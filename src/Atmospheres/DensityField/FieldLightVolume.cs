using System;

namespace ReDefinition.Atmospheres.DensityField
{
    // CASCADED LIGHT VOLUME: per voxel the optical depth along the light direction l (FieldLight.Direction) UP to the volume's top z_top and
    // DOWN to its base z_base, filled from the field. CPU twin of the LightFill kernel (ReDefinitionAtmospheresFieldMarch.compute) and
    // FieldLvRead / FieldLvLevel (CloudFieldLight.cginc). Our own design after our 11-21 LV1 (commit b321e9df: LightVolume.cs,
    // ReDefinitionAtmospheresCloudLight.cginc) and the technique of Schneider 2023 (Nubis^3, PDF p. 151: voxels of summed density refreshed
    // every 8 frames, long-distance shadows); the nested camera-centred windows of growing voxel size follow the clipmap idea (Tanner,
    // Migdal and Jones 1998) and cascaded shadow maps (Engel 2006); see the credits.
    // LAYOUT: Cascades cascades c = 0 .. 5 of GridN x GridN x GridNz voxels, voxel VoxelOf(c) = VoxelM0 4^c horizontally (windows of 2.5,
    //   10, 40, 160, 640, 2560 km), all over [z_base, z_top] (the whole vertical range in which the field can hold cloud, ShellRange), in the
    //   field's chart frame (x east, y north, z altitude), each window about the same centre (the camera's chart point), snapped to its own
    //   voxels. ONE 3D texture RGHalf of GridN x GridN x (GridNz Cascades) (cascade c in slices [GridNz c, GridNz (c + 1)), 12 MB). Stored:
    //   (exp(-up / StoreK), exp(-down / StoreK)) (a half's normal range from MinStored: tau up to 38.8); the hardware's trilinear read
    //   interpolates the stored values within one cascade, the reader decodes. Interpolating the encoded value biases the read toward the
    //   smaller optical depth across a shadow edge (between tau 0 and 20: 2.75 at the midpoint instead of 10).
    // FILL per voxel: two marches from the voxel centre along +l (to z_top) and -l (to z_base): n = clamp(ceil(path / voxel), 1, FillTapsMax)
    //   equal taps of the density entry point, each at the footprint max(voxel, len / 2) (a tap stands for its whole length).
    // SCHEDULE: SlicesPerFrame (4) of the GridNz (32) slices of a cascade per fill round-robin; c0 - c2 fill in every frame (every slice
    //   once in 8 frames), c3 - c5 in every 2nd / 4th / 8th frame, staggered (FS9 (5a), FirstSlice(c, frame)); a new lay fills all slices
    //   at once.
    // READ (Level, Read): the cascade LEVEL lambda at a point for a footprint w is max(lambda_pos, lambda_foot):
    //   lambda_pos = c + (1 - w_c) for the finest cascade c whose window weight w_c > 0 (w_c = saturate(distance of the bilinear footprint
    //     to c's edge / FadeVoxels)); Cascades outside every window;
    //   lambda_foot = max(0, log4(w / VoxelM0)) (no cascade finer than the footprint);
    //   the read is (1 - f) R(c0) + f R(c0 + 1), c0 = floor(lambda), f = lambda - c0, R(Cascades) = 0: continuous in the point and in w,
    //   no window edge (each cascade fades into the next coarser one, which holds the point in its core).
    internal sealed class FieldLightVolume
    {
        internal const int GridN = 128, GridNz = 32, Cascades = 6, SlicesPerFrame = 4, FillTapsMax = 16;
        internal const float CascadeRatio = 4f, StoreK = 4f, MinStored = 6.2e-5f, FadeVoxels = 4f;
        // FS13 (1) THE LIGHT'S LENGTHS BY THE CLOUD SCALE (FS12-REPORT 4.3): the finest voxel resolves the clouds' lobes and self-shadow, whose
        // size follows the cloud heights (the billow period comes from the dome height, H-geo), so it is a REFERENCE length / s_v: VoxelDesignM
        // (FS7-FS12's 19.53125 m) at the s_v it was chosen at (3.0), i.e. 58.59375 reference m, / the product's s_v (ScaleSheet.ProductVariant;
        // the host uploads it as _FsLvGrid.x). At s_v 3.5: 16.74 m. The knob fields of other sheets keep the product's light lengths (named).
        internal const float VoxelDesignM = 19.53125f, VoxelDesignSv = 3f;
        // the home body's s_v from its I6 record (BodyWeather.DefaultSv, D-MOD-1 G4; same value as before)
        internal static readonly float VoxelM0 = (float)(VoxelDesignM * VoxelDesignSv / ReDefinition.Atmospheres.BodyParameters.BodyWeather.DefaultSv);

