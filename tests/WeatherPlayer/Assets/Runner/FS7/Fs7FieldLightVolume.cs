using System;

namespace ReDefinition.WeatherPlayer.Fs7
{
    // FROZEN FS7 COPY (player-only, for the reproducible scene fs7-field): src/Atmospheres/DensityField/FieldLightVolume.cs as of 2026-12-06
    // (the FS7 product state at the FS7 freeze); changed: the namespace. FS8 changes the product code; the product file is the source.
    //
    // LIGHT VOLUME: per voxel the optical depth along the light direction l (FieldLight.Direction) UP to the volume's top z_top and DOWN to
    // its base z_base, filled from the field. CPU twin of the LightFill kernel (ReDefinitionAtmospheresFieldMarch.compute) and FieldLvRead
    // (CloudFieldLight.cginc). Our own design after our 11-21 LV1 (commit b321e9df: LightVolume.cs, ReDefinitionAtmospheresCloudLight.cginc)
    // and the technique of Schneider 2023 (Nubis^3, PDF p. 151: voxels of summed density refreshed every 8 frames, long-distance shadows).
    // LAYOUT: one cascade of GridN x GridN x GridNz voxels of VoxelM0 (19.53125 m) horizontally (a 2.5 km window) over [z_base, z_top] (the
    //   whole vertical range in which the field can hold cloud, ShellRange), in the field's chart frame (x east, y north, z altitude), one 3D
    //   texture RGHalf (2 MB). Stored: (exp(-up / StoreK), exp(-down / StoreK)) (a half's normal range from MinStored: tau up to 38.8);
    //   the hardware's trilinear read interpolates the stored values, the reader decodes. Interpolating the encoded value biases the read
    //   toward the smaller optical depth across a shadow edge (between tau 0 and 20: 2.75 at the midpoint instead of 10).
    // FILL per voxel: two marches from the voxel centre along +l (to z_top) and -l (to z_base): n = clamp(ceil(path / voxel), 1, FillTapsMax)
    //   equal taps of the density entry point, each at the footprint max(voxel, len / 2) (a tap stands for its whole length).
    // SCHEDULE: SlicesPerFrame (4) of the GridNz (32) slices per frame round-robin: every slice once in 8 frames; a new lay (window) fills
    //   all slices at once. READ: where the window holds q's bilinear footprint, faded over FadeVoxels at its edge (weight w; 1 - w is the
    //   caller's cheap path).
    internal sealed class FieldLightVolume
    {
        internal const int GridN = 128, GridNz = 32, SlicesPerFrame = 4, FillTapsMax = 16;
        internal const float VoxelM0 = 19.53125f, StoreK = 4f, MinStored = 6.2e-5f, FadeVoxels = 4f;

        internal readonly float ZBaseM, ZTopM;
        // the light direction (FieldLight.Direction of the sun)
        internal readonly float LightX, LightY, LightZ;
        // the window's origin (chart m): the lower-left corner, a whole number of voxels
        internal readonly float OriginX, OriginY;
        internal readonly float VoxelM;

        internal float DzM { get { return (ZTopM - ZBaseM) / GridNz; } }

        // The vertical range in which the field can hold cloud: from the lowest lowered base (BaseM - LumpClamp BaseLumpM) to the highest
        // top, each widened by half the type's band (DensityFieldSlice.ShareN6's layer test at delta 0).
        internal static void ShellRange(DensityFieldSlice f, out float zBaseM, out float zTopM)
        {
            zBaseM = float.MaxValue;
            zTopM = float.MinValue;
            foreach (FieldType t in f.Types)
            {
                zBaseM = Math.Min(zBaseM, t.BaseM - DensityFieldSlice.LumpClamp * t.BaseLumpM - 0.5f * t.BandM);
                zTopM = Math.Max(zTopM, t.TopM + 0.5f * t.BandM);
            }
        }

        // Lays the window around the chart point (cx, cy): whole voxels, the point in the middle; (sx, sy, sz) the sun.
        internal FieldLightVolume(float cx, float cy, float zBaseM, float zTopM, float sx, float sy, float sz, float voxelM = VoxelM0)
        {
            VoxelM = voxelM;
            ZBaseM = zBaseM;
            ZTopM = zTopM;
            FieldLight.Direction(sx, sy, sz, out LightX, out LightY, out LightZ);
            OriginX = ((float)Math.Floor(cx / voxelM) - GridN / 2) * voxelM;
            OriginY = ((float)Math.Floor(cy / voxelM) - GridN / 2) * voxelM;
        }

        internal static float Encode(float tau)
        {
            return Math.Max((float)Math.Exp(-tau / StoreK), MinStored);
        }

