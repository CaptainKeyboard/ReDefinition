using System;
using ReDefinition.Atmospheres.DensityField.Stub;

namespace ReDefinition.Atmospheres.DensityField
{
    // FS19 (1) THE REDUCED ADVECTION PHASES of one type (D8, P10-v4 2.5 "No raw UT, no UT x wind on the GPU", per-octave modulo reduction in
    // double; FS-FLOW-READINESS gap 1). The band displacement D (m, east / north; today wind x UT, P16's Advect() later) is never formed in
    // float. Every read of the field is a linear map of the advected position, X = A (q - D) + b, A the read's rotation and scale; each
    // read's pattern is periodic, so A D is reduced in DOUBLE modulo that read's own period lattice and only the small remainder reaches the
    // twin and the GPU (CloudFieldDome.cginc _FsAdv, FS_ADV_ROWS rows per type, the same floats):
    //   - a TEXTURE read (repeat sampler, period 1 in uv): its phase A D mod 1 (centred, |phase| <= 1/2);
    //   - a STOCHASTIC-TILING lattice (simplex lattice, hashed vertices): A D = cell T(k) + delta, k the integer skewed cell shift, delta the
    //     remainder (|delta| about one cell); the read uses X - delta for the lattice geometry and the vertex index (i, j) - k for the hash,
    //     wrapped to AdvCells (2^16) per axis, centred (FsAdvCell): the hash is periodic with 2^16 cells and unchanged for |i|, |j| < 2^15,
    //     so the picture at D = 0 is bitwise the FS18 one; the tiled billow read's vertex-relative texture coordinate X - delta - V(i, j)
    //     equals X - D - V(i - k, j - k) (V linear), so no large value enters it either;
    //   - the stub map's warp channel (FieldWeatherMap, periodic since FS19 with the map's own period, read with a repeat sampler): the
    //     displacement mod the map period.
    // Reads: the footprint lattice and texture, the modulation texture (base lump, local threshold), billow octaves 0-2 (tiled + plain), octave
    // 3 (plain), the turret (tiled + plain), the warp. The cover is read at the CURRENT position (P10 2.5), never displaced.
    // Exactness: at D = 0 every phase is 0 and every read is bitwise the FS18 read. For D != 0 the reads equal the unreduced ones up to float
    // rounding of small numbers; the reduction uses the very floats the GPU gets (periods, grid, footprint scale and rotation); the billow
    // rotations use the double angle, so octaves drift against each other by |D| x ~1e-7 (a realisation change at 3e-6 m/s, no jump).
    internal sealed class FieldAdvectPhase
    {
        // the reads with a lattice or a plain phase: billow octaves 0..3, the turret (index DensityFieldSlice.BillowOctaves)
        internal const int BillowReads = DensityFieldSlice.BillowOctaves + 1;
        // the vertex hash period in cells per lattice axis (FsAdvCell)
        internal const int AdvCells = 65536, AdvCellsHalf = 32768;

        // footprint lattice: remainder (m, field frame) and cell shift; texture phase (uv); modulation texture phase (uv)
        internal float FootDx, FootDy, FootKi, FootKj, FootTu, FootTv, ModU, ModV;
        // the warp read's offset (m, map frame)
        internal float WarpX, WarpY;
        // per billow read: lattice remainder (read units), cell shift, plain phase (read units)
        internal readonly float[] BDu = new float[BillowReads], BDv = new float[BillowReads], BKi = new float[BillowReads], BKj = new float[BillowReads];
        internal readonly float[] BPu = new float[BillowReads], BPv = new float[BillowReads];
        // the displacement it was reduced from (double, m)
        internal double De, Dn;

        // The hash index of lattice vertex i under the cell shift k (twin of the shader's FsAdvCell): (i - k) wrapped to [-2^15, 2^15).
        internal static int Cell(int i, float k)
        {
            int c = i - (int)k;
            return ((c + AdvCellsHalf) & (AdvCells - 1)) - AdvCellsHalf;
        }

        internal static double Centred(double a)
        {
            return a - Math.Round(a);
        }

        // A D (in lattice units) -> the skewed cell shift k (mod AdvCells) and the remainder (lattice units).
        internal static void LatticeSplit(double lu, double lv, out float du, out float dv, out float ki, out float kj)
        {
            const double F2 = 0.36602540378443865, G2 = 0.21132486540518713;
            double s = (lu + lv) * F2;
            double kx = Math.Round(lu + s), ky = Math.Round(lv + s);
            double t = (kx + ky) * G2;
            du = (float)(lu - (kx - t));
            dv = (float)(lv - (ky - t));
            ki = (float)Mod(kx, AdvCells);
            kj = (float)Mod(ky, AdvCells);
        }