        internal readonly float ZBaseM, ZTopM;
        // the light direction (FieldLight.Direction of the sun)
        internal readonly float LightX, LightY, LightZ;
        // per cascade the window's origin (chart m): the lower-left corner, a whole number of the cascade's voxels
        internal readonly float[] OriginX = new float[Cascades], OriginY = new float[Cascades];

        internal float DzM { get { return (ZTopM - ZBaseM) / GridNz; } }

        // FS12 review (2) MEASUREMENT: the window fade in voxels for the CPU pictures (NaN = FadeVoxels, the product's)
        internal static float FadeOverride = float.NaN;

        // The voxel of cascade c (m): VoxelM0 4^c (exact in float).
        internal static float VoxelOf(int c)
        {
            float v = VoxelM0;
            for (int i = 0; i < c; i++) v *= CascadeRatio;
            return v;
        }

        // The voxel at a fractional level (m): VoxelM0 CascadeRatio^lambda.
        internal static float VoxelAt(float level)
        {
            return VoxelM0 * (float)Math.Pow(2.0, Log2Ratio * level);
        }

        internal static readonly float Log2Ratio = (float)(Math.Log(CascadeRatio) / Math.Log(2.0));

        // The vertical range in which the field can hold cloud: from the lowest lowered base (BaseM - LumpClamp BaseLumpM) to the highest
        // top, each widened by half the type's band (DensityFieldSlice.ShareN6's layer test at delta 0).
        internal static void ShellRange(DensityFieldSlice f, out float zBaseM, out float zTopM)
        {
            zBaseM = float.MaxValue;
            zTopM = float.MinValue;
            foreach (FieldType t in f.Types)
            {
                // S0 P17 / P20 R3: in the vertical map's frame (the cover-weighted offset) each type's slab moves by delta_t - the frame
                // offset (its range where the type holds cloud; 0 for the stub, whose types share one offset)
                float lo = f.Vertical != null ? f.Vertical.FrameLoM(t.Index) : 0f;
                float hi = f.Vertical != null ? f.Vertical.FrameHiM(t.Index) : 0f;
                zBaseM = Math.Min(zBaseM, t.BaseM - DensityFieldSlice.LumpClamp * t.BaseLumpM - 0.5f * t.BandM + lo);
                zTopM = Math.Max(zTopM, t.TopM + 0.5f * t.BandM + hi);
            }
        }

        // S0 P17 THE VOLUME'S VERTICAL FRAME: with a vertical map (DensityFieldSlice.Vertical, set by whoever fills on the CPU; the GPU reads
        // the chains) the slices stand in the frame z_v = Inverse(z) - the cover-weighted type offset (FieldVerticalMap.FrameZ; S0 P20 R3: type
        // 0's delta_0 before), so the volume follows the terrain-following, base-shifted layer that holds the cloud; null: the flat frame.
        internal Terrain.FieldVerticalMap Vertical;

        // footM: the frame's footprint on the chains (FieldVerticalMap.FrameZ; 0 the level-0 read)
        internal float FrameZ(float x, float y, float z, float footM = 0f)
        {
            return Vertical == null ? z : Vertical.FrameZ(x, y, z, footM);
        }

        internal float RealZ(float x, float y, float zv, float footM = 0f)
        {
            return Vertical == null ? zv : Vertical.RealZ(x, y, zv, footM);
        }

        // the volume's top and base as real heights above (x, y) (in the frame at footprint footM)
        internal float TopRealM(float x, float y, float footM = 0f)
        {
            return RealZ(x, y, ZTopM, footM);
        }

        internal float BaseRealM(float x, float y, float footM = 0f)
        {
            return RealZ(x, y, ZBaseM, footM);
        }

        // GF-BLOCKS (D-GF-51; k20b 20261220-180602 gf4.map_300km: grey blocks with stepped hard edges over land in the far level) THE COLUMN'S
        // STORED FRAME (twin: the LightFill kernel's write of _FsLvFrameOut, FieldLightFillBody; the read FieldLvFrame). A coarse cascade laid
        // each column in the frame read at LEVEL 0 at its voxel centre (one point of the level-0 terrain and offsets standing for a voxel of up
        // to 17 km) and every read between voxels took the level-0 frame at its own point: a far sample landed slices away from the height its
        // column was laid for (|frame(q) - frame(voxel centre)| p90 c3 50 m, c4 147 m, c5 273 - 587 m at 8.3 m slices), lit or shadowed per
        // voxel. Now the column of cascade c is laid in the frame at its fill footprint (FillFootM, smooth at the voxel's scale), the fill stores
        // that frame (h_eff, Delta, offset) at FrameRes x FrameRes points of each column, and a read takes it with ONE bilinear fetch (the first
        // fix read the frame at q at the fill footprint: three chain fetches per cascade read, ~0.4 ms in the polar overcast pose, D-GF-51).
        // Cascades c >= StoredFrameFrom only: c0 - c2 (fill footprint <= 268 m, the chains' level 0) lay and read in the level-0 frame as
        // before (the read's one chain frame read at q is cheaper there than the stored fetch: timing pair 20261221 flight_20km, D-GF-51).
        internal const int StoredFrameFrom = 3;