        internal static float Decode(float v)
        {
            return -StoreK * (float)Math.Log(Math.Max(v, MinStored));
        }

        internal void VoxelCentre(int i, int j, int k, out float x, out float y, out float z)
        {
            x = OriginX + (i + 0.5f) * VoxelM;
            y = OriginY + (j + 0.5f) * VoxelM;
            z = ZBaseM + (k + 0.5f) * DzM;
        }

        // The fill of one voxel (the LightFill kernel): the optical depths up and down from the centre.
        internal void FillTau(int i, int j, int k, FieldLight.Extinction ext, out float up, out float down)
        {
            float x, y, z;
            VoxelCentre(i, j, k, out x, out y, out z);
            DirectTau(ext, x, y, z, VoxelM, out up, out down);
        }

        // The fill's marches from any point (also the CPU checks' "direct march at the read point").
        internal void DirectTau(FieldLight.Extinction ext, float x, float y, float z, float footM, out float up, out float down)
        {
            up = March(ext, x, y, z, LightX, LightY, LightZ, FieldLight.PathUpM(ZTopM, z, LightZ), footM);
            down = March(ext, x, y, z, -LightX, -LightY, -LightZ, FieldLight.PathDownM(ZBaseM, z, LightZ), footM);
        }

        // n = clamp(ceil(path / footM), 1, FillTapsMax) equal taps at the footprint max(footM, len / 2).
        internal static float March(FieldLight.Extinction ext, float x, float y, float z, float dx, float dy, float dz, float path, float footM)
        {
            if (!(path > 0f)) return 0f;
            int n = Math.Min(FillTapsMax, Math.Max(1, (int)Math.Ceiling(path / footM)));
            float len = path / n, tau = 0f, w = Math.Max(footM, 0.5f * len);
            for (int t = 0; t < n; t++)
            {
                float m = (t + 0.5f) * len;
                tau += ext(x + dx * m, y + dy * m, z + dz * m, w) * len;
            }
            return tau;
        }

        // This frame's first slice: SlicesPerFrame consecutive slices from frame x SlicesPerFrame (mod GridNz).
        internal static int FirstSlice(int frame)
        {
            return (int)(((long)frame * SlicesPerFrame) % GridNz);
        }

        // The window's weight at (x, y): saturate(distance of the bilinear footprint to the edge / FadeVoxels).
        internal float WindowWeight(float x, float y)
        {
            float gx = (x - OriginX) / VoxelM - 0.5f, gy = (y - OriginY) / VoxelM - 0.5f;
            float d = Math.Min(Math.Min(gx, GridN - 1f - gx), Math.Min(gy, GridN - 1f - gy));
            return Math.Max(0f, Math.Min(1f, d / FadeVoxels));
        }

        // Trilinear read of the stored pair (clamp addressing, slice centres), decoded. stored(i, j, k) is the texel (up, down).
        internal void ReadStored(float x, float y, float z, Func<int, int, int, float[]> stored, out float up, out float down)
        {
            float gx = Math.Max(0f, Math.Min(GridN - 1f, (x - OriginX) / VoxelM - 0.5f));
            float gy = Math.Max(0f, Math.Min(GridN - 1f, (y - OriginY) / VoxelM - 0.5f));
            float gz = Math.Max(0f, Math.Min(GridNz - 1f, (z - ZBaseM) / DzM - 0.5f));
            int i0 = Math.Min((int)gx, GridN - 2), j0 = Math.Min((int)gy, GridN - 2), k0 = Math.Min((int)gz, GridNz - 2);
            float fx = gx - i0, fy = gy - j0, fz = gz - k0;
            float su = 0f, sd = 0f;
            for (int dk = 0; dk < 2; dk++)
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                float wgt = (di == 0 ? 1f - fx : fx) * (dj == 0 ? 1f - fy : fy) * (dk == 0 ? 1f - fz : fz);
                if (!(wgt > 0f)) continue;
                float[] s = stored(i0 + di, j0 + dj, k0 + dk);
                su += wgt * s[0];
                sd += wgt * s[1];
            }
            up = Decode(su);
            down = Decode(sd);
        }

        // The volume's optical depths at q and the window weight w (0 .. 1; 1 - w is the caller's cheap path). Above z_top: up 0 with the
        // weight of the window (down read at the top slice).
        internal void Read(float x, float y, float z, Func<int, int, int, float[]> stored, out float up, out float down, out float w)
        {
            w = WindowWeight(x, y);
            up = down = 0f;
            if (!(w > 0f)) return;
            ReadStored(x, y, z, stored, out up, out down);
            if (z >= ZTopM) up = 0f;
        }
    }
}
