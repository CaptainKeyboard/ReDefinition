using System;
using System.Collections.Generic;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField.Stub;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // S0 P07 THE ENGINE SIDE OF THE S0 FIELD HOST (no KSP type: the weather player links it for the bundle check). It binds the product
    // field (DECISIONS D-FIELD-1: one density field) to the bundled compute ReDefinitionAtmospheresFieldMarch (kernels March, Accumulate,
    // LightFill) and the composite Hidden/ReDefinition/AtmospheresComposite, as the player's FieldScene binds its product field (the
    // fs8-field recon_9 cell: the same uniforms, textures, light volume and pass order), and records one command buffer per frame at the
    // census event (G0Probe.CompositeEvent = BeforeForwardAlpha) of the camera it is attached to:
    //   merged distance (Camera 00's depth decoded with the GPU projection's planes, DepthPlanes; the scaled-space depth is a "no geometry"
    //   stand-in: the march stops at the body sphere itself) -> light volume fill (round-robin, or a re-lay chunk into the second volume,
    //   LightLaySchedule: the drawn volume stays drawn) -> march (1 of 9 pixels, slot of the frame) -> accumulate (history ping-pong; the
    //   history counts only when the previous render frame drew it) -> depth write (d_c into the camera's depth where alpha >= 0.5) ->
    //   one-depth composite into the camera's colour.
    // Not recorded: the contribution-weighted motion vectors (composite pass 3; C30: only while the upscaler runs, step 6).
    // OFF (Detach): the buffer is removed from the camera and the Depth flag removed if the host added it, so the game's frame is
    // untouched; the host's S0FieldHost disposes the renderer (textures released) when switched off.
    //
    // Stand-ins (labels as FieldScene's): the light is the field slice's stand-in (FieldLight / CloudFieldLight.cginc; P06 owns the
    // network light) with FieldScene's sun colour and ambient; the weather is P03's painted stub with the FS3 meso map ("stub").
    internal sealed class FieldHostRenderer : IDisposable
    {
        internal const string ComputeName = "ReDefinitionAtmospheresFieldMarch";
        internal const string CompositeName = "Hidden/ReDefinition/AtmospheresComposite";
        // S0 P20 R4 the march with the work counters (FieldWorkRows)
        internal const string WorkKernel = "MarchWork";

        // FieldScene's light and look values (look values, no source; the stand-in light's).
        private static readonly Vector4 SunColour = new Vector4(Mathf.PI * 1.0f, Mathf.PI * 0.97f, Mathf.PI * 0.92f, 1f);
        private static readonly Vector4 Ambient = new Vector4(0.25f, 0.30f, 0.40f, 0f);

        // S0 P20 L4-2 the lane-compacted march and the lane gate's clear and count (ReDefinitionAtmospheresFieldMarch.compute)
        internal const string QueueKernel = "MarchQueue", LaneClearKernel = "LaneClear", LaneCountKernel = "LaneCount";
        // FS_QUEUE_TILE: lattice pixels per side of a MarchQueue group's tile
        internal const int QueueTile = 16;

        private readonly ComputeShader cs;
        private readonly Material comp;
        private readonly int kMarch, kAccum, kFill, kWork, kQueue, kLaneClear, kLaneCount, kStub;

        // D-INTEG-1 (1) THE BUDGET GATE (D-BATCH-1): the kernel with the stubs of the planned per-step work (ReDefinitionAtmospheresFieldMarch
        // .compute MarchStub; CloudDensityField.cginc FieldBudgetStub) dispatched INSTEAD of March / MarchQueue while BudgetStubs is set (the
        // S0 test DLL's switch, off by default); its stand-in inputs (an AP volume of P6-v4's 64 x 36 x 64 x two RGBA16F, a medium texture on
        // the weather map's grid, a 64 x 8 J_cont class table) are made at the first switched-on frame. AP slices over SceneDepthMaxM.
        internal const string StubKernel = "MarchStub";
        internal const int StubApW = 64, StubApH = 36, StubApSlices = 64;
        internal static volatile bool BudgetStubs;
        private bool stubBound;
        internal bool CanStub { get { return kStub >= 0; } }

        private Texture3D StubAp(string name)
        {
            var t = new Texture3D(StubApW, StubApH, StubApSlices, TextureFormat.RGBAHalf, false) { name = name, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var px = new Color[StubApW * StubApH * StubApSlices];
            for (int i = 0; i < px.Length; i++) px[i] = new Color(0.01f, 0.02f, 0.03f, 0.9f);
            t.SetPixels(px);
            t.Apply(false, true);
            owned.Add(t);
            return t;
        }

        private Texture2D StubTexture(string name, int w, int h, Color c)
        {
            var t = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true) { name = name, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var px = new Color[w * h];
            for (int i = 0; i < px.Length; i++) px[i] = c;
            t.SetPixels(px);
            t.Apply(false, true);
            owned.Add(t);
            return t;
        }

        private void BindStubs()
        {
            if (stubBound || kStub < 0 || field == null) return;
            stubBound = true;
            cs.SetTexture(kStub, "_FsStubAp0", StubAp("S0 stub AP 0"));
            cs.SetTexture(kStub, "_FsStubAp1", StubAp("S0 stub AP 1"));
            cs.SetTexture(kStub, "_FsStubMedia", StubTexture("S0 stub medium", field.Map.Nx, field.Map.Ny, new Color(1e-5f, 1000f, 1e-6f, 0.5f)));
            cs.SetTexture(kStub, "_FsStubJ", StubTexture("S0 stub J_cont", 64, 8, new Color(0.5f, 0.5f, 0.5f, 1f)));
        }
        private readonly List<UnityEngine.Object> owned = new List<UnityEngine.Object>();
        // GF-BUGS-4 split check L1: the session-cached textures this renderer uses (BindTextureCache; counted in the GPU rows, never released
        // here). SessionCache: the game host's renderer binds through the cache (set before BindSteps); the player's scenes bind uncached.
        private readonly List<Texture> shared = new List<Texture>();
        internal bool SessionCache;

        private StagedTextures.CacheUse Cached(string slot, Func<long> key)
        {
            return SessionCache ? new StagedTextures.CacheUse { Slot = "renderer." + slot, Key = key, Shared = shared } : null;
        }

        // releases the bind's session cache and the staging pool (the game host: off, failure, shutdown)
        internal static void ReleaseSessionCache()
        {
            BindTextureCache.Clear();
            StagedTextures.ReleaseStaging();
        }
        private readonly List<RenderTexture> targets = new List<RenderTexture>();
        private RenderTexture merged, cloud, stats, steps, accumA, accumB, distA, distB, reject;
        // S0 P20 L4-2 each march pixel's loop iterations (March / MarchQueue write it, LaneCount reads it)
        private RenderTexture iters;
        // S0 P20 R4 the work kernel's own targets (MarchWork; never read by the frame's passes)
        private RenderTexture workColour, workStats, workSteps;
        // the two light volumes of LightLaySchedule (drawn / being re-laid)
        private readonly RenderTexture[] volumes = new RenderTexture[2];
        // GF-BLOCKS (D-GF-51): each volume's column frames (_FsLvFrame; the fill writes them beside its volume, the march reads the drawn one's)
        private readonly RenderTexture[] frames = new RenderTexture[2];
        private readonly LightLaySchedule lay = new LightLaySchedule();
        private readonly Vector4[] drawOrigins = new Vector4[FieldLightVolume.Cascades], fillOrigins = new Vector4[FieldLightVolume.Cascades];
        private float zBase, zTop;

        // the light volume's z range of the bound weather (FieldLightVolume.ShellRange; set at the bind and every weather change; CLEAN-1:
        // the player's apply measurement reads it)
        internal float LightZBase { get { return zBase; } }
        internal float LightZTop { get { return zTop; } }
        private Texture2D noGeometry;
        private int width, height;
        private DensityFieldSlice field;
        private PlaceFrame place;
        private readonly CommandBuffer cmd = new CommandBuffer { name = "ReDefinition S0 field" };
        private Camera attached;
        // whether Attach added the Depth flag (S3: Detach removes only that flag)
        private bool depthAdded;
        private bool pingPong;
        // S2: the accumulation history holds a frame drawn in the previous render frame (never read before it was written)
        private bool historyWritten;
        private int lastDrawnFrame = int.MinValue;
        // N1: SetTime's arrays, reused every frame
        private float[] advFlat;
        private Vector4[] adv;

        // S0 P08 SEGMENTS (S0-PLAN 3 "every pass has a proxy segment Atmospheres/<feature>/<pass>"): a marker into the frame's buffer before
        // the first pass (index 0) and after each pass (1..5); segment i is the GPU time from the marker before it to marker i. The game's probe
        // (S0Probe through G0Sampler) and the player (WeatherGpuTimer) set SegmentMark; null (the default) records no marker. The light fill
        // runs every frame; the other four only once the light volume is laid (their markers are missing before).
        internal const int SegStart = 0, SegLightFill = 1, SegDistance = 2, SegMarch = 3, SegAccumulate = 4, SegComposite = 5;
        internal static readonly string[] SegmentNames =
        {
            "Atmospheres/Field/Start", "Atmospheres/Field/LightFill", "Atmospheres/Field/Distance", "Atmospheres/Field/March",
            "Atmospheres/Field/Accumulate", "Atmospheres/Field/Composite",
        };
        internal static Action<CommandBuffer, int> SegmentMark;

        private void Mark(int segment)
        {
            Action<CommandBuffer, int> m = SegmentMark;
            if (m != null) m(cmd, segment);
        }

        // S0 P09 THE COMPOSITE POINT AS DATA (P9-v4 2.2 / 3.6, I11-S; the "INTERFACE CHANGE ... exportable as data at the composite point").
        // CompositePoint is called while a drawing frame is recorded: Before = after the buffer was cleared and before any pass of this frame
        // (the history, the light volumes and the lay schedule as the frame finds them; the camera's colour and depth as the scene left them
        // at the census event), After = after the composite (this frame's accumulation, merged distance and the composited colour). A
        // handler records copies into the buffer (the GPU order is the frame's own) and must leave the camera target bound after After.
        // DepthBound (T1b fix after K1) = right after the frame chose its depth (BindDepth) and before the merged distance: RecordDepthCopy
        // there copies exactly the raw depth pass 0 reads (a Blit of BuiltinRenderTextureType.Depth read the camera's colour in K1). The
        // handler may change the render target there (the merged distance sets its own next).
        // null (the default) records nothing. The test DLL's S0CaptureWriter is the only user (S0Probe in the game, the player's p09-capture).
        internal enum CompositeStage { Before, DepthBound, After }
        internal static Action<CompositeStage, CommandBuffer, FieldHostRenderer> CompositePoint;

        // The composite's pass 4: the raw depth as pass 0 loads it (RawDepth00).
        internal const int PassDepthCopy = 4;

        // False with a bundle built before pass 4 (the capture then refuses instead of writing an empty depth).
        internal bool CanCopyDepth { get { return comp.passCount > PassDepthCopy; } }

        // Records the copy of the frame's raw depth into dst (R32F, the camera's internal size). Valid only at CompositeStage.DepthBound.
        internal void RecordDepthCopy(CommandBuffer c, RenderTexture dst)
        {
            c.SetRenderTarget(dst);
            c.DrawProcedural(Matrix4x4.identity, comp, PassDepthCopy, MeshTopology.Triangles, 3, 1);
        }

        // The composite's pass 5: the global _CameraDepthTexture's size at the frame's event (the depth self-check).
        internal const int PassDepthSize = 5;

        internal bool CanReadDepthSize { get { return comp.passCount > PassDepthSize; } }

        // Records the depth texture's width and height into dst (RGFloat, 1 x 1). Valid at CompositeStage.DepthBound.
        internal void RecordDepthSize(CommandBuffer c, RenderTexture dst)
        {
            c.SetRenderTarget(dst);
            c.DrawProcedural(Matrix4x4.identity, comp, PassDepthSize, MeshTopology.Triangles, 3, 1);
        }

        // S0 P09 REPLAY INPUTS (S0CaptureReplay; null in the game host): the captured scene colour blitted into the camera target before the
        // first pass, and the captured depth (the raw depth pass 0 read, RecordDepthCopy) bound as _Depth00 instead of the camera's.
        internal Texture SceneOverride, DepthOverride;

        // The greatest scene depth in m that ends a ray (_Depth00Range.w; 0: every depth counts). The game host sets it every frame from
        // AerialPerspectivePlan.SceneDepthMaxM (the layer pass's rule, PRUEFPROTOKOLL 349: while the body's ground is not drawn only
        // depths within twice the vessels' unload range count); a replay sets the captured frame's value.
        internal float SceneDepthMaxM;
        // GF4: metres per unit of the attached camera's depth (1: Camera 00; the map view's scaled-space camera: ScaledSpace.ScaleFactor)
        internal float DepthScale = 1f;

        // Camera 00's depth for the merged distance (pass 0) and the copy (pass 4): the global _CameraDepthTexture, or the override.
        private void BindDepth()
        {
            if (DepthOverride != null)
            {
                comp.SetTexture(DepthIds.Depth00, DepthOverride);
                comp.SetFloat(DepthIds.Live, 0f);
            }
            else comp.SetFloat(DepthIds.Live, 1f);
        }

        // Property ids in a nested class (a static PropertyToID in a type the tests touch fails outside the engine).
        private static class DepthIds
        {
            internal static readonly int Depth00 = Shader.PropertyToID("_Depth00"), Live = Shader.PropertyToID("_Depth00Live");
        }

        // The state a capture carries (taken at Before, before the frame's lay step) and a replay restores before its first frame.
        internal sealed class State
        {
            internal bool PingPong, HistoryLive;
            internal LightLaySchedule.State Lay;
        }

        internal sealed class Restore
        {
            internal State State;
            // the history this frame reads (colour, d_c) and both light volumes, as the capture copied them at Before
            internal Texture HistoryColour, HistoryDistance, Volume0, Volume1;
            // GF-BLOCKS: both volumes' column frames (null: not captured)
            internal Texture Frame0, Frame1;
        }

        private Restore pendingRestore;

        // Applied in the next drawing Frame, after its targets exist and before its passes.
        internal void RestoreAtNextFrame(Restore r)
        {
            pendingRestore = r;
        }

        internal State Snapshot()
        {
            return new State { PingPong = pingPong, HistoryLive = historyWritten && lastDrawnFrame == Time.frameCount - 1, Lay = lay.Snapshot() };
        }

        // Valid at Before: the history this frame reads. Valid at After: this frame's accumulation and merged distance.
        internal RenderTexture HistoryColour { get { return pingPong ? accumA : accumB; } }
        internal RenderTexture HistoryDistance { get { return pingPong ? distA : distB; } }
        internal RenderTexture AccumulatedColour { get; private set; }
        internal RenderTexture AccumulatedDistance { get; private set; }
        // GF-PKG-3 item 1 (diagnosis): the last march's own lattice samples before the reconstruction (colour, a = 1 - T) and, with the
        // diagnostic outputs on, its stats (d_c, field queries, cap hit, entries); LatticeSize(W) x LatticeSize(H), texel (px - slot) / Cell
        internal RenderTexture MarchColourLattice { get { return cloud; } }
        internal RenderTexture MarchStatsLattice { get { return diagnosticTargets ? stats : null; } }
        internal RenderTexture MergedDistance { get { return merged; } }
        internal RenderTexture Volume(int i)
        {
            return volumes[i];
        }

        internal RenderTexture FrameVolume(int i)
        {
            return frames[i];
        }

        // THE PER-FRAME CONSTANTS AS UPLOADED (I11-S "raw constant buffers as uploaded"; the values the frame's SetVector calls passed, by
        // name; the light volume's origin and camera arrays once for the fill and once for the draw). The bind's constants are a function of
        // the field (its definition hash) and are not listed. Valid at After.
        private readonly SortedDictionary<string, float[]> uploaded = new SortedDictionary<string, float[]>(StringComparer.Ordinal);

        internal SortedDictionary<string, float[]> Uploaded()
        {
            var copy = new SortedDictionary<string, float[]>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, float[]> kv in uploaded) copy[kv.Key] = (float[])kv.Value.Clone();
            return copy;
        }

        // Recorded only while a capture or a replay asks for it (no allocation per frame otherwise).
        internal bool RecordUploads;

        private bool Recording
        {
            get { return RecordUploads || CompositePoint != null; }
        }

        private void Rec(string name, Vector4 v)
        {
            if (!Recording) return;
            uploaded[name] = new[] { v.x, v.y, v.z, v.w };
        }

        private void Rec(string name, Vector4[] a)
        {
            if (!Recording) return;
            var f = new float[4 * a.Length];
            for (int i = 0; i < a.Length; i++)
            {
                f[4 * i] = a[i].x;
                f[4 * i + 1] = a[i].y;
                f[4 * i + 2] = a[i].z;
                f[4 * i + 3] = a[i].w;
            }
            uploaded[name] = f;
        }

        private void SetCs(string name, Vector4 v)
        {
            cs.SetVector(name, v);
            Rec(name, v);
        }

        private void SetComp(string name, Vector4 v)
        {
            comp.SetVector(name, v);
            Rec("comp." + name, v);
        }

        // The light's lay steps (FieldScene.LayLightAt: GridNz / SlicesPerFrame dispatches of every cascade), one per frame.
        internal const int LayFrames = FieldLightVolume.GridNz / FieldLightVolume.SlicesPerFrame;
        private const int LightFillDepth = FieldLightVolume.SlicesPerFrame * FieldLightVolume.Cascades;

        private FieldHostRenderer(ComputeShader cs, Material comp)
        {
            this.cs = cs;
            this.comp = comp;
            kMarch = cs.FindKernel("March");
            kAccum = cs.FindKernel("Accumulate");
            kFill = cs.FindKernel("LightFill");
            kWork = cs.HasKernel(WorkKernel) ? cs.FindKernel(WorkKernel) : -1;
            // D-GF-77 the far-only lattice's tile classes (a bundle without them runs cell 3 only: Frame's mixed path needs both)
            kClassify = cs.HasKernel("MixClassify") ? cs.FindKernel("MixClassify") : -1;
            kDilate = cs.HasKernel("MixDilate") ? cs.FindKernel("MixDilate") : -1;
            kStub = cs.HasKernel(StubKernel) ? cs.FindKernel(StubKernel) : -1;
            bool lanes = cs.HasKernel(QueueKernel) && cs.HasKernel(LaneClearKernel) && cs.HasKernel(LaneCountKernel);
            kQueue = lanes ? cs.FindKernel(QueueKernel) : -1;
            kLaneClear = lanes ? cs.FindKernel(LaneClearKernel) : -1;
            kLaneCount = lanes ? cs.FindKernel(LaneCountKernel) : -1;
            if (lanes)
            {
                // gf-pkg-5 item 1: 8 words (LaneClear clears all), word 4 the frame's NaN-zeroed march pixels
                laneBuf = new ComputeBuffer(8, sizeof(uint));
                cs.SetBuffer(kLaneClear, "_FsLaneOut", laneBuf);
                cs.SetBuffer(kLaneCount, "_FsLaneOut", laneBuf);
                laneArrived = LaneArrived;
            }
        }

        // the kernels that run the march body (March, MarchQueue and MarchWork when the bundle has them): the same resources
        private int[] MarchKernels
        {
            get
            {
                var l = new List<int> { kMarch };
                if (kQueue >= 0) l.Add(kQueue);
                if (kWork >= 0) l.Add(kWork);
                if (kStub >= 0) l.Add(kStub);
                return l.ToArray();
            }
        }

        // the kernels that bind the weather map, the vertical map and the lift tiles (the march kernels, Accumulate, LightFill)
        private int[] MapKernels
        {
            get { return new List<int>(MarchKernels) { kAccum, kFill }.ToArray(); }
        }

        // ---------------------------------------------------------------- S0 P20 L4-2 THE LANE GATE
        //
        // P4-v4 lever L4-2 (lane compaction, persistent threads) is allowed only below 0.60 active lanes (FieldWorkRows' share). Every frame
        // LaneCount (after the march, either kernel) adds the active-lane share's two sums of the loop iterations per lattice pixel
        // (_MarchIters, written by the march) into a 4-word buffer (cleared by LaneClear before the march). The buffer is read back
        // asynchronously, and each frame's march kernel follows the newest share that has arrived: MarchQueue below LaneCompactionBelow, else
        // March (and March while no share has arrived). Both march the same rays with the same source, so the choice is meant to change only
        // the time (the picture check of FPS-LEVERS-REPORT.md tests it). LaneSetting (the player's -fiLanes) forces either kernel for
        // measurement; the product keeps Auto.
        internal const double LaneCompactionBelow = 0.60;
        // Alternate (measurement only): MarchQueue in every other frame, March in the others
        internal enum LaneMode { Auto = 0, Off = 1, On = 2, Alternate = 3 }
        internal static volatile int LaneSetting = (int)LaneMode.Auto;
        private readonly ComputeBuffer laneBuf;
        private readonly Action<AsyncGPUReadbackRequest> laneArrived;

        // The newest measured active-lane share (NaN before the first readback), the readbacks counted, and whether the last frame marched
        // with MarchQueue.
        internal double LaneShare { get; private set; } = double.NaN;
        internal int LaneReadbacks { get; private set; }
        internal bool LastMarchQueued { get; private set; }

        // Whether the bundle carries the lane-compacted march and the gate's count.
        internal bool CanCompactLanes { get { return kQueue >= 0; } }

        // The kernel choice: Auto = MarchQueue below LaneCompactionBelow (a share must have been measured), Off = March, On = MarchQueue.
        internal static bool UseQueue(LaneMode mode, double share)
        {
            if (mode == LaneMode.On) return true;
            if (mode == LaneMode.Off) return false;
            return !double.IsNaN(share) && share < LaneCompactionBelow;
        }

        // The share from the buffer's words (iterations low, carry; warps' 32 x largest low, carry); NaN when nothing was marched.
        internal static double LaneShareOf(uint sumLo, uint sumHi, uint maxLo, uint maxHi)
        {
            double sum = sumLo + 4294967296.0 * sumHi, max = maxLo + 4294967296.0 * maxHi;
            return max > 0.0 ? sum / max : double.NaN;
        }

        private void LaneArrived(AsyncGPUReadbackRequest r)
        {
            if (r.hasError) return;
            Unity.Collections.NativeArray<uint> a = r.GetData<uint>();
            if (a.Length < 4) return;
            double s = LaneShareOf(a[0], a[1], a[2], a[3]);
            // a frame with nothing marched keeps the share before it
            if (!double.IsNaN(s)) LaneShare = s;
            LaneReadbacks++;
            if (a.Length > 4)
            {
                NanPixels = a[4];
                NanPixelsMax = Math.Max(NanPixelsMax, a[4]);
                NanPixelsSum += a[4];
                NanFrames++;
            }
        }

        // gf-pkg-5 item 1 (the V8 loss's time dependence: MarchWrite zeroes a pixel's colour AND opacity where either is NaN, so a NaN in the
        // light drops the pixel's cloud): the march pixels zeroed that way in the newest read-back frame (March and MarchQueue; not the
        // stub or work kernels), the largest and the sum since ResetNanCount, and the frames read
        internal uint NanPixels { get; private set; }
        internal uint NanPixelsMax { get; private set; }
        internal long NanPixelsSum { get; private set; }
        internal int NanFrames { get; private set; }

        internal void ResetNanCount()
        {
            NanPixelsMax = 0;
            NanPixelsSum = 0;
            NanFrames = 0;
        }

        // The renderer over the bundle's shaders (AtmosphereShaders, the game's loader), or null with the reason.
        // GF-BUGS-4 rebind fix: log (may be null) gets the creation's own parts as rows (renderer.create.compute / .composite: the bundle
        // lookups, AtmosphereShaders caches both after the session's first bind - a rebind reads the cache; .formats; .material; .kernels:
        // the constructor's FindKernel calls and the lane buffer). No part compiles HLSL (the bundle holds compiled programs); the driver's
        // compile of a kernel comes at its first dispatch (the chain's warm-up measured 243 ms for the bake, D-GF-18), i.e. in the first
        // drawn frame of the session's first bind, not in a rebind (same shader objects).
        internal static FieldHostRenderer Create(out string error, StartLog log = null)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            ComputeShader c = AtmosphereShaders.GetCompute(ComputeName, out error);
            t0 = Lap(log, "renderer.create.compute", t0);
            if (c == null) return null;
            Shader s = AtmosphereShaders.Get(CompositeName, out error);
            t0 = Lap(log, "renderer.create.composite", t0);
            if (s == null) return null;
            string formats = FormatProblem();
            t0 = Lap(log, "renderer.create.formats", t0);
            if (formats != null)
            {
                error = formats;
                return null;
            }
            error = null;
            var mat = new Material(s) { name = "ReDefinition S0 composite" };
            t0 = Lap(log, "renderer.create.material", t0);
            var r = new FieldHostRenderer(c, mat);
            Lap(log, "renderer.create.kernels", t0);
            return r;
        }

        // records the ms since t0 under name (log may be null); returns now
        private static long Lap(StartLog log, string name, long t0)
        {
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (log != null) log.Record(name, (t1 - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            return t1;
        }

        // The texture formats the field needs (FieldScene's format gate), or null when all are there.
        private static string FormatProblem()
        {
            if (!SystemInfo.supportsComputeShaders) return "no compute shaders";
            foreach (GraphicsFormat g in new[] { GraphicsFormat.R16G16B16A16_SFloat, GraphicsFormat.R16_SFloat })
                if (!SystemInfo.IsFormatSupported(g, FormatUsage.Sample) || !SystemInfo.IsFormatSupported(g, FormatUsage.Linear))
                    return g + " cannot be sampled with linear filtering";
            if (!SystemInfo.SupportsTextureFormat(TextureFormat.RFloat) || !SystemInfo.SupportsTextureFormat(TextureFormat.RGBAFloat))
                return "RFloat / RGBAFloat textures are not supported";
            if (!SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf)) return "ARGBHalf render textures are not supported";
            return null;
        }

        internal bool Bound { get { return field != null; } }

        // GF1 (D-GF-1 F4) THE CHART MOVED (main thread, in the frame the host applies the move): the place of the new chart
        // (the wind's cloud shift, the lays) and the light volumes' windows moved by the chart's shift (p_new = p_old - (dx, dy)).
        // related false (a reset, the stub <-> an anchor; GF1 CODE-CHECK fix 4): the drawn volume belongs to another chart and is dropped;
        // nothing is drawn until the new lay is complete (FieldHostPlan: laid false).
        internal void SetChart(PlaceFrame newPlace, float dx, float dy, bool related = true)
        {
            place = newPlace;
            if (!related)
            {
                lay.Reset();
                return;
            }
            lay.Shift(dx, dy);
            lay.RequestRelay();
        }

        // GF2 THE RE-ANCHOR CROSS-FADE (DECISIONS D-GF-2 revised): a cross-track re-anchor reshuffles the far noise (R1's residual), so the
        // old chart's picture is not cut but faded into the new chart's over FadeSeconds of real time. No second march: the old picture is
        // the temporal history (its reprojection is chart-free, FieldHostFrame.SetChart keepHistory), blended in the accumulate without its
        // clamp and rejection (ReDefinitionAtmospheresFieldMarch.compute, _FsTemporal.w). The cost is bounded to the fade's frames: the
        // accumulate's fade branch (one more history fetch where the new march sees no cloud).
        internal const float FadeSeconds = 1.5f;
        private float fadeStart = float.NaN;

        internal bool Fading { get { return !float.IsNaN(fadeStart); } }
        // the fade's new-sample weight of the last drawn frame (0 outside a fade)
        internal float LastFadeWeight { get; private set; }

        // the fade's part done (0 .. 1; 1 outside a fade)
        internal float FadeProgress { get { return Fading ? Mathf.Clamp01((Time.realtimeSinceStartup - fadeStart) / FadeSeconds) : 1f; } }

        internal void StartFade()
        {
            fadeStart = Time.realtimeSinceStartup;
        }

        // The weight of a marched pixel's new sample at elapsed seconds into the fade (engine-free): a lattice pixel is marched once per
        // cell^2 frames (du = cell^2 frame / FadeSeconds of the fade), so w = du / (1 - u + du) makes the old share prod(1 - w) fall linearly,
        // 1 - u, to 0 at the fade's end (w 1 there); at least 1e-3 (> 0 marks the fade's frames).
        internal static float FadeWeight(double elapsedS, double frameS, int cell)
        {
            double u = elapsedS / FadeSeconds;
            if (!(u < 1.0)) return 1f;
            double du = cell * cell * Math.Max(frameS, 0.0) / FadeSeconds;
            return (float)Math.Max(1e-3, Math.Min(1.0, du / (1.0 - Math.Max(u, 0.0) + du)));
        }

        internal PlaceFrame Place { get { return place; } }
        internal bool Laid { get { return lay.Laid; } }
        internal int Relays { get { return lay.Relays; } }

        // ---------------------------------------------------------------- bind (FieldScene.BindStbn, BindDome, Bind, BindLight, UploadCost)

        // ceiling: the dome ceiling's bake (DensityFieldSlice.CeilingTexels, from FieldTables on the worker thread; review S6).
        internal void Bind(DensityFieldSlice f, PlaceFrame placeFrame, SpatioTemporalBlueNoise noise, float[] ceiling)
        {
            var s = new StagedStart();
            BindSteps(s, f, placeFrame, noise, ceiling);
            s.RunAll();
        }

        private static double Mb(long bytes) { return bytes / 1048576.0; }

        // GF-BIND: the bind as staged steps (S0FieldHost runs them over frames within its start budget; Bind runs them at once), in the
        // order the one-frame bind ran them: the STBN, the dome's textures (the footprint field in tiles where CopyTexture allows), the
        // threshold and ceiling tables, the map, the light volumes, then the uniforms. The renderer draws nothing before the host hooks
        // it (after the last step).
        internal void BindSteps(StagedStart s, DensityFieldSlice f, PlaceFrame placeFrame, SpatioTemporalBlueNoise noise, float[] ceiling)
        {
            var kl = new List<int>(MarchKernels) { kFill };
            int[] kernels = kl.ToArray();
            s.Add("renderer.begin", () =>
            {
                field = f;
                place = placeFrame;
                chainBoundCover = chainBoundHeight = null;
            });
            // GF-BUGS-4 rebind fix: every texture upload in 64 KiB pieces (StagedTextures / StagedUpload), the scheduler takes as many as
            // fit the frame's headroom; the one-step textures stay as the fallback
            StagedTextures.Stage(s, "renderer.stbn", true, TextureDimension.Tex3D, noise.Size, noise.Size, noise.Slices, 1, TextureFormat.RFloat,
                FilterMode.Point, TextureWrapMode.Repeat, new[] { noise.Values }, 1, 4, Mb(4L * noise.Size * noise.Size * noise.Slices), () =>
                {
                    var stbn = new Texture3D(noise.Size, noise.Size, noise.Slices, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Repeat };
                    stbn.SetPixelData(noise.Values, 0);
                    stbn.Apply(false, true);
                    return stbn;
                }, stbn =>
                {
                    foreach (int k in MarchKernels) cs.SetTexture(k, "_MarchStbn", stbn);
                    cs.SetVector("_MarchStbnSize", new Vector4(noise.Size, noise.Size, noise.Slices, 0f));
                    cs.SetVector("_MarchMeasure", Vector4.zero);
                    cs.SetVector("_FsStrip", Vector4.zero);
                    cs.SetVector("_FsMeasure", Vector4.zero);
                }, owned, "S0 march STBN", Cached("stbn", () => StagedUpload.Fingerprint(new[] { noise.Values }, StagedUpload.FingerprintSamples,
                    noise.Size, noise.Slices, (double)TextureFormat.RFloat)));
            BindDomeSteps(s, f, kernels, ceiling);
            FieldWeatherMap m = f.Map;
            // the map's warp channels (B, A; GPF-2 moves them into the noise), uploaded once: since GPF-1 nothing rewrites the map. Its rect
            // stays the bind's on the GPU: the warp is periodic over the map and read with the repeat sampler, so the host moving the CPU
            // map's rect with the chart (whole texels) reads the same warp at every chart point as a rolled map at the new rect would.
            StagedTextures.Stage(s, "renderer.map", true, TextureDimension.Tex2D, m.Nx, m.Ny, 1, 1, TextureFormat.RGBA32, FilterMode.Bilinear,
                TextureWrapMode.Clamp, new[] { m.Rgba }, 4, 4, Mb(4L * m.Nx * m.Ny), () => MapTexture(m), t =>
                {
                    mapTex = t;
                    cs.SetVector("_FqVertical", new Vector4(f.VerticalFilterMaxM, f.GroundM, 0f, 0f));
                    cs.SetVector("_FsMapRect", new Vector4(m.OriginXM, m.OriginYM, 1f / (m.Nx * m.TexelM), 1f / (m.Ny * m.TexelM)));
                    cs.SetVector("_FsMapInfo", new Vector4(m.TexelM, m.Nx, m.Ny, FieldWeatherMap.WarpAmplitudeM));
                    foreach (int kern in MapKernels)
                        cs.SetTexture(kern, "_FsMap", mapTex);
                }, owned, "S0 weather map");
            s.Add("renderer.uniforms", () =>
            {
                // the live switch (VerticalMapOn) is applied per frame (ApplyVerticalSwitch); the bind starts in the switch's state
                vertApplied = !(VerticalMapOn && f.Vertical != null);
                ApplyVerticalSwitch();
                ChainFrame();
                int nt = f.Types.Length;
                var layer = new Vector4[nt];
                var shape = new Vector4[nt];
                for (int t = 0; t < nt; t++)
                {
                    FieldType ty = f.Types[t];
                    layer[t] = new Vector4(ty.BaseM, ty.TopM, ty.KappaPerM, ty.Plateau);
                    shape[t] = new Vector4(ty.WidthM, ty.DepthM, ty.LipschitzA, ty.DetailBound);
                }
                cs.SetVectorArray("_FsLayer", layer);
                cs.SetVectorArray("_FsShape", shape);
                SetTime(0.0);
                cs.SetVector("_FsClear", new Vector4(DensityFieldSlice.ClearCoverMargin, DensityFieldSlice.ClearMaxM, 0f, 0f));
                cs.SetVector("_FsPhase", new Vector4(FieldLight.G, 0f, 0f, 0f));
                cs.SetVector("_FsLightReuse", new Vector4(FieldLight.ReuseM, FieldCost.LightCutW, FieldCost.LightCutAccum ? 1f : 0f, 0f));
                cs.SetVector("_FsCost", new Vector4(FieldCost.BillowLodCut, FieldCost.BillowTCut, FieldCost.BillowTCutFirst, 0f));
                cs.SetVector("_FsSunColour", SunColour);
                cs.SetVector("_FsAmbient", Ambient);
                cs.SetVector("_FsCloudShift", Vector4.zero);
                cs.SetVector("_FsCloudShiftSc", Vector4.zero);
                cs.SetVector("_FsProbeDir", Vector4.zero);
                cs.SetVector("_MarchStep2", Vector4.zero);
                cs.SetVector("_FsTemporalMotion", TemporalMotion(false, false));
                cs.SetVector("_MarchRequery", new Vector4(1f, FieldColumnUnion.RequeryOvershootKappa, 0f, 0f));
            });
            BindLightSteps(s, f);
        }

        // ---------------------------------------------------------------- GPF-1 item 3 (c) THE WEATHER CHAIN (Chain.FieldChainBinding)
        // The host hands the chain's front pair every frame (SetChain; null before the first bake: _FsChain.x 0, no weather); the textures are
        // rebound when the pair changes (a finished bake swaps the front), the uniforms follow the chart's place frame (SetChart).
        private Texture chainCover, chainHeight, chainBoundCover, chainBoundHeight, chainStandIn;
        private int chainN;

        internal void SetChain(Texture cover, Texture height, int n)
        {
            chainCover = cover;
            chainHeight = height;
            chainN = n;
        }

        // GPF-1 item 4: the terrain chain (static per body; null: the flat field), the front lift max chain and its largest lift (the chain's
        // lift pass), the blend depth H_b of the camera's place (m)
        private Texture terrainTex, liftChainTex, terrainBound, liftBound;
        private float liftMaxM, blendDepthM;

        internal void SetTerrainChain(Texture terrain, Texture lift, float liftMax, float hb)
        {
            terrainTex = terrain;
            liftChainTex = lift;
            liftMaxM = liftMax;
            blendDepthM = hb;
        }

        internal bool ChainBound { get { return chainBoundCover != null && !ReferenceEquals(chainBoundCover, chainStandIn); } }

        private void ChainFrame()
        {
            if (field == null) return;
            bool on = chainCover != null && chainHeight != null && chainN > 0;
            if (chainStandIn == null) chainStandIn = Chain.FieldChainBinding.StandIn(owned);
            Texture c = on ? chainCover : chainStandIn, h = on ? chainHeight : chainStandIn;
            if (!ReferenceEquals(c, chainBoundCover) || !ReferenceEquals(h, chainBoundHeight))
            {
                foreach (int kern in MapKernels)
                {
                    cs.SetTexture(kern, Chain.FieldChainBinding.CoverName, c);
                    cs.SetTexture(kern, Chain.FieldChainBinding.HeightName, h);
                }
                chainBoundCover = c;
                chainBoundHeight = h;
            }
            Vector4[] u = Chain.FieldChainBinding.Uniforms(on, on ? chainN : 0, place, field.Types[0].BaseM, field.Types.Length > 1 ? field.Types[1].BaseM : 0f);
            for (int i = 0; i < u.Length; i++) SetCs(Chain.FieldChainBinding.UniformNames[i], u[i]);
            // GPF-1 item 4: the terrain chain and the lift max chain (stand-ins without them: the flat field, no lift); P17's live switch
            // (VerticalMapOn, applied as vertApplied) turns the terrain off as it turned the vertical map off before
            bool tOn = terrainTex != null && vertApplied;
            Texture t = tOn ? terrainTex : chainStandIn, l = tOn && liftChainTex != null ? liftChainTex : chainStandIn;
            if (!ReferenceEquals(t, terrainBound) || !ReferenceEquals(l, liftBound))
            {
                foreach (int kern in MapKernels)
                {
                    cs.SetTexture(kern, Chain.FieldChainBinding.TerrainName, t);
                    cs.SetTexture(kern, Chain.FieldChainBinding.LiftName, l);
                }
                terrainBound = t;
                liftBound = l;
            }
            liftDrawnM = tOn && liftChainTex != null ? liftMaxM : 0f;
            SetCs(Chain.FieldChainBinding.TerrainInfoName, Chain.FieldChainBinding.TerrainInfo(tOn, blendDepthM, true, liftDrawnM));
        }

        private float liftDrawnM;

        // GF-PKG-4 item 1 THE LARGEST LIFT THE SHADER CAN DRAW (m; the lift max chain's largest lift while it is bound, else 0): the
        // shell-wide bound's margin above the flat top (MarchConstants.WidenToShell). The last ChainFrame's.
        internal float LiftMaxM { get { return liftDrawnM; } }

        // a light re-lay filling (the host's frame flags)
        internal bool Relaying { get { return lay.Relaying; } }
        // gf-pkg-6 / GF-PKG-4 item 2 THE RE-LAY'S CALM FRAME: set by the game host before each frame (S0ApplyLog.UploadHold on the chart
        // move frames, hitches and the test DLL's work; false: a re-lay starts at once, the weather player's scenes)
        internal bool RelayHold;

        // S0 P17 (P17-CHECK C2) THE MAP'S LIVE SWITCH: the S0 test DLL's cell (S0Probe's vertical on/off cell) sets it; the renderer applies it
        // in the next frame: since GPF-1 the terrain chain on / off (ChainFrame) and a fresh lay and history (the light volume's frame
        // changes). Default on. With no vertical map in the field (no raster) the switch has nothing to switch.
        internal static volatile bool VerticalMapOn = true;
        private bool vertApplied;
        // the weather map's texture (its warp channels; Bind)
        private Texture mapTex;

        // GF5 (GF-PKG-4 code check F7, the leak row home -> other body -> home): the renderer's GPU resources now, counted from their sizes
        // and formats (Unity's driver counter reads 0 in KSP's release player, G0Memory): every owned texture (the map, the chain stand-in, light
        // volumes, noise and tables), every screen target, each with all its mip levels and slices, and the lane gate's buffer
        internal int GpuObjects
        {
            get
            {
                int n = laneBuf != null ? 1 : 0;
                foreach (UnityEngine.Object o in owned)
                    if (o is Texture) n++;
                foreach (Texture t in shared)
                    if (t != null) n++;
                foreach (RenderTexture t in targets)
                    if (t != null) n++;
                return n;
            }
        }

        internal long GpuBytes
        {
            get
            {
                long b = laneBuf != null ? (long)laneBuf.count * laneBuf.stride : 0;
                foreach (UnityEngine.Object o in owned)
                {
                    var t = o as Texture;
                    if (t != null) b += TextureBytes(t);
                }
                foreach (Texture t in shared)
                    if (t != null) b += TextureBytes(t);
                foreach (RenderTexture t in targets)
                    if (t != null) b += TextureBytes(t);
                return b;
            }
        }

        // split check rev 2 R3: the part of GpuBytes held by the session cache (BindTextureCache); the probe counts the cache's rest beside
        // the renderer so no texture is counted twice
        internal long SharedBytes
        {
            get
            {
                long b = 0;
                foreach (Texture t in shared)
                    if (t != null) b += TextureBytes(t);
                return b;
            }
        }

        // a texture's bytes over its mip levels (array slices and 3D depth included; a 3D level halves its depth, an array keeps it)
        internal static long TextureBytes(Texture t)
        {
            if (t == null) return 0;
            long block = UnityEngine.Experimental.Rendering.GraphicsFormatUtility.GetBlockSize(t.graphicsFormat);
            int depth = 1;
            bool volume = false;
            var a = t as Texture2DArray;
            var v = t as Texture3D;
            var r = t as RenderTexture;
            if (a != null) depth = a.depth;
            else if (v != null)
            {
                depth = v.depth;
                volume = true;
            }
            else if (r != null && r.dimension != UnityEngine.Rendering.TextureDimension.Tex2D)
            {
                depth = r.volumeDepth;
                volume = r.dimension == UnityEngine.Rendering.TextureDimension.Tex3D;
            }
            return LevelBytes(t.width, t.height, depth, volume, Math.Max(1, t.mipmapCount), block);
        }

        // the bytes of a w x h x d texture's first `levels` mip levels at `block` bytes per texel (volume: the depth halves per level too)
        internal static long LevelBytes(int w, int h, int d, bool volume, int levels, long block)
        {
            long b = 0;
            for (int k = 0; k < levels; k++)
            {
                b += (long)Math.Max(1, w >> k) * Math.Max(1, h >> k) * (volume ? Math.Max(1, d >> k) : Math.Max(1, d)) * block;
            }
            return b;
        }

        // CLEAN-1 the screen targets' bytes on the GPU now (the march, accumulation, distance and flag targets and, while held, the work
        // kernel's; not the light volumes)
        internal long TargetBytes
        {
            get
            {
                long b = 0;
                foreach (RenderTexture t in targets)
                    if (t != null) b += (long)t.width * t.height * BytesPerTexel(t.format);
                return b;
            }
        }

        private static int BytesPerTexel(RenderTextureFormat f)
        {
            return f == RenderTextureFormat.ARGBFloat ? 16 : f == RenderTextureFormat.ARGBHalf ? 8 : f == RenderTextureFormat.RFloat ? 4 : 0;
        }

        // readable: keep the CPU copy (4 MB for the map at 1 024^2), else released.
        internal static Texture2D MapTexture(FieldWeatherMap m, bool readable = false)
        {
            var map = new Texture2D(m.Nx, m.Ny, TextureFormat.RGBA32, false, true) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            map.SetPixelData(m.Rgba, 0);
            map.Apply(false, !readable);
            return map;
        }

        internal bool VerticalDrawn { get { return vertApplied; } }

        private void ApplyVerticalSwitch()
        {
            bool on = VerticalMapOn && field != null && field.Vertical != null;
            if (on == vertApplied) return;
            vertApplied = on;
            // GPF-1: the lays compare the camera with the FLAT volume top (LayCentre without a vertical map): the field's CPU vertical map
            // lies on the stub's rect and no longer follows the chart (the feed that rebuilt it per chart is gone)
            lay.Vertical = null;
            lay.Reset();
            historyWritten = false;
        }

        // the footprint field's mip levels of a size (the full chain down to 1 x 1)
        internal static int FullChain(int size)
        {
            int n = 1;
            while (size > 1)
            {
                size >>= 1;
                n++;
            }
            return n;
        }

        private void BindDomeSteps(StagedStart s, DensityFieldSlice f, int[] kernels, float[] ceil)
        {
            FootprintField ff = f.Foot;
            // GF-BIND / GF-BUGS-4 rebind fix: the footprint field (2048^2 RGBAHalf with its mips, 45 MB: the bind's largest upload), the
            // modulation texture and the billow volume into GPU-only targets in 64 KiB pieces copied on the GPU (StagedTextures), where the
            // platform copies textures into render textures and the texture has its full mip chain (the one-step texture had it: levels
            // past the data stay as they were); the same texels, format, filter and wrap as the one-step textures (kept as the fallback). The
            // pieces are whole rows or whole slices (StagedUpload), so any size works (the F9 power-of-two guard of the square tiles is gone).
            Texture foot = null, mod = null, billow = null;
            if (ff.ModMips == null) throw new InvalidOperationException("the footprint field has no modulation texture (size dome off)");
            StagedTextures.Stage(s, "renderer.foot", ff.Levels == FullChain(ff.Size), TextureDimension.Tex2D, ff.Size, ff.Size, 1, ff.Levels,
                TextureFormat.RGBAHalf, FilterMode.Trilinear, TextureWrapMode.Repeat, ff.Mips, 4, 8, Mb(8L * ff.Size * ff.Size * 4 / 3), () =>
                {
                    var t2 = new Texture2D(ff.Size, ff.Size, TextureFormat.RGBAHalf, true, true) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear };
                    for (int k = 0; k < ff.Levels && k < t2.mipmapCount; k++) t2.SetPixelData(ff.Mips[k], k);
                    t2.Apply(false, true);
                    return t2;
                }, t => foot = t, owned, "S0 footprint field", Cached("foot", () => StagedUpload.Fingerprint(ff.Mips, StagedUpload.FingerprintSamples,
                    ff.Size, ff.Levels, ff.PeriodM, ff.GradMax, (double)TextureFormat.RGBAHalf)));
            const int ms = FootprintField.ModTexSize;
            StagedTextures.Stage(s, "renderer.mod", ff.ModLevels == FullChain(ms), TextureDimension.Tex2D, ms, ms, 1, ff.ModLevels, TextureFormat.RHalf,
                FilterMode.Trilinear, TextureWrapMode.Repeat, ff.ModMips, 1, 2, Mb(2L * ms * ms * 4 / 3), () =>
                {
                    var t2 = new Texture2D(ms, ms, TextureFormat.RHalf, true, true) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear };
                    for (int k = 0; k < ff.ModLevels && k < t2.mipmapCount; k++) t2.SetPixelData(ff.ModMips[k], k);
                    t2.Apply(false, true);
                    return t2;
                }, t => mod = t, owned, "S0 footprint modulation", Cached("mod", () => StagedUpload.Fingerprint(ff.ModMips, StagedUpload.FingerprintSamples,
                    ms, ff.ModLevels, ff.ModPeriodM, (double)TextureFormat.RHalf)));
            BillowVolume bv = f.Billow;
            // the billow volume (128^3 RGBA32 with its mips, 9.6 MB): a 64 KiB piece is one level-0 slice
            StagedTextures.Stage(s, "renderer.billow", bv.Levels == FullChain(bv.Size), TextureDimension.Tex3D, bv.Size, bv.Size, bv.Size, bv.Levels,
                TextureFormat.RGBA32, FilterMode.Trilinear, TextureWrapMode.Repeat, bv.Mips, 4, 4, Mb(4L * bv.Size * bv.Size * bv.Size * 8 / 7), () =>
                {
                    var t3 = new Texture3D(bv.Size, bv.Size, bv.Size, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear };
                    for (int k = 0; k < bv.Levels; k++) t3.SetPixelData(bv.Mips[k], k);
                    t3.Apply(false, true);
                    return t3;
                }, t => billow = t, owned, "S0 billow volume", Cached("billow", () => StagedUpload.Fingerprint(bv.Mips, StagedUpload.FingerprintSamples,
                    bv.Size, bv.Levels, (double)TextureFormat.RGBA32)));
            s.Add("renderer.dome", () =>
            {
                foreach (int kern in kernels)
                {
                    cs.SetTexture(kern, "_FsFoot", foot);
                    cs.SetTexture(kern, "_FsModTex", mod);
                    cs.SetTexture(kern, "_FsBillow", billow);
                }
            });
            BindDomeTables(s, f, kernels, ceil);
        }

        private void BindDomeTables(StagedStart s, DensityFieldSlice f, int[] kernels, float[] ceil)
        {
            if (ceil == null || ceil.Length != FieldTables.CeilingLength(f)) throw new ArgumentException("the ceiling bake is missing or has the wrong length");
            Texture thrTex = null;
            s.Add("renderer.tables", () =>
            {
                thrTex = DomeUniforms(f);
                owned.Add(thrTex);
            }, Mb(4L * FieldType.ThresholdCoverNodes * FieldType.ThresholdCoverLevels * f.Types.Length));
            // the dome ceiling cells (512 x 512 RGBAFloat at two types, 4 MB)
            int cw = 2 * DensityFieldSlice.CeilingCoverSteps, chh = DensityFieldSlice.CeilingCoverSteps * f.Types.Length;
            StagedTextures.Stage(s, "renderer.ceiling", true, TextureDimension.Tex2D, cw, chh, 1, 1, TextureFormat.RGBAFloat, FilterMode.Point,
                TextureWrapMode.Clamp, new[] { ceil }, 4, 16, Mb(16L * cw * chh), () =>
                {
                    var ceilTex = new Texture2D(cw, chh, TextureFormat.RGBAFloat, false, true)
                        { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, name = "S0 dome ceiling cells" };
                    ceilTex.SetPixelData(ceil, 0);
                    ceilTex.Apply(false, true);
                    return ceilTex;
                }, ceilTex =>
                {
                    foreach (int kern in kernels)
                    {
                        cs.SetTexture(kern, "_FsThrCover", thrTex);
                        cs.SetTexture(kern, "_FsCeil", ceilTex);
                    }
                }, owned, "S0 dome ceiling cells");
        }

        // the dome's uniforms and its threshold cover table (returned, not yet bound)
        private Texture DomeUniforms(DensityFieldSlice f)
        {
            FootprintField ff = f.Foot;
            BillowVolume bv = f.Billow;
            cs.SetVector("_FsModInfo", new Vector4(1f / ff.ModPeriodM, ff.ModLodShift, 0f, 0f));
            cs.SetVector("_FsSizeLaw", new Vector4(DensityFieldSlice.SizeAspectK * (float)ff.LambdaMinM, (float)ff.LambdaMinM, ff.AMean, 0f));
            float rfc, rfs;
            DensityFieldSlice.RotCosSin(DensityFieldSlice.RotFDeg, out rfc, out rfs);
            cs.SetVector("_FsFootInfo", new Vector4(1f / ff.PeriodM, ff.TexelM, ff.GridM, FootprintField.GRange));
            cs.SetVector("_FsFootLevelRot", new Vector4(ff.GradMax, ff.Levels - 1, rfc, rfs));
            cs.SetVector("_FsFootBand", new Vector4(ff.GMean0, f.VStepFactor, f.BandFootFactor, f.FootLodK));
            cs.SetVectorArray("_FsFootVar", Levels(ff.GVariance, ff.GCovariance, ff.Levels));
            cs.SetVectorArray("_FsModVar", Levels(ff.MVariance, ff.MCovariance, ff.Levels));
            cs.SetVectorArray("_FsSizeVar", Levels(ff.AVariance, ff.ACovariance, ff.Levels));
            cs.SetVector("_FsBillowInfo", new Vector4(bv.ErosionGain, bv.Levels, bv.Size, f.OverlapLengthM));
            var erode = new Vector4[8];
            for (int k = 0; k < erode.Length; k++)
            {
                int l = Math.Min(k, bv.Levels - 1);
                erode[k] = new Vector4(bv.ErodeMeanB[l], bv.ErodeMeanW[l], 0f, 0f);
            }
            cs.SetVectorArray("_FsBillowErode", erode);
            var dome = new Vector4[f.Types.Length * 5];
            for (int t = 0; t < f.Types.Length; t++)
            {
                FieldType ty = f.Types[t];
                dome[5 * t] = new Vector4(ty.FootScale, ty.FootOffsetX, ty.FootOffsetY, ty.LowerShare);
                dome[5 * t + 1] = new Vector4(ty.TopLo, ty.RimKnee, ty.TopGain, ty.TopFill);
                dome[5 * t + 2] = new Vector4(ty.BaseLumpM, ty.BillowAmp, ty.BandM, ty.EdgePower);
                dome[5 * t + 3] = new Vector4(ty.CurlM, ty.WispHeight, ty.BillowPeriodM, ty.SetChordM);
                dome[5 * t + 4] = new Vector4(ty.TopMid, ty.TopCoverGain, ty.RimMaxM, 0f);
            }
            cs.SetVectorArray("_FsDome", dome);
            cs.SetVector("_FsMod", new Vector4(FootprintField.ModScale, FootprintField.ModAmp, 0f, 0f));
            int perType = FieldType.ThresholdCoverLevels * FieldType.ThresholdCoverNodes;
            var thr = new float[f.Types.Length * perType];
            for (int t = 0; t < f.Types.Length; t++)
                for (int i = 0; i < perType; i++)
                    thr[t * perType + i] = f.Types[t].ThresholdCover != null ? f.Types[t].ThresholdCover[i]
                        : (i % FieldType.ThresholdCoverNodes) / (float)(FieldType.ThresholdCoverNodes - 1);
            var thrTex = new Texture2D(FieldType.ThresholdCoverNodes, FieldType.ThresholdCoverLevels * f.Types.Length, TextureFormat.RFloat, false, true)
                { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, name = "S0 threshold cover" };
            thrTex.SetPixelData(thr, 0);
            thrTex.Apply(false, true);
            return thrTex;
        }

        // FieldScene's level packing: 12 variances then 12 covariances in 6 float4.
        private static Vector4[] Levels(float[] variance, float[] covariance, int levels)
        {
            var fv = new float[24];
            for (int k = 0; k < Math.Min(12, levels); k++)
            {
                fv[k] = variance[k];
                fv[12 + k] = covariance[k];
            }
            var v = new Vector4[6];
            for (int i = 0; i < 6; i++) v[i] = new Vector4(fv[4 * i], fv[4 * i + 1], fv[4 * i + 2], fv[4 * i + 3]);
            return v;
        }

        private void BindLightSteps(StagedStart s, DensityFieldSlice f)
        {
            // two volumes (LightLaySchedule: the drawn one and the one a re-lay fills); bound per dispatch in the command buffer
            for (int n = 0; n < 2; n++)
            {
                int i = n;
                s.Add("renderer.light_volume#" + i, () =>
                {
                    // GF-BUGS-4 split check L1: the allocation is kept across rebinds in the session cache (its content is laid anew by every
                    // bind: lay.Reset in BindLightUniforms), keyed by its size
                    string slot = "renderer.light_volume#" + i;
                    long key = StagedUpload.Fingerprint<byte>(null, 0, FieldLightVolume.GridN, FieldLightVolume.GridNz, FieldLightVolume.Cascades,
                        (double)RenderTextureFormat.ARGBHalf);
                    RenderTexture v = SessionCache ? BindTextureCache.Get(slot, key) as RenderTexture : null;
                    if (v == null)
                    {
                        v = new RenderTexture(FieldLightVolume.GridN, FieldLightVolume.GridN, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                        {
                            name = "S0 field light volume " + i, dimension = TextureDimension.Tex3D, volumeDepth = FieldLightVolume.GridNz * FieldLightVolume.Cascades,
                            enableRandomWrite = true, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
                        };
                        // split check F4: an uncreated volume fails the bind (no dispatch into a texture that does not exist)
                        if (!v.Create())
                        {
                            UnityEngine.Object.DestroyImmediate(v);
                            throw new InvalidOperationException("the light volume " + i + " could not be created");
                        }
                        if (SessionCache) BindTextureCache.Put(slot, key, v);
                        else owned.Add(v);
                    }
                    if (SessionCache) shared.Add(v);
                    volumes[i] = v;
                    // GF-BLOCKS (D-GF-51): the volume's column frames, laid anew by every fill (not cached)
                    frames[i] = NewFrameVolume("S0 field light frame " + i);
                    if (!frames[i].IsCreated())
                    {
                        UnityEngine.Object.DestroyImmediate(frames[i]);
                        frames[i] = null;
                        throw new InvalidOperationException("the light frame volume " + i + " could not be created");
                    }
                    owned.Add(frames[i]);
                }, Mb(8L * FieldLightVolume.GridN * FieldLightVolume.GridN * FieldLightVolume.GridNz * FieldLightVolume.Cascades
                      + 16L * FieldLightVolume.GridN * FieldLightVolume.GridN * FieldLightVolume.FrameRes * FieldLightVolume.FrameRes
                      * (FieldLightVolume.Cascades - FieldLightVolume.StoredFrameFrom)));
            }
            s.Add("renderer.light", () => BindLightUniforms(f));
        }

        // GF-BLOCKS (D-GF-51) a light volume's column frames: (h_eff, Delta, offset, 0) at FrameRes x FrameRes points of each column of the
        // cascades from StoredFrameFrom on (slice c - StoredFrameFrom), ARGBFloat (float: TtInverse's lower piece divides by 1 - Delta / H_b,
        // so half's 2 - 4 m steps at km heights would be amplified), bilinear
        internal static RenderTexture NewFrameVolume(string name)
        {
            int n = FieldLightVolume.GridN * FieldLightVolume.FrameRes;
            var t = new RenderTexture(n, n, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)
            {
                name = name, dimension = TextureDimension.Tex3D, volumeDepth = FieldLightVolume.Cascades - FieldLightVolume.StoredFrameFrom,
                enableRandomWrite = true,
                filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
            };
            t.Create();
            return t;
        }

        private void BindLightUniforms(DensityFieldSlice f)
        {
            foreach (int k in MarchKernels)
            {
                cs.SetTexture(k, "_FsLv", volumes[0]);
                cs.SetTexture(k, "_FsLvFrame", frames[0]);
            }
            cs.SetTexture(kFill, "_FsLvOut", volumes[0]);
            cs.SetTexture(kFill, "_FsLvFrameOut", frames[0]);
            FieldLightVolume.ShellRange(f, out zBase, out zTop);
            lay.Reset();
            cs.SetVector("_FsLvGrid", new Vector4(FieldLightVolume.VoxelM0, FieldLightVolume.Cascades, FieldLightVolume.GridN, FieldLightVolume.GridNz));
            cs.SetVector("_FsLvZ", new Vector4(zBase, zTop, FieldLightVolume.FadeVoxels, FieldLightVolume.StoreK));
            cs.SetVector("_FsLvFill", new Vector4(0f, FieldLightVolume.SlicesPerFrame, FieldLightVolume.FillTapsMax, FieldLight.MaxPathM));
            cs.SetVector("_FsLightPath", new Vector4(FieldLight.NearVoxels, FieldLightVolume.Log2Ratio, FieldLightVolume.FootLevelOffset, FieldLight.MinMu));
        }

        // ---------------------------------------------------------------- per frame

        // FieldScene.SetTime: the band displacement wind x UT in DOUBLE, reduced on the CPU (DensityFieldSlice.SetAdvectionUt,
        // FieldAdvectPhase); only the reduced phases reach the GPU (P10-v4 2.5 / A8: no UT on the GPU). The frozen knobs' _FsWind is not
        // read by the product kernels and is not set.
        internal void SetTime(double ut)
        {
            field.SetAdvectionUt(ut);
            int nt = field.Types.Length, rows = FieldAdvectPhase.Rows;
            if (advFlat == null || advFlat.Length != nt * rows * 4)
            {
                advFlat = new float[nt * rows * 4];
                adv = new Vector4[nt * rows];
            }
            for (int t = 0; t < nt; t++) field.Types[t].Phase.Pack(advFlat, t * rows * 4);
            for (int i = 0; i < adv.Length; i++) adv[i] = new Vector4(advFlat[4 * i], advFlat[4 * i + 1], advFlat[4 * i + 2], advFlat[4 * i + 3]);
            cs.SetVectorArray("_FsAdv", adv);
            Rec("_FsAdv", adv);
        }

        // The per-band cloud shifts of the reprojection over dtS game seconds (FieldScene.SetCloudShift).
        // GF1: the wind in the chart's axes (the field's advection turn, DensityFieldSlice.AdvectCos / AdvectSin; identity on the stub's chart).
        private void SetCloudShift(double dtS)
        {
            FieldType cu = field.Types[0], sc = field.Types[1];
            double c = field.AdvectCos, s = field.AdvectSin;
            Double3 cuS = place.East * ((c * cu.WindEastMs + s * cu.WindNorthMs) * dtS) + place.North * ((-s * cu.WindEastMs + c * cu.WindNorthMs) * dtS);
            Double3 scS = place.East * ((c * sc.WindEastMs + s * sc.WindNorthMs) * dtS) + place.North * ((-s * sc.WindEastMs + c * sc.WindNorthMs) * dtS);
            SetCs("_FsCloudShift", new Vector4((float)cuS.X, (float)cuS.Y, (float)cuS.Z, 0f));
            SetCs("_FsCloudShiftSc", new Vector4((float)scS.X, (float)scS.Y, (float)scS.Z, 0f));
        }

        // THE SUN AND THE SKY IN THE STAND-IN (P07 review S7; labelled stand-in until P06 / P30 own the light, the night light included):
        // the sun direction in the place's frame (FieldScene.SetLight, field light on). GF2 (global-feed DESIGN 2.3): the sun PER PLACE
        // (_FsSunPlace.x 1; CloudFieldLight.cginc FieldSunAt, twin FieldLight.ToLocalAt): every sample turns it into its own local frame, the
        // sun term is 0 below THAT sample's horizon and the sky ambient follows THAT sample's sun elevation (FieldLight.SkyGate: 0 below
        // -5.7 deg, 1 above +5.7 deg), so the colour and the ambient go up undimmed (before GF2 one gate at the place for the whole field).
        // _FsSunColour.w (the display exposure) stays 1.
        // GF2 fix (k20 20261218-235535): _FsSunPlace.y the sine of the star's angular radius (the disc's limb crossing, FieldSunVisible)
        private void SetSun(float e, float n, float u, float sinRadius)
        {
            SetCs("_FsSun", new Vector4(e, n, u, 1f));
            SetCs("_FsSunPlace", new Vector4(1f, sinRadius, 0f, 0f));
            SetCs("_FsSunColour", SunColour);
            SetCs("_FsAmbient", Ambient);
        }

        private static void Copy(float[] src, Vector4[] dst)
        {
            for (int c = 0; c < dst.Length; c++) dst[c] = new Vector4(src[4 * c], src[4 * c + 1], src[4 * c + 2], src[4 * c + 3]);
        }

        // Uploads one frame's constants and records its passes (FieldHostPlan.Passes) into the buffer at the census event of cam.
        internal string[] Frame(Camera cam, HostFrame f, bool enabled, bool homeBody)
        {
            bool restoring = pendingRestore != null && enabled && Bound && homeBody && cam != null;
            string[] plan = FieldHostPlan.Passes(enabled, Bound, lay.Laid || (restoring && pendingRestore.State.Lay.HasDraw), homeBody, cam != null);
            if (plan.Length == 0)
            {
                Detach();
                return plan;
            }
            Attach(cam);
            // K1-FIXES-CHECK N3: the depth texture asked for every frame, as the layer pass does (another module may clear the flag);
            // Detach still removes it only where Attach added it
            cam.depthTextureMode |= DepthTextureMode.Depth;
            EnsureTargets(cam.pixelWidth, cam.pixelHeight, f.Cell, f.Mixed);
            cmd.Clear();
            if (restoring)
            {
                ApplyRestore(pendingRestore);
                pendingRestore = null;
            }
            Action<CompositeStage, CommandBuffer, FieldHostRenderer> tap = CompositePoint;
            if (tap != null) tap(CompositeStage.Before, cmd, this);
            if (SceneOverride != null) cmd.Blit(SceneOverride, BuiltinRenderTextureType.CameraTarget);
            Upload(f, cam);
            SetSun(f.SunEast, f.SunNorth, f.SunUp, f.SunSinRadius);
            // P17: the map's live switch (a change re-lays the light volume in the new frame; ChainFrame binds the terrain by it)
            ApplyVerticalSwitch();
            // GPF-1: the chain's front pair and frame
            ChainFrame();
            // the light volumes' work of this frame (a re-lay fills the other volume; the drawn one stays drawn)
            // gf-pkg-6 (k20 apply #43: the frame after a swap+move 20.96 ms with a re-lay starting in it, frames around 17.9 ms): a NEW
            // re-lay starts under a calm-frame rule (since GPF-1: not in a chart move's two frames, not after a hitch, not during the test
            // DLL's work; bounded by the host's rule, RelayHold)
            lay.HoldStart = RelayHold;
            lay.Next(f.Camera, place, zBase, zTop, f.SunEast, f.SunNorth, f.SunUp);
            plan = FieldHostPlan.Passes(enabled, Bound, lay.Laid, homeBody, true);
            Mark(SegStart);
            Copy(lay.FillOrigins, fillOrigins);
            Rec("_FsLvOrigin.fill", fillOrigins);
            var lvFill = new Vector4(lay.FillFirstSlice, FieldLightVolume.SlicesPerFrame, FieldLightVolume.FillTapsMax, FieldLight.MaxPathM);
            var lvFillCam = new Vector4(lay.FillCamX, lay.FillCamY, 0f, 0f);
            Rec("_FsLvFill", lvFill);
            Rec("_FsLvCam.fill", lvFillCam);
            Rec("_FsLvVolumes", new Vector4(lay.FillVolume, lay.DrawVolume, lay.Laid ? 1f : 0f, 0f));
            cmd.SetComputeVectorArrayParam(cs, "_FsLvOrigin", fillOrigins);
            cmd.SetComputeVectorParam(cs, "_FsLvFill", lvFill);
            cmd.SetComputeVectorParam(cs, "_FsLvCam", lvFillCam);
            cmd.SetComputeTextureParam(cs, kFill, "_FsLvOut", volumes[lay.FillVolume]);
            cmd.SetComputeTextureParam(cs, kFill, "_FsLvFrameOut", frames[lay.FillVolume]);
            cmd.DispatchCompute(cs, kFill, FieldLightVolume.GridN / 8, FieldLightVolume.GridN / 8, LightFillDepth);
            Mark(SegLightFill);
            if (!lay.Laid)
            {
                // the first lay after the bind: nothing drawn, so the next drawn frame starts a fresh history
                historyWritten = false;
                return plan;
            }
            // S2: the history counts only if the previous render frame drew it into these targets
            bool history = f.HistoryValid && historyWritten && lastDrawnFrame == Time.frameCount - 1;
            SetCloudShift(history ? f.DtUt : 0.0);
            // z: the lattice layout of the march targets (CLEAN-1; made for FieldHostFrame.Cell); w: the product's outputs only while the
            // diagnostic outputs are off (CLEAN-1, R28)
            if (f.Cell != targetCell) throw new InvalidOperationException("the march targets' lattice is made for cell " + targetCell + ", not " + f.Cell);
            SetCs("_FsInterleave", new Vector4(f.Cell, f.Slot, 1f, diagnosticTargets ? 0f : 1f));
            SetCs("_MarchJitter", new Vector4(f.JitterX, f.JitterY, 0f, 0f));
            // GF2 the re-anchor cross-fade's weight (0 outside a fade; a fade without history ends at once)
            float fade = 0f;
            if (Fading)
            {
                double elapsed = Time.realtimeSinceStartup - fadeStart;
                fade = history ? FadeWeight(elapsed, Time.unscaledDeltaTime, f.Cell) : 0f;
                if (!history || elapsed >= FadeSeconds)
                {
                    fadeStart = float.NaN;
                    fade = 0f;
                }
            }
            LastFadeWeight = fade;
            SetCs("_FsTemporal", new Vector4(FieldHostFrame.NewWeight, history ? 1f : 0f, ReconPointHistory ? 1f : 0f, fade));
            // SAV-1 item 0 (d) the cause split's switches (player only; all off = the product's values set at the bind)
            cs.SetVector("_FsTemporalMotion", TemporalMotion(ReconMotionWeightOff, ReconClampOff, ReconVarianceClip));
            RenderTexture acc = pingPong ? accumB : accumA, accDist = pingPong ? distB : distA;
            RenderTexture hist = pingPong ? accumA : accumB, histDist = pingPong ? distA : distB;
            pingPong = !pingPong;
            AccumulatedColour = acc;
            AccumulatedDistance = accDist;

            // N6 (fixed after K1): Camera 00's depth as the game's layer pass reads it in game (PRUEFPROTOKOLL 374 / 375): the composite
            // loads Unity's global _CameraDepthTexture by name (_Depth00Live 1; Attach asked the camera for it). K1: binding
            // BuiltinRenderTextureType.Depth by SetGlobalTexture at BeforeForwardAlpha was "not found" in KSP every frame. A replay binds
            // the captured depth as _Depth00 instead (_Depth00Live 0).
            BindDepth();
            if (tap != null) tap(CompositeStage.DepthBound, cmd, this);
            cmd.SetRenderTarget(merged);
            Draw(0);
            Mark(SegDistance);
            // the march reads the drawn volume with its own windows
            Copy(lay.DrawOrigins, drawOrigins);
            Rec("_FsLvOrigin.draw", drawOrigins);
            Rec("_FsLvCam.draw", new Vector4(lay.DrawCamX, lay.DrawCamY, 0f, 0f));
            cmd.SetComputeVectorArrayParam(cs, "_FsLvOrigin", drawOrigins);
            cmd.SetComputeVectorParam(cs, "_FsLvCam", new Vector4(lay.DrawCamX, lay.DrawCamY, 0f, 0f));
            // S0 P20 L4-2 the lane gate: this frame's march kernel from the newest measured share; the gate's count cleared before it
            bool queue = kQueue >= 0 && (LaneSetting == (int)LaneMode.Alternate ? (Time.frameCount & 1) == 0 : UseQueue((LaneMode)LaneSetting, LaneShare));
            if (kLaneClear >= 0) cmd.DispatchCompute(cs, kLaneClear, 1, 1, 1);
            // the drawn volume on BOTH march kernels every frame: a kernel the gate picks after frames of the other must not read the volume
            // bound at its last own frame (the lay schedule swaps the drawn volume between the two)
            BindDrawnVolume(kMarch);
            if (kQueue >= 0) BindDrawnVolume(kQueue);
            // the budget gate's kernel instead of the march while its switch is on (measurement only)
            bool stub = BudgetStubs && kStub >= 0;
            if (stub) BindStubs();
            SetCs("_FsStub", new Vector4(stub ? 1f : 0f, SceneDepthMaxM, StubApSlices, 0f));
            if (stub)
            {
                queue = false;
                BindDrawnVolume(kStub);
                cmd.DispatchCompute(cs, kStub, (width / f.Cell + 7) / 8, (height / f.Cell + 7) / 8, 1);
            }
            bool mixed = f.Mixed && !stub && kClassify >= 0 && kDilate >= 0;
            if (mixed)
            {
                // D-GF-74 / D-GF-77 the two lattices: the tile classes from the previous frame's accumulated d_c (MixClassify, MixDilate),
                // then cell 3 over the tiles that need it and cell 4 into its own targets over the tiles that need it, each on the kernel
                // the lane gate picks (MarchQueue pulls only the rays its tile needs); the gate's count is not run in this mode (the share
                // stays the last measured)
                float diag = diagnosticTargets ? 0f : 1f;
                var mix = new Vector4(1f, FieldHostFrame.SparseFarNearM, FieldHostFrame.SparseFarFarM, 0f);
                cmd.SetComputeVectorParam(cs, "_FsMix", mix);
                cmd.SetComputeTextureParam(cs, kClassify, "_FsHistDist", histDist);
                cmd.SetComputeTextureParam(cs, kClassify, "_FsMixTilesOut", mixTiles);
                cmd.DispatchCompute(cs, kClassify, (mixTiles.width + 7) / 8, (mixTiles.height + 7) / 8, 1);
                cmd.SetComputeTextureParam(cs, kDilate, "_FsMixTiles", mixTiles);
                cmd.SetComputeTextureParam(cs, kDilate, "_FsMixTilesDOut", mixTilesD);
                cmd.DispatchCompute(cs, kDilate, (mixTiles.width + 7) / 8, (mixTiles.height + 7) / 8, 1);
                int k = queue ? kQueue : kMarch;
                DispatchMarch(k, queue, f.Cell);
                int n4 = FieldHostFrame.SparseCell;
                cmd.SetComputeVectorParam(cs, "_FsInterleave", new Vector4(n4, f.Slot4, 1f, diag));
                cmd.SetComputeVectorParam(cs, "_FsMix", new Vector4(mix.x, mix.y, mix.z, 1f));
                cmd.SetComputeTextureParam(cs, k, "_MarchColour", cloud4);
                cmd.SetComputeTextureParam(cs, k, "_MarchStats", stats4);
                DispatchMarch(k, queue, n4);
                // back to cell 3 for the accumulate (and the next frames' bindings)
                cmd.SetComputeTextureParam(cs, k, "_MarchColour", cloud);
                cmd.SetComputeTextureParam(cs, k, "_MarchStats", stats);
                cmd.SetComputeVectorParam(cs, "_FsInterleave", new Vector4(f.Cell, f.Slot, 1f, diag));
                cmd.SetComputeVectorParam(cs, "_FsInterleave4", new Vector4(n4, f.Slot4, 1f, 0f));
                cmd.SetComputeVectorParam(cs, "_FsMix", new Vector4(1f, FieldHostFrame.SparseFarNearM, FieldHostFrame.SparseFarFarM, 0f));
            }
            else
            {
                cmd.SetComputeVectorParam(cs, "_FsMix", Vector4.zero);
                if (stub) { }
                else if (queue) cmd.DispatchCompute(cs, kQueue, (width / f.Cell + QueueTile - 1) / QueueTile, (height / f.Cell + QueueTile - 1) / QueueTile, 1);
                else cmd.DispatchCompute(cs, kMarch, (width / f.Cell + 7) / 8, (height / f.Cell + 7) / 8, 1);
                if (kLaneCount >= 0) cmd.DispatchCompute(cs, kLaneCount, (width / f.Cell + 7) / 8, (height / f.Cell + 7) / 8, 1);
            }
            Mark(SegMarch);
            LastMarchQueued = queue;
            if (laneBuf != null && !mixed) cmd.RequestAsyncReadback(laneBuf, laneArrived);
            cmd.SetComputeTextureParam(cs, kAccum, "_MarchColour", cloud);
            cmd.SetComputeTextureParam(cs, kAccum, "_MarchStats", stats);
            cmd.SetComputeTextureParam(cs, kAccum, "_MarchColour4", mixed ? cloud4 : cloud);
            cmd.SetComputeTextureParam(cs, kAccum, "_MarchStats4", mixed ? stats4 : stats);
            cmd.SetComputeTextureParam(cs, kAccum, "_MarchDistance", merged);
            cmd.SetComputeTextureParam(cs, kAccum, "_FsHistory", hist);
            cmd.SetComputeTextureParam(cs, kAccum, "_FsHistDist", histDist);
            cmd.SetComputeTextureParam(cs, kAccum, "_FsAccum", acc);
            cmd.SetComputeTextureParam(cs, kAccum, "_FsAccumDist", accDist);
            cmd.SetComputeTextureParam(cs, kAccum, "_FsRejectOut", reject);
            cmd.DispatchCompute(cs, kAccum, (width + 7) / 8, (height + 7) / 8, 1);
            Mark(SegAccumulate);
            // the depth write and the composite read the ACCUMULATED colour and d_c (FS3-PLAUSIBILITY R3)
            comp.SetTexture("_CloudColour", acc);
            comp.SetTexture("_CloudStats", accDist);
            cmd.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            Draw(1);
            Draw(2);
            Mark(SegComposite);
            historyWritten = true;
            lastDrawnFrame = Time.frameCount;
            if (tap != null) tap(CompositeStage.After, cmd, this);
            // S0 P20 R4 the work rows on request: after the composite and outside every segment marker; CLEAN-1: their targets exist only
            // from a request until its readbacks are in
            if (kWork >= 0 && workServed != WorkRequests)
            {
                workServed = WorkRequests;
                RecordWork(f);
            }
            else if (workColour != null && workPending == 0) ReleaseWorkTargets();
            return plan;
        }

        // ---------------------------------------------------------------- S0 P20 R4 THE WORK ROWS (FieldWorkRows)
        //
        // A probe or a scene asks for one frame's work rows by incrementing WorkRequests; the next drawing frame records, after its composite,
        // the kernel MarchWork (the march with counters: the same samples as this frame's March, its own targets) over the same lattice and two
        // readbacks; their callback reduces them (FieldWorkRows.Reduce) into LastWork and counts WorkResults. Not timed (no segment marker).
        // The player reads the pictures at once instead (ReadWorkNow).
        // CLEAN-1 (R28, DUPLICATION-AUDIT 4.1): the work kernel's three full-size targets (82.9 MB at 1920 x 1080) are made at a request and
        // released by the first drawing frame without a request after both readbacks are in (the player reads them at once before that
        // frame); a frame without a request holds none of them.
        internal static volatile int WorkRequests;
        internal static volatile int WorkResults;
        internal static FieldWorkRows LastWork;

        // SAV-1 item 0 (d) THE RECONSTRUCTION'S CAUSE SPLIT (SAVINGS-DESIGN rev 2 5 item 0 (d); weather player gf-motion only, off in the
        // game): the history read at a point (_FsTemporal.z, the ghost test's control), the new-sample weight under motion off
        // (_FsTemporalMotion.y 0: wNew = NewWeight always), the history's box clamp off (_FsTemporalMotion.w 1; new diagnostic)
        internal static volatile bool ReconPointHistory, ReconMotionWeightOff, ReconClampOff;
        // SAV-1 V1b (D-GF-69, SAVINGS-DESIGN rev 2 item 1 V1b): the history's variance clip over the 4 x 4 sparse lattice neighbourhood,
        // gamma rising with motion (FieldMarch.compute FsVarianceClip, _FsTemporalMotion.x 1); a switch until measured, off by default
        internal static volatile bool ReconVarianceClip;

        internal static Vector4 TemporalMotion(bool motionWeightOff, bool clampOff, bool varianceClip = false)
        {
            return new Vector4(varianceClip ? 1f : 0f, motionWeightOff ? 0f : FieldHostFrame.MotionWeight, FieldHostFrame.MotionPx, clampOff ? 1f : 0f);
        }
        private int workServed;
        private int workCell = 1, workSlot;
        private float[] workStepsData, workStatsData;
        // readbacks of the work targets not yet in, and the targets' generation (a readback of released targets is ignored)
        private int workPending, workGeneration;

        // Whether the bundle carries the work kernel.
        internal bool CanCountWork { get { return kWork >= 0; } }

        // Whether the work kernel's targets are allocated now (CLEAN-1: only from a request until its readbacks are in).
        internal bool WorkTargetsHeld { get { return workColour != null; } }

        private void EnsureWorkTargets()
        {
            if (workColour != null) return;
            // S0 P20 R4 the work kernel: the same distance, its own colour and work pictures (FieldWorkRows)
            workColour = Rt(RenderTextureFormat.ARGBHalf, true, "S0 work colour");
            workStats = Rt(RenderTextureFormat.ARGBFloat, true, "S0 work stats");
            workSteps = Rt(RenderTextureFormat.ARGBFloat, true, "S0 work steps");
            cs.SetTexture(kWork, "_MarchDistance", merged);
            cs.SetTexture(kWork, "_MarchColour", workColour);
            cs.SetTexture(kWork, "_MarchStats", workStats);
            cs.SetTexture(kWork, "_MarchSteps", workSteps);
        }

        private void ReleaseWorkTargets()
        {
            foreach (RenderTexture r in new[] { workColour, workStats, workSteps })
            {
                if (r == null) continue;
                targets.Remove(r);
                UnityEngine.Object.Destroy(r);
            }
            workColour = workStats = workSteps = null;
            workPending = 0;
            workGeneration++;
        }

        private void RecordWork(HostFrame f)
        {
            EnsureWorkTargets();
            workCell = f.Cell;
            workSlot = f.Slot;
            workStepsData = null;
            workStatsData = null;
            BindDrawnVolume(kWork);
            cmd.DispatchCompute(cs, kWork, (width / f.Cell + 7) / 8, (height / f.Cell + 7) / 8, 1);
            int w = width, h = height, cell = f.Cell, slot = f.Slot, gen = workGeneration;
            workPending += 2;
            cmd.RequestAsyncReadback(workSteps, r => WorkArrived(r, true, w, h, cell, slot, gen));
            cmd.RequestAsyncReadback(workStats, r => WorkArrived(r, false, w, h, cell, slot, gen));
        }

        private void WorkArrived(AsyncGPUReadbackRequest r, bool isSteps, int w, int h, int cell, int slot, int gen)
        {
            if (gen != workGeneration) return;
            if (workPending > 0) workPending--;
            if (r.hasError) return;
            float[] data = r.GetData<float>().ToArray();
            if (isSteps) workStepsData = data;
            else workStatsData = data;
            if (workStepsData == null || workStatsData == null) return;
            LastWork = FieldWorkRows.Reduce(workStepsData, workStatsData, w, h, cell, slot);
            workStepsData = null;
            workStatsData = null;
            WorkResults++;
        }

        // The work rows of the last recorded MarchWork, read at once (the player: after the frame that recorded it was rendered).
        internal FieldWorkRows ReadWorkNow()
        {
            if (kWork < 0 || workSteps == null) return null;
            float[] st = ReadNow(workSteps), sa = ReadNow(workStats);
            return st != null && sa != null ? FieldWorkRows.Reduce(st, sa, width, height, workCell, workSlot) : null;
        }

        private static float[] ReadNow(RenderTexture rt)
        {
            AsyncGPUReadbackRequest req = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBAFloat);
            req.WaitForCompletion();
            return req.hasError ? null : req.GetData<float>().ToArray();
        }

        // The capture's state into this frame: the CPU flags and the lay schedule, the history it reads and both volumes by GPU copies at
        // the head of the buffer (the GPU order is the frame's). The history counts as the previous render frame's when the capture's did.
        private void ApplyRestore(Restore r)
        {
            pingPong = r.State.PingPong;
            historyWritten = r.State.HistoryLive;
            lastDrawnFrame = r.State.HistoryLive ? Time.frameCount - 1 : int.MinValue;
            lay.Restore(r.State.Lay);
            if (r.HistoryColour != null) cmd.CopyTexture(r.HistoryColour, HistoryColour);
            if (r.HistoryDistance != null) cmd.CopyTexture(r.HistoryDistance, HistoryDistance);
            if (r.Volume0 != null) cmd.CopyTexture(r.Volume0, volumes[0]);
            if (r.Volume1 != null) cmd.CopyTexture(r.Volume1, volumes[1]);
            // GF-BLOCKS: the volumes' column frames (a capture made before D-GF-51 has none and is refused by S0CaptureReplay.Begin: the
            // drawn volume is not re-laid, so its coarse cascades would read uninitialised frames until their slice 0 refilled)
            if (r.Frame0 != null) cmd.CopyTexture(r.Frame0, frames[0]);
            if (r.Frame1 != null) cmd.CopyTexture(r.Frame1, frames[1]);
        }

        // the drawn light volume and its column frames on a march kernel (in the frame's command buffer)
        private void BindDrawnVolume(int k)
        {
            cmd.SetComputeTextureParam(cs, k, "_FsLv", volumes[lay.DrawVolume]);
            cmd.SetComputeTextureParam(cs, k, "_FsLvFrame", frames[lay.DrawVolume]);
        }

        private void Draw(int pass)
        {
            cmd.DrawProcedural(Matrix4x4.identity, comp, pass, MeshTopology.Triangles, 3, 1);
        }

        // FieldScene.Upload: the march constants to the compute and the composite, the previous frame's camera for the reprojection.
        private void Upload(HostFrame f, Camera cam)
        {
            MarchConstants k = f.Constants, prev = f.Previous;
            Set("_MarchCamHi", k.CamHi);
            Set("_MarchCamLo", k.CamLo);
            Set("_MarchCamFwd", k.CamFwd);
            Set("_MarchCamRight", k.CamRight);
            Set("_MarchCamUp", k.CamUp);
            Set("_MarchTarget", k.Target);
            Set("_MarchShellC", k.ShellC);
            Set("_MarchShellR", k.ShellR);
            Set("_MarchPlaceE", k.PlaceE);
            Set("_MarchPlaceN", k.PlaceN);
            Set("_MarchPlaceU", k.PlaceU);
            Set("_MarchPlaceA", k.PlaceA);
            Set("_MarchPlaceP", k.PlaceP);
            Set("_MarchPlaceLat", k.PlaceLat);
            Set("_MarchBounds", k.Bounds);
            Set("_MarchFootprint", k.Footprint);
            Set("_MarchStep", k.Step);
            Set("_MarchLimits", k.Limits);
            Set("_MarchLight", k.Light);
            Set("_MarchOverlap", k.Overlap);
            Set("_MarchFloor2", k.Floor2);
            SetComp("_PrevFwd", V(prev.CamFwd));
            SetComp("_PrevRight", V(prev.CamRight));
            SetComp("_PrevUp", V(prev.CamUp));
            // w: the render frame's wall-clock seconds, read only by the motion-vector pass 3 (not recorded in S0; a capture's replay names
            // it and leaves it out of the constants' comparison)
            SetComp("_PrevDelta", new Vector4((float)f.Delta.X, (float)f.Delta.Y, (float)f.Delta.Z, Time.unscaledDeltaTime));
            SetCs("_FsPrevFwd", V(prev.CamFwd));
            SetCs("_FsPrevRight", V(prev.CamRight));
            SetCs("_FsPrevUp", V(prev.CamUp));
            SetCs("_FsPrevDelta", new Vector4((float)f.Delta.X, (float)f.Delta.Y, (float)f.Delta.Z, 0f));
            // S1: the planes of the GPU's own projection (DepthPlanes), not the camera's near / far properties
            Matrix4x4 p = cam.projectionMatrix;
            float near, far;
            DepthPlanes.FromProjection(p.m22, p.m23, out near, out far);
            // GF4: the map view's camera draws scaled space: its planes x the scale (DepthScale) give the eye depth in metres; the reversed-Z
            // depth of an eye depth scaled with both planes is the same value, so pass 1 writes the cloud depth in the camera's own units
            near *= DepthScale;
            far *= DepthScale;
            SetComp("_Depth00Range", new Vector4(near, far, 0f, SceneDepthMaxM));
            SetComp("_DepthScaledRange", new Vector4(1f, 2f, (float)MarchCamera.ScaledSpaceFactor, 0f));
        }

        private void Set(string name, float[] v)
        {
            Vector4 x = V(v);
            cs.SetVector(name, x);
            comp.SetVector(name, x);
            Rec(name, x);
        }

        private static Vector4 V(float[] a)
        {
            return new Vector4(a[0], a[1], a[2], a[3]);
        }

        // CLEAN-1 (R28 "diagnostics behind a debug switch"; DUPLICATION-AUDIT 1.8): the march's diagnostic outputs, read by no pass of the
        // frame and by no getter: _MarchSteps (the step bounds), _FsRejectOut (the distance rejection's flags) and _MarchStats yzw (field
        // queries, cap hit, entries). Off (the default) the kernels skip the writes (_FsInterleave.w 1), the step bounds and the flags get
        // 1 x 1 stand-ins (the kernels still bind them) and the stats target is R32F (x = d_c, the only channel Accumulate reads). A change
        // makes the targets anew at the next drawn frame (the history starts again).
        internal static volatile bool DiagnosticOutputs;
        // the switch the current targets were made with
        private bool diagnosticTargets;

        // CLEAN-1 (DUPLICATION-AUDIT 4.7) THE LATTICE LAYOUT: each frame marches one pixel of every FieldHostFrame.Cell x Cell block (its slot),
        // and Accumulate reads the march's targets only at that frame's lattice pixels, so the march colour, stats, step bounds and iterations
        // hold the lattice alone: LatticeSize(W) x LatticeSize(H) texels (1/9 of the screen), texel (px - slot) / Cell (_FsInterleave.z 1,
        // FsStore in the march body). The accumulation, distance and flag targets stay full size.
        internal static int LatticeSize(int screen)
        {
            return LatticeSize(screen, FieldHostFrame.Cell);
        }

        // gf-pkg-5 item 4: the lattice of cell n (FieldHostFrame.ActiveCell; the targets are made for the frame's cell)
        internal static int LatticeSize(int screen, int cell)
        {
            return (screen + cell - 1) / cell;
        }

        // the cell the current march targets were made for
        private int targetCell = FieldHostFrame.Cell;

        // The march's targets at the camera's internal size (FieldScene.CreateTargets, the product's part), recreated on a size change.
        // D-GF-74: the far-only cell 4 lattice's colour and d_c targets (made only while the frame runs both lattices); D-GF-77 the tile
        // classes and their dilation (FS_MIX_TILE = MixTilePx px tiles; always made: the march kernels declare them)
        private RenderTexture cloud4, stats4, mixTiles, mixTilesD;
        private bool targetMixed;
        internal const int MixTilePx = 16;
        private int kClassify = -1, kDilate = -1;

        private void DispatchMarch(int k, bool queue, int n)
        {
            if (queue) cmd.DispatchCompute(cs, k, (width / n + QueueTile - 1) / QueueTile, (height / n + QueueTile - 1) / QueueTile, 1);
            else cmd.DispatchCompute(cs, k, (width / n + 7) / 8, (height / n + 7) / 8, 1);
        }

        private void EnsureTargets(int w, int h, int cell, bool mixed = false)
        {
            bool diagnostics = DiagnosticOutputs;
            if (w == width && h == height && merged != null && diagnostics == diagnosticTargets && cell == targetCell && mixed == targetMixed) return;
            ReleaseTargets();
            width = w;
            height = h;
            diagnosticTargets = diagnostics;
            // gf-pkg-5 item 4: a cell change (the SparseRays switch) makes the targets anew (the history starts again once)
            targetCell = cell;
            int lw = LatticeSize(w, cell), lh = LatticeSize(h, cell);
            merged = Rt(RenderTextureFormat.RFloat, false, "S0 merged distance R32F");
            cloud = Rt(RenderTextureFormat.ARGBHalf, true, "S0 march colour (lattice)", lw, lh);
            stats = diagnostics ? Rt(RenderTextureFormat.ARGBFloat, true, "S0 march stats (lattice)", lw, lh)
                : Rt(RenderTextureFormat.RFloat, true, "S0 march d_c R32F (lattice)", lw, lh);
            steps = diagnostics ? Rt(RenderTextureFormat.ARGBFloat, true, "S0 march step bounds (lattice)", lw, lh)
                : Rt(RenderTextureFormat.ARGBFloat, true, "S0 march step bounds stand-in (diagnostics off)", 1, 1);
            accumA = Rt(RenderTextureFormat.ARGBHalf, true, "S0 accumulation A");
            accumB = Rt(RenderTextureFormat.ARGBHalf, true, "S0 accumulation B");
            distA = Rt(RenderTextureFormat.RFloat, true, "S0 accumulated distance A");
            distB = Rt(RenderTextureFormat.RFloat, true, "S0 accumulated distance B");
            reject = diagnostics ? Rt(RenderTextureFormat.RFloat, true, "S0 reject flags")
                : Rt(RenderTextureFormat.RFloat, true, "S0 reject flags stand-in (diagnostics off)", 1, 1);
            if (noGeometry == null)
            {
                // the scaled-space depth stand-in: one texel of reversed-Z 0 = no geometry (Load outside a texture reads 0 as well)
                noGeometry = new Texture2D(1, 1, TextureFormat.RFloat, false, true) { name = "S0 no scaled geometry" };
                noGeometry.SetPixelData(new float[] { 0f }, 0);
                noGeometry.Apply(false, true);
                owned.Add(noGeometry);
            }
            comp.SetTexture("_DepthScaled", noGeometry);
            comp.SetTexture("_MergedDistance", merged);
            // the composite reads the accumulated targets (Frame binds this frame's before its draws; the march's lattice targets never)
            comp.SetTexture("_CloudColour", accumA);
            comp.SetTexture("_CloudStats", distA);
            cs.SetTexture(kMarch, "_MarchDistance", merged);
            cs.SetTexture(kMarch, "_MarchColour", cloud);
            cs.SetTexture(kMarch, "_MarchStats", stats);
            cs.SetTexture(kMarch, "_MarchSteps", steps);
            // the budget gate's kernel: the same targets
            if (kStub >= 0)
            {
                cs.SetTexture(kStub, "_MarchDistance", merged);
                cs.SetTexture(kStub, "_MarchColour", cloud);
                cs.SetTexture(kStub, "_MarchStats", stats);
                cs.SetTexture(kStub, "_MarchSteps", steps);
            }
            // S0 P20 L4-2 the lane-compacted march: the same targets
            if (kQueue >= 0)
            {
                cs.SetTexture(kQueue, "_MarchDistance", merged);
                cs.SetTexture(kQueue, "_MarchColour", cloud);
                cs.SetTexture(kQueue, "_MarchStats", stats);
                cs.SetTexture(kQueue, "_MarchSteps", steps);
                iters = Rt(RenderTextureFormat.RFloat, true, "S0 march iterations (lattice)", lw, lh);
                foreach (int k in new[] { kMarch, kQueue, kLaneCount }) cs.SetTexture(k, "_MarchIters", iters);
            }
            // D-GF-77 the tile classes (bound to both march kernels: FS_MIX_SELECT declares them)
            int tw = (w + MixTilePx - 1) / MixTilePx, th = (h + MixTilePx - 1) / MixTilePx;
            mixTiles = Rt(RenderTextureFormat.RFloat, true, "S0 far-only tile classes", tw, th);
            mixTilesD = Rt(RenderTextureFormat.RFloat, true, "S0 far-only tile classes (dilated)", tw, th);
            cs.SetTexture(kMarch, "_FsMixTilesD", mixTilesD);
            if (kQueue >= 0) cs.SetTexture(kQueue, "_FsMixTilesD", mixTilesD);
            // D-GF-74 the cell 4 lattice's targets
            targetMixed = mixed;
            cloud4 = stats4 = null;
            if (mixed)
            {
                int l4w = LatticeSize(w, FieldHostFrame.SparseCell), l4h = LatticeSize(h, FieldHostFrame.SparseCell);
                cloud4 = Rt(RenderTextureFormat.ARGBHalf, true, "S0 march colour (cell 4 lattice, far only)", l4w, l4h);
                stats4 = Rt(RenderTextureFormat.RFloat, true, "S0 march d_c R32F (cell 4 lattice, far only)", l4w, l4h);
            }
            // (the work kernel's targets: EnsureWorkTargets at a request, CLEAN-1)
            pingPong = false;
            // S2: new targets hold no history (their content after Create is undefined)
            historyWritten = false;
        }

        private RenderTexture Rt(RenderTextureFormat f, bool random, string name)
        {
            return Rt(f, random, name, width, height);
        }

        private RenderTexture Rt(RenderTextureFormat f, bool random, string name, int w, int h)
        {
            var r = new RenderTexture(w, h, 0, f, RenderTextureReadWrite.Linear) { name = name, enableRandomWrite = random, filterMode = FilterMode.Point };
            r.Create();
            targets.Add(r);
            return r;
        }

        private void ReleaseTargets()
        {
            foreach (RenderTexture r in targets)
                if (r != null) UnityEngine.Object.Destroy(r);
            targets.Clear();
            merged = null;
            cloud4 = stats4 = mixTiles = mixTilesD = null;
            workColour = workStats = workSteps = null;
            workPending = 0;
            workGeneration++;
            AccumulatedColour = null;
            AccumulatedDistance = null;
        }

        // The buffer at the census event of cam (appended after the buffers already there, as G0's census saw them), with the camera's
        // depth texture switched on for the merged distance.
        // D-GF-43 (the map-view bug: k20m 151628 / k20b 173748 pictures - the flight camera shows dense clouds, the map camera at the same
        // time an almost clear, strongly blue-veiled disc): in flight the buffer runs on Camera 00, after the scaled-space camera drew the
        // planet AND its transparent atmosphere shell, so the clouds lie over the air glow. In the map view the renderer attaches to the
        // scaled-space (planetarium) camera itself; at BeforeForwardAlpha the scaled planet's transparent atmosphere is drawn AFTER the
        // clouds and veils them. On a scaled camera (DepthScale != 1) the buffer runs at AfterForwardAlpha: the same order as in flight.
        private CameraEvent attachedEvent = CameraEvent.BeforeForwardAlpha;

        private void Attach(Camera cam)
        {
            CameraEvent ev = DepthScale != 1f ? CameraEvent.AfterForwardAlpha : CameraEvent.BeforeForwardAlpha;
            if (attached == cam && attachedEvent == ev) return;
            Detach();
            attached = cam;
            attachedEvent = ev;
            depthAdded = (cam.depthTextureMode & DepthTextureMode.Depth) == 0;
            cam.depthTextureMode |= DepthTextureMode.Depth;
            cam.AddCommandBuffer(ev, cmd);
        }

        // Removes the buffer and only the Depth flag the host added (S3: flags other modules set meanwhile stay): the game's frame as
        // without the host. The history is stale after a detach.
        internal void Detach()
        {
            historyWritten = false;
            if (attached == null) return;
            attached.RemoveCommandBuffer(attachedEvent, cmd);
            if (depthAdded) attached.depthTextureMode &= ~DepthTextureMode.Depth;
            depthAdded = false;
            attached = null;
        }

        internal bool Attached { get { return attached != null; } }

        public void Dispose()
        {
            Detach();
            ReleaseTargets();
            foreach (UnityEngine.Object o in owned)
                if (o != null) UnityEngine.Object.Destroy(o);
            owned.Clear();
            // L1: the session-cached textures stay (BindTextureCache owns them)
            shared.Clear();
            if (comp != null) UnityEngine.Object.Destroy(comp);
            if (laneBuf != null) laneBuf.Release();
            cmd.Release();
            field = null;
        }
    }
}