        // the footprint of the frame cascade c lays its columns in: its fill footprint from StoredFrameFrom on, else 0 (level 0)
        internal float LayFootM(int c, float x, float y)
        {
            return c < StoredFrameFrom ? 0f : FillFootM(c, x, y);
        }

        internal void ColumnFrame(int c, int i, int j, out float hEff, out float dReal, out float off)
        {
            float v = VoxelOf(c);
            FrameAt(c, OriginX[c] + (i + 0.5f) * v, OriginY[c] + (j + 0.5f) * v, out hEff, out dReal, out off);
        }

        // the frame of cascade c at (x, y): at its lay footprint there
        internal void FrameAt(int c, float x, float y, out float hEff, out float dReal, out float off)
        {
            if (Vertical == null)
            {
                hEff = dReal = off = 0f;
                return;
            }
            // GF-ORBIT2 check F1 (D-GF-58 F1): the fill's frame keeps lambda_8 like its density reads (GPU: g_fsLightQuery around
            // FieldLightFillBody's FieldFrameAtFoot calls); the stored frames (FrameSample) follow
            bool keep = DensityFieldSlice.FillQuery;
            DensityFieldSlice.FillQuery = true;
            try
            {
                Vertical.Frame(x, y, LayFootM(c, x, y), out hEff, out dReal, out off);
            }
            finally
            {
                DensityFieldSlice.FillQuery = keep;
            }
        }

        // the stored frames' samples per voxel and axis (twin CloudFieldLight.cginc FS_LV_FRAME_RES; _FsLvFrame GridN FrameRes texels a side,
        // sample (m, n) of cascade c at Origin + (m + 1/2) voxel / FrameRes, each the frame at its own point and fill footprint). Measured
        // (GfBlocksLightFrameTests, home raster, land points, p90 against the frame at q itself, the first fix's read that removed the blocks
        // in k20b 20261220-203639): 1 sample a voxel c3 / c4 / c5 0.95 / 9.8 / 18.0 m, 2: 0.05 / 1.3 / 5.0 m, 3: 0.02 / 0.49 / 1.8 m, 4:
        // 0.01 / 0.18 / 0.66 m at 8.3 m slices; against the voxel centre's lay (the gf-blocks bar, 2 slices) c5 2: 18.4 m (misses), 3: 13.0 m
        // (the first fix: 7.1 m). 3: odd, so the middle sample is the column centre (the read there lands exactly on the laid slice); 7 MB a
        // volume (cascades 3 - 5), 9 frames per column once per refresh cycle (the fill of slice 0).
        internal const int FrameRes = 3;

        // sample (m, n) of cascade c (c >= StoredFrameFrom; GPU slice c - StoredFrameFrom)
        internal void FrameSample(int c, int m, int n, out float hEff, out float dReal, out float off)
        {
            float s = VoxelOf(c) / FrameRes;
            FrameAt(c, OriginX[c] + (m + 0.5f) * s, OriginY[c] + (n + 0.5f) * s, out hEff, out dReal, out off);
        }

