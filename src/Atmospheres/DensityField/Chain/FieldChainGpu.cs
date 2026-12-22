using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres.DensityField.Chain
{
    // GPF-1 item 2 THE WEATHER CHAIN ON THE GPU (DESIGN-GPU-FIELD rev 2 2 / 3.1 / 7.2; the kernel ReDefinitionAtmospheresFieldChain.compute,
    // the layout and its CPU twin FieldChainBake). Texture2DArrays (Cover, Height: RGBAHalf; Lift: RGHalf, the lift and the types' offset spread; 6 slices, FieldChainBake.Size(n) a
    // side, FieldChainBake.Levels mips).
    // D-GF-28 THREE BAKED SETS AND A SHOWN PAIR: a set (cover, height, lift) is baked from two packed keyframes (FieldChainState buffers of
    // the regime pass or the warp tier) at a weather UT in bands of rows (Step; the caller spends them under its frame budget), its mips
    // generated (GenerateMips: the premultiplied box means, D17), then with a terrain chain (SetTerrain) the lift pass (kernel ChainLift, per
    // level and face in bands, its twin FieldTerrainChain.BakeLift) over the UNION of the bake and the newer front, and the readback of its
    // top level. The finished bake waits (Done) until the caller swaps it in (Swap: the feed's clock, FieldChainClock): older = newer,
    // newer = the bake (a jump: both the bake). Every frame Mix writes the SHOWN pair = older + (newer - older) w (kernel ChainMix), which the
    // field reads with the newer front's lift (it bounds every mix of the pair). No set is written while it is a front.
    internal sealed class FieldChainGpu : IDisposable
    {
        internal const string ComputeName = "ReDefinitionAtmospheresFieldChain";
        internal const int Slices = 6;
        private const int Group = 8;

        private static readonly int IdA = Shader.PropertyToID("_ChainA"), IdB = Shader.PropertyToID("_ChainB");
        private static readonly int IdGrid = Shader.PropertyToID("_ChainGrid"), IdBlend = Shader.PropertyToID("_ChainBlend");
        private static readonly int IdCover = Shader.PropertyToID("_ChainCover"), IdHeight = Shader.PropertyToID("_ChainHeight");
        private static readonly int IdFace = Shader.PropertyToID("_ChainFace");

        // GPF-1 item 4 (D-GF-20 (2)): the lift pass (kernel ChainLift) and its textures; D-GF-28 the union's second state
        private static readonly int IdLiftCover = Shader.PropertyToID("_LiftCover"), IdLiftHeight = Shader.PropertyToID("_LiftHeight");
        private static readonly int IdLiftCover2 = Shader.PropertyToID("_LiftCover2"), IdLiftHeight2 = Shader.PropertyToID("_LiftHeight2");
        private static readonly int IdLiftTerrain = Shader.PropertyToID("_LiftTerrain"), IdLiftPrev = Shader.PropertyToID("_LiftPrev");
        private static readonly int IdLiftOut = Shader.PropertyToID("_LiftOut"), IdLiftFace = Shader.PropertyToID("_LiftFace");
        private static readonly int IdLiftTop = Shader.PropertyToID("_LiftTop"), IdLiftBase = Shader.PropertyToID("_LiftBase");

        // D-GF-28: the mix (kernel ChainMix)
        private static readonly int IdMixCoverO = Shader.PropertyToID("_MixCoverO"), IdMixHeightO = Shader.PropertyToID("_MixHeightO");
        private static readonly int IdMixCoverN = Shader.PropertyToID("_MixCoverN"), IdMixHeightN = Shader.PropertyToID("_MixHeightN");
        private static readonly int IdMixCover = Shader.PropertyToID("_MixCover"), IdMixHeight = Shader.PropertyToID("_MixHeight");
        private static readonly int IdMixLevel = Shader.PropertyToID("_MixLevel"), IdMixW = Shader.PropertyToID("_MixW");

        private readonly ComputeShader cs;
        private readonly int kernel, liftKernel, mixKernel, liftTopKernel;
        // D-GF-136: the lift's top level reduced on the GPU (kernel ChainLiftTop) to its two maxima (the lift, the spread; float2) in this
        // buffer, which is what the CPU reads back: a structured buffer has no texture format to be supported or refused
        private ComputeBuffer liftTopBuf;
        private static readonly int IdLiftTopSrc = Shader.PropertyToID("_LiftTopSrc"), IdLiftTopOut = Shader.PropertyToID("_LiftTopOut");
        private readonly CommandBuffer cb = new CommandBuffer { name = "ReDefinition weather chain bake" };
        private readonly CommandBuffer mixCb = new CommandBuffer { name = "ReDefinition weather chain mix" };
        // the three baked sets and the shown pair
        private readonly RenderTexture[] cover = new RenderTexture[3], height = new RenderTexture[3], lift = new RenderTexture[3];
        private RenderTexture coverShown, heightShown, liftPrev;
        // the sets of the older and the newer front (-1 before the first swap; equal after a jump) and the bake's
        private int older = -1, newer = -1, back;
        private readonly int[] grid = new int[4];
        private readonly int[] face = new int[4];
        private readonly int[] liftFace = new int[4];
        private readonly int[] mixLevel = new int[4];
        // the terrain chain (static per body; null: no lift pass, the lift stays 0) and the pass's numbers
        private Texture terrain;
        private Vector4 liftTop, liftBase;

        // the packed keyframes' face texels (the output's interior) and the level-0 size
        internal readonly int N, Size;

        // the bake in progress (its inputs held until it is done)
        private ComputeBuffer bakeA, bakeB;
        private Vector4 bakeBlend;
        private int bakeSlice = -1, bakeN;
        private double bakeUt = double.NaN;
        private float doneLiftMax, doneSpreadMax;

        // rows: completed bakes, swaps, the weather UTs of the fronts (NaN before the first), the shown pair's last weight
        internal int Bakes { get; private set; }
        internal int Swaps { get; private set; }
        internal double FrontUt { get; private set; } = double.NaN;
        internal double OlderUt { get; private set; } = double.NaN;
        internal double FrontAlpha { get; private set; } = double.NaN;
        internal double MixW { get; private set; } = double.NaN;
        // D-GF-33: mixes dispatched and skipped (the probe's row); the fronts of the last mix
        internal long Mixes { get; private set; }
        internal long MixesSkipped { get; private set; }
        private long mixedSwaps = -1;
        private int mixedOlder = -1, mixedNewer = -1;
        private bool mixedClear;
        internal bool Ready { get { return newer >= 0; } }
        internal bool Baking { get { return bakeSlice >= 0; } }
        // a finished bake waits for Swap; its weather UT
        internal bool Done { get; private set; }
        internal double BakeUt { get { return bakeUt; } }

        internal Action<CommandBuffer> BeforeDispatch, AfterDispatch;

        // stage (GF-BIND, the field host's staged start): each target's creation goes through stage(name, step, MB) in order instead of
        // running here (null: at once); the chain is used only after every staged step ran
        internal FieldChainGpu(ComputeShader compute, int n, Action<string, Action, double> stage = null)
        {
            if (compute == null) throw new ArgumentNullException("compute");
            if (n < 2) throw new ArgumentOutOfRangeException("n");
            if (stage == null) stage = (s, a, mb) => a();
            cs = compute;
            kernel = cs.FindKernel("ChainBake");
            liftKernel = cs.FindKernel("ChainLift");
            mixKernel = cs.FindKernel("ChainMix");
            liftTopKernel = cs.FindKernel("ChainLiftTop");
            N = n;
            Size = FieldChainBake.Size(n);
            double half4 = 6.0 * Size * Size * 8 * 4 / 3 / 1048576.0, half2 = half4 / 2;
            for (int j = 0; j < 3; j++)
            {
                int k = j;
                stage("chain.cover#" + k, () => cover[k] = NewTexture("cover " + k), half4);
                stage("chain.height#" + k, () => height[k] = NewTexture("height " + k), half4);
                stage("chain.lift#" + k, () => lift[k] = NewTexture("lift " + k, RenderTextureFormat.RGHalf), half2);
            }
            stage("chain.shown_cover", () => coverShown = NewTexture("shown cover"), half4);
            stage("chain.shown_height", () => heightShown = NewTexture("shown height"), half4);
            stage("chain.lift_copy", () =>
            {
                liftPrev = NewTexture("lift level copy", RenderTextureFormat.RGHalf);
                liftTopBuf = new ComputeBuffer(1, 8);
            }, half2);
            back = 0;
        }

        // GPF-1 item 4: the terrain chain (FieldChainBinding.UploadTerrain) and the lift pass's numbers (FieldTerrainChain.LiftParams.Packed);
        // null: no lift pass (LiftMaxM 0). Takes effect from the next bake.
        internal void SetTerrain(Texture terrainChain, float[] liftParams)
        {
            terrain = terrainChain;
            if (liftParams != null && liftParams.Length >= 8)
            {
                liftTop = new Vector4(liftParams[0], liftParams[1], liftParams[2], liftParams[3]);
                liftBase = new Vector4(liftParams[4], liftParams[5], liftParams[6], liftParams[7]);
            }
        }

        private RenderTexture NewTexture(string name, RenderTextureFormat format = RenderTextureFormat.ARGBHalf)
        {
            var d = new RenderTextureDescriptor(Size, Size, format, 0)
            {
                dimension = TextureDimension.Tex2DArray, volumeDepth = 6, enableRandomWrite = true, useMipMap = true, autoGenerateMips = false,
                mipCount = FieldChainBake.Levels, sRGB = false,
            };
            var t = new RenderTexture(d) { name = "ReDefinition chain " + name, filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp };
            t.Create();
            return t;
        }

        // the shown pair (the field's reads) and the newer front's lift max chain and its largest lift (m; the top level's readback, 0 before
        // the first). GPF-1 item 4 / D-GF-28: the newer front's lift bounds every mix of the pair (its pass ran over the union).
        internal RenderTexture Cover { get { return coverShown; } }
        internal RenderTexture Height { get { return heightShown; } }
        internal RenderTexture Lift { get { return newer >= 0 && lifted[newer] ? lift[newer] : null; } }
        // the sets whose lift pass ran (a set baked before SetTerrain has no lift chain)
        private readonly bool[] lifted = new bool[3];
        internal float LiftMaxM { get; private set; }
        // D-GF-28: the newer front's largest types' offset spread S (m; the lift chain's G channel at its top level): every delta_t - the
        // cover-weighted frame offset lies within +-S; a row only (D-GF-30: widening the light volume by it darkened the coarse cascades)
        internal float SpreadMaxM { get; private set; }
        // the newer front's own textures (the bake's parity reads)
        internal RenderTexture NewerCover { get { return newer >= 0 ? cover[newer] : null; } }
        internal RenderTexture NewerHeight { get { return newer >= 0 ? height[newer] : null; } }
        // the newer front's lift texture whether or not it counts as lifted (the player's parity read only; the field reads Lift)
        internal RenderTexture NewerLift { get { return newer >= 0 ? lift[newer] : null; } }
        // D-GF-136: lift top readbacks that failed; each dropped its bake, so the previous front stayed shown (a row)
        internal int LiftReadbackFailures { get; private set; }
        // JOINT2-CHECK F2: the failures since the last read that worked, and the last failure's reason (the host's log and status)
        internal int LiftReadbackRun { get; private set; }
        internal string LastLiftReadbackFailure { get; private set; } = "";
        // [CLAUDE] JOINT2-CHECK F2: consecutive failed lift top readbacks before the chain gives up. Since the readback stores its result in
        // its completion callback (f3da0f57) a working device does not fail it (field-chain-parity, k20: 0); a failure is a device fault
        // (a removed device, a lost buffer). One or two are absorbed (each costs one bake time, 0.4 s in flight to ~9 s in the KSC); a
        // third in a row means the fault persists, so the weather would stand still: the chain is rebuilt (RunChain's catch).
        internal const int MaxLiftReadbackRun = 3;

        // A3 H3 (rev 4 C.1 "RenderTexture loss", a non-initial event): whether a made target lost its GPU side (a device reset or a mode
        // change releases render textures; their contents are gone even where Unity creates them again on the next use). The host checks
        // it every frame and starts the chain anew through its staged start
        internal bool TargetsLost()
        {
            for (int k = 0; k < 3; k++)
                if (Lost(cover[k]) || Lost(height[k]) || Lost(lift[k]))
                    return true;
            return Lost(coverShown) || Lost(heightShown) || Lost(liftPrev);
        }

        // a made target that is gone (destroyed: Unity's null) or released
        internal static bool Lost(RenderTexture t) { return !ReferenceEquals(t, null) && (t == null || !t.IsCreated()); }

        // 8 RGBAHalf (three sets' cover / height, the shown pair) + 4 RGHalf (three lifts, the level copy), with their mips
        internal long Bytes { get { return 8L * 6 * Size * Size * 8 * 4 / 3 + 4L * 6 * Size * Size * 4 * 4 / 3; } }

        // Starts a bake of keyframes a (UT ta) and b (UT tb > ta) at weather UT t (a bake in progress is replaced; none may be Done). The
        // buffers must stay valid until the bake is done (the caller checks its source and Resets when a slot is rewritten).
        // sourceN: the packed keyframes' face texels (L0Cube.N for the full classes, the warp tier's grid for its states).
        internal void Begin(ComputeBuffer a, ComputeBuffer b, int sourceN, double ta, double tb, double t, double radiusM)
        {
            if (a == null || b == null) throw new ArgumentNullException(a == null ? "a" : "b");
            if (!(tb > ta)) throw new ArgumentException("the second keyframe must follow the first");
            if (sourceN < 2 || a.count < 6 * sourceN * sourceN || b.count < 6 * sourceN * sourceN) throw new ArgumentOutOfRangeException("sourceN");
            if (Done) throw new InvalidOperationException("a finished bake waits for its swap");
            bakeN = sourceN;
            double dk = tb - ta, alpha = Math.Max(0.0, Math.Min(1.0, (t - ta) / dk));
            bakeA = a;
            bakeB = b;
            // (t - t_A) and (t_B - t) reduced in double (P2-v4 6), within the bracket
            bakeBlend = new Vector4((float)alpha, (float)(alpha * dk), (float)((1.0 - alpha) * dk), (float)radiusM);
            bakeUt = ta + alpha * dk;
            bakeTa = ta;
            bakeTb = tb;
            back = Free();
            bakeSlice = 0;
            bakeRow = 0;
            liftLevel = liftSlice = liftRow = 0;
            liftTopRead.Clear();
        }

        // a set that is neither front
        private int Free()
        {
            for (int k = 0; k < 3; k++)
                if (k != older && k != newer) return k;
            throw new InvalidOperationException("no free set");
        }

        // the keyframe UTs of the bake in progress (NaN: none)
        private double bakeTa = double.NaN, bakeTb = double.NaN;
        internal double BakeKeyA { get { return bakeSlice >= 0 ? bakeTa : double.NaN; } }
        internal double BakeKeyB { get { return bakeSlice >= 0 ? bakeTb : double.NaN; } }
        internal ComputeBuffer BakeBufferA { get { return bakeA; } }
        internal ComputeBuffer BakeBufferB { get { return bakeB; } }

        // GPF-1 item 3 (D-GF-18 (2)): the bake's rows done on the current face (bands of rows per dispatch)
        private int bakeRow;

        // GPF-1 item 4: the lift pass after the bake's mips (level, face, row; bands of rows per dispatch), then the top level's readback
        // (the largest lift for the march's extended sphere) before the bake is done, so a front's lift and its maximum always belong together
        private int liftLevel, liftSlice, liftRow;
        // D-GF-136: the lift top readback's result, stored by its completion callback in the frame it completes (LiftTopLatch)
        private readonly LiftTopLatch liftTopRead = new LiftTopLatch();

        private bool Lifting { get { return terrain != null; } }

        // [CLAUDE] the lift kernel's cost per texel over the bake kernel's: 1.5 measured (field-chain-parity 2026-12-19: 0.79 vs 0.56 ms per
        // level-0 face, one state); D-GF-28's union (two states) measured 2026-12-20 (gpf1-d28-parity): 0.853 vs 0.586 ms = 1.46
        internal const double LiftCostRatio = 1.5;

        // The dispatches (Step calls) of one whole bake at maxRows rows per bake band (the same bands Step cuts: the bake's faces, then every
        // lift level's faces at least one band each) and the readback's: the feed's look-ahead counts these, not texels (the small levels
        // cost a band per face whatever their size)
        internal int StepsPerBake(int maxRows)
        {
            long want = Math.Max(Group, ((long)Math.Max(maxRows, 1) + Group - 1) / Group * Group);
            int steps = Slices * (int)((Size + want - 1) / want);
            if (Lifting)
            {
                long wantL = Math.Max(Group, (long)(want / LiftCostRatio) / Group * Group);
                for (int l = 0; l < FieldChainBake.Levels; l++)
                {
                    int s = Size >> l;
                    steps += Slices * (int)((s + wantL - 1) / wantL);
                }
            }
            return steps + 1;
        }

        // A3 H5 (rev 4 B2: every producer in the pot) THE COPIES A BAKE STEP RECORDS BESIDES ITS DISPATCH (GPU bytes; the feed books them):
        // the back set's GenerateMips of cover and height after the last bake band (per array and level l >= 1 the parent's four texels
        // read and one written: 6 x (Size >> l)^2 x 8 B x 5) and, per lift level, the CopyTexture into the level copy (6 x (Size >> l)^2 x
        // 4 B read and written)
        internal static long MipBytes(int size)
        {
            long b = 0;
            for (int l = 1; l < FieldChainBake.Levels; l++)
            {
                long s = Math.Max(1, size >> l);
                b += Slices * s * s * 8L * 5L;
            }
            return 2L * b;
        }

        internal static long LiftCopyBytes(int size, int level)
        {
            long s = Math.Max(1, size >> level);
            return 2L * Slices * s * s * 4L;
        }

        // the copy bytes the next Step(maxRows) records (0: its band ends neither the bake's faces nor a lift level, or no dispatch)
        internal long NextStepCopyBytes(int maxRows = int.MaxValue)
        {
            return StepCopyBytes(Size, maxRows, bakeSlice, bakeRow, liftLevel, liftSlice, liftRow);
        }

        // engine-free: Step's band rule (the same rows) at a position of the bake
        internal static long StepCopyBytes(int size, int maxRows, int bakeSlice, int bakeRow, int liftLevel, int liftSlice, int liftRow)
        {
            if (bakeSlice < 0 || (bakeSlice >= Slices && liftLevel >= FieldChainBake.Levels)) return 0L;
            long want = Math.Max(Group, ((long)Math.Max(maxRows, 1) + Group - 1) / Group * Group);
            if (bakeSlice < Slices)
            {
                long rows = Math.Min(want, size - bakeRow);
                return bakeSlice == Slices - 1 && bakeRow + rows >= size ? MipBytes(size) : 0L;
            }
            int s = size >> liftLevel;
            long wantL = Math.Max(Group, (long)(want / LiftCostRatio) / Group * Group);
            long rowsL = Math.Min(wantL, s - liftRow);
            return liftSlice == Slices - 1 && liftRow + rowsL >= s ? LiftCopyBytes(size, liftLevel) : 0L;
        }

        // A3 H5 THE MIX'S GPU TIMESTAMPS (rev 4 D.3 / H: the 0.26 ms mix estimate sizes the chain's reserve and the warp limits, never measured
        // in the game): the test DLL's probe sets MixMark (G0Sampler's proxy markers; false before the mix's dispatches, true after); null (the
        // default) records nothing
        internal static Action<CommandBuffer, bool> MixMark;

        // ONE dispatch of the bake: at most maxRows rows (rounded up to the group height) of the current face (int.MaxValue: the rest of the
        // face); the last bake band generates the back set's mips; then the lift pass's bands (with a terrain chain), the readback; then
        // Done. False: nothing to do (or the readback still in flight).
        internal bool Step(int maxRows = int.MaxValue)
        {
            if (bakeSlice < 0) return false;
            if (bakeSlice >= Slices && liftLevel >= FieldChainBake.Levels)
            {
                // the readback of the lift top's two maxima (ChainLiftTop's buffer: the lift, the offset spread); no lift pass: nothing read
                if (!liftTopRead.Requested) return Finish(0f, 0f);
                // the callback stored the result in the frame the request completed (a later poll of the request would see it disposed)
                if (!liftTopRead.Arrived) return false;
                if (liftTopRead.Error)
                {
                    // D-GF-136 (GPF-1-CODE-CHECK F5's rule: a front's largest lift must be its own): the bake is dropped, never swapped in
                    // unlifted; the shown fronts stay and the feed starts the next bake (WantsBake: neither Baking nor Done). JOINT2-CHECK
                    // F2: the host logs each failure (LiftReadbackFailures moved, LastLiftReadbackFailure); MaxLiftReadbackRun failures in a
                    // row throw, so the host's chain-failure path (RunChain's catch: rebuild once, then off until the next bind) takes over
                    // instead of dropping and restarting the same bake without end while the weather stands still
                    LiftReadbackFailures++;
                    LiftReadbackRun++;
                    LastLiftReadbackFailure = "the lift top readback reported an error (bake at weather UT " + bakeUt.ToString("0") + ", failure "
                                              + LiftReadbackRun + " in a row)";
                    Reset();
                    if (LiftReadbackRun >= MaxLiftReadbackRun)
                        throw new InvalidOperationException(LastLiftReadbackFailure + ": " + MaxLiftReadbackRun + " in a row, the chain gives up");
                    return false;
                }
                LiftReadbackRun = 0;
                return Finish(liftTopRead.LiftMaxM, liftTopRead.SpreadMaxM);
            }
            long want = Math.Max(Group, ((long)Math.Max(maxRows, 1) + Group - 1) / Group * Group);
            cb.Clear();
            if (BeforeDispatch != null) BeforeDispatch(cb);
            if (bakeSlice < Slices)
            {
                int rows = (int)Math.Min(want, Size - bakeRow);
                Record(cb, bakeA, bakeB, bakeN, bakeBlend, bakeSlice, bakeRow, rows);
                bakeRow += rows;
                if (bakeRow >= Size)
                {
                    bakeRow = 0;
                    bakeSlice++;
                }
                if (bakeSlice >= Slices)
                {
                    cb.GenerateMips(cover[back]);
                    cb.GenerateMips(height[back]);
                    liftLevel = liftSlice = liftRow = 0;
                    if (!Lifting) liftLevel = FieldChainBake.Levels;
                }
            }
            else
            {
                int s = Size >> liftLevel;
                // the lift kernel costs LiftCostRatio x the bake's per texel: fewer rows per band, so a band stays within the feed's slice
                long wantL = Math.Max(Group, (long)(want / LiftCostRatio) / Group * Group);
                int rows = (int)Math.Min(wantL, s - liftRow);
                RecordLift(cb, liftLevel, liftSlice, liftRow, rows);
                liftRow += rows;
                if (liftRow >= s)
                {
                    liftRow = 0;
                    liftSlice++;
                }
                if (liftSlice >= Slices)
                {
                    // the level's copy for the next level's children (a UAV mip cannot be read while another mip of it is written)
                    for (int f = 0; f < Slices; f++) cb.CopyTexture(lift[back], f, liftLevel, liftPrev, f, liftLevel);
                    liftSlice = 0;
                    liftLevel++;
                    // D-GF-136: after the top level the reduction of its maxima into the readback buffer (one group, in this band's step)
                    if (liftLevel >= FieldChainBake.Levels) RecordLiftTop(cb);
                }
            }
            if (AfterDispatch != null) AfterDispatch(cb);
            Graphics.ExecuteCommandBuffer(cb);
            if (bakeSlice >= Slices && liftLevel >= FieldChainBake.Levels && Lifting && !liftTopRead.Requested) RequestLiftTop();
            return true;
        }

        // D-GF-136 THE LIFT TOP'S MAXIMA: the kernel ChainLiftTop reduces the top level of the back lift (every face; the CPU used only its
        // largest lift and spread, the march's extended sphere and the spread row) to one float2 in liftTopBuf, which is read back (8 bytes;
        // no texture format check). Before: the RG16F texture level was read, and the request was POLLED in Step - a request's data live
        // only in the frame it completes, so a Step in a later frame saw it disposed as an error (field-chain-parity 2026-12-22, steps every
        // second frame: three errors and the front swapped in unlifted; later the buffer read the same way failed once). Now the
        // completion callback stores the result (RequestLiftTop, LiftTopLatch).
        private void RecordLiftTop(CommandBuffer c)
        {
            grid[0] = bakeN;
            grid[1] = Size;
            grid[2] = N;
            grid[3] = FieldChainBake.Gutter;
            c.SetComputeIntParams(cs, IdGrid, grid);
            liftFace[0] = 0;
            liftFace[1] = 0;
            liftFace[2] = 0;
            liftFace[3] = FieldChainBake.Levels - 1;
            c.SetComputeIntParams(cs, IdLiftFace, liftFace);
            c.SetComputeTextureParam(cs, liftTopKernel, IdLiftTopSrc, lift[back]);
            c.SetComputeBufferParam(cs, liftTopKernel, IdLiftTopOut, liftTopBuf);
            c.DispatchCompute(cs, liftTopKernel, 1, 1, 1);
        }

        // the request with a completion callback (runs in the frame it completes, the only frame its data live); the callback of a bake
        // reset, replaced or disposed since is ignored by its generation (LiftTopLatch)
        private void RequestLiftTop()
        {
            int gen = liftTopRead.Start();
            AsyncGPUReadback.Request(liftTopBuf, r => OnLiftTop(r, gen));
        }

        private void OnLiftTop(AsyncGPUReadbackRequest r, int gen)
        {
            if (!liftTopRead.IsCurrent(gen)) return;
            if (r.hasError)
            {
                liftTopRead.Arrive(gen, true, 0f, 0f);
                return;
            }
            Unity.Collections.NativeArray<float> d = r.GetData<float>();
            liftTopRead.Arrive(gen, false, d[0], d[1]);
        }

        // a finished bake: with a terrain chain only after its lift top was read (a failed read drops the bake: a front is never unlifted)
        private bool Finish(float liftMax, float spreadMax)
        {
            doneLiftMax = liftMax;
            doneSpreadMax = spreadMax;
            lifted[back] = Lifting;
            liftTopRead.Clear();
            Bakes++;
            bakeSlice = -1;
            doneA = bakeA;
            doneB = bakeB;
            doneTa = bakeTa;
            doneTb = bakeTb;
            bakeA = bakeB = null;
            Done = true;
            return true;
        }

        // the finished bake's inputs (the newer front's after its swap: the position row's CPU twin)
        private ComputeBuffer doneA, doneB;
        private double doneTa = double.NaN, doneTb = double.NaN;
        internal ComputeBuffer NewerBufferA { get; private set; }
        internal ComputeBuffer NewerBufferB { get; private set; }
        internal double NewerKeyA { get; private set; } = double.NaN;
        internal double NewerKeyB { get; private set; } = double.NaN;
        // x alpha, y dtA, z dtB (s), w the body radius (m): the kernel's _ChainBlend; the packed keyframes' face texels
        internal Vector4 NewerBlend { get; private set; }
        internal int NewerSourceN { get; private set; }

        // D-GF-28: the finished bake becomes the newer front (jump: the older too). The caller mixes the shown pair after.
        internal void Swap(bool jump)
        {
            if (!Done) throw new InvalidOperationException("no finished bake");
            older = jump || newer < 0 ? back : newer;
            newer = back;
            LiftMaxM = doneLiftMax;
            SpreadMaxM = doneSpreadMax;
            OlderUt = older == newer ? bakeUt : FrontUt;
            FrontUt = bakeUt;
            FrontAlpha = bakeBlend.x;
            NewerBufferA = doneA;
            NewerBufferB = doneB;
            NewerKeyA = doneTa;
            NewerKeyB = doneTb;
            NewerBlend = bakeBlend;
            NewerSourceN = bakeN;
            doneA = doneB = null;
            Done = false;
            Swaps++;
        }

        // LOAD PATH (check F4): the finished bake becomes the newer front and the OLDER set takes a copy of the shown pair - the mix on
        // screen - so a fade starts exactly from what is shown (not from the shown newer front, which differs at w < 1). The older set of
        // the last pair is the one freed by the rotation, so no set is added. When older = newer (after a jump or a fade's end) the shown
        // pair is the newer front and the plain rotation does it. Returns the copied bytes (the caller books them).
        // Residual: the newer front's lift covers the bake and the shown newer front; the copied mix may hold the last older front's clouds
        // above it where they were higher (fading out within the fade)
        internal long SwapFromShown()
        {
            if (!Done) throw new InvalidOperationException("no finished bake");
            if (newer < 0 || older == newer)
            {
                Swap(false);
                return 0L;
            }
            int keep = older;
            Graphics.CopyTexture(coverShown, cover[keep]);
            Graphics.CopyTexture(heightShown, height[keep]);
            double shownUt = OlderUt + (FrontUt - OlderUt) * (double.IsNaN(MixW) ? 1.0 : MixW);
            older = keep;
            newer = back;
            LiftMaxM = doneLiftMax;
            SpreadMaxM = doneSpreadMax;
            OlderUt = shownUt;
            FrontUt = bakeUt;
            FrontAlpha = bakeBlend.x;
            NewerBufferA = doneA;
            NewerBufferB = doneB;
            NewerKeyA = doneTa;
            NewerKeyB = doneTb;
            NewerBlend = bakeBlend;
            NewerSourceN = bakeN;
            doneA = doneB = null;
            Done = false;
            Swaps++;
            return ShownBytes;
        }

        // the shown pair's two RGBAHalf arrays with their mips (the copy of SwapFromShown)
        internal long ShownBytes { get { return 2L * 6 * Size * Size * 8 * 4 / 3; } }

        // LOAD PATH: a fade's end (FieldChainClock.EndFade): the older front becomes the newer one (the jump's state, older = newer), so the
        // next bake may take the freed set. When the last mix was the newer front exactly (w 1, not from clear) the shown pair stays as it is
        internal void Collapse()
        {
            if (newer < 0) return;
            bool exact = MixW >= 1.0 && mixedNewer == newer && mixedSwaps == Swaps;
            older = newer;
            OlderUt = FrontUt;
            if (exact)
            {
                mixedOlder = older;
                mixedClear = false;
            }
        }

        // D-GF-28: the shown pair at weight w between the fronts (every level; one dispatch per level, the six faces in z). D-GF-33: skipped
        // while the fronts are the last mix's and w moved less than minStepW from the last mixed w (the caller's step: a fixed share of a
        // texel of pattern motion, so at 1x the mix runs every few seconds, under warp every frame); the ends 0 and 1 are always mixed exactly.
        // LOAD PATH: fromClear reads the older front as zero (the fade from clear sky, FieldChainMix.Texel fromClear)
        internal void Mix(double w, double minStepW = 0.0, bool fromClear = false)
        {
            if (newer < 0) return;
            bool atEnd = (w <= 0.0 || w >= 1.0) && w != MixW;
            if (mixedSwaps == Swaps && mixedOlder == older && mixedNewer == newer && mixedClear == fromClear && !double.IsNaN(MixW) && !atEnd
                && Math.Abs(w - MixW) < minStepW)
            {
                MixesSkipped++;
                return;
            }
            mixedSwaps = Swaps;
            mixedOlder = older;
            mixedNewer = newer;
            mixedClear = fromClear;
            Mixes++;
            MixW = w;
            mixCb.Clear();
            Action<CommandBuffer, bool> mark = MixMark;
            if (mark != null) mark(mixCb, false);
            mixCb.SetComputeVectorParam(cs, IdMixW, new Vector4((float)w, fromClear ? 1f : 0f, 0f, 0f));
            mixCb.SetComputeTextureParam(cs, mixKernel, IdMixCoverO, cover[older]);
            mixCb.SetComputeTextureParam(cs, mixKernel, IdMixHeightO, height[older]);
            mixCb.SetComputeTextureParam(cs, mixKernel, IdMixCoverN, cover[newer]);
            mixCb.SetComputeTextureParam(cs, mixKernel, IdMixHeightN, height[newer]);
            for (int l = 0; l < FieldChainBake.Levels; l++)
            {
                int s = Size >> l;
                mixLevel[0] = l;
                mixLevel[1] = s;
                mixCb.SetComputeIntParams(cs, IdMixLevel, mixLevel);
                mixCb.SetComputeTextureParam(cs, mixKernel, IdMixCover, coverShown, l);
                mixCb.SetComputeTextureParam(cs, mixKernel, IdMixHeight, heightShown, l);
                mixCb.DispatchCompute(cs, mixKernel, (s + Group - 1) / Group, (s + Group - 1) / Group, Slices);
            }
            if (mark != null) mark(mixCb, true);
            Graphics.ExecuteCommandBuffer(mixCb);
        }

        private void RecordLift(CommandBuffer c, int level, int slice, int row0, int rows)
        {
            grid[0] = bakeN;
            grid[1] = Size;
            grid[2] = N;
            grid[3] = FieldChainBake.Gutter;
            c.SetComputeIntParams(cs, IdGrid, grid);
            liftFace[0] = slice;
            liftFace[1] = row0;
            liftFace[2] = rows;
            liftFace[3] = level;
            c.SetComputeIntParams(cs, IdLiftFace, liftFace);
            c.SetComputeVectorParam(cs, IdLiftTop, liftTop);
            c.SetComputeVectorParam(cs, IdLiftBase, liftBase);
            // D-GF-28: the union with the newer front (the bake itself before the first)
            int partner = newer >= 0 ? newer : back;
            c.SetComputeTextureParam(cs, liftKernel, IdLiftCover, cover[back]);
            c.SetComputeTextureParam(cs, liftKernel, IdLiftHeight, height[back]);
            c.SetComputeTextureParam(cs, liftKernel, IdLiftCover2, cover[partner]);
            c.SetComputeTextureParam(cs, liftKernel, IdLiftHeight2, height[partner]);
            c.SetComputeTextureParam(cs, liftKernel, IdLiftTerrain, terrain);
            c.SetComputeTextureParam(cs, liftKernel, IdLiftPrev, liftPrev);
            c.SetComputeTextureParam(cs, liftKernel, IdLiftOut, lift[back], level);
            int s = Size >> level;
            c.DispatchCompute(cs, liftKernel, (s + Group - 1) / Group, (rows + Group - 1) / Group, 1);
        }

        private void Record(CommandBuffer c, ComputeBuffer a, ComputeBuffer b, int sourceN, Vector4 blend, int slice, int row0, int rows)
        {
            grid[0] = sourceN;
            grid[1] = Size;
            grid[2] = N;
            grid[3] = FieldChainBake.Gutter;
            c.SetComputeIntParams(cs, IdGrid, grid);
            face[0] = slice;
            face[1] = row0;
            face[2] = rows;
            face[3] = 0;
            c.SetComputeIntParams(cs, IdFace, face);
            c.SetComputeVectorParam(cs, IdBlend, blend);
            c.SetComputeBufferParam(cs, kernel, IdA, a);
            c.SetComputeBufferParam(cs, kernel, IdB, b);
            c.SetComputeTextureParam(cs, kernel, IdCover, cover[back], 0);
            c.SetComputeTextureParam(cs, kernel, IdHeight, height[back], 0);
            c.DispatchCompute(cs, kernel, (Size + Group - 1) / Group, (rows + Group - 1) / Group, 1);
        }

        // D-GF-18 (2) THE WARM-UP at bind: one group of each kernel (the bake on a zero 2^2 cube into the back set, the lift, the mix into the
        // shown pair from the back set; all rewritten before they are read), so the first-dispatch compiles (243 ms measured for the bake)
        // happen at bind and not in a play frame
        internal void WarmUp()
        {
            using (var zero = new ComputeBuffer(6 * 2 * 2, FieldChainState.Bytes))
            {
                zero.SetData(new uint[6 * 2 * 2 * 4]);
                cb.Clear();
                Record(cb, zero, zero, 2, new Vector4(0f, 0f, 0f, 1f), 0, 0, Group);
                // GPF-1 item 4: the lift kernel's compile too (one band of level 0 into the back lift, rewritten by every bake)
                Texture keep = terrain;
                if (terrain == null) terrain = liftPrev;
                int n = bakeN;
                bakeN = 2;
                RecordLift(cb, 0, 0, 0, Group);
                bakeN = n;
                terrain = keep;
                // D-GF-136: the lift top's reduction kernel too (its buffer is rewritten by every lifted bake before it is read)
                RecordLiftTop(cb);
                mixLevel[0] = 0;
                mixLevel[1] = Group;
                cb.SetComputeIntParams(cs, IdMixLevel, mixLevel);
                cb.SetComputeVectorParam(cs, IdMixW, Vector4.zero);
                cb.SetComputeTextureParam(cs, mixKernel, IdMixCoverO, cover[back]);
                cb.SetComputeTextureParam(cs, mixKernel, IdMixHeightO, height[back]);
                cb.SetComputeTextureParam(cs, mixKernel, IdMixCoverN, cover[back]);
                cb.SetComputeTextureParam(cs, mixKernel, IdMixHeightN, height[back]);
                cb.SetComputeTextureParam(cs, mixKernel, IdMixCover, coverShown, 0);
                cb.SetComputeTextureParam(cs, mixKernel, IdMixHeight, heightShown, 0);
                cb.DispatchCompute(cs, mixKernel, 1, 1, 1);
                Graphics.ExecuteCommandBuffer(cb);
            }
        }

        // a cut / rebind: the bake in progress and a finished one not yet swapped are dropped (the fronts stay until a new bake swaps)
        internal void Reset()
        {
            bakeSlice = -1;
            bakeRow = 0;
            bakeA = bakeB = null;
            liftLevel = liftSlice = liftRow = 0;
            // a readback in flight belongs to the dropped bake: its callback is ignored (generation)
            liftTopRead.Clear();
            Done = false;
        }

        // AUDIT 2026-12-21 H6 (b): the 12 targets are released AND destroyed (Release alone frees the GPU memory but keeps the native
        // RenderTexture objects until UnloadUnusedAssets: 12 per rebind / off / chain failure), as FieldHostRenderer does
        public void Dispose()
        {
            // a readback in flight finds a cleared latch (its callback reads only after the generation matches; nothing is read then)
            liftTopRead.Clear();
            for (int k = 0; k < 3; k++)
            {
                Free(cover[k]);
                Free(height[k]);
                Free(lift[k]);
                cover[k] = height[k] = lift[k] = null;
            }
            Free(coverShown);
            Free(heightShown);
            Free(liftPrev);
            coverShown = heightShown = liftPrev = null;
            if (liftTopBuf != null) liftTopBuf.Release();
            liftTopBuf = null;
            older = newer = -1;
            cb.Release();
            mixCb.Release();
        }

        private static void Free(RenderTexture t)
        {
            if (t == null) return;
            t.Release();
            UnityEngine.Object.Destroy(t);
        }
    }
}
