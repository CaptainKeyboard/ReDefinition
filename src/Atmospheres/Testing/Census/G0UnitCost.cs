using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres
{
    // THE M2 UNIT-COST KERNELS' HOST (S0 P10; P9-v4 3.4; G0-UNITCOST-TODO.md): loads G0UnitCost.compute from the Atmospheres bundle by name
    // (AtmosphereShaders.GetCompute, the game's loader path), makes its textures from G0UnitData (128^3 R8 Texture3D, the same volume as an
    // R8 and a BC4 Texture2DArray, the 32^3 occupancy grid; Unity 2019.4 makes no compressed Texture3D) and the R16F output of the pixel
    // count, and runs every kernel once per frame between proxy timestamp markers (G0UnitTable: slot 0 before, slot 1 + k after kernel k;
    // the order rotated per frame). The markers come from the caller: the game's G0Sampler.MarkSegment (S0Probe cell menu.m2_kernels), the
    // weather player's WeatherGpuTimer (p10-units, p08-dry). Engine code; the arithmetic is G0UnitTable's.
    internal sealed class G0UnitCost : IDisposable
    {
        private readonly ComputeShader cs;
        private readonly int[] kernels;
        private readonly bool[] active;
        private Texture3D volume, occupancy;
        private Texture2DArray arrayR8, arrayBc4;
        private RenderTexture output;
        private readonly CommandBuffer buffer = new CommandBuffer { name = "ReDefinition M2 unit kernels" };
        private readonly int[] size = new int[4];

        internal int Width { get; private set; }
        internal int Height { get; private set; }
        // whether the BC4 array exists (else the two BC4 kernels do not run), and why not
        internal bool Bc4 { get; private set; }
        internal string Bc4Note { get; private set; }
        // the CPU seconds of the textures' making and upload
        internal double SetupSeconds { get; private set; }
        internal int OccupiedCells { get; private set; }
        internal byte[] OccupancyBytes { get; private set; }

        // the kernels that run (BC4's only with the array)
        internal bool[] Active
        {
            get { return (bool[])active.Clone(); }
        }

        private G0UnitCost(ComputeShader cs, int[] kernels)
        {
            this.cs = cs;
            this.kernels = kernels;
            active = new bool[kernels.Length];
        }

        // The host with its textures, or null with the reason.
        internal static G0UnitCost Create(out string error)
        {
            ComputeShader c = AtmosphereShaders.GetCompute(G0UnitTable.ComputeName, out error);
            if (c == null) return null;
            var ids = new int[G0UnitTable.Kernels.Length];
            for (int k = 0; k < ids.Length; k++)
            {
                try
                {
                    ids[k] = c.FindKernel(G0UnitTable.Kernels[k]);
                }
                catch (Exception e)
                {
                    error = "kernel " + G0UnitTable.Kernels[k] + " not found in " + G0UnitTable.ComputeName + " (" + e.GetType().Name + ")";
                    return null;
                }
            }
            if (!SystemInfo.SupportsTextureFormat(TextureFormat.R8))
            {
                error = "the device has no R8 textures";
                return null;
            }
            var host = new G0UnitCost(c, ids);
            host.Build();
            error = null;
            return host;
        }

        private void Build()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            byte[] vol = G0UnitData.Volume();
            int occupied;
            byte[] occ = G0UnitData.Occupancy(G0UnitData.OccupiedShare, out occupied);
            OccupiedCells = occupied;
            OccupancyBytes = occ;
            int n = G0UnitData.N;
            volume = new Texture3D(n, n, n, TextureFormat.R8, false) { name = "M2 unit volume R8", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear };
            volume.SetPixelData(vol, 0, 0);
            volume.Apply(false, true);
            occupancy = new Texture3D(G0UnitData.OccN, G0UnitData.OccN, G0UnitData.OccN, TextureFormat.R8, false)
                { name = "M2 unit occupancy", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Point };
            occupancy.SetPixelData(occ, 0, 0);
            occupancy.Apply(false, true);
            arrayR8 = new Texture2DArray(n, n, n, TextureFormat.R8, false, true) { name = "M2 unit array R8", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear };
            for (int z = 0; z < n; z++) arrayR8.SetPixelData(vol, 0, z, z * n * n);
            arrayR8.Apply(false, true);
            Bc4 = SystemInfo.SupportsTextureFormat(TextureFormat.BC4);
            Bc4Note = Bc4 ? "BC4 Texture2DArray 128 x 128 x 128 (Unity 2019.4 refuses a compressed Texture3D)" : "the device has no BC4 textures";
            if (Bc4)
            {
                try
                {
                    byte[] blocks = G0UnitData.Bc4Volume(vol);
                    int slice = G0UnitData.Bc4SliceBytes;
                    arrayBc4 = new Texture2DArray(n, n, n, TextureFormat.BC4, false, true) { name = "M2 unit array BC4", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear };
                    for (int z = 0; z < n; z++) arrayBc4.SetPixelData(blocks, 0, z, z * slice);
                    arrayBc4.Apply(false, true);
                }
                catch (Exception e)
                {
                    Bc4 = false;
                    Bc4Note = "the BC4 array could not be made (" + e.GetType().Name + ": " + e.Message + ")";
                    if (arrayBc4 != null) UnityEngine.Object.Destroy(arrayBc4);
                    arrayBc4 = null;
                }
            }
            for (int k = 0; k < kernels.Length; k++) active[k] = Bc4 || !G0UnitTable.UsesBc4(k);

            float[] w, b;
            G0UnitData.Layer(out w, out b);
            var wv = new Vector4[64];
            for (int i = 0; i < 64; i++) wv[i] = new Vector4(w[4 * i], w[4 * i + 1], w[4 * i + 2], w[4 * i + 3]);
            var bv = new Vector4[4];
            for (int i = 0; i < 4; i++) bv[i] = new Vector4(b[4 * i], b[4 * i + 1], b[4 * i + 2], b[4 * i + 3]);
            cs.SetVectorArray("_UcW", wv);
            cs.SetVectorArray("_UcB", bv);
            // the coherent ray's step: 1 texel, slanted through the volume
            Vector3 step = new Vector3(0.31f, 0.17f, 0.935f).normalized;
            cs.SetVector("_UcStep", new Vector4(step.x, step.y, step.z, 0f));
            Bind(1, "_UcVol", volume);
            Bind(2, "_UcArrR8", arrayR8);
            if (Bc4) Bind(3, "_UcArrBc4", arrayBc4);
            Bind(4, "_UcVol", volume);
            Bind(5, "_UcArrR8", arrayR8);
            if (Bc4) Bind(6, "_UcArrBc4", arrayBc4);
            Bind(9, "_UcVol", volume);
            Bind(10, "_UcVol", volume);
            Bind(10, "_UcOcc", occupancy);
            SetupSeconds = watch.Elapsed.TotalSeconds;
        }

        private void Bind(int kernel, string name, Texture t)
        {
            cs.SetTexture(kernels[kernel], name, t);
        }

        // The output of that pixel count (R16F, random write), bound to every kernel.
        internal void SetResolution(int width, int height)
        {
            if (output != null && Width == width && Height == height) return;
            ReleaseOutput();
            Width = width;
            Height = height;
            output = new RenderTexture(width, height, 0, RenderTextureFormat.RHalf, RenderTextureReadWrite.Linear)
                { name = "M2 unit output R16F", enableRandomWrite = true };
            output.Create();
            for (int k = 0; k < kernels.Length; k++) cs.SetTexture(kernels[k], "_UcOut", output);
            size[0] = width;
            size[1] = height;
            size[2] = 0x2545;
            size[3] = 0;
        }

        // One frame: every active kernel once between its markers, in the frame's rotated order.
        internal void Execute(int frame, Action<CommandBuffer, int> mark)
        {
            Begin(mark);
            foreach (int k in G0UnitTable.Order(frame))
                if (active[k]) Dispatch(k, mark);
            Graphics.ExecuteCommandBuffer(buffer);
        }

        // One frame with one kernel only (the player's check of the interleaved times against single dispatches).
        internal void ExecuteSingle(int kernel, Action<CommandBuffer, int> mark)
        {
            Begin(mark);
            if (active[kernel]) Dispatch(kernel, mark);
            Graphics.ExecuteCommandBuffer(buffer);
        }

        private void Begin(Action<CommandBuffer, int> mark)
        {
            buffer.Clear();
            buffer.SetComputeIntParams(cs, "_UcSize", size);
            if (mark != null) mark(buffer, 0);
        }

        private void Dispatch(int k, Action<CommandBuffer, int> mark)
        {
            buffer.DispatchCompute(cs, kernels[k], G0UnitTable.Groups(Width), G0UnitTable.Groups(Height), 1);
            if (mark != null) mark(buffer, G0UnitTable.Slot(k));
        }

        private void ReleaseOutput()
        {
            if (output == null) return;
            output.Release();
            UnityEngine.Object.Destroy(output);
            output = null;
        }

        public void Dispose()
        {
            buffer.Release();
            ReleaseOutput();
            foreach (Texture t in new Texture[] { volume, occupancy, arrayR8, arrayBc4 })
                if (t != null) UnityEngine.Object.Destroy(t);
            volume = occupancy = null;
            arrayR8 = arrayBc4 = null;
        }
    }
}