        // FS12 (3) THE WINDOWS' CENTRE FOR A VIEW. A camera at or below the volume's top (ground, near and in-layer views): its own chart
        // point (FS8 - FS11's rule, unchanged; the nearest cloud is about the camera). A camera above it (flight, orbit): the MIDPOINT (chart)
        // between the NEAREST VISIBLE LAYER POINT (the nearest hit of the frame's nine rays, corners, edge centres and centre, with the sphere
        // at the volume's mid height zMidM: where the view's footprints are smallest) and the LOOK-AT POINT (the centre ray's hit), so the
        // visible layer between them lies inside one window and no window edge crosses the frame's middle; the nearest point alone where the
        // centre ray misses the layer; the camera's own chart point where no ray hits. Before (FS11) every view used the camera's chart point:
        // at orbit_slant / limb the visible clouds lay 100 - 300 km from the sub-camera point, in the 5 - 20 km voxels of cascades 4 / 5 or on a
        // window's edge (FS12-REPORT 1 (3): the squared cu_high patch); the nearest point alone left the c3 window's edge across the patch
        // (FS12 CPU picture f3_slant_laycentre). The host (FieldScene.LayLight) and the CPU pictures (Fs12Explore) call this one function.
        // S0 P17 (P17-CHECK C7): with the field's vertical map the camera is compared with the REAL volume top above its chart point
        // (zTopM is the volume frame's top); the layer hits stay on the flat zMidM sphere (a window-centre heuristic).
        internal static void LayCentre(CloudRender.MarchCamera cam, CloudRender.PlaceFrame place, float zTopM, float zMidM, out float cx, out float cy,
            Terrain.FieldVerticalMap vertical = null)
        {
            double x, y, z;
            place.Chart(cam.Position, out x, out y, out z);
            cx = (float)x;
            cy = (float)y;
            float top = vertical == null ? zTopM : vertical.RealZ(cx, cy, zTopM);
            if (!(z > top)) return;
            double r = place.RadiusM + zMidM, best = double.MaxValue, nx = x, ny = y, mx = 0.0, my = 0.0;
            bool any = false, mid = false;
            for (int j = 0; j < 3; j++)
            for (int i = 0; i < 3; i++)
            {
                CloudRender.Double3 d = cam.Ray(0.5 * i * cam.Width, 0.5 * j * cam.Height);
                double b = CloudRender.Double3.Dot(cam.Position, d), c = CloudRender.Double3.Dot(cam.Position, cam.Position) - r * r, disc = b * b - c;
                if (disc < 0.0) continue;
                double t = -b - Math.Sqrt(disc);
                if (!(t > 0.0)) continue;
                place.Chart(cam.Position + d * t, out x, out y, out z);
                if (i == 1 && j == 1)
                {
                    mid = true;
                    mx = x;
                    my = y;
                }
                if (t < best)
                {
                    best = t;
                    any = true;
                    nx = x;
                    ny = y;
                }
            }
            if (!any) return;
            cx = (float)(mid ? 0.5 * (nx + mx) : nx);
            cy = (float)(mid ? 0.5 * (ny + my) : ny);
        }

