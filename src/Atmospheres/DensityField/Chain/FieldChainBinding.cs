using System;
using System.Collections.Generic;
using ReDefinition.Atmospheres.CloudRender;
using UnityEngine;

namespace ReDefinition.Atmospheres.DensityField.Chain
{
    // GPF-1 item 3 (c) THE CHAIN'S BINDING (CloudDensityField.cginc FieldWeather / FieldChainBound): the two textures (_FsChainCover,
    // _FsChainHeight: FieldChainGpu's front pair in the game, FieldChainRead's texels uploaded bit for bit in the player) and the uniforms
    // _FsChain, _FsChainSize, _FsChainM0..2, _FsChainBase from the chain size, the march's place frame and the types' BaseM (the same numbers
    // FieldChainRead.SetFrame gives the CPU twin). Off (no bake yet): 1 x 1 stand-ins and _FsChain.x 0 (no weather).
    internal static class FieldChainBinding
    {
        internal const string CoverName = "_FsChainCover", HeightName = "_FsChainHeight";
        internal static readonly string[] UniformNames = { "_FsChain", "_FsChainSize", "_FsChainM0", "_FsChainM1", "_FsChainM2", "_FsChainBase" };

        // the six uniforms (UniformNames' order); place null or n 0: off
        internal static Vector4[] Uniforms(bool on, int n, PlaceFrame place, float base0, float base1)
        {
            var u = new Vector4[UniformNames.Length];
            if (place == null || n <= 0)
            {
                u[0] = new Vector4(0f, 1f, 1f, 1f);
                u[1] = new Vector4(1f, 0f, 1f, 1f);
                return u;
            }
            var r = new float[9];
            FieldChainRead.FrameRows(place, r);
            double texel = 0.5 * Math.PI * place.RadiusM / n;
            // D-GF-58 A: w the far read's k / L0 texel, _FsChainBase.z the production rule's 8 / L0 texel (the light fill's read; FieldChainRead
            // LambdaPerM / LambdaPerM8, the same doubles)
            u[0] = new Vector4(on ? 1f : 0f, n, FieldChainBake.Levels, (float)(FieldChainRead.ReadKNow / texel));
            u[1] = new Vector4(FieldChainBake.Size(n), FieldChainBake.Gutter, (float)(place.RadiusM * 0.5 * Math.PI / n * FieldChainRead.FaceMetricLow),
                (float)place.RadiusM);
            // w: the chart's R cos lat0, R, lat0 (as MarchConstants.PlaceLat and FieldChainRead.SetFrame)
            u[2] = new Vector4(r[0], r[1], r[2], (float)(place.RadiusM * Math.Cos(place.LatitudeRad)));
            u[3] = new Vector4(r[3], r[4], r[5], (float)place.RadiusM);
            u[4] = new Vector4(r[6], r[7], r[8], (float)place.LatitudeRad);
            u[5] = new Vector4(base0, base1, (float)(FieldChainRead.ProductionK / texel), 0f);
            return u;
        }

        // The CPU chain's texels as two RGBAHalf Texture2DArrays with Levels mips (bit for bit the twin's); the caller owns them.
        internal static Texture2DArray[] Upload(FieldChainRead r)
        {
            int s = r.Side(0);
            var t = new Texture2DArray[2];
            for (int k = 0; k < 2; k++)
            {
                t[k] = new Texture2DArray(s, s, 6, TextureFormat.RGBAHalf, r.Levels, true)
                    { name = "ReDefinition chain (CPU) " + (k == 0 ? "cover" : "height"), filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp };
                ushort[][] levels = k == 0 ? r.Cover : r.Height;
                for (int l = 0; l < r.Levels; l++)
                {
                    int sl = r.Side(l), per = sl * sl * 4;
                    var slice = new ushort[per];
                    for (int f = 0; f < 6; f++)
                    {
                        Array.Copy(levels[l], f * per, slice, 0, per);
                        t[k].SetPixelData(slice, l, f);
                    }
                }
                t[k].Apply(false, true);
            }
            return t;
        }

