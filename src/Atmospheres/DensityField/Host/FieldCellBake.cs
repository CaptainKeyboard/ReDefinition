using System;
using System.Collections.Generic;
using UnityEngine;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // S0 P20 R4 LEVER (a) THE CELL BAKE ON THE GPU (kernel CellBake of ReDefinitionAtmospheresFieldMarch; CloudDensityField.cginc _FsCellMap,
    // _FsCellVLo, _FsCellVHi, _FsCellVDh; CPU twin Terrain.FieldCellTable). Per bilinear cell of the bound weather map (nx x ny texels: (nx + 1) x
    // (ny + 1) cells, index i0 + 1 for the cell whose lower-left texel is i0 in [-1, n - 1]) the minima and maxima of its four texels' covers
    // and vertical-map channels and per type the minimum of (delta_t - h_eff), computed by the SAME gathers the march made per clear sample
    // before R4 and stored as 32-bit floats (the gathers' values bit for bit). Baked once per weather build: Bind and UpdateWeather of the host
    // (the map's and the vertical map's textures are written only there), and by the player's FieldScene after its bind. The four textures
    // must be bound to every kernel that runs FieldSampleDome with a clear distance (March, MarchWork, Probe); an unbound texture drops the
    // dispatch. Memory: 3 x RGBAFloat + 1 x RGFloat at (nx + 1) x (ny + 1) (about 59 MB at 1 024^2).
    internal sealed class FieldCellBake : IDisposable
    {
        internal const string KernelName = "CellBake";

        private readonly ComputeShader cs;
        private readonly int kernel;
        private RenderTexture map, vLo, vHi, vDh;
        private int cellsX, cellsY;

        // Bakes done (one per weather build).
        internal int Bakes { get; private set; }

        private FieldCellBake(ComputeShader cs)
        {
            this.cs = cs;
            kernel = cs.FindKernel(KernelName);
        }

        // The bake of cs, or null when the bundle predates it (no CellBake kernel).
        internal static FieldCellBake For(ComputeShader cs)
        {
            return cs != null && cs.HasKernel(KernelName) ? new FieldCellBake(cs) : null;
        }

        // Bakes the cells of mapTex / vertTex (nx x ny texels; _FsMapInfo must be set on cs) and binds the four textures to the kernels.
        internal void Bake(Texture mapTex, Texture vertTex, int nx, int ny, IEnumerable<int> kernels)
        {
            Ensure(nx + 1, ny + 1);
            cs.SetTexture(kernel, "_FsMap", mapTex);
            cs.SetTexture(kernel, "_FsVert", vertTex);
            cs.SetTexture(kernel, "_FsCellMapOut", map);
            cs.SetTexture(kernel, "_FsCellVLoOut", vLo);
            cs.SetTexture(kernel, "_FsCellVHiOut", vHi);
            cs.SetTexture(kernel, "_FsCellVDhOut", vDh);
            cs.Dispatch(kernel, (cellsX + 7) / 8, (cellsY + 7) / 8, 1);
            Bakes++;
            foreach (int k in kernels) BindTo(k);
        }

        internal void BindTo(int k)
        {
            cs.SetTexture(k, "_FsCellMap", map);
            cs.SetTexture(k, "_FsCellVLo", vLo);
            cs.SetTexture(k, "_FsCellVHi", vHi);
            cs.SetTexture(k, "_FsCellVDh", vDh);
        }

        private void Ensure(int w, int h)
        {
            if (map != null && w == cellsX && h == cellsY) return;
            Release();
            cellsX = w;
            cellsY = h;
            map = Target(RenderTextureFormat.ARGBFloat, "S0 cell covers");
            vLo = Target(RenderTextureFormat.ARGBFloat, "S0 cell vertical minima");
            vHi = Target(RenderTextureFormat.ARGBFloat, "S0 cell vertical maxima");
            vDh = Target(RenderTextureFormat.RGFloat, "S0 cell delta - h_eff minima");
        }

        private RenderTexture Target(RenderTextureFormat f, string name)
        {
            var r = new RenderTexture(cellsX, cellsY, 0, f, RenderTextureReadWrite.Linear)
            {
                name = name, enableRandomWrite = true, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
            };
            r.Create();
            return r;
        }

        private void Release()
        {
            foreach (RenderTexture r in new[] { map, vLo, vHi, vDh })
                if (r != null) UnityEngine.Object.Destroy(r);
            map = vLo = vHi = vDh = null;
        }

        public void Dispose()
        {
            Release();
        }
    }
}