        // Lays every cascade's window around the chart point (cx, cy): whole voxels, the point in the middle; (sx, sy, sz) the sun.
        internal FieldLightVolume(float cx, float cy, float zBaseM, float zTopM, float sx, float sy, float sz)
        {
            ZBaseM = zBaseM;
            ZTopM = zTopM;
            FieldLight.Direction(sx, sy, sz, out LightX, out LightY, out LightZ);
            CameraX = cx;
            CameraY = cy;
            for (int c = 0; c < Cascades; c++)
            {
                float v = VoxelOf(c);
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
            float v = VoxelOf(c);
            x = OriginX[c] + (i + 0.5f) * v;
            y = OriginY[c] + (j + 0.5f) * v;
            // P17: the slice's real height above (x, y); GF-BLOCKS: in the column's frame (ColumnFrame, at LayFootM)
            // GF-ORBIT2 check F1: under FillQuery (lambda_8, the GPU fill's frame read)
            bool keep = DensityFieldSlice.FillQuery;
            DensityFieldSlice.FillQuery = true;
            try
            {
                z = RealZ(x, y, ZBaseM + (k + 0.5f) * DzM, LayFootM(c, x, y));
            }
            finally
            {
                DensityFieldSlice.FillQuery = keep;
            }
        }

        // The fill of one voxel of cascade c (the LightFill kernel): the optical depths up and down from the centre.
        internal void FillTau(int c, int i, int j, int k, FieldLight.Extinction ext, out float up, out float down)
        {
            float x, y, z;
            VoxelCentre(c, i, j, k, out x, out y, out z);
            DirectTau(ext, x, y, z, FillFootM(c, x, y), out up, out down, LayFootM(c, x, y));
        }

        // The fill's marches from any point (also the CPU checks' "direct march at the read point"). The tap length is at most the voxel and
        // at most FillSlices slices of the volume along l (DzM FillSlices / mu0): the vertical structure (cloud tops, bases) is resolved at
        // every cascade (FS8: with the voxel alone a coarse cascade took one tap over the whole path and smeared the deck's top upward).
        // frameFootM: the footprint of the frame of the top and base (GF-BLOCKS: the fill passes the column's LayFootM; < 0: footM, the
        // LightProbe's FieldLvFillTau)
        internal void DirectTau(FieldLight.Extinction ext, float x, float y, float z, float footM, out float up, out float down, float frameFootM = -1f)
        {
            float stepM = Math.Min(footM, FillSlices * DzM / FieldLight.Mu0(LightZ));
            float fm = frameFootM < 0f ? footM : frameFootM;
            // FS15 (1): the fill reads without the far soft mean (DensityFieldSlice.FillQuery)
            bool keep = DensityFieldSlice.FillQuery;
            DensityFieldSlice.FillQuery = true;
            try
            {
                // GF-BLOCKS: the top and base in the column's frame
                up = March(ext, x, y, z, LightX, LightY, LightZ, FieldLight.PathUpM(TopRealM(x, y, fm), z, LightZ), footM, stepM);
                down = March(ext, x, y, z, -LightX, -LightY, -LightZ, FieldLight.PathDownM(BaseRealM(x, y, fm), z, LightZ), footM, stepM);
            }
            finally
            {
                DensityFieldSlice.FillQuery = keep;
            }
        }

        // FS13 (b) THE COLUMN'S UNION COVER (twin CloudFieldLight.cginc FieldLvFillTau's third channel): the fill's own taps (both marches)
        // as covers c_vol, their largest saturate(c): the share of the voxel's footprint whose column along l holds cloud (a lower bound of
        // the union; one Cu layer: the body's projected cover). SunTau divides the column's optical depth by it (the in-cloud column).
        internal void FillTau(int c, int i, int j, int k, FieldLight.Cover cover, out float up, out float down, out float union)
        {
            float x, y, z;
            VoxelCentre(c, i, j, k, out x, out y, out z);
            // (FS14 phase F (1): a box mean of the finer cascade's fills was built and REMOVED (coordinator 12-08): the read jump at the
            // window edge was the same with and without it (0.045 / 0.099 on two fields), at x1.74 fill taps, ~+0.23 ms; FS14-REPORT F1)
            DirectTau(cover, x, y, z, FillFootM(c, x, y), out up, out down, out union, LayFootM(c, x, y));
        }

        // FS14 phase E (2) THE CASCADE HANDOVER (twin ReDefinitionAtmospheresFieldMarchBody.cginc FieldLightFillBody / CloudFieldLight.cginc
        // FieldLvFillFoot): cascade c >= 1 fills with the finer cascade's query footprint inside the finer window and blends to its own over
        // HandoverVoxels of its voxels outside it (geometric in the footprint: VoxelOf(c - 1) x CascadeRatio^t, t = saturate(Chebyshev distance
        // outside the finer window / (HandoverVoxels VoxelOf(c)))). Measured (FS14 phase D): inside a tall cloud c0's footprint-16.7 m depth
        // was 34 and c1's footprint-67 m depth 17 at the same point: the read jumped at c0's window edge (0.082 against 0.02); with the
        // handover c1 holds c0's definition where c0 fades out and changes to its own only over ~0.5 km.
        internal const float HandoverVoxels = 8f;

        internal float FillFootM(int c, float x, float y)
        {
            float v = VoxelOf(c);
            if (c < 1) return v;
            float vc = VoxelOf(c - 1), ext = GridN * vc;
            float dx = Math.Max(Math.Max(OriginX[c - 1] - x, x - (OriginX[c - 1] + ext)), 0f);
            float dy = Math.Max(Math.Max(OriginY[c - 1] - y, y - (OriginY[c - 1] + ext)), 0f);
            float t = Math.Max(0f, Math.Min(1f, Math.Max(dx, dy) / (HandoverVoxels * v)));
            return vc * (float)Math.Pow(CascadeRatio, t);
        }

        internal void DirectTau(FieldLight.Cover cover, float x, float y, float z, float footM, out float up, out float down, out float union,
            float frameFootM = -1f)
        {
            float stepM = Math.Min(footM, FillSlices * DzM / FieldLight.Mu0(LightZ));
            float fm = frameFootM < 0f ? footM : frameFootM;
            float uu, ud;
            // FS15 (1): the fill reads without the far soft mean (DensityFieldSlice.FillQuery)
            bool keep = DensityFieldSlice.FillQuery;
            DensityFieldSlice.FillQuery = true;
            try
            {
                up = MarchUnion(cover, x, y, z, LightX, LightY, LightZ, FieldLight.PathUpM(TopRealM(x, y, fm), z, LightZ), footM, stepM, out uu);
                down = MarchUnion(cover, x, y, z, -LightX, -LightY, -LightZ, FieldLight.PathDownM(BaseRealM(x, y, fm), z, LightZ), footM, stepM,
                    out ud);
            }
            finally
            {
                DensityFieldSlice.FillQuery = keep;
            }
            union = Math.Max(uu, ud);
        }

        // March's taps with the cover query: tau = sum c k len, union = max saturate(c) (c k NaN: 0, the cover's guard).
        internal static float MarchUnion(FieldLight.Cover cover, float x, float y, float z, float dx, float dy, float dz, float path, float footM,
            float stepM, out float union)
        {
            union = 0f;
            if (!(path > 0f)) return 0f;
            int n = Math.Min(FillTapsMax, Math.Max(1, (int)Math.Ceiling(path / (stepM > 0f ? stepM : footM))));
            float len = path / n, tau = 0f, w = Math.Max(footM, 0.5f * len);
            for (int t = 0; t < n; t++)
            {
                float m = (t + 0.5f) * len, k, beta;
                float cv = cover(x + dx * m, y + dy * m, z + dz * m, w, 0f, out k, out beta);
                tau += cv * k * len;
                union = Math.Max(union, Math.Max(0f, Math.Min(1f, cv)));
            }
            return tau;
        }

        // FS13 (b): the stored triple (Encode(up), Encode(down), union) of a voxel (the CPU twin of the fill's texel).
        internal float[] FillStored(int c, int i, int j, int k, FieldLight.Cover cover)
        {
            float up, down, union;
            FillTau(c, i, j, k, cover, out up, out down, out union);
            return new[] { Encode(up), Encode(down), union };
        }

        // the fill tap's longest vertical extent in slices
        internal const float FillSlices = 2f;

        // n = clamp(ceil(path / stepM), 1, FillTapsMax) equal taps at the footprint max(footM, len / 2) (stepM: footM unless given).
        internal static float March(FieldLight.Extinction ext, float x, float y, float z, float dx, float dy, float dz, float path, float footM,
            float stepM = 0f)
        {
            if (!(path > 0f)) return 0f;
            int n = Math.Min(FillTapsMax, Math.Max(1, (int)Math.Ceiling(path / (stepM > 0f ? stepM : footM))));
            float len = path / n, tau = 0f, w = Math.Max(footM, 0.5f * len);
            for (int t = 0; t < n; t++)
            {
                float m = (t + 0.5f) * len;
                tau += ext(x + dx * m, y + dy * m, z + dz * m, w) * len;
            }
            return tau;
        }

        // This frame's first slice: SlicesPerFrame consecutive slices from frame x SlicesPerFrame (mod GridNz) (the full-rate cascades).
        internal static int FirstSlice(int frame)
        {
            return (int)(((long)frame * SlicesPerFrame) % GridNz);
        }

        // FS9 (5a) THE FILL SCHEDULE BY CASCADE: cascades c < FullRateCascades (c0 .. c2) fill SlicesPerFrame slices in every frame (every
        // slice once in GridNz / SlicesPerFrame = 8 frames); a coarse cascade c >= 3 fills SlicesPerFrame slices only in every FillPeriod(c) =
        // 2^(c - 2)-th frame (c3 every 2nd, c4 every 4th, c5 every 8th: every slice once in 16 / 32 / 64 frames), STAGGERED by FillPhase(c) =
        // 2^(c - 3) - 1 (c3 on frames 0 mod 2, c4 on 1 mod 4, c5 on 3 mod 8), so no two coarse cascades fill in one frame (at most four of the
        // six cascades per frame). The voxel function is unchanged (exact): only when a voxel is refreshed changes. Coarse voxels (1.25 - 20
        // km) move far less than a voxel in the 0.03 - 0.13 s (at 60 fps) between their refreshes. A lay fills every slice at once.
        internal const int FullRateCascades = 3;
        // frames until every slice of every cascade is refreshed (c5: 8 refreshes x 8 frames)
        internal const int FullRefreshFrames = GridNz / SlicesPerFrame << (Cascades - 1 - FullRateCascades + 1);

        internal static int FillPeriod(int c)
        {
            return c < FullRateCascades ? 1 : 1 << (c - FullRateCascades + 1);
        }

        internal static int FillPhase(int c)
        {
            return c < FullRateCascades ? 0 : (FillPeriod(c) >> 1) - 1;
        }

        // Cascade c's first slice in this frame, or -1 when the cascade is not filled in this frame (the GPU's _FsLvOrigin[c].w).
        internal static int FirstSlice(int c, int frame)
        {
            int p = FillPeriod(c);
            long u = (long)frame - FillPhase(c);
            if ((u % p + p) % p != 0) return -1;
            long fills = u >= 0 ? u / p : -((-u + p - 1) / p);
            return (int)(((fills * SlicesPerFrame) % GridNz + GridNz) % GridNz);
        }

        // Cascade c's window weight at (x, y): saturate(distance of the bilinear footprint to the edge / FadeVoxels).
        internal float WindowWeight(int c, float x, float y)
        {
            float v = VoxelOf(c);
            float gx = (x - OriginX[c]) / v - 0.5f, gy = (y - OriginY[c]) / v - 0.5f;
            float d = Math.Min(Math.Min(gx, GridN - 1f - gx), Math.Min(gy, GridN - 1f - gy));
            return Math.Max(0f, Math.Min(1f, d / (float.IsNaN(FadeOverride) ? FadeVoxels : FadeOverride)));
        }

        // FS12 review (2) THE LEVEL FLOOR OF A LAY AWAY FROM THE CAMERA: lambda = max(lambda_lay, lambda_foot, min(lambda_cam, lambda_foot +
        // FootLevelOffset)), lambda_cam the window level of windows of the cascades' sizes centred (unsnapped) on the CAMERA's chart point
        // (CameraX / CameraY; within a voxel of the lay's own where LayCentre is the camera point: ground, in-layer and nadir views as before).
        // Without the floor, a lay away from the camera (LayCentre) put 19.5 m light under 5 m footprints in the middle of flight_3km /
        // deck_edge_above / flight_20km while the rest of the frame read 78 m and coarser: a visible square of sharper-lit clouds
        // (FS12-CODE-REVIEW 2a). With it the lay is never finer than the camera's clipmap where that is within 4^FootLevelOffset = 16 footprints
        // (the camera-centred clipmap's own ratio, voxel ~ D / 64 ~ 16 w at a window's edge), so LayCentre only helps where the camera's
        // clipmap is coarser than that (orbit_slant: c4, 34 footprints, at the cu_high). A floor of lambda_foot + 2 alone coarsened orbit_nadir
        // (c3 for c1 / c2; Fs12Explore.ExploreWindowFade, SHEET_9_level_*).
        internal static float FootLevelOffset = 2f;

        // the camera's chart point (the lay about it gives lambda_cam); defaults to the lay centre
        internal float CameraX, CameraY;

        internal static float FootLevel(float w)
        {
            float l = w > 0f ? (float)(Math.Log(w / VoxelM0) / Math.Log(2.0)) / Log2Ratio : 0f;
            return Math.Max(l, 0f);
        }

        // The window level of windows of the cascades' sizes centred on (cx, cy) at (x, y) (the finest window that holds the point, faded). Not
        // snapped to voxels (they hold no data; FS12-CODE-REVIEW-2 note 4: a snapped centre moves the fade band by a voxel step when the
        // camera moves, a pop of up to 0.25 level).
        private float WindowLevel(float x, float y, float cx, float cy)
        {
            for (int c = 0; c < Cascades; c++)
            {
                float v = VoxelOf(c);
                float ox = cx - GridN / 2 * v, oy = cy - GridN / 2 * v;
                float gx = (x - ox) / v - 0.5f, gy = (y - oy) / v - 0.5f;
                float d = Math.Min(Math.Min(gx, GridN - 1f - gx), Math.Min(gy, GridN - 1f - gy));
                float wc = Math.Max(0f, Math.Min(1f, d / (float.IsNaN(FadeOverride) ? FadeVoxels : FadeOverride)));
                if (wc > 0f) return c + (1f - wc);
            }
            return Cascades;
        }

        // The level lambda at (x, y) for the footprint w (see the header and the floor above), in [0, Cascades].
        internal float Level(float x, float y, float w)
        {
            float lp = Cascades;
            for (int c = 0; c < Cascades; c++)
            {
                float wc = WindowWeight(c, x, y);
                if (wc > 0f)
                {
                    lp = c + (1f - wc);
                    break;
                }
            }
            float lf = FootLevel(w);
            float floor = Math.Min(WindowLevel(x, y, CameraX, CameraY), lf + FootLevelOffset);
            return Math.Min(Math.Max(Math.Max(lp, lf), floor), Cascades);
        }

        // GF-BLOCKS: cascade c's frame height of the real height z at (x, y): the stored frame samples (FrameSample) blended bilinearly
        // (clamp addressing; twin FieldLvSample's one fetch of _FsLvFrame), then z_v of that frame.
        internal float StoredFrameZ(int c, float x, float y, float z)
        {
            if (Vertical == null) return z;
            int nf = GridN * FrameRes;
            float v = VoxelOf(c) / FrameRes;
            float gx = Math.Max(0f, Math.Min(nf - 1f, (x - OriginX[c]) / v - 0.5f));
            float gy = Math.Max(0f, Math.Min(nf - 1f, (y - OriginY[c]) / v - 0.5f));
            int i0 = Math.Min((int)gx, nf - 2), j0 = Math.Min((int)gy, nf - 2);
            float fx = gx - i0, fy = gy - j0, sh = 0f, sd = 0f, so = 0f;
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                float wgt = (di == 0 ? 1f - fx : fx) * (dj == 0 ? 1f - fy : fy);
                if (!(wgt > 0f)) continue;
                float h, d, o;
                FrameSample(c, i0 + di, j0 + dj, out h, out d, out o);
                sh += wgt * h;
                sd += wgt * d;
                so += wgt * o;
            }
            return Vertical.FrameZOf(sh, sd, so, z);
        }