        // GPF-1 item 4: the terrain chain (_FsChainTerrain, RGHalf) and the lift max chain (_FsChainLift, RHalf) and their uniform
        internal const string TerrainName = "_FsChainTerrain", LiftName = "_FsChainLift", TerrainInfoName = "_FsTerrainInfo";

        // _FsTerrainInfo: x on, y H_b (m), z the chart Jacobian beyond the chart's rect (the game host), w the largest lift (m)
        internal static Vector4 TerrainInfo(bool on, float blendDepthM, bool chartFoot, float liftMaxM)
        {
            return new Vector4(on ? 1f : 0f, blendDepthM, chartFoot ? 1f : 0f, on ? liftMaxM : 0f);
        }

        // The CPU terrain chain's texels: [0] the terrain (RGHalf), [1] the lift max chain (RHalf), Levels mips each, bit for bit the twin's;
        // the caller owns them. liftToo false: only [0] (the game, whose lift the chain's GPU pass writes).
        internal static Texture2DArray[] UploadTerrain(FieldTerrainChain r, bool liftToo = true)
        {
            int s = r.Side(0);
            var t = new Texture2DArray[liftToo ? 2 : 1];
            for (int k = 0; k < t.Length; k++)
            {
                int per0 = k == 0 ? 2 : 1;
                t[k] = new Texture2DArray(s, s, 6, k == 0 ? TextureFormat.RGHalf : TextureFormat.RHalf, r.Levels, true)
                    { name = "ReDefinition " + (k == 0 ? "terrain chain" : "lift max chain (CPU)"), filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp };
                ushort[][] levels = k == 0 ? r.Terrain : r.Lift;
                for (int l = 0; l < r.Levels; l++)
                {
                    int sl = r.Side(l), per = sl * sl * per0;
                    var slice = new ushort[per];
                    for (int f = 0; f < 6; f++)
                    {
                        Array.Copy(levels[l], f * per, slice, 0, per);
                        t[k].SetPixelData(slice, l, f);
                    }
                }
                t[k].Apply(false, true);
            }
            return t;
        }

        // GF-BUGS-4 rebind fix: the game's terrain chain (UploadTerrain(r, false)[0], ~8.5 MB at N 512 in one frame) as staged steps: a
        // GPU-only 2D-array target (RGHalf, 6 layers, r.Levels mips, trilinear, clamp: the same as the one-step texture), the texels in 64 KiB
        // pieces (Host.StagedTextures), then got(the texture). The one-step upload is the fallback where the platform cannot copy into render
        // textures. keep collects what was made (the caller releases it if the start is dropped).
        internal static void StageTerrain(FieldTerrainChain r, Host.StagedStart s, List<UnityEngine.Object> keep, Action<Texture> got)
        {
            int side = r.Side(0);
            Host.StagedTextures.Stage(s, "chain.terrain", true, UnityEngine.Rendering.TextureDimension.Tex2DArray, side, side, 6, r.Levels, TextureFormat.RGHalf,
                FilterMode.Trilinear, TextureWrapMode.Clamp, r.Terrain, 2, 4, 4.0 * side * side * 6 * 4 / 3 / 1048576.0, () => UploadTerrain(r, false)[0], got,
                keep, "ReDefinition terrain chain");
        }

        // 1 x 1 stand-ins (zero) for a kernel set that has no chain yet; added to keep
        internal static Texture2DArray StandIn(List<UnityEngine.Object> keep)
        {
            var t = new Texture2DArray(1, 1, 6, TextureFormat.RGBAHalf, false, true) { name = "ReDefinition chain stand-in" };
            var z = new ushort[4];
            for (int f = 0; f < 6; f++) t.SetPixelData(z, 0, f);
            t.Apply(false, true);
            if (keep != null) keep.Add(t);
            return t;
        }

        // Binds textures and uniforms on a compute's kernels (the player's scenes; the game's renderer records them itself).
        internal static void Bind(ComputeShader cs, int[] kernels, Texture cover, Texture height, Vector4[] uniforms)
        {
            foreach (int k in kernels)
            {
                cs.SetTexture(k, CoverName, cover);
                cs.SetTexture(k, HeightName, height);
            }
            for (int i = 0; i < UniformNames.Length; i++) cs.SetVector(UniformNames[i], uniforms[i]);
        }
    }
}
