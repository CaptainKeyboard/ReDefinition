using System;
using ReDefinition.Atmospheres.DensityField;

namespace ReDefinition.WeatherPlayer.Fs6
{
    // FROZEN FS6 COPY (player-only, for the reproducible scene fs6-field): src/Atmospheres/DensityField/FieldLightVolume.cs as of 2026-12-06
    // (the FS6 product state at the FS6 freeze); changed: the namespace and the added using of ReDefinition.Atmospheres.DensityField
    // (CellularNoise). FS7 changes the product code; the product file is the source.
    //
    // S0 FS6 (7) LIGHT VOLUME: the sun's optical depth from voxel centres to the shell top, filled from the field. CPU twin of the LightFill
    // kernel (ReDefinitionAtmospheresFieldMarch.compute) and FieldLvRead (CloudFieldLight.cginc). Reimplemented after our own 11-21 LV1
    // (commit b321e9df: LightVolume.cs, ReDefinitionAtmospheresCloudLight.cginc; internal) and Schneider 2023 (Nubis^3: summed density in
    // voxels, refreshed every 8 frames, long-distance shadows); no code taken.
    // LAYOUT (from LV1's 2 cascades of 128 x 128 x 32 at 312.5 / 1250 m; CHANGED after the CPU check FieldLightTests.ExploreNearLength* /
    // ExploreVolumeVoxel, 12-06: the S0 shell is 155-345 m (dz 5.9 m) and a sun path at most ~220 m long, so 312.5 m voxels average whole
    // clouds away: lit-sample mean |dT| 0.089 against 0.031 at 19.5 m, the volume's own read error 0.046 against 0.0145). A 4-cascade form
    // (19.5 / 78 / 312.5 / 1250 m) was measured: read error per cascade 0.0187 / 0.045 / 0.048 / 0.094 against the bar 0.02, so only
    // cascade 0 meets it; by the coordinator's decision (12-06) the volume is that ONE cascade and the light outside its window is the cheap
    // path (FieldLight.SunTauVolume). Layout: 19.53125 m voxels (= 312.5 / 16), a 2.5 km window, 128 x 128 x 32, in the field's own chart
    // frame (x east, y north, z altitude; the equirectangular chart about the stub place, so the window is axis-aligned in the coordinates
    // the density query takes), 32 slices over [z_base, z_top] = the lowest type base to the highest type top; one 3D texture 128 x 128 x
    // 32, RHalf: 1 MB (the code keeps Cascades general: cascade c's slices at z c x 32 ..). Stored: exp(-tau / StoreK) (LV1's encoding; a
    // half's normal range from MinStored, tau up to 38.8); the hardware's trilinear read interpolates the stored value, the reader decodes.
    // FILL per voxel: a direct sun march from the voxel centre to z_top (path SunPathM, at most FieldLight.MaxPathM), n = clamp(ceil(path /
    // voxel), 1, FillTapsMax) equal taps of the density entry point at the voxel's footprint.
    // SCHEDULE: SlicesPerFrame (4) of the 32 slices per frame round-robin: a full refresh every 8 frames (Nubis^3's rate); a new lay
    // (window) fills all slices at once. READ: where the window holds q's bilinear footprint, faded over FadeVoxels at its edge (weight w;
    // 1 - w is the caller's cheap path).
    internal sealed class FieldLightVolume
    {
        internal const int Cascades = 1, GridN = 128, GridNz = 32, SlicesPerFrame = 4, FillTapsMax = 16;
        internal const float VoxelM0 = 19.53125f, FarScale = 4f, StoreK = 4f, MinStored = 6.2e-5f, FadeVoxels = 4f;

        internal readonly float ZBaseM, ZTopM;
        internal readonly float SunX, SunY, SunZ;
        // the window origins (chart m) of the cascades: the lower-left corner, a whole number of voxels
        internal readonly float[] OriginX = new float[Cascades], OriginY = new float[Cascades];

        internal float DzM { get { return (ZTopM - ZBaseM) / GridNz; } }

        // cascade 0's voxel (m; VoxelM0 in the product, other values for the CPU checks)
        internal readonly float Voxel0M;

        internal float VoxelM(int c)
        {
            return Voxel0M * (float)Math.Pow(FarScale, c);
        }

        // Lays the windows around the chart point (cx, cy): whole voxels, the point in the middle.
        internal FieldLightVolume(float cx, float cy, float zBaseM, float zTopM, float sunX, float sunY, float sunZ, float voxel0M = VoxelM0)
        {
            Voxel0M = voxel0M;
            ZBaseM = zBaseM;
            ZTopM = zTopM;
            SunX = sunX;
            SunY = sunY;
            SunZ = sunZ;
            for (int c = 0; c < Cascades; c++)
            {
                float v = VoxelM(c);
                OriginX[c] = ((float)Math.Floor(cx / v) - GridN / 2) * v;
                OriginY[c] = ((float)Math.Floor(cy / v) - GridN / 2) * v;
            }
        }