        // The frame height a read of cascade c takes (twin FieldLvRead): the level-0 frame at q below StoredFrameFrom (one chain read per
        // read), the stored frames from it on.
        internal float ReadFrameZ(int c, float x, float y, float z)
        {
            return c < StoredFrameFrom ? FrameZ(x, y, z) : StoredFrameZ(c, x, y, z);
        }

        // The frame heights of a read of c0 and c0 + 1 (twin FieldLvRead): c0 + 1 takes c0's where both lay at one footprint at q (the window
        // fade band: c0 + 1 fills with c0's voxel inside c0's window, and c0's fill footprint there is its own voxel), or both read level 0.
        internal void PairFrameZ(int c0, bool second, float x, float y, float z, out float zA, out float zB)
        {
            zA = c0 < Cascades ? ReadFrameZ(c0, x, y, z) : z;
            zB = zA;
            if (!second) return;
            int c1 = c0 + 1;
            if (c1 < StoredFrameFrom) return;
            if (c0 >= StoredFrameFrom)
            {
                float f0 = FillFootM(c0, x, y), f1 = FillFootM(c1, x, y);
                if (Math.Abs(f1 - f0) <= 1e-3f * f1) return;
            }
            zB = StoredFrameZ(c1, x, y, z);
        }

        // Trilinear read of cascade c's stored pair (clamp addressing, slice centres of the cascade), decoded; the slice coordinate in the
        // frame the read takes (ReadFrameZ); above z_top no depth up. stored(c, i, j, k) is the texel (up, down).
        internal void ReadStored(int c, float x, float y, float z, Func<int, int, int, int, float[]> stored, out float up, out float down)
        {
            ReadStoredAt(c, x, y, ReadFrameZ(c, x, y, z), stored, out up, out down);
        }

