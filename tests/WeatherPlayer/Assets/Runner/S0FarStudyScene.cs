using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.Sites;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // The stub's Cu record everywhere (S0 P04d "stub-wide", labelled stub): a full-screen Cu 0.3 field for the far-design study. Never an
    // acceptance field (S0-PLAN section 3 PAINTED FIELD).
    internal sealed class S0FarStudyCuEverywhere : IWeatherStateView
    {
        private readonly WeatherTexel texel;

        internal S0FarStudyCuEverywhere(StubI1 stub)
        {
            texel = new WeatherTexel(WeatherStateSource.PaintedStub) { HEffM = stub.HEffM, BoundaryLayerDepthM = stub.Cu.TopM - stub.HEffM };
            texel[Genus.Cu] = stub.Cu;
            texel.TotalCover = stub.Cu.Amount;
        }

        public WeatherTexel At(double xEastM, double yNorthM)
        {
            return texel;
        }
    }

    // S0 package P04d, DESIGN STUDY of the far / orbit Cu site design (player only; no production file changed). The march of each candidate
    // is priced INSIDE its march kernel on a full-screen Cu 0.3 field at S0's poses (orbit_nadir, limb, map; S0MarchPoses), with samples,
    // re-queries and the binding step bound logged; the realisation error against a sub-ray reference (REF: exact chords, T1's box filter
    // of one realisation, no light) on 64 x 64 patches, and against the exact enumeration E. Kernels and design notes:
    // S0FarStudyResources/Resources/ReDefinitionS0FarStudy.compute and S0FarStudy.cginc. Light: none (alpha = 1 - T, the nadir-proxy
    // reading of T1 (a), (b), (d)). -mode scene -scene s0-far-study. Output lines p04d.*.
    [WeatherScene("s0-far-study")]
    public class S0FarStudyScene : WeatherSceneBase
    {
        // P04f (S0OverlapLawScene) overrides these; P04d's behaviour is the default.
        protected virtual string Tag { get { return "p04d"; } }
        protected virtual bool FullP04d { get { return true; } }

        protected virtual List<string> PoseNames()
        {
            return new List<string>(S0MarchPoses.Names) { "pcp_nadir" };
        }

        private protected virtual MarchCamera Camera(string name, PlaceFrame place)
        {
            // R7: the study's PCP-band pose (not an S0 pose): nadir at 900 km over the place, north up.
            return name == "pcp_nadir"
                ? new MarchCamera(place.Point(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, PcpNadirAltitudeM), place.Up * -1.0, place.North,
                    S0MarchPoses.FovYDeg, W, H)
                : S0MarchPoses.Pose(name, stub.Cu.TopM);
        }

        // Before the poses (P04f: the GPU check of the shadow share); false stops the run.
        protected virtual bool PreFlight()
        {
            return true;
        }

        // Per-cell constants before the value frames (P04f: _FarCs, step scale); the scale multiplies N_max.
        private protected virtual float CellSetup(string[] cell, MarchConstants k)
        {
            cs.SetVector("_FarCs", new Vector4(1f, 0f, 1f, 32f));
            return 1f;
        }

        // Extra statistics of a cell's product value frame (P04f: the CS counters).
        protected virtual void CellStats(string key, string[] cell, float[] o0, float[] o1)
        {
        }

        protected ComputeShader Cs { get { return cs; } }
        protected int KernelOf(string name) { return kernels[name]; }
        protected static float[] ReadRt(RenderTexture rt) { return Read(rt); }

        // P04g (S0FarSiteScene): further march-type kernels bound like MarchKernels (field textures, STBN, outputs, lists).
        private protected virtual string[] ExtraKernels()
        {
            return new string[0];
        }

        private IEnumerable<string> AllMarchKernels()
        {
            foreach (string k in MarchKernels) yield return k;
            foreach (string k in ExtraKernels()) yield return k;
        }

        private protected const int W = S0MarchPoses.Width, H = S0MarchPoses.Height;
        private const int TileSize = 128;
        // Periodic lattice: N cells per period (power of two: the PCP's top level is the period mean); list margin M cells (>= the largest
        // half footprint of the E cells, limb w_f <= ~830 m -> 12.2 cells).
        private protected const int N = 512, Margin = 16;
        private const int Warm = 90, Timed = 300, WarmE = 10, TimedE = 60, WarmELimb = 3, TimedELimb = 20;
        // strip height of the value frames and timed strips (P04f sets it per cell); a strip above StripAbortS ends its value frame and the
        // cell is skipped (P04f guard against a lost device)
        protected int StripRows = 60;
        private const double StripAbortS = 0.6;
        private bool frameAborted;
        private double frameStripMax;
        private const float CoveredAlpha = 0.01f;
        // P3-v4 2.3's N_crit with floor: k_s p (1 - p) (dY / (eps max(Y_mean, Y_floor)))^2; eps 0.05, Y_floor 0.05 (P3-v4); here p, dY, Y
        // of the flat stand-in (J 0.95 over the S0 sea ~0.1): computed in Run.
        private const float Eps = 0.05f, YFloor = 0.05f;

        private ComputeShader cs, siteCs;
        private readonly Dictionary<string, int> kernels = new Dictionary<string, int>();
        private protected RenderTexture out0, out1, pcp;
        private protected ComputeBuffer pyramid, qBuf, seedBuf, profileBuf, pars, cand, boxes, heads, blockSums, entries;
        private int[] levelOffset;
        private protected int top;
        private protected readonly List<UnityEngine.Object> owned = new List<UnityEngine.Object>();
        private protected float spacing, density, nCrit;
        private protected StubI1 stub;
        private protected ActivationTable activation;

        private static readonly string[] MarchKernels =
        {
            "FarMarchE", "FarMarchEd3", "FarMarchEa", "FarMarchPT", "FarMarchPB", "FarMarchX", "FarM1", "FarRef", "FarOverlapErr", "FarMarchCS",
        };
        // R7: the PCP-band study pose (nadir at 900 km: w_f ~654 m at the centre, n ~76 .. a few hundred toward the disc edge).
        private const double PcpNadirAltitudeM = 900000.0;
        // Candidate (d)'s error check: hashed points per footprint, and the footprints (orbit 72.5 / 130 m, limb 90 / 160 / 210 / 280 m).
        private const int ErrPoints = 65536;
        private static readonly float[] ErrWidths = { 72.5f, 130f, 90f, 160f, 210f, 280f };

        protected struct Patch
        {
            internal string Name;
            internal int X0, Y0, Size, Sub, Tile;
        }

        public override IEnumerator Run()
        {
            cs = Resources.Load<ComputeShader>("ReDefinitionS0FarStudy");
            siteCs = Resources.Load<ComputeShader>("ReDefinitionAtmospheresSiteLists");
            bool ready = cs != null && siteCs != null;
            Sink.Flag(Tag + ".shaders_loaded", ready);
            bool timers = WeatherGpuTimer.Start();
            Sink.Flag(Tag + ".timers_available", timers);
            // R9: a run without the proxy's timers is a lost run: stop at once.
            if (!ready || !timers) yield break;
            foreach (string k in new[] { "FarSiteBuild", "FarPcpBake", "FarPcpBakeQuad", "FarPcpReduce", "FarPcpToTex" })
                kernels[k] = cs.FindKernel(k);
            foreach (string k in AllMarchKernels())
                kernels[k] = cs.FindKernel(k);
            Debug.Log("WEATHERPLAYER p04d field: stub-wide (" + StubI1.Label + "), the stub's Cu record everywhere, periodic site lattice; no light");

            // ---------------------------------------------------------------- field
            var watch = System.Diagnostics.Stopwatch.StartNew();
            ScaleSheet sheet = ScaleSheet.ForHomeBody(S0FieldQueryCostScene.HomeRadiusM, S0FieldQueryCostScene.HomeSiderealDayS, true, true,
                S0FieldQueryCostScene.HomeSurfacePressureKpa, VerticalScaleVariant.WidthHorizontalSv30);
            stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(S0FieldQueryCostScene.HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg));
            spacing = CumulusPopulation.Standard.SpacingM(sheet);
            float period = N * spacing;
            TextureOctaves octaves = TextureOctaves.Build(TileSize, ProceduralField.CoarsePeriodM, 0x50345030u);
            GenusTexture[] genera = ProceduralField.S0Genera(octaves, 20000);
            KneeTable knee = KneeTable.Build(KneeTable.ResidualSamples(octaves, ProceduralField.KneeLod, ProceduralField.KneeLod, 16384,
                0x50345030u ^ 0x6b6e6565u));
            float mapMargin = 4f * ProceduralField.TexelM;
            int mapN = (int)Math.Ceiling((period + 2f * mapMargin) / ProceduralField.TexelM);
            var view = new S0FarStudyCuEverywhere(stub);
            FieldMaps maps = FieldMaps.Build(view, view, sheet, genera, -mapMargin, -mapMargin, ProceduralField.TexelM, mapN, mapN, ProceduralField.ZoneTexels);
            var query = new ProceduralQuery(maps, octaves, genera, knee)
            {
                VerticalFilterMaxM = (stub.Cu.TopM - stub.Cu.BaseM) / ProceduralQuery.ShellVerticalCells, GroundM = stub.HEffM,
            };
            ActivationTable table = ActivationTable.Build(CumulusPopulation.Standard, 0x7a1b1e5U, CumulusField.GroupCu, 800, 1);
            activation = table;
            density = table.Probability(stub.Cu.Amount);
            Sink.Info(Tag + ".field_build_s", watch.Elapsed.TotalSeconds);
            Sink.Info(Tag + ".spacing_m", spacing);
            Sink.Info(Tag + ".period_m", period);
            Sink.Info(Tag + ".cells_per_period", N);
            Sink.Info(Tag + ".active_probability_q", density);
            Sink.Info(Tag + ".cu_base_m", stub.Cu.BaseM);
            Sink.Info(Tag + ".cu_top_m", stub.Cu.TopM);
            // N_crit (P3-v4 2.3): p = Cu amount, dY = J - background, Y_mean = p J + (1 - p) background; k_s = 1 + CV(site area)^2 of the
            // log-uniform size factor [0.5, 2] (area ~ s^2).
            {
                double p = stub.Cu.Amount, j = 0.95, bgY = 0.1, dY = j - bgY, yMean = p * j + (1 - p) * bgY;
                double l4 = Math.Log(4.0), e2 = (4.0 - 0.25) / (2.0 * l4), e4 = (16.0 - 1.0 / 16.0) / (4.0 * l4), ks = 1.0 + (e4 - e2 * e2) / (e2 * e2);
                nCrit = (float)Math.Min(4096.0, ks * p * (1 - p) * Math.Pow(dY / (Eps * Math.Max(yMean, YFloor)), 2));
                Sink.Info(Tag + ".n_crit", nCrit);
                Sink.Info(Tag + ".k_s", ks);
            }

            // ---------------------------------------------------------------- shared bindings
            Texture2DArray keyA = BindField(octaves, genera, knee, maps, query);
            qBuf = new ComputeBuffer(table.Q.Length, 4);
            qBuf.SetData(table.Q);
            seedBuf = new ComputeBuffer(4, 4);
            seedBuf.SetData(new uint[] { StubI1.Seed, 0u, 0u, 0u });
            float invTexel = 1f / maps.TexelM;
            cs.SetVector("_FarRecordMap", new Vector4(maps.OriginXM, maps.OriginYM, invTexel, (int)Genus.Cu));
            cs.SetVector("_FarRecordSize", new Vector4(maps.Nx, maps.Ny, 0f, 0f));
            cs.SetVector("_FarPeriod", new Vector4(period, 1f / period, N, spacing));
            top = (int)Math.Round(Math.Log(N, 2));
            cs.SetVector("_FarPcpInfo", new Vector4(top, 0f, 0f, 0f));
            profileBuf = Profile(stub);
            foreach (KeyValuePair<string, int> k in kernels)
            {
                cs.SetBuffer(k.Value, "_FarQ", qBuf);
                cs.SetBuffer(k.Value, "_FarSeed", seedBuf);
                cs.SetBuffer(k.Value, "_FarProfile", profileBuf);
                cs.SetTexture(k.Value, "_FqKeyA", keyA);
            }
            // representative site for L_par (size 1.25, aspect 1) and L_h between M1 columns (its diameter)
            float rRep = 0.5f * CumulusPopulation.Standard.UnitDiameter * 1.25f * spacing;
            float vRep = 0.75f * (stub.Cu.TopM - stub.Cu.BaseM) * 1.25f / 2f;
            cs.SetVector("_FarShape", new Vector4(rRep, rRep, vRep, 2f * rRep));
            cs.SetVector("_FarOptions", new Vector4(1f, 0f, query.VerticalFilterMaxM, 0f));
            cs.SetVector("_FarBand", new Vector4(nCrit, density, -0.5f, 1f));
            Sink.Info(Tag + ".rep_site_semi_axis_m", rRep);
            Sink.Info(Tag + ".rep_site_semi_vertical_m", vRep);
            yield return Frames(1);

            // ---------------------------------------------------------------- periodic site lists (for E / Ed3)
            BuildLists();
            yield return Frames(1);

            // ---------------------------------------------------------------- PCP bake (closed form) + check bake (quadrature) + timing
            CreatePcp();
            if (FullP04d) CheckBake();
            BakeNow(false);
            if (FullP04d) yield return BakeTiming();

            // ---------------------------------------------------------------- STBN, targets
            SpatioTemporalBlueNoise noise = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
            Texture3D stbn = StbnTexture(noise);
            out0 = Rt("p04d out0");
            out1 = Rt("p04d out1");
            foreach (string k in AllMarchKernels())
            {
                cs.SetTexture(kernels[k], "_MarchStbn", stbn);
                cs.SetTexture(kernels[k], "_FarOut0", out0);
                cs.SetTexture(kernels[k], "_FarOut1", out1);
                cs.SetTexture(kernels[k], "_FarPcpTex", pcp);
                cs.SetBuffer(kernels[k], "_SiteEntries", entries);
                cs.SetBuffer(kernels[k], "_SiteHeads", heads);
            }
            cs.SetVector("_MarchStbnSize", new Vector4(noise.Size, noise.Size, noise.Slices, 0f));
            cs.SetVector("_MarchMeasure", Vector4.zero);
            cs.SetVector("_MarchSites", new Vector4(0f, 0f, spacing, 0f));
            cs.SetVector("_MarchSiteGrid", new Vector4(-Margin, -Margin, N + 2 * Margin, N + 2 * Margin));

            // ---------------------------------------------------------------- poses
            PlaceFrame place = S0MarchPoses.Place;
            var region = new OccupiedRegion(stub.Cu.BaseM, stub.Cu.TopM, place.Point(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg,
                0.5 * (stub.Cu.BaseM + stub.Cu.TopM)), 1e7, stub.HEffM);
            var settings = new MarchSettings();
            float lv = CoverUnion.DecorrelationLengthM(sheet);
            if (FullP04d) OverlapError();
            yield return Frames(1);
            bool flown = PreFlight();
            Sink.Flag(Tag + ".preflight_passed", flown);
            if (!flown) yield break;
            List<string> poses = PoseNames();
            foreach (string pose in poses)
            {
                IEnumerator p = Pose(pose, place, region, settings, lv);
                while (true)
                {
                    bool more;
                    try
                    {
                        more = p.MoveNext();
                    }
                    catch (Exception e)
                    {
                        Sink.Flag(Tag + "." + pose + ".completed", false);
                        Debug.Log("WEATHERPLAYER p04d pose " + pose + " failed: " + e);
                        break;
                    }
                    if (!more)
                    {
                        Sink.Flag(Tag + "." + pose + ".completed", true);
                        break;
                    }
                    yield return p.Current;
                }
            }

            foreach (ComputeBuffer b in new[] { pyramid, qBuf, seedBuf, profileBuf, pars, cand, boxes, heads, blockSums, entries })
                if (b != null) b.Release();
            foreach (UnityEngine.Object o in owned) UnityEngine.Object.Destroy(o);
            Sink.Flag(Tag + ".run_completed", true);
        }

        // ---------------------------------------------------------------- field upload (S0MarchScene.BindField with the study's parts)

        private Texture2DArray BindField(TextureOctaves o, GenusTexture[] genera, KneeTable knee, FieldMaps m, ProceduralQuery query)
        {
            Texture3D coarse = S0FieldQueryCostScene.Tile(o.Coarse, owned), fine = S0FieldQueryCostScene.Tile(o.Fine, owned);
            Texture2DArray keyA = S0FieldQueryCostScene.MapArray(m.KeyA, m.Nx, m.Ny, owned);
            Texture2DArray keyB = S0FieldQueryCostScene.MapArray(m.KeyB, m.Nx, m.Ny, owned);
            Texture2DArray type = S0FieldQueryCostScene.MapArray(m.Type, m.Nx, m.Ny, owned);
            Texture2D part = S0FieldQueryCostScene.Raw(m.Partition, m.Nx, m.Ny, TextureFormat.RGHalf, FilterMode.Point);
            owned.Add(part);
            Texture2D kneeTex = S0FieldQueryCostScene.Raw(knee.Rgba, KneeTable.Columns, KneeTable.Rows, TextureFormat.RGBAHalf, FilterMode.Bilinear);
            owned.Add(kneeTex);
            foreach (string k in AllMarchKernels())
            {
                int kernel = kernels[k];
                cs.SetTexture(kernel, "_FqTileCoarse", coarse);
                cs.SetTexture(kernel, "_FqTileFine", fine);
                cs.SetTexture(kernel, "_FqKeyB", keyB);
                cs.SetTexture(kernel, "_FqType", type);
                cs.SetTexture(kernel, "_FqPartition", part);
                cs.SetTexture(kernel, "_FqKnee", kneeTex);
            }
            cs.SetVector("_FqMap", new Vector4(m.OriginXM, m.OriginYM, 1f / m.TexelM, 0f));
            cs.SetVector("_FqMapSize", new Vector4(m.Nx, m.Ny, 1f / (m.TexelM * m.Nx), 1f / (m.TexelM * m.Ny)));
            cs.SetVector("_FqTile", new Vector4(1f / o.CoarsePeriodM, 1f / o.FinePeriodM, 1f / o.CoarseCellM, 1f / o.FineCellM));
            cs.SetVector("_FqTileLevels", new Vector4(o.Coarse.Levels - 1, o.Fine.Levels - 1, 0f, 0f));
            cs.SetVector("_FqScaleC", S0FieldQueryCostScene.V(o.Coarse.Scale));
            cs.SetVector("_FqBiasC", S0FieldQueryCostScene.V(o.Coarse.Bias));
            cs.SetVector("_FqScaleF", S0FieldQueryCostScene.V(o.Fine.Scale));
            cs.SetVector("_FqBiasF", S0FieldQueryCostScene.V(o.Fine.Bias));
            cs.SetVectorArray("_FqVarC", S0FieldQueryCostScene.Variances(o.Coarse.MipVariance, o.Coarse.Levels));
            cs.SetVectorArray("_FqVarF", S0FieldQueryCostScene.Variances(o.Fine.MipVariance, o.Fine.Levels));
            cs.SetVectorArray("_FqCovC", S0FieldQueryCostScene.Variances(o.Coarse.MipCovariance, o.Coarse.Levels));
            cs.SetVectorArray("_FqCovF", S0FieldQueryCostScene.Variances(o.Fine.MipCovariance, o.Fine.Levels));
            cs.SetVectorArray("_FqMeanC", S0FieldQueryCostScene.Variances(o.Coarse.MeanOffset, o.Coarse.Levels));
            cs.SetVectorArray("_FqMeanF", S0FieldQueryCostScene.Variances(o.Fine.MeanOffset, o.Fine.Levels));
            FieldMotion st = FieldMotion.Static;
            float norm = 1f / Mathf.Sqrt(Mathf.Max(st.WA * st.WA + st.WB * st.WB, 1e-12f));
            cs.SetVector("_FqPhaseA", new Vector4(st.DAx, st.DAy, st.DAz, st.WA * norm));
            cs.SetVector("_FqShiftA", new Vector4(st.ShiftAx, st.ShiftAy, st.ShiftAz, 0f));
            cs.SetVector("_FqPhaseB", new Vector4(st.DBx, st.DBy, st.DBz, st.WB * norm));
            cs.SetVector("_FqShiftB", new Vector4(st.ShiftBx, st.ShiftBy, st.ShiftBz, 0f));
            cs.SetVector("_FqKeyOffsets", new Vector4(st.KeyAx, st.KeyAy, st.KeyBx, st.KeyBy));
            cs.SetVector("_FqKeyWeight", new Vector4(st.KeyW, 0f, 0f, 0f));
            var ampC = new Vector4[10];
            var ampF = new Vector4[10];
            var gen = new Vector4[10];
            for (int g = 0; g < 10; g++)
            {
                GenusTexture t = genera[g];
                if (t == null) continue;
                ampC[g] = new Vector4(t.Amplitudes[0], t.Amplitudes[1], t.Amplitudes[2], t.Amplitudes[3]);
                ampF[g] = new Vector4(t.Amplitudes[4], t.Amplitudes[5], t.Amplitudes[6], t.Amplitudes[7]);
                gen[g] = new Vector4((int)t.Kind, 1f / t.KneeWidth, t.LParCapM, 0f);
            }
            cs.SetVectorArray("_FqAmpC", ampC);
            cs.SetVectorArray("_FqAmpF", ampF);
            cs.SetVectorArray("_FqGenus", gen);
            cs.SetVector("_FqKneeCoord", new Vector4(KneeTable.XRange, KneeTable.UMax, KneeTable.Columns, KneeTable.Rows));
            cs.SetVector("_FqVertical", new Vector4(query.VerticalFilterMaxM, query.GroundM, 0f, 0f));
            Sink.Info(Tag + ".fq_vertical_max_m", query.VerticalFilterMaxM);
            return keyA;
        }

        // The size-averaged cross-section profile of the Cu kernel over z_rel = (z - base) / H (P3-v4 2.3 a_type): sites of size s (log-uniform
        // [0.5, 2], area ~ s^2) reach z_rel = s / 2, centre s / 8, vertical semi-axis 3 s / 8 (CloudSitesMake). Nodes: a and its cumulative
        // integral (fine sub-steps).
        private ComputeBuffer Profile(StubI1 s)
        {
            const int n = 64, sub = 64, sizes = 400;
            Func<double, double> a = zr =>
            {
                if (zr < 0 || zr > 1) return 0.0;
                double sum = 0;
                for (int i = 0; i < sizes; i++)
                {
                    double size = Math.Exp(Math.Log(0.5) + (i + 0.5) / sizes * Math.Log(4.0));
                    double t = (zr - size / 8.0) / (3.0 * size / 8.0);
                    if (zr <= size / 2.0 && Math.Abs(t) < 1.0) sum += size * size * (1 - t * t);
                }
                return sum / sizes;
            };
            var nodes = new Vector4[n + 1];
            double cum = 0, aMax = 0, peak = 0;
            for (int i = 0; i <= n; i++)
            {
                double zr = (double)i / n;
                if (i > 0)
                {
                    for (int k = 0; k < sub; k++)
                        cum += a((i - 1 + (k + 0.5) / sub) / n) / (n * sub);
                }
                double v = a(zr);
                if (v > aMax)
                {
                    aMax = v;
                    peak = zr;
                }
                nodes[i] = new Vector4((float)v, (float)cum, 0f, 0f);
            }
            var b = new ComputeBuffer(n + 1, 16);
            b.SetData(nodes);
            cs.SetVector("_FarLayer", new Vector4(s.Cu.BaseM, s.Cu.TopM - s.Cu.BaseM, (float)aMax, (float)cum));
            cs.SetVector("_FarLayer2", new Vector4((float)peak, 0f, 0f, 0f));
            Sink.Info(Tag + ".profile.a_max", aMax);
            Sink.Info(Tag + ".profile.peak_z_rel", peak);
            Sink.Info(Tag + ".profile.integral", cum);
            Sink.Info(Tag + ".profile.mean_cvol_over_ccol", cum / aMax);
            return b;
        }

        // ---------------------------------------------------------------- periodic site lists (production count / scan / fill kernels)

        private protected void BuildLists()
        {
            var layout = new SiteListLayout(-Margin, -Margin, N + 2 * Margin, N + 2 * Margin, spacing);
            int kCount = siteCs.FindKernel("ListCount"), kBlocks = siteCs.FindKernel("ScanBlocks"), kSums = siteCs.FindKernel("ScanSums");
            int kAdd = siteCs.FindKernel("ScanAdd"), kFill = siteCs.FindKernel("ListFill");
            pars = new ComputeBuffer(SiteListLayout.ParamCount, 4);
            cand = new ComputeBuffer(layout.CandidateCells, CloudSiteEntry.Stride);
            boxes = new ComputeBuffer(layout.CandidateCells, 16);
            heads = new ComputeBuffer(layout.ListCells + 1, 4, ComputeBufferType.Raw);
            blockSums = new ComputeBuffer(layout.ScanBlocks, 4);
            entries = new ComputeBuffer(1, CloudSiteEntry.Stride);
            uint capacity = 0;
            int kBuild = kernels["FarSiteBuild"];
            cs.SetBuffer(kBuild, "_FarParams", pars);
            cs.SetBuffer(kBuild, "_FarCandidates", cand);
            cs.SetBuffer(kBuild, "_FarBoxes", boxes);
            foreach (int k in new[] { kCount, kBlocks, kSums, kAdd, kFill })
                siteCs.SetBuffer(k, "_SiteParams", pars);
            foreach (int k in new[] { kCount, kFill })
            {
                siteCs.SetBuffer(k, "_SiteBoxes", boxes);
                siteCs.SetBuffer(k, "_SiteCandidates", cand);
            }
            foreach (int k in new[] { kCount, kBlocks, kAdd, kFill })
                siteCs.SetBuffer(k, "_SiteHeads", heads);
            foreach (int k in new[] { kBlocks, kSums, kAdd })
                siteCs.SetBuffer(k, "_SiteBlockSums", blockSums);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            uint total = 0;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                pars.SetData(layout.Params(StubI1.Seed, 0u, capacity));
                siteCs.SetBuffer(kCount, "_SiteEntries", entries);
                siteCs.SetBuffer(kFill, "_SiteEntries", entries);
                cs.Dispatch(kBuild, SiteListLayout.Groups(layout.CandidateCells, SiteListLayout.GroupSize), 1, 1);
                siteCs.Dispatch(kCount, SiteListLayout.Groups(layout.ListCells + 1, SiteListLayout.GroupSize), 1, 1);
                siteCs.Dispatch(kBlocks, layout.ScanBlocks, 1, 1);
                siteCs.Dispatch(kSums, 1, 1, 1);
                siteCs.Dispatch(kAdd, layout.ScanBlocks, 1, 1);
                siteCs.Dispatch(kFill, SiteListLayout.Groups(layout.ListCells, SiteListLayout.GroupSize), 1, 1);
                var t = new uint[1];
                heads.GetData(t, 0, layout.ListCells, 1);
                total = t[0];
                if (total <= capacity) break;
                entries.Release();
                capacity = total;
                entries = new ComputeBuffer((int)Math.Max(1u, capacity), CloudSiteEntry.Stride);
            }
            Sink.Info(Tag + ".lists.build_wall_s", watch.Elapsed.TotalSeconds);
            Sink.Info(Tag + ".lists.cells", layout.ListCells);
            Sink.Info(Tag + ".lists.entries", total);
            Sink.Info(Tag + ".lists.bytes", (layout.ListCells + 1) * 4.0 + total * (double)CloudSiteEntry.Stride);
            Sink.Info(Tag + ".lists.entries_per_cell", total / (double)layout.ListCells);
            // C1-exact totals reference: sum kappa V of the active sites of one period (candidate cells with centre cell in [0, N)^2).
            var e = new CloudSiteEntry[layout.CandidateCells];
            cand.GetData(e);
            double mass = 0;
            int active = 0;
            for (int i = 0; i < e.Length; i++)
            {
                int ix = layout.CandX0 + i % layout.CandNx, iy = layout.CandY0 + i / layout.CandNx;
                if (ix < 0 || iy < 0 || ix >= N || iy >= N || !(e[i].Major > 0f)) continue;
                active++;
                double h = e[i].Top - e[i].Base;
                mass += e[i].Kappa * 80.0 * Math.PI / 81.0 * e[i].Major * e[i].Minor * 0.75 * h;
            }
            periodMass = mass;
            Sink.Info(Tag + ".period.active_sites", active);
            Sink.Info(Tag + ".period.active_share", active / (double)(N * N));
            Sink.Info(Tag + ".period.mean_column_tau", mass / ((double)N * N * spacing * spacing));
        }

        private double periodMass;

        // ---------------------------------------------------------------- PCP

        private void CreatePcp()
        {
            levelOffset = new int[top + 1];
            int total = 0;
            for (int l = 0; l <= top; l++)
            {
                levelOffset[l] = total;
                int n = N >> l;
                total += n * n;
            }
            pyramid = new ComputeBuffer(total, 16);
            pcp = new RenderTexture(N, N, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)
            {
                name = "p04d PCP", useMipMap = true, autoGenerateMips = false, enableRandomWrite = true, wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear,
            };
            pcp.Create();
            owned.Add(pcp);
            foreach (string k in new[] { "FarPcpBake", "FarPcpBakeQuad", "FarPcpReduce", "FarPcpToTex" })
                cs.SetBuffer(kernels[k], "_FarPyramid", pyramid);
            Sink.Info(Tag + ".pcp.texture_bytes", total * 16.0);
            Sink.Info(Tag + ".pcp.pyramid_buffer_bytes", total * 16.0);
        }

        private void RecordBake(CommandBuffer cmd, bool quad, bool timed)
        {
            int kBake = kernels[quad ? "FarPcpBakeQuad" : "FarPcpBake"], kReduce = kernels["FarPcpReduce"], kTex = kernels["FarPcpToTex"];
            if (timed) WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabStart);
            cmd.DispatchCompute(cs, kBake, (N + 7) / 8, (N + 7) / 8, 1);
            if (timed) WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabMarched);
            for (int l = 0; l < top; l++)
            {
                int nd = N >> (l + 1);
                cmd.SetComputeVectorParam(cs, "_FarLevel", new Vector4(levelOffset[l], levelOffset[l + 1], nd, N >> l));
                cmd.DispatchCompute(cs, kReduce, (nd + 7) / 8, (nd + 7) / 8, 1);
            }
            if (timed) WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabComposited);
            for (int l = 0; l <= top; l++)
            {
                int nd = N >> l;
                cmd.SetComputeVectorParam(cs, "_FarLevel", new Vector4(0f, levelOffset[l], nd, nd));
                cmd.SetComputeTextureParam(cs, kTex, "_FarPcpMip", pcp, l);
                cmd.DispatchCompute(cs, kTex, (nd + 7) / 8, (nd + 7) / 8, 1);
            }
            if (timed) WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.PraecipitatioStart);
        }

        private void BakeNow(bool quad)
        {
            var cmd = new CommandBuffer { name = "p04d bake" };
            RecordBake(cmd, quad, false);
            Graphics.ExecuteCommandBuffer(cmd);
            cmd.Release();
        }

        private float[] ReadLevel0()
        {
            var v = new Vector4[N * N];
            pyramid.GetData(v, 0, 0, N * N);
            var f = new float[N * N * 4];
            for (int i = 0; i < v.Length; i++)
            {
                f[i * 4] = v[i].x;
                f[i * 4 + 1] = v[i].y;
                f[i * 4 + 2] = v[i].z;
                f[i * 4 + 3] = v[i].w;
            }
            return f;
        }

        // The closed-form bake against the 16 x 16 point-column bake and against the period's exact site mass (C1-exact totals).
        private void CheckBake()
        {
            BakeNow(true);
            float[] quad = ReadLevel0();
            BakeNow(false);
            float[] exact = ReadLevel0();
            double sumM1 = 0, sumQ = 0, sumC = 0, sumCq = 0, sumM2 = 0, sumM2q = 0, maxDm = 0, maxDc = 0;
            var dm = new List<double>();
            for (int i = 0; i < N * N; i++)
            {
                sumC += exact[i * 4];
                sumCq += quad[i * 4];
                sumM1 += exact[i * 4 + 1];
                sumQ += quad[i * 4 + 1];
                sumM2 += exact[i * 4 + 2];
                sumM2q += quad[i * 4 + 2];
                double d = Math.Abs(exact[i * 4 + 1] - quad[i * 4 + 1]);
                maxDm = Math.Max(maxDm, d);
                maxDc = Math.Max(maxDc, Math.Abs(exact[i * 4] - quad[i * 4]));
                dm.Add(d);
            }
            dm.Sort();
            double area = spacing * spacing;
            Sink.Info(Tag + ".bake.m1_total_rel_vs_site_mass", sumM1 * area / periodMass - 1.0);
            Sink.Info(Tag + ".bake.quad_m1_total_rel_vs_site_mass", sumQ * area / periodMass - 1.0);
            Sink.Info(Tag + ".bake.m1_cell_abs_diff_vs_quad_p99", dm[(int)(dm.Count * 0.99)]);
            Sink.Info(Tag + ".bake.m1_cell_abs_diff_vs_quad_max", maxDm);
            Sink.Info(Tag + ".bake.mean_m1", sumM1 / (N * N));
            Sink.Info(Tag + ".bake.mean_ccol_union_rule", sumC / (N * N));
            Sink.Info(Tag + ".bake.mean_ccol_exact_union_quad", sumCq / (N * N));
            Sink.Info(Tag + ".bake.ccol_cell_abs_diff_max", maxDc);
            Sink.Info(Tag + ".bake.mean_m2_no_cross_terms", sumM2 / (N * N));
            Sink.Info(Tag + ".bake.mean_m2_quad_with_cross_terms", sumM2q / (N * N));
        }

        private IEnumerator BakeTiming()
        {
            if (!WeatherGpuTimer.Available) yield break;
            var cmd = new CommandBuffer { name = "p04d bake timed" };
            RecordBake(cmd, false, true);
            Cam.AddCommandBuffer(CameraEvent.AfterEverything, cmd);
            var seg = new float[8];
            var bake = new List<double>();
            var reduce = new List<double>();
            var copy = new List<double>();
            for (int i = 0; i < Warm + 200 && bake.Count < 100; i++)
            {
                yield return Frames(1);
                float tot;
                int frame;
                if (!WeatherGpuTimer.Read(seg, out tot, out frame) || i < Warm) continue;
                if (seg[1] < 0f || seg[2] < 0f || seg[3] < 0f) continue;
                bake.Add(seg[1]);
                reduce.Add(seg[2]);
                copy.Add(seg[3]);
            }
            Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, cmd);
            cmd.Release();
            Median(Tag + ".bake.ms.level0", bake);
            Median(Tag + ".bake.ms.reduce", reduce);
            Median(Tag + ".bake.ms.copy_to_texture", copy);
            Sink.Info(Tag + ".bake.cells_level0", N * N);
        }

        private protected void Median(string key, List<double> v)
        {
            v.Sort();
            Sink.Info(key + ".frames", v.Count);
            Sink.Info(key + ".median", v.Count > 0 ? v[v.Count / 2] : double.NaN);
            Sink.Info(key + ".p99", v.Count > 0 ? v[Math.Min(v.Count - 1, (int)(v.Count * 0.99))] : double.NaN);
        }

        // ---------------------------------------------------------------- poses and cells

        protected virtual Patch[] Patches(string pose)
        {
            switch (pose)
            {
                case "orbit_nadir":
                    return new[]
                    {
                        new Patch { Name = "centre", X0 = 822, Y0 = 448, Size = 64, Sub = 16, Tile = 64 },
                        new Patch { Name = "low_left", X0 = 100, Y0 = 100, Size = 64, Sub = 16, Tile = 64 },
                        new Patch { Name = "high_right", X0 = 1500, Y0 = 800, Size = 64, Sub = 16, Tile = 64 },
                        new Patch { Name = "bottom", X0 = 822, Y0 = 40, Size = 64, Sub = 16, Tile = 64 },
                    };
                case "limb":
                    // near_horizon: alpha ~1 (tau along 16-40), its (b) is weak (near-saturated), stated in the reading (R5)
                    return new[]
                    {
                        // low_left: run 1's middle_left (X0 100, Y0 250) lies ~2 deg below the curved horizon at the image edge; a REF tile
                        // there took 2.2 s and lost the device. low_left (X0 100, Y0 20) looks ~42 deg down, as "middle" does at the centre.
                        new Patch { Name = "near_horizon", X0 = 822, Y0 = 404, Size = 64, Sub = 16, Tile = 4 },
                        new Patch { Name = "middle", X0 = 822, Y0 = 250, Size = 64, Sub = 16, Tile = 4 },
                        new Patch { Name = "low_left", X0 = 100, Y0 = 20, Size = 64, Sub = 16, Tile = 4 },
                        new Patch { Name = "low", X0 = 822, Y0 = 40, Size = 64, Sub = 16, Tile = 4 },
                    };
                case "pcp_nadir":
                    return new[]
                    {
                        new Patch { Name = "centre", X0 = 822, Y0 = 448, Size = 64, Sub = 32, Tile = 8 },
                        new Patch { Name = "off_centre", X0 = 1050, Y0 = 600, Size = 64, Sub = 32, Tile = 8 },
                    };
                default:
                    return new[] { new Patch { Name = "centre", X0 = 822, Y0 = 448, Size = 64, Sub = 16, Tile = 64 } };
            }
        }

        // Cells per pose: (name, kernel, options): option "noband" switches the band to the expectation off (realised PCP at every w_f),
        // "floorprod" restores the product floor (the map deck defect's rule).
        protected virtual string[][] Cells(string pose)
        {
            switch (pose)
            {
                case "orbit_nadir":
                    return new[]
                    {
                        new[] { "E", "FarMarchE", "strips,sample" }, new[] { "Ed3", "FarMarchEd3", "strips,sample" },
                        new[] { "Ea", "FarMarchEa", "strips,sample" }, new[] { "PT", "FarMarchPT", "sample" },
                        new[] { "PB", "FarMarchPB", "sample" }, new[] { "PB1", "FarMarchPB", "box-1,sample" }, new[] { "X", "FarMarchX", "sample" },
                        new[] { "M1", "FarM1", "" }, new[] { "M1b1", "FarM1", "box-1" },
                    };
                case "limb":
                    return new[]
                    {
                        new[] { "E", "FarMarchE", "strips,sample" }, new[] { "Ed3", "FarMarchEd3", "strips,untimed,sample" },
                        new[] { "Ea", "FarMarchEa", "strips,sample" }, new[] { "PT", "FarMarchPT", "sample" },
                        new[] { "PB", "FarMarchPB", "sample" }, new[] { "PB1", "FarMarchPB", "box-1,sample" }, new[] { "X", "FarMarchX", "sample" },
                        new[] { "M1", "FarM1", "" }, new[] { "M1b1", "FarM1", "box-1" },
                    };
                case "pcp_nadir":
                    // E left out: half footprints ~330-750 m exceed the list margin (16 cells).
                    return new[]
                    {
                        new[] { "PT", "FarMarchPT", "sample" }, new[] { "PB", "FarMarchPB", "sample" },
                        new[] { "PB1", "FarMarchPB", "box-1,sample" }, new[] { "X", "FarMarchX", "sample" },
                        new[] { "M1", "FarM1", "" }, new[] { "M1b1", "FarM1", "box-1" },
                    };
                default:
                    return new[]
                    {
                        new[] { "X", "FarMarchX", "sample" }, new[] { "X_floorprod", "FarMarchX", "floorprod,sample" },
                        new[] { "PB", "FarMarchPB", "sample" }, new[] { "PB_noband", "FarMarchPB", "noband,sample" }, new[] { "M1", "FarM1", "" },
                        new[] { "M1_noband", "FarM1", "noband" },
                    };
            }
        }

        private protected virtual IEnumerator Pose(string name, PlaceFrame place, OccupiedRegion region, MarchSettings settings, float lv)
        {
            string key = Tag + "." + name;
            MarchCamera cam = Camera(name, place);
            MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, region, settings, lv, 0);
            Upload(k);
            Sink.Info(key + ".shell_bottom_m", k.ShellBottomM);
            Sink.Info(key + ".shell_top_m", k.ShellTopM);
            Sink.Info(key + ".h_cell_m", k.Step[2]);

            // REF on the patches (tiles, a readback after each tile so that no submission runs long)
            Patch[] patches = Patches(name);
            var refs = new float[patches.Length][];
            if (name != "map")
            {
                for (int pi = 0; pi < patches.Length; pi++)
                {
                    Patch p = patches[pi];
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    double tileMax = 0;
                    bool skipped = false;
                    for (int ty = 0; ty < p.Size && !skipped; ty += p.Tile)
                    for (int tx = 0; tx < p.Size && !skipped; tx += p.Tile)
                    {
                        var tw = System.Diagnostics.Stopwatch.StartNew();
                        Dispatch("FarRef", p.X0 + tx, p.Y0 + ty, p.Tile, p.Tile, p.Sub);
                        AsyncGPUReadback.Request(out0, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
                        tileMax = Math.Max(tileMax, tw.Elapsed.TotalSeconds);
                        if (tileMax > 0.5) skipped = true;
                    }
                    Sink.Info(key + ".ref." + p.Name + ".tile_wall_max_s", tileMax);
                    Sink.Flag(key + ".ref." + p.Name + ".complete", !skipped);
                    if (skipped)
                    {
                        yield return Frames(1);
                        continue;
                    }
                    refs[pi] = Cut(Read(out0), p);
                    Sink.Info(key + ".ref." + p.Name + ".wall_s", watch.Elapsed.TotalSeconds);
                    Sink.Info(key + ".ref." + p.Name + ".sub_rays", p.Sub * p.Sub);
                    Sink.Info(key + ".ref." + p.Name + ".alpha_mean", MeanCh(refs[pi], 0));
                    Sink.Info(key + ".ref." + p.Name + ".dda_steps_per_subray", MeanCh(refs[pi], 2));
                    yield return Frames(1);
                }
            }

            // Comparison frames (R2 / R3): texture part off (per-sample cells), no T_min termination; kept per cell for the comparisons at
            // the end of the pose (vs REF, vs E, vs M1).
            var cmp = new Dictionary<string, float[]>();
            var order = new List<string>();
            foreach (string[] cell in Cells(name))
            {
                string ck = key + "." + cell[0];
                string kernel = cell[1];
                bool strips = cell[2].Contains("strips"), untimed = cell[2].Contains("untimed"), perSample = cell[2].Contains("sample");
                float floorCap = cell[2].Contains("floorprod") ? 0f : 1f, filterMax = (stub.Cu.TopM - stub.Cu.BaseM) / 4f;
                cs.SetVector("_FarBand", new Vector4(nCrit, density, -0.5f, cell[2].Contains("noband") ? 0f : 1f));
                cs.SetVector("_FarOptions", new Vector4(floorCap, 0f, filterMax, 0f));
                cs.SetVector("_FarPcpInfo", new Vector4(top, cell[2].Contains("box-1") ? -1f : 0f, 0f, 0f));
                float nScale = CellSetup(cell, k);
                cs.SetVector("_MarchLimits", new Vector4(k.Limits[0] * nScale, k.Limits[1], k.Limits[2], 0f));

                // product-configuration value frame: step statistics, picture, the summed wall-clock guard (R4)
                double wall = ValueFrame(kernel, strips);
                Sink.Info(ck + (strips ? ".strips_wall_sum_s" : ".frame_wall_s"), wall);
                if (strips) Sink.Info(ck + ".strip_wall_max_s", frameStripMax);
                if (frameAborted)
                {
                    Sink.Info(ck + ".aborted_strip_wall_s", frameStripMax);
                    yield return Frames(1);
                    continue;
                }
                float[] o0 = Read(out0), o1 = Read(out1);
                double totalSamples, marched;
                StepStats(ck, o0, o1, out totalSamples, out marched);
                CellStats(ck, cell, o0, o1);
                WritePng(o0, Tag + "-stub-wide-" + name + "-" + cell[0] + ".png");
                if (name == "map")
                {
                    if (cell[0] == "X") xMap = o0;
                    DiscSpread(ck, o0, cell[0] == "X" ? null : xMap);
                }

                // comparison frames: T_min 0; per-sample cells texture on and texture off (the difference logged, R2)
                if (name != "map")
                {
                    cs.SetVector("_MarchLimits", new Vector4(k.Limits[0] * nScale,0f, k.Limits[2], 0f));
                    float[] on0 = null;
                    if (perSample)
                    {
                        ValueFrame(kernel, strips);
                        on0 = Read(out0);
                        cs.SetVector("_FarOptions", new Vector4(floorCap, 1f, filterMax, 0f));
                    }
                    ValueFrame(kernel, strips);
                    float[] c0 = Read(out0);
                    cs.SetVector("_FarOptions", new Vector4(floorCap, 0f, filterMax, 0f));
                    cs.SetVector("_MarchLimits", new Vector4(k.Limits[0] * nScale,k.Limits[1], k.Limits[2], 0f));
                    if (on0 != null)
                    {
                        Sink.Info(ck + ".texture_on_minus_off.alpha_mean_screen", (MeanCh(on0, 0) - MeanCh(c0, 0)));
                        Sink.Info(ck + ".texture_on_minus_off.tau_mean_screen", (MeanCh(on0, 1) - MeanCh(c0, 1)));
                        Sink.Info(ck + ".texture_on_over_off.tau_rel", MeanCh(c0, 1) > 0 ? MeanCh(on0, 1) / MeanCh(c0, 1) - 1.0 : double.NaN);
                    }
                    Sink.Info(ck + ".cmp.cap_hit_share_marched", CapShare(c0));
                    cmp[cell[0]] = c0;
                    order.Add(cell[0]);
                }

                // timing
                if (!WeatherGpuTimer.Available || untimed || wall > 1.0)
                {
                    if (wall > 1.0) Sink.Info(ck + ".not_timed_wall_s", wall);
                    continue;
                }
                bool isE = cell[0].StartsWith("E");
                int warm = isE ? (strips ? WarmELimb : WarmE) : Warm, timed = isE ? (strips ? TimedELimb : TimedE) : Timed;
                var cmd = new CommandBuffer { name = "p04d timed" };
                WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabStart);
                if (strips)
                {
                    for (int y0 = 0; y0 < H; y0 += StripRows)
                        RecordDispatch(cmd, kernel, 0, y0, W, Math.Min(StripRows, H - y0), 0);
                }
                else
                {
                    RecordDispatch(cmd, kernel, 0, 0, W, H, 0);
                }
                WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabMarched);
                Cam.AddCommandBuffer(CameraEvent.AfterEverything, cmd);
                var seg = new float[8];
                var ms = new List<double>();
                for (int i = 0; i < warm + 3 * timed && ms.Count < timed; i++)
                {
                    cs.SetVector("_MarchLimits", new Vector4(k.Limits[0] * nScale,k.Limits[1], k.Limits[2], i % SpatioTemporalBlueNoise.DefaultSlices));
                    yield return Frames(1);
                    float tot;
                    int frame;
                    if (!WeatherGpuTimer.Read(seg, out tot, out frame) || i < warm) continue;
                    if (seg[1] < 0f) continue;
                    ms.Add(seg[1]);
                }
                Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, cmd);
                cmd.Release();
                Median(ck + ".ms.march", ms);
                if (ms.Count > 0)
                {
                    double med = ms[ms.Count / 2];
                    if (perSample && totalSamples > 0)
                        Sink.Info(ck + ".ns_per_sample", med * 1e6 / totalSamples);
                    if (marched > 0)
                        Sink.Info(ck + ".ns_per_marched_pixel", med * 1e6 / marched);
                    if (name == "map" && marched > 0)
                        // R6: latency-bound disc (~0.6 % of the screen); LABELLED extrapolation to P4-v4's "disc ~50 % px" (0.82 M px)
                        Sink.Info(ck + ".ms_extrapolated_to_0.82M_px_LABELLED", med / marched * 0.5 * W * H);
                }
                yield return Frames(1);
            }

            // comparisons (comparison frames): vs REF on the patches, vs E (patches + screen), vs M1 (patches + screen) for per-sample cells
            float[] eC, m1C;
            cmp.TryGetValue("E", out eC);
            cmp.TryGetValue("M1", out m1C);
            foreach (string cn in order)
            {
                string ck = key + "." + cn;
                float[] c0 = cmp[cn];
                for (int pi = 0; pi < patches.Length; pi++)
                {
                    float[] c = Cut(c0, patches[pi]);
                    if (refs[pi] != null) Compare(ck + ".vs_ref." + patches[pi].Name, c, refs[pi], patches[pi].Size);
                    if (eC != null && cn != "E") Compare(ck + ".vs_E." + patches[pi].Name, c, Cut(eC, patches[pi]), patches[pi].Size);
                    if (m1C != null && !cn.StartsWith("M1")) Compare(ck + ".vs_M1." + patches[pi].Name, c, Cut(m1C, patches[pi]), patches[pi].Size);
                }
                if (eC != null && cn != "E") Screen(ck + ".vs_E.screen", c0, eC);
                if (m1C != null && !cn.StartsWith("M1")) Screen(ck + ".vs_M1.screen", c0, m1C);
            }
            cmp.Clear();
            cs.SetVector("_FarBand", new Vector4(nCrit, density, -0.5f, 1f));
            cs.SetVector("_FarOptions", new Vector4(1f, 0f, (stub.Cu.TopM - stub.Cu.BaseM) / 4f, 0f));
            cs.SetVector("_FarPcpInfo", new Vector4(top, 0f, 0f, 0f));
        }

        // ---------------------------------------------------------------- dispatch, constants, readback

        private protected void Upload(MarchConstants k)
        {
            var pairs = new[]
            {
                new KeyValuePair<string, float[]>("_MarchCamHi", k.CamHi), new KeyValuePair<string, float[]>("_MarchCamLo", k.CamLo),
                new KeyValuePair<string, float[]>("_MarchCamFwd", k.CamFwd), new KeyValuePair<string, float[]>("_MarchCamRight", k.CamRight),
                new KeyValuePair<string, float[]>("_MarchCamUp", k.CamUp), new KeyValuePair<string, float[]>("_MarchTarget", k.Target),
                new KeyValuePair<string, float[]>("_MarchShellC", k.ShellC), new KeyValuePair<string, float[]>("_MarchShellR", k.ShellR),
                new KeyValuePair<string, float[]>("_MarchPlaceE", k.PlaceE), new KeyValuePair<string, float[]>("_MarchPlaceN", k.PlaceN),
                new KeyValuePair<string, float[]>("_MarchPlaceU", k.PlaceU), new KeyValuePair<string, float[]>("_MarchPlaceA", k.PlaceA),
                new KeyValuePair<string, float[]>("_MarchPlaceP", k.PlaceP), new KeyValuePair<string, float[]>("_MarchPlaceLat", k.PlaceLat),
                new KeyValuePair<string, float[]>("_MarchBounds", k.Bounds), new KeyValuePair<string, float[]>("_MarchFootprint", k.Footprint),
                new KeyValuePair<string, float[]>("_MarchStep", k.Step), new KeyValuePair<string, float[]>("_MarchLimits", k.Limits),
                new KeyValuePair<string, float[]>("_MarchLight", k.Light), new KeyValuePair<string, float[]>("_MarchOverlap", k.Overlap),
            };
            foreach (KeyValuePair<string, float[]> p in pairs)
                cs.SetVector(p.Key, S0FieldQueryCostScene.V(p.Value));
        }

        private protected void Dispatch(string kernel, int x0, int y0, int w, int h, int sub)
        {
            cs.SetVector("_FarRect", new Vector4(x0, y0, 0f, sub));
            cs.SetVector("_FarRectSize", new Vector4(w, h, 0f, 0f));
            cs.Dispatch(kernels[kernel], (w + 7) / 8, (h + 7) / 8, 1);
        }

        private protected void RecordDispatch(CommandBuffer cmd, string kernel, int x0, int y0, int w, int h, int sub)
        {
            cmd.SetComputeVectorParam(cs, "_FarRect", new Vector4(x0, y0, 0f, sub));
            cmd.SetComputeVectorParam(cs, "_FarRectSize", new Vector4(w, h, 0f, 0f));
            cmd.DispatchCompute(cs, kernels[kernel], (w + 7) / 8, (h + 7) / 8, 1);
        }

        private protected RenderTexture Rt(string name)
        {
            var r = new RenderTexture(W, H, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)
            {
                name = name, enableRandomWrite = true, filterMode = FilterMode.Point,
            };
            r.Create();
            owned.Add(r);
            return r;
        }

        private protected static float[] Read(RenderTexture rt)
        {
            AsyncGPUReadbackRequest req = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBAFloat);
            req.WaitForCompletion();
            if (req.hasError) throw new InvalidOperationException("readback failed: " + rt.name);
            NativeArray<float> data = req.GetData<float>();
            return data.ToArray();
        }

        private protected Texture3D StbnTexture(SpatioTemporalBlueNoise n)
        {
            var tex = new Texture3D(n.Size, n.Size, n.Slices, TextureFormat.R16, false);
            tex.SetPixelData(n.ToR16Bytes(), 0);
            tex.filterMode = FilterMode.Point;
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.Apply(false, true);
            owned.Add(tex);
            return tex;
        }

        private protected static float[] Cut(float[] full, Patch p)
        {
            var c = new float[p.Size * p.Size * 4];
            for (int y = 0; y < p.Size; y++)
                Array.Copy(full, ((p.Y0 + y) * W + p.X0) * 4, c, y * p.Size * 4, p.Size * 4);
            return c;
        }

        private protected static double MeanCh(float[] v, int ch)
        {
            double s = 0;
            int n = v.Length / 4;
            for (int i = 0; i < n; i++) s += v[i * 4 + ch];
            return n > 0 ? s / n : 0;
        }

        // ---------------------------------------------------------------- statistics

        // Samples, re-queries, bound shares and cap hits over the marched pixels and the cloud-covered ones; alpha and optical-depth means.
        // One value frame of a kernel over the whole image: strips (StripRows rows, one submission each with a readback) or one dispatch;
        // returns the SUMMED wall time (R4: the guard reads the sum, the timed frame records every strip into one command buffer).
        private double ValueFrame(string kernel, bool strips)
        {
            double sum = 0;
            frameAborted = false;
            frameStripMax = 0;
            if (strips)
            {
                for (int y0 = 0; y0 < H; y0 += StripRows)
                {
                    var w = System.Diagnostics.Stopwatch.StartNew();
                    Dispatch(kernel, 0, y0, W, Math.Min(StripRows, H - y0), 0);
                    AsyncGPUReadback.Request(out0, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
                    double ws = w.Elapsed.TotalSeconds;
                    sum += ws;
                    frameStripMax = Math.Max(frameStripMax, ws);
                    if (ws > StripAbortS)
                    {
                        frameAborted = true;
                        break;
                    }
                }
            }
            else
            {
                var w = System.Diagnostics.Stopwatch.StartNew();
                Dispatch(kernel, 0, 0, W, H, 0);
                AsyncGPUReadback.Request(out0, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
                sum = w.Elapsed.TotalSeconds;
            }
            return sum;
        }

        // Candidate (d) (N1): the approximate ellipse-box cover against the exact one over the periodic lists, per footprint: max and mean
        // |d cover| per site (widest cross-section), mean and max |d union| per footprint, mean sites per footprint.
        private void OverlapError()
        {
            int kErr = kernels["FarOverlapErr"];
            var buf = new ComputeBuffer(ErrPoints, 16);
            cs.SetBuffer(kErr, "_FarErr", buf);
            var v = new Vector4[ErrPoints];
            foreach (float w in ErrWidths)
            {
                cs.SetVector("_FarErrW", new Vector4(w, ErrPoints, 0f, 0f));
                cs.Dispatch(kErr, (ErrPoints + 63) / 64, 1, 1);
                buf.GetData(v);
                double mx = 0, sum = 0, n = 0, uSum = 0, uMax = 0;
                foreach (Vector4 e in v)
                {
                    mx = Math.Max(mx, e.x);
                    sum += e.y;
                    n += e.z;
                    uSum += e.w;
                    uMax = Math.Max(uMax, e.w);
                }
                string key = Tag + ".overlap_d.w" + w.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                Sink.Info(key + ".site_cover_err_max", mx);
                Sink.Info(key + ".site_cover_err_mean", n > 0 ? sum / n : 0);
                Sink.Info(key + ".sites_per_footprint", n / ErrPoints);
                Sink.Info(key + ".union_err_mean", uSum / ErrPoints);
                Sink.Info(key + ".union_err_max", uMax);
            }
            buf.Release();
        }

        private static double CapShare(float[] o0)
        {
            double marched = 0, caps = 0;
            for (int i = 0; i < W * H; i++)
            {
                if (!(o0[i * 4 + 2] > 0f)) continue;
                marched++;
                caps += o0[i * 4 + 3];
            }
            return marched > 0 ? caps / marched : 0;
        }

        private protected void StepStats(string key, float[] o0, float[] o1, out double totalSamples, out double marchedPixels)
        {
            double marched = 0, covered = 0, samples = 0, samplesCov = 0, req = 0, nA = 0, nB = 0, nC = 0, caps = 0, alpha = 0, tau = 0;
            var sc = new List<double>();
            for (int i = 0; i < W * H; i++)
            {
                float n = o0[i * 4 + 2];
                alpha += o0[i * 4];
                tau += o0[i * 4 + 1];
                if (!(n > 0f)) continue;
                marched++;
                samples += n;
                if (o0[i * 4] < CoveredAlpha) continue;
                covered++;
                samplesCov += n;
                sc.Add(n);
                req += o1[i * 4];
                nA += o1[i * 4 + 1];
                nB += o1[i * 4 + 2];
                nC += o1[i * 4 + 3];
                caps += o0[i * 4 + 3];
            }
            sc.Sort();
            totalSamples = samples;
            marchedPixels = marched;
            double steps = samplesCov - req - caps;
            Sink.Info(key + ".pixels_marched", marched);
            Sink.Info(key + ".pixels_covered", covered);
            Sink.Info(key + ".alpha_mean_screen", alpha / (W * H));
            Sink.Info(key + ".tau_mean_screen", tau / (W * H));
            Sink.Info(key + ".samples_marched_mean", marched > 0 ? samples / marched : 0);
            Sink.Info(key + ".samples_covered_mean", covered > 0 ? samplesCov / covered : 0);
            Sink.Info(key + ".samples_covered_p99", sc.Count > 0 ? sc[Math.Min(sc.Count - 1, (int)(sc.Count * 0.99))] : 0);
            Sink.Info(key + ".requeries_covered_mean", covered > 0 ? req / covered : 0);
            Sink.Info(key + ".share_a", steps > 0 ? nA / steps : 0);
            Sink.Info(key + ".share_b", steps > 0 ? nB / steps : 0);
            Sink.Info(key + ".share_c", steps > 0 ? nC / steps : 0);
            Sink.Info(key + ".cap_hit_share_covered", covered > 0 ? caps / covered : 0);
        }

        // T1 on the alpha proxy (no light): (a) block mean rel, (b) window-16 std ratio, (d) pixel p95 |d alpha|; column totals (sum of the
        // mean optical depths) rel. test vs reference, both patches of size x size.
        private protected void Compare(string key, float[] test, float[] reference, int size)
        {
            double mt = MeanCh(test, 0), mr = MeanCh(reference, 0);
            Sink.Info(key + ".alpha_mean", mt);
            Sink.Info(key + ".block_mean_rel", mr > 0 ? (mt - mr) / mr : double.NaN);
            double tt = MeanCh(test, 1), tr = MeanCh(reference, 1);
            Sink.Info(key + ".tau_total_rel", tr > 0 ? tt / tr - 1.0 : double.NaN);
            var d = new List<double>();
            for (int i = 0; i < size * size; i++) d.Add(Math.Abs(test[i * 4] - reference[i * 4]));
            d.Sort();
            Sink.Info(key + ".p95_abs_dalpha", d[(int)(d.Count * 0.95)]);
            const int win = 16;
            var ratios = new List<double>();
            int inside = 0;
            for (int wy = 0; wy + win <= size; wy += win)
            for (int wx = 0; wx + win <= size; wx += win)
            {
                double st = Std(test, size, wx, wy, win), sr = Std(reference, size, wx, wy, win);
                if (!(sr > 1e-6)) continue;
                double r = st / sr;
                ratios.Add(r);
                if (r >= 0.9 && r <= 1.1) inside++;
            }
            ratios.Sort();
            double mean = 0;
            foreach (double r in ratios) mean += r;
            Sink.Info(key + ".std_ratio_mean", ratios.Count > 0 ? mean / ratios.Count : double.NaN);
            Sink.Info(key + ".std_ratio_min", ratios.Count > 0 ? ratios[0] : double.NaN);
            Sink.Info(key + ".std_ratio_max", ratios.Count > 0 ? ratios[ratios.Count - 1] : double.NaN);
            Sink.Info(key + ".std_windows_inside_0.9_1.1", ratios.Count > 0 ? inside / (double)ratios.Count : double.NaN);
        }

        private static double Std(float[] v, int size, int x0, int y0, int win)
        {
            double s = 0, s2 = 0;
            for (int y = y0; y < y0 + win; y++)
            for (int x = x0; x < x0 + win; x++)
            {
                double a = v[(y * size + x) * 4];
                s += a;
                s2 += a * a;
            }
            double n = win * win, m = s / n;
            return Math.Sqrt(Math.Max(s2 / n - m * m, 0.0));
        }

        // Whole-screen comparison against E over the pixels either marches: mean alpha rel, optical-depth total rel, p95 |d alpha|.
        private void Screen(string key, float[] test, float[] e)
        {
            double at = 0, ae = 0, tt = 0, te = 0;
            var d = new List<double>();
            for (int i = 0; i < W * H; i++)
            {
                if (!(e[i * 4 + 2] > 0f) && !(test[i * 4 + 2] > 0f)) continue;
                at += test[i * 4];
                ae += e[i * 4];
                tt += test[i * 4 + 1];
                te += e[i * 4 + 1];
                d.Add(Math.Abs(test[i * 4] - e[i * 4]));
            }
            d.Sort();
            Sink.Info(key + ".alpha_rel", ae > 0 ? at / ae - 1.0 : double.NaN);
            Sink.Info(key + ".tau_total_rel", te > 0 ? tt / te - 1.0 : double.NaN);
            Sink.Info(key + ".p95_abs_dalpha", d.Count > 0 ? d[(int)(d.Count * 0.95)] : double.NaN);
        }

        private float[] xMap;

        // Map: over the disc (marched pixels at least 3 px inside its edge) the mean alpha, and the pixel-to-pixel spread of alpha minus the
        // expectation X at the same pixel (the realised spread at fixed geometry; the disc's own spread is mostly the viewing angle), against
        // eps max(Y, Y_floor) (the expectation band's admission in D4 / P3-v4 2.3: the realised spread below visibility).
        private void DiscSpread(string key, float[] o0, float[] baseOrNull)
        {
            double s = 0, s2 = 0, n = 0, ds = 0, ds2 = 0;
            for (int y = 3; y < H - 3; y++)
            for (int x = 3; x < W - 3; x++)
            {
                bool inner = true;
                for (int k = -3; k <= 3 && inner; k += 3)
                    inner = o0[((y + k) * W + x) * 4 + 2] > 0f && o0[(y * W + x + k) * 4 + 2] > 0f;
                if (!inner) continue;
                double a = o0[(y * W + x) * 4];
                s += a;
                s2 += a * a;
                n++;
                if (baseOrNull != null)
                {
                    double dd = a - baseOrNull[(y * W + x) * 4];
                    ds += dd;
                    ds2 += dd * dd;
                }
            }
            double m = n > 0 ? s / n : 0;
            Sink.Info(key + ".disc_pixels", n);
            Sink.Info(key + ".disc_alpha_mean", m);
            Sink.Info(key + ".disc_alpha_std", n > 0 ? Math.Sqrt(Math.Max(s2 / n - m * m, 0)) : double.NaN);
            Sink.Info(key + ".disc_visibility_bar", Eps * Math.Max(m, YFloor));
            // R9: P3-v4 2.3's bar in luminance, expressed in alpha: eps max(Y_mean, Y_floor) / dY, Y_mean = bg + dY alpha_mean (J 0.95, bg 0.1)
            const double bgY = 0.1, dY = 0.85;
            Sink.Info(key + ".disc_visibility_bar_luminance_form", Eps * Math.Max(bgY + dY * m, YFloor) / dY);
            if (baseOrNull != null && n > 0)
            {
                double dm = ds / n;
                Sink.Info(key + ".disc_minus_X_mean", dm);
                Sink.Info(key + ".disc_minus_X_std", Math.Sqrt(Math.Max(ds2 / n - dm * dm, 0)));
            }
        }

        private protected void WritePng(float[] o0, string file)
        {
            var tex = new Texture2D(W, H, TextureFormat.RGBA32, false, true);
            var px = new Color32[W * H];
            for (int i = 0; i < W * H; i++)
            {
                byte v = (byte)Mathf.Clamp(Mathf.RoundToInt(o0[i * 4] * 255f), 0, 255);
                px[i] = new Color32(v, v, v, 255);
            }
            tex.SetPixels32(px);
            tex.Apply();
            File.WriteAllBytes(Path.Combine(Output, file), tex.EncodeToPNG());
            UnityEngine.Object.Destroy(tex);
        }
    }
}