        internal static float Encode(float tau)
        {
            return Math.Max((float)Math.Exp(-tau / StoreK), MinStored);
        }

        internal static float Decode(float v)
        {
            return -StoreK * (float)Math.Log(Math.Max(v, MinStored));
        }

        internal void VoxelCentre(int c, int i, int j, int k, out float x, out float y, out float z)
        {
            float v = VoxelM(c);
            x = OriginX[c] + (i + 0.5f) * v;
            y = OriginY[c] + (j + 0.5f) * v;
            z = ZBaseM + (k + 0.5f) * DzM;
        }

        // The fill of one voxel (the LightFill kernel): the sun's optical depth from the centre to z_top.
        internal float FillTau(int c, int i, int j, int k, FieldLight.Extinction ext)
        {
            float x, y, z;
            VoxelCentre(c, i, j, k, out x, out y, out z);
            return DirectTau(ext, x, y, z, VoxelM(c));
        }

        // The direct march of the fill from any point (also the CPU check's "direct sun march at the read point").
        internal float DirectTau(FieldLight.Extinction ext, float x, float y, float z, float footM)
        {
            float path = FieldLight.SunPathM(ZTopM, z, SunZ);
            if (!(path > 0f)) return 0f;
            int n = Math.Min(FillTapsMax, Math.Max(1, (int)Math.Ceiling(path / footM)));
            float len = path / n, tau = 0f;
            for (int t = 0; t < n; t++)
            {
                float m = (t + 0.5f) * len;
                tau += ext(x + SunX * m, y + SunY * m, z + SunZ * m, footM) * len;
            }
            return tau;
        }

        // This frame's slices (global index g = c x GridNz + k): SlicesPerFrame consecutive ones from frame x SlicesPerFrame (mod 64).
        internal static int FirstSlice(int frame)
        {
            return (int)(((long)frame * SlicesPerFrame) % (Cascades * GridNz));
        }

        // The weight a cascade's window has at (x, y): saturate(distance of the bilinear footprint to the edge / FadeVoxels).
        internal float WindowWeight(int c, float x, float y)
        {
            float v = VoxelM(c);
            float gx = (x - OriginX[c]) / v - 0.5f, gy = (y - OriginY[c]) / v - 0.5f;
            float d = Math.Min(Math.Min(gx, GridN - 1f - gx), Math.Min(gy, GridN - 1f - gy));
            return Math.Max(0f, Math.Min(1f, d / FadeVoxels));
        }

        // Trilinear read of the stored value in cascade c (clamp addressing, slice centres), decoded. stored(c, i, j, k) is the texel.
        internal float ReadCascade(int c, float x, float y, float z, Func<int, int, int, int, float> stored)
        {
            float v = VoxelM(c);
            float gx = Math.Max(0f, Math.Min(GridN - 1f, (x - OriginX[c]) / v - 0.5f));
            float gy = Math.Max(0f, Math.Min(GridN - 1f, (y - OriginY[c]) / v - 0.5f));
            float gz = Math.Max(0f, Math.Min(GridNz - 1f, (z - ZBaseM) / DzM - 0.5f));
            int i0 = Math.Min((int)gx, GridN - 2), j0 = Math.Min((int)gy, GridN - 2), k0 = Math.Min((int)gz, GridNz - 2);
            float fx = gx - i0, fy = gy - j0, fz = gz - k0;
            float s = 0f;
            for (int dk = 0; dk < 2; dk++)
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                float wgt = (di == 0 ? 1f - fx : fx) * (dj == 0 ? 1f - fy : fy) * (dk == 0 ? 1f - fz : fz);
                if (wgt > 0f) s += wgt * stored(c, i0 + di, j0 + dj, k0 + dk);
            }
            return Decode(s);
        }

        // The volume's optical depth at q and its weight w (0 .. 1; 1 - w is the caller's fallback). Above z_top: 0 with w = 1.
        internal float Read(float x, float y, float z, Func<int, int, int, int, float> stored, out float w)
        {
            w = 0f;
            if (z >= ZTopM)
            {
                w = 1f;
                return 0f;
            }
            float sum = 0f;
            for (int c = 0; c < Cascades && w < 1f; c++)
            {
                float wc = WindowWeight(c, x, y);
                if (!(wc > 0f)) continue;
                float take = (1f - w) * wc;
                sum += take * ReadCascade(c, x, y, z, stored);
                w += take;
            }
            return w > 0f ? sum / w : 0f;
        }
    }
}