        // the same at the frame height zv
        private void ReadStoredAt(int c, float x, float y, float zv, Func<int, int, int, int, float[]> stored, out float up, out float down)
        {
            float v = VoxelOf(c);
            float gx = Math.Max(0f, Math.Min(GridN - 1f, (x - OriginX[c]) / v - 0.5f));
            float gy = Math.Max(0f, Math.Min(GridN - 1f, (y - OriginY[c]) / v - 0.5f));
            float gz = Math.Max(0f, Math.Min(GridNz - 1f, (zv - ZBaseM) / DzM - 0.5f));
            int i0 = Math.Min((int)gx, GridN - 2), j0 = Math.Min((int)gy, GridN - 2), k0 = Math.Min((int)gz, GridNz - 2);
            float fx = gx - i0, fy = gy - j0, fz = gz - k0;
            float su = 0f, sd = 0f, sn = 0f;
            for (int dk = 0; dk < 2; dk++)
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                float wgt = (di == 0 ? 1f - fx : fx) * (dj == 0 ? 1f - fy : fy) * (dk == 0 ? 1f - fz : fz);
                if (!(wgt > 0f)) continue;
                float[] s = stored(c, i0 + di, j0 + dj, k0 + dk);
                su += wgt * s[0];
                sd += wgt * s[1];
                sn += wgt * (s.Length > 2 ? s[2] : 1f);
            }
            up = zv >= ZTopM ? 0f : Decode(su);
            down = Decode(sd);
            lastUnion = sn;
        }

