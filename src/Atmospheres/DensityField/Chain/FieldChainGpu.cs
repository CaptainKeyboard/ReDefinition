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
    internal sealed class FieldChainGpu : IDisposable
    {
        internal const string ComputeName = "ReDefinitionAtmospheresFieldChain";
        internal const int Slices = 6;
        private const int Group = 8;

        private static readonly int IdA = Shader.PropertyToID("_ChainA"), IdB = Shader.PropertyToID("_ChainB");
        private static readonly int IdGrid = Shader.PropertyToID("_ChainGrid"), IdBlend = Shader.PropertyToID("_ChainBlend");
        private static readonly int IdCover = Shader.PropertyToID("_ChainCover"), IdHeight = Shader.PropertyToID("_ChainHeight");
        private static readonly int IdFace = Shader.PropertyToID("_ChainFace");

        private readonly ComputeShader cs;
        private readonly int kernel;
        private readonly CommandBuffer cb = new CommandBuffer { name = "ReDefinition weather chain bake" };
        private RenderTexture coverFront, heightFront, coverBack, heightBack;
        private readonly int[] grid = new int[4];
        private readonly int[] face = new int[4];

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
            N = n;
            Size = FieldChainBake.Size(n);
            coverFront = NewTexture("front cover");
            heightFront = NewTexture("front height");
            coverBack = NewTexture("back cover");
            heightBack = NewTexture("back height");
        }

        private RenderTexture NewTexture(string name)
        {
            var d = new RenderTextureDescriptor(Size, Size, RenderTextureFormat.ARGBHalf, 0)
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

        internal long Bytes { get { return 4L * 6 * Size * Size * 8 * 4 / 3; } }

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
            bakeSlice = 0;
        }

        // ONE dispatch of the bake (a face); the last one generates the back pair's mips and swaps. False: nothing to do.
        internal bool Step()
        {
            if (bakeSlice < 0) return false;
            cb.Clear();
            if (BeforeDispatch != null) BeforeDispatch(cb);
            grid[0] = bakeN;
            grid[1] = Size;
            grid[2] = N;
            grid[3] = FieldChainBake.Gutter;
            cb.SetComputeIntParams(cs, IdGrid, grid);
            face[0] = bakeSlice;
            cb.SetComputeIntParams(cs, IdFace, face);
            cb.SetComputeVectorParam(cs, IdBlend, bakeBlend);
            cb.SetComputeBufferParam(cs, kernel, IdA, bakeA);
            cb.SetComputeBufferParam(cs, kernel, IdB, bakeB);
            cb.SetComputeTextureParam(cs, kernel, IdCover, coverBack, 0);
            cb.SetComputeTextureParam(cs, kernel, IdHeight, heightBack, 0);
            int groups = (Size + Group - 1) / Group;
            cb.DispatchCompute(cs, kernel, groups, groups, 1);
            bakeSlice++;
            if (bakeSlice >= Slices)
            {
                cb.GenerateMips(coverBack);
                cb.GenerateMips(heightBack);
            }
            if (AfterDispatch != null) AfterDispatch(cb);
            Graphics.ExecuteCommandBuffer(cb);
            if (bakeSlice >= Slices)
            {
                Swap(ref coverFront, ref coverBack);
                Swap(ref heightFront, ref heightBack);
                FrontUt = bakeUt;
                FrontAlpha = bakeBlend.x;
                Bakes++;
                bakeSlice = -1;
                bakeA = bakeB = null;
            }
            return true;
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
            bakeA = bakeB = null;
        }

        public void Dispose()
        {
            foreach (RenderTexture t in new[] { coverFront, heightFront, coverBack, heightBack })
                if (t != null) t.Release();
            coverFront = heightFront = coverBack = heightBack = null;
            cb.Release();
        }
    }
}
