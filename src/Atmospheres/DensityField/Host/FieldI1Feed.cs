using System;
using System.Threading;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField.I1Input;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.DensityField.Terrain;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.WeatherState;
using Unity.Collections;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // S0 P20 THE FIELD READS THE GENERATOR'S I1 (D-P20-3 item (1); S0-PLAN P20 Done "the stub I1 of P03 is replaced in the host by the
    // generator's I1"; P20B-CHECK A4.5 / C5). The engine side of FieldI1FeedCore, on the main thread of the game host (S0FieldHost) and the
    // player's field-i1 scene:
    //   READ BACK: every keyframe the generator (GeneratorI1Host) holds Ready and the CPU does not have is read back from its GPU buffer by
    //     AsyncGPUReadback in ReadbackChunks pieces, ONE PIECE ISSUED PER FRAME (the copy into the managed buffer happens in each piece's
    //     callback, ~2 MB, so no frame copies the whole 47 MB). Before each piece the keyframe must still be Ready at the same UT in the
    //     same buffer (a buffer the plan freed and rebuilds is never read; the read is dropped). A readback request copies at its place in
    //     the GPU's order, so later regime slices into a reused buffer cannot reach it.
    //   DECODE AND BUILD on one worker thread at a time (below-normal priority, at most half the cores in the reader's loop): the decode
    //     (FieldI1Keyframe.FromBytes), then FieldI1Reader.Build into a scratch map.
    //   APPLY (TakeApply, main thread): the scratch bytes into the field's map, the reader's vertical map into the field; the caller then
    //     calls FieldHostRenderer.UpdateWeather. The fallback puts the stub's bytes and the terrain map back.
    //     APPLY HITCH: ApplyFrame first stages the pending change into the renderer's back textures over StageSteps frames
    //     (FieldHostRenderer.StageWeather), then TakeApply and the swap run in one frame.
    // Off: Dispose waits for the worker (<= 2 s); RestoreStub puts the stub back on the CPU (the host binds that field again when switched on).
    // M1 (FIELD-I1-CHECK deviation 10, no garbage per build): two vertical maps of the map's grid are kept and the build rewrites the one the
    // field does not hold (FieldI1Reader.Buffers; the field, the renderer's textures and the lay schedule read only the held one), the value
    // scratch is kept, and a decode overwrites the keyframe the core dropped last. LastBuild.Vertical is therefore valid only until the next
    // build but one (nothing reads it; the rows take the scalars and bands).
    internal sealed class FieldI1Feed : IDisposable
    {
        // [CLAUDE] pieces of one keyframe readback (47.2 MB / 24 = 1.97 MB per piece, a quarter face)
        internal const int ReadbackChunks = 24;

        private readonly DensityFieldSlice field;
        private readonly FieldVerticalMap terrain;
        private readonly byte[] stubRgba;
        private readonly float stubX0, stubY0;
        private readonly FieldWeatherMap scratch;
        private readonly float lvM;
        private readonly int threads;
        internal readonly FieldI1FeedCore Core = new FieldI1FeedCore();

        // GF1 FOLLOW (D-GF-1): the stub's chart (P03's geographic frame about the place the feed was made for, the map's rect as built), the
        // chart the field shows (Applied: the stub's, or the last applied build's), the chart the next build is made in (Target, set by the
        // game host every frame from FieldChart.Next; null = the chart shown, so the player's scenes build about the stub's place as
        // before) and P11's rasters for the builds in a moved chart (null: the terrain map, which then only serves the stub's rect).
        internal readonly FieldChart StubChart;
        internal FieldChart Applied { get; private set; }
        internal FieldChart Target;
        private readonly FieldI1Reader.Ground ground;
        private FieldChart jobChart;

        // the readback in flight
        private readonly byte[] raw = new byte[I1Layout.KeyframeBytes()];
        private int readBuffer = -1, readIssued, readArrived, readGeneration;
        private double readUt = double.NaN;
        private volatile bool readError;

        // the worker's job
        private Thread worker;
        private volatile bool jobDone = true;
        private FieldI1Step jobKind;
        private FieldI1Keyframe decoded;
        private double decodeUt = double.NaN;
        private FieldI1Reader.Result built;
        private string jobError;
        private bool decodePending;
        // M1: the two reused vertical maps (null until built) and the build's buffers
        private readonly FieldVerticalMap[] pool = new FieldVerticalMap[2];
        private readonly FieldI1Reader.Buffers buffers = new FieldI1Reader.Buffers();

        // rows
        internal int Readbacks { get; private set; }
        internal int ReadbacksDropped { get; private set; }
        internal FieldI1Reader.Result LastBuild { get; private set; }
        internal string LastError { get; private set; }

        internal FieldI1Feed(DensityFieldSlice field, double lat0Deg, double lon0Deg, double radiusM, float lvM, FieldI1Reader.Ground ground = null)
        {
            if (field == null) throw new ArgumentNullException("field");
            this.field = field;
            terrain = field.Vertical;
            stubRgba = (byte[])field.Map.Rgba.Clone();
            stubX0 = field.Map.OriginXM;
            stubY0 = field.Map.OriginYM;
            scratch = field.Map.Copy();
            this.lvM = lvM;
            this.ground = ground;
            threads = Math.Max(1, Environment.ProcessorCount / 2);
            StubChart = FieldChart.OfStub(new CloudRender.PlaceFrame(lat0Deg, lon0Deg, radiusM), field.Map);
            Applied = StubChart;
        }

        // GF1 rows: builds that moved the chart, and the last move's kind
        internal int ChartMoves { get; private set; }

        // GF1 (D-GF-1 F5) THE POSITION CHECK: the field's map at a chart point against the O3 blend of the shown bracket at that point's
        // latitude / longitude as the game reports them (independent of the chart's inverse). False without a shown generator bracket.
        internal bool PositionCheck(double latDeg, double lonDeg, double chartX, double chartY, out double mapCu, out double mapSc, out double i1Cu, out double i1Sc)
        {
            mapCu = mapSc = i1Cu = i1Sc = double.NaN;
            if (Core.Shown != FieldI1Shown.Generator) return false;
            FieldI1Keyframe a = Core.Find(Core.ShownKeyA), b = Core.Find(Core.ShownKeyB);
            if (a == null || b == null || !(b.Ut > a.Ut)) return false;
            double alpha = Core.ShownAlpha, dk = b.Ut - a.Ut;
            var s = new float[4];
            FieldI1Reader.Blend(a, b, alpha, alpha * dk, (1.0 - alpha) * dk, latDeg, lonDeg, Applied.Place.RadiusM, s);
            i1Cu = Math.Max(0f, Math.Min(1f, s[0]));
            i1Sc = Math.Max(0f, Math.Min(1f, s[1]));
            var m = new float[4];
            field.Map.Sample((float)chartX, (float)chartY, m);
            mapCu = m[0];
            mapSc = m[1];
            return true;
        }

        internal WeatherStateSource Source { get { return Core.Shown == FieldI1Shown.Generator ? WeatherStateSource.Generator : WeatherStateSource.PaintedStub; } }

        internal string Status { get { return Core.Status; } }

        // ONE FRAME (main thread). gen: the generator (null: not running, notRunning says why); weatherUt: I12's WeatherUt.
        internal void Frame(GeneratorI1Host gen, double weatherUt, double realNow, string notRunning)
        {
            Frame(gen, null, weatherUt, realNow, notRunning);
        }

        // GF-BUGS-1 item 1 (k20b 20261219-005257 warp.pass: at 1 000x / 10 000x / 100 000x the field showed the stub the whole pass, "no
        // bracket at WeatherUt", smooth.applies 0): above R3's margin rate (529x) I12 names class W, the full classes' plan builds nothing
        // (RdfKeyframePlan.LevelOf -1), and the game host ran no warp tier. Now the field reads the FIRST source with a bracket at WeatherUt:
        // the full classes' keyframes, else the warp tier's complete states (warp, WarpTierHost) while their lag behind WeatherUt stays
        // within MaxWarpLagStrides strides; with neither, the source that is building (the full classes while their plan has a level, else
        // the tier). A change of source drops the CPU keyframes and holds the last build (FieldI1FeedCore.SourceChanged).
        internal const double MaxWarpLagStrides = 2.0;
        private II1KeySource source;
        internal bool ReadsWarpTier { get; private set; }
        // GF-BUGS-1 check F1 / F3: the source's serial (one per switch) and the running build's; whether the field SHOWS a build made from the
        // warp tier's states (latched at the apply, false on the stub) and the count of such builds applied
        private int sourceSerial, jobSourceSerial;
        private bool jobFromWarp;
        internal bool ShowsWarpTier { get; private set; }
        internal int WarpBuildsShown { get; private set; }

        internal void Frame(GeneratorI1Host gen, WarpTierHost warp, double weatherUt, double realNow, string notRunning)
        {
            frameNo++;
            chunkDue = false;
            // a finished decode joins the CPU keyframes
            if (jobDone && decodePending)
            {
                decodePending = false;
                if (jobError != null)
                {
                    // M3: a failed decode leaves the drawn bracket as it is (TakeApply's stub fallback is for failed builds only)
                    LastError = jobError;
                    Core.DecodeFailed(decodeUt, jobError);
                    jobError = null;
                }
                else if (decoded != null) Core.Add(decoded);
                decoded = null;
            }
            FieldI1Keyframe ka, kb;
            if (gen == null)
            {
                source = null;
                ReadsWarpTier = false;
                DropRead();
                Core.Keep(u => false);
                Step(Core.Decide(false, 0, 0, weatherUt, realNow, !Idle || InSwapWindow, notRunning ?? "the generator is not running", out ka, out kb), null, null, weatherUt);
                return;
            }
            int a, b;
            double alpha;
            bool bracket = gen.TryBracket(weatherUt, out a, out b, out alpha);
            II1KeySource src = gen;
            string why = bracket ? "" : FieldI1FeedCore.NoBracketReason(gen.KeyframesReady, gen.KeyPackOverflows);
            if (!bracket && warp != null)
            {
                int wa, wb;
                double walpha, lag;
                if (warp.TryBracket(weatherUt, out wa, out wb, out walpha, out lag) && lag <= MaxWarpLagStrides * warp.Plan.StrideS)
                {
                    bracket = true;
                    a = wa;
                    b = wb;
                    src = warp;
                }
                else if (gen.Plan.Level < 0)
                {
                    src = warp;
                    why = "warp tier: no two complete states at WeatherUt yet (" + warp.Frames + " states built, stride "
                          + warp.Plan.StrideS.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " s)";
                }
            }
            if (source != null && !ReferenceEquals(src, source))
            {
                DropRead();
                Core.SourceChanged(realNow);
                sourceSerial++;
            }
            source = src;
            ReadsWarpTier = ReferenceEquals(src, warp);
            // GF-BUGS-1 check F2: a state is a pure function of its UT, so the warp tier's keyframes on the CPU stay while they are at or
            // after the bracket's lower UT, even when the tier recycled their slot (it recycles a slot about one stride after its state)
            if (ReadsWarpTier && bracket)
            {
                double lowUt = src.KeyUtOf(a);
                Core.Keep(u => u >= lowUt || ReadyBuffer(src, u) >= 0);
            }
            else Core.Keep(u => ReadyBuffer(src, u) >= 0);
            ReadBack(src);
            // GF1: a target chart other than the one shown asks for a move build (shown on the generator only: from the stub the next build
            // is a fresh one anyway)
            bool move = Target != null && !ReferenceEquals(Target, Applied) && Core.Shown == FieldI1Shown.Generator;
            // GF3 fix (code check 6): the coarse level only while it is wanted; a wanted level without a cube asks for a build at once (as
            // a move: no O3 wait), a level no longer wanted drops its cube
            if (!BuildCoarse && Coarse != null)
            {
                Coarse = null;
                CoarseVersion++;
            }
            if (BuildCoarse && Coarse == null && Core.Shown == FieldI1Shown.Generator && !Applied.Stub) move = true;
            FieldI1Step s = Core.Decide(bracket, bracket ? src.KeyUtOf(a) : 0, bracket ? src.KeyUtOf(b) : 0, weatherUt, realNow, !Idle || InSwapWindow, why, move, out ka, out kb);
            Step(s, ka, kb, weatherUt);
        }

        // no job running and nothing waiting to be applied
        private bool Idle { get { return jobDone && !applyPending && !decodePending; } }

        private void Step(FieldI1Step s, FieldI1Keyframe a, FieldI1Keyframe b, double weatherUt)
        {
            if (s == FieldI1Step.None) return;
            if (s == FieldI1Step.RestoreStub)
            {
                jobKind = FieldI1Step.RestoreStub;
                jobDone = true;
                built = null;
                applyPending = true;
                pendingSerial++;
                return;
            }
            // the reused vertical map the field does not hold (field.Vertical changes only on the main thread, in TakeApply / RestoreStub, never
            // while a build runs)
            int slot = pool[0] != null && ReferenceEquals(pool[0], field.Vertical) ? 1 : 0;
            buffers.Into = pool[slot];
            // GF1: the build's chart (the target, else the chart shown; the stub's chart when the field shows the stub and no target is set)
            FieldChart chart = Target ?? Applied;
            jobChart = chart;
            // GF-BUGS-1 check F1 / F3: the source the build is made from (a switch while it runs makes it a previous source's build)
            jobSourceSerial = sourceSerial;
            jobFromWarp = ReadsWarpTier;
            // gf-pkg-6 fix 2a: the chart and cube shown now (only an apply changes them, and none runs while the build is pending)
            FieldChart shownChart = Applied;
            FieldCoarseCube shownCube = Coarse;
            Start(FieldI1Step.BuildGenerator, () =>
            {
                // the scratch's rect onto the chart's (its warp bytes roll with it; F3)
                if (scratch.OriginXM != (float)chart.RectX0 || scratch.OriginYM != (float)chart.RectY0) scratch.MoveOrigin((float)chart.RectX0, (float)chart.RectY0);
                // the stub's chart keeps the bind's terrain map (its own rect; bit for bit as before GF1); an anchor chart samples P11's rasters
                // per texel (the terrain map then gives only its blend depth), without rasters flat ground
                FieldVerticalMap t = chart.Stub || ground != null ? terrain : null;
                built = FieldI1Reader.Build(scratch, t, chart.Stub ? null : ground, field.Types, field.GroundM, chart.Place, a, b, weatherUt, lvM, threads, buffers);
                pool[slot] = built.Vertical;
                // GF3: the coarse far level from the same bracket and UT (the back cube; the front one is the renderer's until TakeApply)
                coarseBackValid = false;
                if (BuildCoarse && !chart.Stub)
                {
                    coarseBack.Build(a, b, weatherUt, chart.Place.RadiusM, field.Types, field.GroundM, ground, threads, lvM);
                    // GF-PKG-2 item 1: the far level's lift (the chart's lift tiles stop at its edge), the chart's blend depth
                    coarseBack.PrepareLift(field.Types, built.Vertical != null ? built.Vertical.BlendDepthM : 0f);
                    coarseBackRim = coarseBack.RimDifference(scratch, chart.Place, CoarseRimM);
                    coarseBackValid = true;
                }
                JumpRows(shownChart, shownCube, chart);
            });
        }

        // gf-pkg-6 (APPLY-COST-ANALYSIS fix 2a) THE D-OPT-1 JUMP ROW ON THE WORKER: the old map, chart and cube are constant while the build
        // is pending, so its three candidates (the chart change, the cube change, a blended apply's swap step) are made at the end of the
        // build; TakeApply picks among them as before and makes them on the main thread only if the chart or cube shown changed meanwhile
        private FieldChart jumpChart;
        private FieldCoarseCube jumpCube;
        private double jumpOnBody = double.NaN, jumpCubes = double.NaN, jumpSwapStep = double.NaN;

        private void JumpRows(FieldChart shownChart, FieldCoarseCube shownCube, FieldChart chart)
        {
            jumpChart = shownChart;
            jumpCube = shownCube;
            jumpOnBody = jumpCubes = jumpSwapStep = double.NaN;
            if (shownChart != null && !shownChart.Stub) jumpOnBody = MeanCoverChangeOnBody(field.Map, shownChart.Place, scratch, chart.Place, 32);
            if (coarseBackValid && shownCube != null)
            {
                jumpCubes = MeanCubeChange(shownCube, coarseBack, 8);
                jumpSwapStep = shownChart != null && !shownChart.Stub ? shownCube.RimDifference(field.Map, shownChart.Place, (double)field.Map.Nx * field.Map.TexelM, 32) : 0.0;
            }
        }

        // GF3 THE COARSE FAR LEVEL (FieldCoarseCube; DESIGN 2.4): built with every generator build in an anchor chart while BuildCoarse is
        // set (the game host: always; the player's scenes: never), double-buffered (the worker writes the back cube, TakeApply swaps), the
        // renderer uploads the front one (Coarse, CoarseVersion). CoarseRimM: the rim inside the chart's edge over which the chart blends
        // into the cube (DESIGN 2.4: 32 km); CoarseRimDifference: the last applied build's mean |chart - cube| there (GF3 Done < 2/255).
        internal const float CoarseRimM = 32000f;
        internal volatile bool BuildCoarse;
        private FieldCoarseCube coarseFront = new FieldCoarseCube(), coarseBack = new FieldCoarseCube();
        private bool coarseBackValid;
        private double coarseBackRim = double.NaN;
        internal FieldCoarseCube Coarse { get; private set; }
        internal int CoarseVersion { get; private set; }
        internal double CoarseRimDifference { get; private set; } = double.NaN;
        internal double CoarseBuildSeconds { get { return Coarse != null ? Coarse.Seconds : double.NaN; } }

        private bool applyPending;

        // MAIN THREAD: applies a finished build (or the stub) to the field; true when the renderer must call UpdateWeather.
        internal bool TakeApply()
        {
            if (!jobDone) return false;
            if (jobError != null)
            {
                LastError = jobError;
                string error = jobError;
                jobError = null;
                if (jobKind != FieldI1Step.BuildGenerator)
                {
                    // M3: a failed DECODE (a keyframe read back, often the one ahead) leaves the drawn bracket as it is; the keyframe is read
                    // again while the generator holds it Ready
                    Core.DecodeFailed(decodeUt, error);
                    return false;
                }
                applyPending = false;
                built = null;
                Core.BuildFailed(error);
                if (Core.Shown == FieldI1Shown.Generator) return ApplyStub();
                return false;
            }
            if (!applyPending) return false;
            applyPending = false;
            if (jobKind == FieldI1Step.RestoreStub) return ApplyStub();
            if (jobKind != FieldI1Step.BuildGenerator || built == null) return false;
            // D-OPT-1 THE SMOOTHNESS ROW (code check fix 2: chart-free): an apply is the field's only step between frames; its size is the
            // mean |change| of the two covers at the SAME BODY POINTS (the new map's every 32nd texel per axis, the old map read where that
            // point lies in the old chart), so moves and re-anchors count as well; NaN (not counted) when under a quarter of the points lie
            // in the old map
            // GF-PKG-2 item 3: a build from or into the warp tier's states is shown through the W-state blend (FieldHostRenderer): its step is
            // the cube change, spread over the blend's frames (the host's row multiplies it by each frame's weight step)
            bool blended = (jobFromWarp || ShowsWarpTier) && coarseBackValid && Coarse != null && Core.Shown == FieldI1Shown.Generator;
            LastApplyBlended = blended;
            LastSwapStep = double.NaN;
            // gf-pkg-6 fix 2a: the worker's candidates hold while the chart and cube shown are those of the build's start
            bool rowsReady = ReferenceEquals(jumpChart, Applied) && ReferenceEquals(jumpCube, Coarse);
            if (blended)
            {
                LastApplyJump = rowsReady ? jumpCubes : MeanCubeChange(Coarse, coarseBack, 8);
                ApplyJumps++;
                // check F12: the swap frame's own cover step: inside the old chart the old chart's texels give way to the old cube at w 0
                // (mean of max(|Cu|, |deck|) difference over every 32nd chart texel; 0 for an old stub chart)
                LastSwapStep = rowsReady ? jumpSwapStep
                    : Applied != null && !Applied.Stub ? Coarse.RimDifference(field.Map, Applied.Place, (double)field.Map.Nx * field.Map.TexelM, 32) : 0.0;
            }
            else if (Core.Shown == FieldI1Shown.Generator && jobChart != null && Applied != null && !Applied.Stub)
            {
                // every 32nd texel: 1 024 points, ~0.1 ms (on the worker since gf-pkg-6, JumpRows)
                double jump = rowsReady ? jumpOnBody : MeanCoverChangeOnBody(field.Map, Applied.Place, scratch, jobChart.Place, 32);
                // GF-BUGS-1 item 1: under rails warp the camera's nadir moves thousands of km between two builds (1 000x in an orbit: ~2 200 km
                // per real second, a build every ~2.3 s), so two charts never overlap and the chart's row stays NaN (k20b warp.pass applies
                // 0 at every rate); the coarse cubes (old front, new back) cover the whole body at the same directions: their change counts
                // where the charts cannot be compared
                if (double.IsNaN(jump) && coarseBackValid && Coarse != null) jump = rowsReady ? jumpCubes : MeanCubeChange(Coarse, coarseBack, 8);
                if (!double.IsNaN(jump))
                {
                    LastApplyJump = jump;
                    ApplyJumps++;
                }
            }
            jumpChart = null;
            jumpCube = null;
            // gf-pkg-6 fix 2b: the map's bytes staged into the CPU back map during the staging (StepMapBack) become the field's by a
            // reference flip; else (not staged: the one-frame path) the copy as before
            if (mapBack != null && backSerial == pendingSerial)
            {
                CopyRows(scratch.Rgba, mapBack, field.Map.Nx * 4, backRows, field.Map.Ny - backRows);
                mapBack = field.Map.ExchangeBytes(mapBack);
                MapFlips++;
            }
            else Buffer.BlockCopy(scratch.Rgba, 0, field.Map.Rgba, 0, scratch.Rgba.Length);
            backSerial = -1;
            // GF1: the field's map takes the build's rect with its bytes (the warp bytes were rolled in the scratch)
            field.Map.OriginXM = scratch.OriginXM;
            field.Map.OriginYM = scratch.OriginYM;
            // S0 P20 R3: the frame's covers are now the field's map (the same bytes; the GPU's _FsMap), not the scratch the next build rewrites
            built.Vertical.RebindCovers(field.Map);
            field.Vertical = built.Vertical;
            LastBuild = built;
            // GF3: the build's coarse cube becomes the front one in the same frame as its chart
            if (coarseBackValid)
            {
                FieldCoarseCube c = coarseFront;
                coarseFront = coarseBack;
                coarseBack = c;
                coarseBackValid = false;
                Coarse = coarseFront;
                CoarseVersion++;
                CoarseRimDifference = coarseBackRim;
                if (blended) BlendVersion = CoarseVersion;
            }
            if (jobChart != null && !ReferenceEquals(jobChart, Applied))
            {
                if (jobChart.Move != FieldChartMove.Reset || !Applied.Stub) ChartMoves++;
                Applied = jobChart;
            }
            bool current = jobSourceSerial == sourceSerial;
            Core.AppliedGenerator(built.KeyUtA, built.KeyUtB, built.Alpha, current);
            ShowsWarpTier = jobFromWarp;
            if (jobFromWarp) WarpBuildsShown++;
            built = null;
            return true;
        }

        // D-OPT-1: the last same-chart apply's mean |cover change| (Cu and deck, 0..1) and the count of such applies
        internal double LastApplyJump { get; private set; } = double.NaN;
        internal int ApplyJumps { get; private set; }
        // GF-PKG-2 item 3: the last apply goes through the W-state blend (its cube's version: BlendVersion), and the last build job's real
        // seconds on the worker (the blend's length: the next state is about that far away)
        internal bool LastApplyBlended { get; private set; }
        internal int BlendVersion { get; private set; } = -1;
        internal double LastJobSeconds { get; private set; } = double.NaN;
        // check F12: a blended apply's swap-frame cover step (the old chart's detail against the old cube; NaN for an unblended apply)
        internal double LastSwapStep { get; private set; } = double.NaN;

        // the mean |cover change| (Cu and deck, 0..1) of two cubes at every stride-th interior face texel (the same directions in both)
        internal static double MeanCubeChange(FieldCoarseCube before, FieldCoarseCube after, int stride)
        {
            double sum = 0.0;
            int n = 0;
            const int g = FieldCoarseCube.G;
            for (int f = 0; f < FieldCoarseCube.Faces; f++)
            for (int j = 1; j <= FieldCoarseCube.N; j += stride)
            for (int i = 1; i <= FieldCoarseCube.N; i += stride)
            {
                int k = ((f * g + j) * g + i) * 4;
                sum += (Math.Abs(after.Map[k] - before.Map[k]) + Math.Abs(after.Map[k + 1] - before.Map[k + 1])) / 510.0;
                n++;
            }
            return n > 0 ? sum / n : double.NaN;
        }

        internal static double MeanCoverChangeOnBody(FieldWeatherMap before, CloudRender.PlaceFrame beforePlace, FieldWeatherMap after,
            CloudRender.PlaceFrame afterPlace, int stride)
        {
            double sum = 0.0;
            int n = 0, all = 0;
            var s = new float[4];
            double bx1 = before.OriginXM + before.Nx * before.TexelM, by1 = before.OriginYM + before.Ny * before.TexelM;
            for (int j = 0; j < after.Ny; j += stride)
            for (int i = 0; i < after.Nx; i += stride)
            {
                all++;
                double x = after.OriginXM + (i + 0.5) * after.TexelM, y = after.OriginYM + (j + 0.5) * after.TexelM;
                double bx, by;
                beforePlace.ChartOf(afterPlace.Inverse(x, y), out bx, out by);
                if (!(bx >= before.OriginXM && bx < bx1 && by >= before.OriginYM && by < by1)) continue;
                before.Sample((float)bx, (float)by, s);
                int k = (j * after.Nx + i) * 4;
                sum += (Math.Abs(after.Rgba[k] / 255.0 - s[0]) + Math.Abs(after.Rgba[k + 1] / 255.0 - s[1])) / 2.0;
                n++;
            }
            return n > 0 && n * 4 >= all ? sum / n : double.NaN;
        }

        private bool ApplyStub()
        {
            RestoreStub();
            return true;
        }

        // APPLY HITCH: what the next TakeApply puts into the field, for the renderer's staged back set (FieldHostRenderer.StageWeather):
        // a finished build's map bytes (the scratch) and vertical map, or the stub's bytes and the terrain map; serial changes with every
        // new pending change. False: TakeApply applies nothing, or it handles a failed job (that path updates the renderer at once).
        // Nothing rewrites these while the change is pending (no build or decode starts until it is applied: Idle).
        private int pendingSerial;

        internal bool PendingWeather(out byte[] rgba, out FieldVerticalMap vertical, out int serial)
        {
            rgba = null;
            vertical = null;
            serial = pendingSerial;
            if (!jobDone || jobError != null || !applyPending) return false;
            if (jobKind == FieldI1Step.RestoreStub)
            {
                rgba = stubRgba;
                vertical = terrain;
                return true;
            }
            if (jobKind != FieldI1Step.BuildGenerator || built == null) return false;
            rgba = scratch.Rgba;
            vertical = built.Vertical;
            return true;
        }

        // What one ApplyFrame did.
        // Held (GF-PKG-2 check F10): a staged change is ready and waits for the renderer's W-state blend (nothing applied)
        internal enum ApplyStep { None, Staged, Swapped, Updated, Held }

        // APPLY HITCH (FIELD-I1 merge row field_i1_apply_frames_over_bar, D-FPS-3): main-thread milliseconds of the last frame that applied a change
        // (TakeApply, then SwapWeather or UpdateWeather) and of its TakeApply alone (the CPU field's 4 MB map copy).
        internal double LastApplyMs { get; private set; }
        internal double LastTakeApplyMs { get; private set; }

        // ONE FRAME OF THE APPLY (main thread, after Frame), the game host's and the player's: a pending change is staged into the
        // renderer's back set, one slice per frame (Staged); in the frame after the last slice the CPU field takes it (TakeApply) and the
        // back set is drawn from that frame on (SwapWeather; Swapped). A change the renderer cannot stage and a failed job's stub apply
        // at once (TakeApply, UpdateWeather; Updated). stage false: always at once (the player's sync comparison only).
        // The added latency: StageSteps frames (33 at the 1 024^2 grid) before the frame that applies; the O3 blend holds meanwhile.
        // GF-PKG-2 item 3: holdSwap (the renderer's W-state blend still runs): a staged change waits, staged, until the blend has ended.
        internal ApplyStep ApplyFrame(FieldHostRenderer renderer, bool stage = true, bool holdSwap = false)
        {
            ApplyStep step = ApplyFrameCore(renderer, stage, holdSwap);
            bool applied = step == ApplyStep.Swapped || step == ApplyStep.Updated;
            if (applied) lastApplyFrameNo = frameNo;
            // gf-pkg-6 fix 1: the readback piece Frame left to this call goes out now unless this frame applied a change (or is the
            // frame after one); else it waits for the frame after the swap's two
            // code check F2: a piece's ~2 MB copy lands in its callback 1-3 frames later, so none goes out while a staged set is held
            // Ready or within the last ReadbackSwapLead staging steps (the copy would land in the swap's two frames)
            bool nearSwap = step == ApplyStep.Held || step == ApplyStep.Staged && renderer != null && renderer.StageStepsLeft <= ReadbackSwapLead;
            if (chunkDue && !applied && !InSwapWindow && !nearSwap) IssueDueChunk();
            chunkDue = false;
            return step;
        }

        private ApplyStep ApplyFrameCore(FieldHostRenderer renderer, bool stage, bool holdSwap)
        {
            byte[] rgba;
            FieldVerticalMap vm;
            int serial;
            FieldHostRenderer.Stage st = FieldHostRenderer.Stage.Unstageable;
            if (stage && PendingWeather(out rgba, out vm, out serial)) st = renderer.StageWeather(rgba, vm, serial);
            else if (renderer.Staging) renderer.CancelStage();
            // gf-pkg-6 fix 2b: one slice of the CPU map per staging (or held) frame, so that the swap frame only flips the reference
            if (st == FieldHostRenderer.Stage.Staging || holdSwap && st == FieldHostRenderer.Stage.Ready) StepMapBack();
            if (st == FieldHostRenderer.Stage.Staging) return ApplyStep.Staged;
            if (holdSwap && st == FieldHostRenderer.Stage.Ready) return ApplyStep.Held;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!TakeApply()) return ApplyStep.None;
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (st == FieldHostRenderer.Stage.Ready) renderer.SwapWeather();
            else renderer.UpdateWeather();
            long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
            double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            LastTakeApplyMs = (t1 - t0) * f;
            LastApplyMs = (t2 - t0) * f;
            return st == FieldHostRenderer.Stage.Ready ? ApplyStep.Swapped : ApplyStep.Updated;
        }

        // gf-pkg-6 (APPLY-COST-ANALYSIS fix 2b) THE CPU BACK MAP: the pending build's map bytes (the scratch) are copied into it in
        // MapBackSlices row slices, one per staging frame (as the renderer's GPU back set; 64 rows = 256 KB at the 1 024^2 grid), and
        // TakeApply flips it with the field's map (FieldWeatherMap.ExchangeBytes) instead of copying 4 MB in the swap frame. [CLAUDE] 16
        // slices: the renderer's map slicing, inside the 33 staging frames
        internal const int MapBackSlices = 16;
        private byte[] mapBack;
        private int backSerial = -1, backRows;
        // the swaps that flipped the staged CPU map (the rest copied in the swap frame)
        internal int MapFlips { get; private set; }

        private void StepMapBack()
        {
            if (jobKind != FieldI1Step.BuildGenerator || built == null || !applyPending) return;
            FieldWeatherMap m = field.Map;
            if (mapBack == null || mapBack.Length != m.Rgba.Length) mapBack = new byte[m.Rgba.Length];
            if (backSerial != pendingSerial)
            {
                backSerial = pendingSerial;
                backRows = 0;
            }
            if (backRows >= m.Ny) return;
            backRows += CopyRows(scratch.Rgba, mapBack, m.Nx * 4, backRows, SliceRows(m.Ny));
        }

        internal static int SliceRows(int ny)
        {
            return (ny + MapBackSlices - 1) / MapBackSlices;
        }

        // rows [fromRow, fromRow + rows) of rowBytes each from src into dst (clipped to the arrays); returns the rows copied
        internal static int CopyRows(byte[] src, byte[] dst, int rowBytes, int fromRow, int rows)
        {
            int total = Math.Min(src.Length, dst.Length) / rowBytes;
            int n = Math.Max(0, Math.Min(rows, total - fromRow));
            if (n > 0) Buffer.BlockCopy(src, fromRow * rowBytes, dst, fromRow * rowBytes, n * rowBytes);
            return n;
        }

        // gf-pkg-6 (APPLY-COST-ANALYSIS fix 1) NO WORKER JOB IN A SWAP'S TWO FRAMES: the frame that applied a change (ApplyFrame Swapped /
        // Updated) and the frame after it start no build, no decode and issue no readback piece (the same two frames as the coarse
        // upload's hold, S0ApplyLog.UploadHold); they start from the frame after. frameNo counts Frame calls (one per game frame).
        private int frameNo, lastApplyFrameNo = int.MinValue / 2;
        private bool chunkDue;
        private II1KeySource chunkSource;

        internal static bool SwapWindow(int frame, int lastApplyFrame)
        {
            return frame - lastApplyFrame >= 0 && frame - lastApplyFrame <= 1;
        }

        private bool InSwapWindow { get { return SwapWindow(frameNo, lastApplyFrameNo); } }

        // a build is finished and its change is pending: this frame's ApplyFrame may swap it in
        private bool SwapMayCome { get { return jobDone && applyPending; } }

        // [CLAUDE] 3: AsyncGPUReadback callbacks arrive 1-3 frames after the request (GF-PKG-6-DFPS9-CODE-CHECK F2)
        internal const int ReadbackSwapLead = 3;

        private void IssueDueChunk()
        {
            if (readBuffer < 0 || readIssued >= ReadbackChunks || chunkSource == null) return;
            IssueChunk(chunkSource.I1(readBuffer), readIssued);
            readIssued++;
        }

        // APPLY-COST (measurement rows, product side flags only): a worker job (a build or a decode) runs now
        internal bool JobRunning { get { return !jobDone; } }

        // The stub's map and the terrain map back into the field (CPU; the caller updates the renderer if it is bound).
        internal void RestoreStub()
        {
            FieldI1Reader.RestoreStub(field.Map, stubRgba);
            // GF3: the stub has no far level (the coarse cube is the generator's)
            if (Coarse != null)
            {
                Coarse = null;
                CoarseVersion++;
            }
            // GF1 (R9): the stub is painted about its own place: its rect and chart come back with it, and the scratch starts from them
            field.Map.OriginXM = stubX0;
            field.Map.OriginYM = stubY0;
            if (jobDone)
            {
                Buffer.BlockCopy(stubRgba, 0, scratch.Rgba, 0, stubRgba.Length);
                scratch.OriginXM = stubX0;
                scratch.OriginYM = stubY0;
            }
            field.Vertical = terrain;
            Applied = StubChart;
            ShowsWarpTier = false;
            Core.AppliedStub();
        }

        // ---------------------------------------------------------------- readback

        private static int ReadyBuffer(II1KeySource src, double ut)
        {
            for (int k = 0; k < src.KeyBuffers; k++)
                if (src.KeyReady(k) && src.KeyUtOf(k) == ut) return k;
            return -1;
        }

        private void DropRead()
        {
            if (readBuffer >= 0) ReadbacksDropped++;
            readBuffer = -1;
            readGeneration++;
            readUt = double.NaN;
        }

        private void ReadBack(II1KeySource src)
        {
            if (readBuffer >= 0)
            {
                // the keyframe must still be Ready in its buffer before every piece; else the read is dropped. GF-BUGS-1 check F2: a read whose
                // pieces have ALL arrived is complete in raw (its copies were taken before any reuse of the buffer) and is never dropped
                bool complete = readArrived >= ReadbackChunks && !readError;
                if (!complete && (!src.KeyReady(readBuffer) || src.KeyUtOf(readBuffer) != readUt || readError))
                {
                    DropRead();
                    readError = false;
                    return;
                }
                if (readIssued < ReadbackChunks)
                {
                    // gf-pkg-6 fix 1: not in a swap's two frames; while a finished build waits to be swapped in, the piece waits for
                    // this frame's ApplyFrame (issued there when the frame applies nothing)
                    if (InSwapWindow) return;
                    if (SwapMayCome)
                    {
                        chunkDue = true;
                        chunkSource = src;
                        return;
                    }
                    IssueChunk(src.I1(readBuffer), readIssued);
                    readIssued++;
                    return;
                }
                if (readArrived < ReadbackChunks || !Idle || InSwapWindow) return;
                // complete: decode on the worker
                double ut = readUt;
                readBuffer = -1;
                Readbacks++;
                decodePending = true;
                decodeUt = ut;
                // M1: into the keyframe the core dropped last (no build runs now: Idle)
                FieldI1Keyframe reuse = Core.TakeSpare();
                Start(FieldI1Step.None, () => { decoded = FieldI1Keyframe.FromBytes(raw, ut, reuse); });
                return;
            }
            if (!Idle) return;
            // the next Ready keyframe the CPU lacks (the earliest first: the bracket before the one ahead)
            int pick = -1;
            for (int k = 0; k < src.KeyBuffers; k++)
            {
                if (!src.KeyReady(k) || Core.Has(src.KeyUtOf(k))) continue;
                if (pick < 0 || src.KeyUtOf(k) < src.KeyUtOf(pick)) pick = k;
            }
            if (pick < 0) return;
            readBuffer = pick;
            readUt = src.KeyUtOf(pick);
            readIssued = 0;
            readArrived = 0;
            readError = false;
            readGeneration++;
        }

        private void IssueChunk(UnityEngine.ComputeBuffer buffer, int chunk)
        {
            int size = raw.Length / ReadbackChunks, offset = chunk * size;
            if (chunk == ReadbackChunks - 1) size = raw.Length - offset;
            int generation = readGeneration;
            AsyncGPUReadback.Request(buffer, size, offset, req =>
            {
                if (generation != readGeneration) return;
                if (req.hasError)
                {
                    readError = true;
                    return;
                }
                NativeArray<byte> data = req.GetData<byte>();
                NativeArray<byte>.Copy(data, 0, raw, offset, size);
                readArrived++;
            });
        }

        // ---------------------------------------------------------------- the worker

        private void Start(FieldI1Step kind, Action job)
        {
            jobKind = kind;
            jobDone = false;
            jobError = null;
            if (kind == FieldI1Step.BuildGenerator)
            {
                applyPending = true;
                pendingSerial++;
            }
            bool timed = kind == FieldI1Step.BuildGenerator;
            worker = new Thread(() =>
            {
                try
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    job();
                    if (timed) LastJobSeconds = watch.Elapsed.TotalSeconds;
                }
                catch (Exception e)
                {
                    jobError = e.GetType().Name + ": " + e.Message;
                }
                finally
                {
                    jobDone = true;
                }
            }) { IsBackground = true, Name = "ReDefinition S0 field I1 input", Priority = ThreadPriority.BelowNormal };
            worker.Start();
        }

        public void Dispose()
        {
            readGeneration++;
            if (worker != null && worker.IsAlive) worker.Join(2000);
            worker = null;
        }
    }
}