        private static double Mod(double a, double n)
        {
            double r = a - n * Math.Floor(a / n);
            return r >= n ? r - n : r;
        }

        // Reduce the displacement (de, dn) (m) for type t of field f. mapPeriodM: the warp channel's period (the stub map's size; 0 = no warp).
        internal void Reduce(DensityFieldSlice f, FieldType t, double de, double dn, double mapPeriodM)
        {
            De = de;
            Dn = dn;
            // the footprint frame: p_f = R(RotF) q FootScale + offset; cos / sin are the very floats of the twin's Rotate and the GPU's
            // _FsFootLevelRot.zw (one helper, DensityFieldSlice.RotCosSin; FS19 review (3)), widened to double for the reduction
            float cf, sf;
            DensityFieldSlice.RotCosSin(DensityFieldSlice.RotFDeg, out cf, out sf);
            double c = cf, s = sf, fs = t.FootScale;
            double fx = (c * de - s * dn) * fs, fy = (s * de + c * dn) * fs;
            FootprintField foot = f.Foot;
            if (foot != null)
            {
                double grid = foot.GridM;
                float du, dv;
                LatticeSplit(fx / grid, fy / grid, out du, out dv, out FootKi, out FootKj);
                FootDx = (float)(du * grid);
                FootDy = (float)(dv * grid);
                double invP = 1f / foot.PeriodM;
                FootTu = (float)Centred(fx * invP);
                FootTv = (float)Centred(fy * invP);
                if (foot.ModPeriodM > 0f)
                {
                    double invM = 1f / foot.ModPeriodM;
                    ModU = (float)Centred(fx * invM);
                    ModV = (float)Centred(fy * invM);
                }
                else
                {
                    // FS19 review (5): no modulation texture, no phase (no stale value of an earlier field state)
                    ModU = 0f;
                    ModV = 0f;
                }
            }
            else
            {
                FootDx = FootDy = FootKi = FootKj = FootTu = FootTv = ModU = ModV = 0f;
            }
            if (mapPeriodM > 0.0)
            {
                WarpX = (float)(de - mapPeriodM * Math.Round(de / mapPeriodM));
                WarpY = (float)(dn - mapPeriodM * Math.Round(dn / mapPeriodM));
            }
            else
            {
                // FS19 review (5): a non-periodic warp is read undisplaced (DensityFieldSlice logs it when the field moves)
                WarpX = 0f;
                WarpY = 0f;
            }
            for (int r = 0; r < BillowReads; r++)
            {
                bool turret = r == DensityFieldSlice.BillowOctaves;
                float per = turret ? t.BillowPeriodM * DensityFieldSlice.TurretPeriodScale : t.BillowPeriodM * DensityFieldSlice.BillowScale[r];
                double deg = turret ? DensityFieldSlice.TurretRotDeg : DensityFieldSlice.BillowRotDeg[r];
                double ra = deg * Math.PI / 180.0, rc = Math.Cos(ra), rs = Math.Sin(ra);
                double u = per > 0f ? (rc * de - rs * dn) / per : 0.0, v = per > 0f ? (rs * de + rc * dn) / per : 0.0;
                BPu[r] = (float)Centred(u);
                BPv[r] = (float)Centred(v);
                float du, dv;
                LatticeSplit(u / BillowVolume.GridTiles, v / BillowVolume.GridTiles, out du, out dv, out BKi[r], out BKj[r]);
                BDu[r] = du * BillowVolume.GridTiles;
                BDv[r] = dv * BillowVolume.GridTiles;
            }
        }

        // The rows of the GPU's _FsAdv for this type (FS_ADV_ROWS float4 = 44 floats, layout in CloudDensityField.cginc).
        internal const int Rows = 11;

        internal void Pack(float[] o, int at)
        {
            Array.Clear(o, at, Rows * 4);
            o[at + 0] = FootDx;
            o[at + 1] = FootDy;
            o[at + 2] = FootKi;
            o[at + 3] = FootKj;
            o[at + 4] = FootTu;
            o[at + 5] = FootTv;
            o[at + 6] = ModU;
            o[at + 7] = ModV;
            o[at + 8] = WarpX;
            o[at + 9] = WarpY;
            for (int r = 0; r < BillowReads; r++)
            {
                int k = at + 4 * (3 + r);
                o[k] = BDu[r];
                o[k + 1] = BDv[r];
                o[k + 2] = BKi[r];
                o[k + 3] = BKj[r];
                o[at + 32 + 2 * r] = BPu[r];
                o[at + 33 + 2 * r] = BPv[r];
            }
        }
    }
}
