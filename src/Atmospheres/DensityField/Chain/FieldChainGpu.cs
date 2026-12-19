using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres.DensityField.Chain
{
    // GPF-1 item 2 THE WEATHER CHAIN ON THE GPU (DESIGN-GPU-FIELD rev 2 2 / 3.1 / 7.2; the kernel ReDefinitionAtmospheresFieldChain.compute,
    // the layout and its CPU twin FieldChainBake). Two Texture2DArray pairs (Cover, Height; RGBAHalf, 6 slices, FieldChainBake.Size(n) a side,
    // FieldChainBake.Levels mips): the FRONT pair is what the field reads, the BACK pair is baked from two packed keyframes (FieldChainState
    // buffers of the regime pass or the warp tier) at a weather UT in Slices dispatches (one per call, a face each; the caller spends them
    // under its frame budget), then its mips are generated (GenerateMips: the premultiplied box means, D17) and the pairs swap. The front
    // pair is never written while read: no partial bake is ever shown. Reset (a cut, a rebind): nothing pending.
    // GPF-1 item 4: with a terrain chain (SetTerrain) the bake is followed by the lift pass (kernel ChainLift, per level and face in bands,
    // its twin FieldTerrainChain.BakeLift) into the back lift max chain and the readback of its top level (LiftMaxM); the swap takes all three.
    internal sealed class FieldChainGpu : IDisposable
    {
        internal const string ComputeName = "ReDefinitionAtmospheresFieldChain";
        internal const int Slices = 6;
        private const int Group = 8;

        private static readonly int IdA = Shader.PropertyToID("_ChainA"), IdB = Shader.PropertyToID("_ChainB");
        private static readonly int IdGrid = Shader.PropertyToID("_ChainGrid"), IdBlend = Shader.PropertyToID("_ChainBlend");
        private static readonly int IdCover = Shader.PropertyToID("_ChainCover"), IdHeight = Shader.PropertyToID("_ChainHeight");
        private static readonly int IdFace = Shader.PropertyToID("_ChainFace");

        // GPF-1 item 4 (D-GF-20 (2)): the lift pass (kernel ChainLift) and its textures
        private static readonly int IdLiftCover = Shader.PropertyToID("_LiftCover"), IdLiftHeight = Shader.PropertyToID("_LiftHeight");
        private static readonly int IdLiftTerrain = Shader.PropertyToID("_LiftTerrain"), IdLiftPrev = Shader.PropertyToID("_LiftPrev");
        private static readonly int IdLiftOut = Shader.PropertyToID("_LiftOut"), IdLiftFace = Shader.PropertyToID("_LiftFace");
        private static readonly int IdLiftTop = Shader.PropertyToID("_LiftTop"), IdLiftBase = Shader.PropertyToID("_LiftBase");

        private readonly ComputeShader cs;
        private readonly int kernel, liftKernel;
        private readonly CommandBuffer cb = new CommandBuffer { name = "ReDefinition weather chain bake" };
        private RenderTexture coverFront, heightFront, coverBack, heightBack;
        private RenderTexture liftFront, liftBack, liftPrev;
        private readonly int[] grid = new int[4];
        private readonly int[] face = new int[4];
        private readonly int[] liftFace = new int[4];
        // the terrain chain (static per body; null: no lift pass, the lift stays 0) and the pass's numbers
        private Texture terrain;
        private Vector4 liftTop, liftBase;

        // the packed keyframes' face texels (the output's interior) and the level-0 size
        internal readonly int N, Size;

        // the bake in progress (its inputs held until it swaps)
        private ComputeBuffer bakeA, bakeB;
        private Vector4 bakeBlend;
        private int bakeSlice = -1, bakeN;

        // rows: completed bakes, the weather UT and blend of the front pair (NaN before the first)
        internal int Bakes { get; private set; }
        internal double FrontUt { get; private set; } = double.NaN;
        internal double FrontAlpha { get; private set; } = double.NaN;
        internal bool Ready { get { return Bakes > 0; } }
        internal bool Baking { get { return bakeSlice >= 0; } }
        private double bakeUt;

        internal Action<CommandBuffer> BeforeDispatch, AfterDispatch;

        internal FieldChainGpu(ComputeShader compute, int n)
        {
            if (compute == null) throw new ArgumentNullException("compute");
            if (n < 2) throw new ArgumentOutOfRangeException("n");
            cs = compute;
            kernel = cs.FindKernel("ChainBake");
            liftKernel = cs.FindKernel("ChainLift");
            N = n;
            Size = FieldChainBake.Size(n);
            coverFront = NewTexture("front cover");
            heightFront = NewTexture("front height");
            coverBack = NewTexture("back cover");
            heightBack = NewTexture("back height");
            liftFront = NewTexture("front lift", RenderTextureFormat.RHalf);
            liftBack = NewTexture("back lift", RenderTextureFormat.RHalf);
            liftPrev = NewTexture("lift level copy", RenderTextureFormat.RHalf);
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

        // the front pair (the field's reads)
        internal RenderTexture Cover { get { return coverFront; } }
        internal RenderTexture Height { get { return heightFront; } }
        // GPF-1 item 4: the lift max chain of the front pair and its largest lift (m; the top level's readback, 0 before the first)
        internal RenderTexture Lift { get { return liftFront; } }
        internal float LiftMaxM { get; private set; }

        internal long Bytes { get { return 4L * 6 * Size * Size * 8 * 4 / 3 + 3L * 6 * Size * Size * 2 * 4 / 3; } }

        // Starts a bake of keyframes a (UT ta) and b (UT tb > ta) at weather UT t (a running bake is replaced). The buffers must stay valid
        // until the bake swaps (the regime pass's held keyframes and the tier's states do: neither is rewritten while it is a bracket).
        // sourceN: the packed keyframes' face texels (L0Cube.N for the full classes, the warp tier's grid for its states).
        internal void Begin(ComputeBuffer a, ComputeBuffer b, int sourceN, double ta, double tb, double t, double radiusM)
        {
            if (a == null || b == null) throw new ArgumentNullException(a == null ? "a" : "b");
            if (!(tb > ta)) throw new ArgumentException("the second keyframe must follow the first");
            if (sourceN < 2 || a.count < 6 * sourceN * sourceN || b.count < 6 * sourceN * sourceN) throw new ArgumentOutOfRangeException("sourceN");
            bakeN = sourceN;
            double dk = tb - ta, alpha = Math.Max(0.0, Math.Min(1.0, (t - ta) / dk));
            bakeA = a;
            bakeB = b;
            // (t - t_A) and (t_B - t) reduced in double (P2-v4 6), within the bracket
            bakeBlend = new Vector4((float)alpha, (float)(alpha * dk), (float)((1.0 - alpha) * dk), (float)radiusM);
            bakeUt = t;
            bakeTa = ta;
            bakeTb = tb;
            bakeSlice = 0;
            bakeRow = 0;
            liftLevel = liftSlice = liftRow = 0;
            readback = null;
        }

        // the keyframe UTs of the bake in progress (NaN: none) and of the front pair
        private double bakeTa = double.NaN, bakeTb = double.NaN;
        internal double BakeKeyA { get { return bakeSlice >= 0 ? bakeTa : double.NaN; } }
        internal double BakeKeyB { get { return bakeSlice >= 0 ? bakeTb : double.NaN; } }
        internal ComputeBuffer BakeBufferA { get { return bakeA; } }
        internal ComputeBuffer BakeBufferB { get { return bakeB; } }
        internal double FrontKeyA { get; private set; } = double.NaN;
        internal double FrontKeyB { get; private set; } = double.NaN;

        // GPF-1 item 3 (D-GF-18 (2)): the bake's rows done on the current face (bands of rows per dispatch)
        private int bakeRow;

        // GPF-1 item 4: the lift pass after the bake's mips (level, face, row; bands of rows per dispatch), then the top level's readback
        // (the largest lift for the march's extended sphere) before the swap, so the front's lift and its maximum always belong together
        private int liftLevel, liftSlice, liftRow;
        private AsyncGPUReadbackRequest? readback;

        private bool Lifting { get { return terrain != null; } }

        // [CLAUDE] the lift kernel's cost per texel over the bake kernel's (0.79 / 0.56 ms per level-0 face, rounded up)
        internal const double LiftCostRatio = 1.5;

        // the texels of one whole bake, the lift pass's included (the feed's look-ahead)
        internal double TexelsPerBake
        {
            get
            {
                double t = 6.0 * Size * Size;
                if (Lifting)
                    for (int l = 0; l < FieldChainBake.Levels; l++) t += LiftCostRatio * 6.0 * (Size >> l) * (Size >> l);
                return t;
            }
        }

        // the output texels still to bake, the lift pass's included (the host's budget rows)
        internal long TexelsLeft
        {
            get
            {
                if (bakeSlice < 0) return 0;
                long left = bakeSlice < Slices ? ((long)(Slices - bakeSlice) * Size - bakeRow) * Size : 0;
                if (!Lifting) return left;
                for (int l = bakeSlice < Slices ? 0 : liftLevel; l < FieldChainBake.Levels; l++)
                {
                    long s = Size >> l;
                    left += bakeSlice >= Slices && l == liftLevel ? ((Slices - liftSlice) * s - liftRow) * s : Slices * s * s;
                }
                return left;
            }
        }

        // ONE dispatch of the bake: at most maxRows rows (rounded up to the group height) of the current face (int.MaxValue: the rest of the
        // face); the last bake band generates the back pair's mips; then the lift pass's bands (with a terrain chain), the readback and the
        // swap. False: nothing to do (or the readback still in flight).
        internal bool Step(int maxRows = int.MaxValue)
        {
            if (bakeSlice < 0) return false;
            if (bakeSlice >= Slices && liftLevel >= FieldChainBake.Levels)
            {
                // the readback of the lift's top level
                if (readback == null) return Finish(0f);
                AsyncGPUReadbackRequest r = readback.Value;
                if (!r.done) return false;
                float max = 0f;
                if (!r.hasError)
                    for (int f = 0; f < Slices; f++)
                        foreach (ushort h in r.GetData<ushort>(f))
                            max = Math.Max(max, FieldQuery.HalfPrecision.FromBits(h));
                else max = LiftMaxM;
                return Finish(max);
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
                    cb.GenerateMips(coverBack);
                    cb.GenerateMips(heightBack);
                    liftLevel = liftSlice = liftRow = 0;
                    if (!Lifting) liftLevel = FieldChainBake.Levels;
                }
            }
            else
            {
                int s = Size >> liftLevel;
                // the lift kernel costs LiftCostRatio x the bake's per texel (measured field-chain-parity 2026-12-19: 0.79 vs 0.56 ms per
                // level-0 face): fewer rows per band, so a band stays within the feed's slice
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
                    for (int f = 0; f < Slices; f++) cb.CopyTexture(liftBack, f, liftLevel, liftPrev, f, liftLevel);
                    liftSlice = 0;
                    liftLevel++;
                }
            }
            if (AfterDispatch != null) AfterDispatch(cb);
            Graphics.ExecuteCommandBuffer(cb);
            if (bakeSlice >= Slices && liftLevel >= FieldChainBake.Levels && Lifting && readback == null)
            {
                int top = FieldChainBake.Levels - 1, s = Size >> top;
                readback = AsyncGPUReadback.Request(liftBack, top, 0, s, 0, s, 0, Slices, TextureFormat.RHalf);
            }
            return true;
        }

        private bool Finish(float liftMax)
        {
            Swap(ref coverFront, ref coverBack);
            Swap(ref heightFront, ref heightBack);
            Swap(ref liftFront, ref liftBack);
            LiftMaxM = liftMax;
            readback = null;
            FrontUt = bakeUt;
            FrontAlpha = bakeBlend.x;
            FrontKeyA = bakeTa;
            FrontKeyB = bakeTb;
            Bakes++;
            bakeSlice = -1;
            bakeA = bakeB = null;
            return true;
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
            c.SetComputeTextureParam(cs, liftKernel, IdLiftCover, coverBack);
            c.SetComputeTextureParam(cs, liftKernel, IdLiftHeight, heightBack);
            c.SetComputeTextureParam(cs, liftKernel, IdLiftTerrain, terrain);
            c.SetComputeTextureParam(cs, liftKernel, IdLiftPrev, liftPrev);
            c.SetComputeTextureParam(cs, liftKernel, IdLiftOut, liftBack, level);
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
            c.SetComputeTextureParam(cs, kernel, IdCover, coverBack, 0);
            c.SetComputeTextureParam(cs, kernel, IdHeight, heightBack, 0);
            c.DispatchCompute(cs, kernel, (Size + Group - 1) / Group, (rows + Group - 1) / Group, 1);
        }

        // D-GF-18 (2) THE WARM-UP at bind: one group of the kernel on a zero 2^2 cube into the back pair (rewritten by every bake before it
        // swaps), so the kernel's first-dispatch compile (243 ms measured) happens at bind and not in a play frame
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
                Graphics.ExecuteCommandBuffer(cb);
            }
        }

        private static void Swap(ref RenderTexture x, ref RenderTexture y)
        {
            RenderTexture t = x;
            x = y;
            y = t;
        }

        // a cut / rebind: the bake in progress is dropped (the front pair stays until a new bake swaps)
        internal void Reset()
        {
            bakeSlice = -1;
            bakeRow = 0;
            bakeA = bakeB = null;
            liftLevel = liftSlice = liftRow = 0;
            readback = null;
        }

        public void Dispose()
        {
            foreach (RenderTexture t in new[] { coverFront, heightFront, coverBack, heightBack, liftFront, liftBack, liftPrev })
                if (t != null) t.Release();
            coverFront = heightFront = coverBack = heightBack = liftFront = liftBack = liftPrev = null;
            cb.Release();
        }
    }
}