        private float lastUnion;

        // FS13 (b) the volume's three channels at q at the level lambda: Read's (up, down) and the column's UNION COVER (the stored third
        // channel, linear, the same blend; 0 beyond the cascades).
        internal void Read(float x, float y, float z, float level, Func<int, int, int, int, float[]> stored, out float up, out float down, out float union,
            out int fetches)
        {
            up = down = union = 0f;
            fetches = 0;
            int c0 = Math.Min((int)Math.Floor(level), Cascades);
            float f = level - c0, zA, zB;
            PairFrameZ(c0, c0 + 1 < Cascades && f > 0f, x, y, z, out zA, out zB);
            if (c0 < Cascades && f < 1f)
            {
                float u, d;
                ReadStoredAt(c0, x, y, zA, stored, out u, out d);
                up += (1f - f) * u;
                down += (1f - f) * d;
                union += (1f - f) * lastUnion;
                fetches++;
            }
            if (c0 + 1 < Cascades && f > 0f)
            {
                float u, d;
                ReadStoredAt(c0 + 1, x, y, zB, stored, out u, out d);
                up += f * u;
                down += f * d;
                union += f * lastUnion;
                fetches++;
            }
        }

        // The volume's optical depths (up, down) at q at the level lambda (Level): (1 - f) R(c0) + f R(c0 + 1), R(Cascades) = 0. Above z_top
        // (per cascade in its stored frame, ReadStored): up 0. fetches: the cascades read (0 .. 2).
        internal void Read(float x, float y, float z, float level, Func<int, int, int, int, float[]> stored, out float up, out float down, out int fetches)
        {
            up = down = 0f;
            fetches = 0;
            int c0 = Math.Min((int)Math.Floor(level), Cascades);
            float f = level - c0, zA, zB;
            PairFrameZ(c0, c0 + 1 < Cascades && f > 0f, x, y, z, out zA, out zB);
            if (c0 < Cascades && f < 1f)
            {
                float u, d;
                ReadStoredAt(c0, x, y, zA, stored, out u, out d);
                up += (1f - f) * u;
                down += (1f - f) * d;
                fetches++;
            }
            if (c0 + 1 < Cascades && f > 0f)
            {
                float u, d;
                ReadStoredAt(c0 + 1, x, y, zB, stored, out u, out d);
                up += f * u;
                down += f * d;
                fetches++;
            }
        }
    }
}
