using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // THE GENERATOR'S TEMPERATURE COLUMN OF A BODY (D-MOD-1 G2; P1-v3 2.3 "I6 carries ... the reference column for cloud physics. Earth-
    // composition bodies: the reference column converted by s_v, anchored at the game's surface temperature"; I6 "column"). The A3 column
    // (ReferenceColumn, anchored per latitude at the game's daily-mean sea-level temperature, SurfaceTemperatureProfile) tabulated on a
    // latitude x reference-height grid, so the CPU double reference, its float twins and the GPU (_RdfColumn, _RdfColumnAxes,
    // RdfTraceCommon.cginc) read the SAME numbers with the same bilinear rule. Replaces the Earth zonal stand-in of RdfReference (T_s = 300 -
    // 45 sin^2(lat), 6.5 K/km, 1013.25 hPa barometric), which ignored the body's air. Heights are reference-equivalent metres above sea level
    // (body = / s_v).
    // THE ROWS FOLLOW A3's OWN BREAKPOINTS (D-MOD-2 3), so the table IS the A3 column, not an approximation of it:
    //   heights: every 500 m from 0 to the dynamics reference's troposphere top (11 km: the parcel ceiling of the RDF and the regime) -
    //     the AFGL members are piecewise linear on 1 km nodes (AfglColumns) - plus the A3 taper's knees (the coldest and the warmest
    //     member's tropopause, where the extrapolation offset reaches 0);
    //   latitudes: every 1 deg [CLAUDE: a uniform base], plus the surface profile's nodes (Ts linear between them) and the latitudes where
    //     Ts crosses an AFGL member's surface temperature (the A3 blend changes its member pair there).
    // Between two such rows T and ln p are bilinear in (latitude, height): the blend weight and the extrapolation offset are linear in Ts,
    // Ts is linear in latitude, the members are linear in height. Pure and immutable.
    internal sealed class GeneratorColumn
    {
        // the uniform base of the rows [CLAUDE]
        internal const double BaseLatStepDeg = 1.0;
        internal const double DzE = 500.0;

        // the rows: latitudes (rad, ascending, -pi/2 .. pi/2) and heights (reference m, ascending, 0 .. TopE)
        private readonly double[] latRows, zRows;
        private readonly float[] latRowsF, zRowsF;
        // THE O(1) CELL INDEX (D-MOD-2 fix 1): per cell of the uniform base grid (1 deg, 500 m) the largest row k0 at or below the base cell's
        // start and the rows k0, k0 + 1, k0 + 2 (clamped to the last row) in ONE record, so the cell of x needs one read: x in [row k0, row
        // k0 + 2) gives k0 or k0 + 1 directly (a base cell holds at most one breakpoint row on this path); otherwise (two breakpoints in one
        // base cell, or a rounding of the base index) the steps over the rows from k0. The result is always the binary search's: the largest
        // row <= x, at most the second-last.
        private readonly int[] latStart, zStart;
        private readonly double[] latCellRows, zCellRows;
        private readonly float[] latCellsF, zCellsF;
        internal readonly double LatInvStep, ZInvStep;
        private readonly float latInvStepF, zInvStepF;
        internal readonly double TopE;
        // [lat row x ZRows + z row]: T (K) and ln p (p in hPa)
        private readonly double[] t, lnp;
        // the float copies the twins and the GPU read
        private readonly float[] tf, lnpf;

        internal int LatRows { get { return latRows.Length; } }
        internal int ZRows { get { return zRows.Length; } }

        private GeneratorColumn(double[] latRowsRad, double[] zRowsE, double[] tK, double[] lnPHpa)
        {
            latRows = latRowsRad;
            zRows = zRowsE;
            TopE = zRowsE[zRowsE.Length - 1];
            t = tK;
            lnp = lnPHpa;
            latRowsF = new float[latRows.Length];
            for (int i = 0; i < latRows.Length; i++) latRowsF[i] = (float)latRows[i];
            zRowsF = new float[zRows.Length];
            for (int j = 0; j < zRows.Length; j++) zRowsF[j] = (float)zRows[j];
            tf = new float[t.Length];
            lnpf = new float[t.Length];
            for (int i = 0; i < t.Length; i++)
            {
                tf[i] = (float)t[i];
                lnpf[i] = (float)lnp[i];
            }
            LatInvStep = 180.0 / (BaseLatStepDeg * Math.PI);
            ZInvStep = 1.0 / DzE;
            latInvStepF = (float)LatInvStep;
            zInvStepF = (float)ZInvStep;
            latStart = Starts(latRows, LatInvStep);
            zStart = Starts(zRows, ZInvStep);
            latCellRows = CellRows(latRows, latStart);
            zCellRows = CellRows(zRows, zStart);
            latCellsF = CellsF(latStart, latCellRows);
            zCellsF = CellsF(zStart, zCellRows);
        }

        // per base cell the rows k0, k0 + 1, k0 + 2 (clamped to the last row)
        private static double[] CellRows(double[] rows, int[] start)
        {
            int n = rows.Length;
            var r = new double[3 * start.Length];
            for (int b = 0; b < start.Length; b++)
                for (int q = 0; q < 3; q++) r[3 * b + q] = rows[Math.Min(start[b] + q, n - 1)];
            return r;
        }

        // the float records (k0, row k0, row k0 + 1, row k0 + 2) of the float twin and the GPU (_RdfColumnCells)
        private static float[] CellsF(int[] start, double[] cellRows)
        {
            var d = new float[4 * start.Length];
            for (int b = 0; b < start.Length; b++)
            {
                d[4 * b] = start[b];
                for (int q = 0; q < 3; q++) d[4 * b + 1 + q] = (float)cellRows[3 * b + q];
            }
            return d;
        }

        // per base cell b (0 .. nb - 1) the largest row index i <= n - 2 with rows[i] <= row0 + b / inv
        private static int[] Starts(double[] rows, double inv)
        {
            int n = rows.Length;
            int nb = Math.Max(1, (int)Math.Ceiling((rows[n - 1] - rows[0]) * inv - 1e-9));
            var s = new int[nb];
            int i = 0;
            for (int b = 0; b < nb; b++)
            {
                double x = rows[0] + b / inv;
                while (i < n - 2 && rows[i + 1] <= x) i++;
                s[b] = i;
            }
            return s;
        }

        private static double[] Sorted(List<double> v)
        {
            v.Sort();
            var o = new List<double>();
            foreach (double x in v)
                if (o.Count == 0 || x - o[o.Count - 1] > 1e-6) o.Add(x);
            return o.ToArray();
        }

        private static List<double> UniformZ(double topE)
        {
            if (!(topE >= DzE)) throw new ArgumentOutOfRangeException("topE");
            int zr = (int)Math.Round(topE / DzE) + 1;
            if (Math.Abs((zr - 1) * DzE - topE) > 1e-6) throw new ArgumentException("the top must lie on the 500 m grid", "topE");
            var z = new List<double>();
            for (int j = 0; j < zr; j++) z.Add(j * DzE);
            return z;
        }

        private static List<double> UniformLatDeg()
        {
            var l = new List<double>();
            int n = (int)Math.Round(180.0 / BaseLatStepDeg);
            for (int i = 0; i <= n; i++) l.Add(-90.0 + BaseLatStepDeg * i);
            return l;
        }

        // The column of a body from its game surface temperature profile (A3 per latitude); topE: the parcel ceiling (reference m).
        internal static GeneratorColumn From(SurfaceTemperatureProfile surface, double topE)
        {
            if (surface == null) throw new ArgumentNullException("surface");
            // heights: the 500 m base and the taper knees inside (0, topE)
            List<double> z = UniformZ(topE);
            var family = AfglColumns.FamilyByWarmth;
            foreach (AfglMember m in new[] { family[0], family[family.Count - 1] })
                if (m.TropopauseM > 0.0 && m.TropopauseM < topE) z.Add(m.TropopauseM);
            // latitudes (deg): the 1 deg base, the profile's nodes, the crossings of the members' surface temperatures
            List<double> lat = UniformLatDeg();
            double step = surface.LatitudeStepDeg;
            for (int i = 0; i < surface.Count; i++) lat.Add(-90.0 + step * i);
            for (int i = 0; i + 1 < surface.Count; i++)
            {
                double a = surface.ValueAt(i), b = surface.ValueAt(i + 1);
                foreach (AfglMember m in family)
                {
                    double ts = m.SurfaceTemperatureK;
                    if ((ts - a) * (ts - b) < 0.0) lat.Add(-90.0 + step * (i + (ts - a) / (b - a)));
                }
            }
            double[] latDeg = Sorted(lat), zs = Sorted(z);
            var latRad = new double[latDeg.Length];
            var tK = new double[latDeg.Length * zs.Length];
            var lp = new double[latDeg.Length * zs.Length];
            for (int i = 0; i < latDeg.Length; i++)
            {
                latRad[i] = latDeg[i] * Math.PI / 180.0;
                ReferenceColumn c = surface.ColumnAt(latDeg[i]);
                for (int j = 0; j < zs.Length; j++)
                {
                    tK[i * zs.Length + j] = c.TemperatureK(zs[j]);
                    lp[i * zs.Length + j] = Math.Log(c.PressureHpa(zs[j]));
                }
            }
            return new GeneratorColumn(latRad, zs, tK, lp);
        }

        // A column sampled from any temperature (K) and pressure (hPa) function of (latitude rad, reference height m) on the uniform base rows
        // (a body override, or a test's fixed column).
        internal static GeneratorColumn FromFunctions(Func<double, double, double> temperatureK, Func<double, double, double> pressureHpa, double topE)
        {
            if (temperatureK == null) throw new ArgumentNullException("temperatureK");
            if (pressureHpa == null) throw new ArgumentNullException("pressureHpa");
            double[] zs = UniformZ(topE).ToArray();
            List<double> latDeg = UniformLatDeg();
            var latRad = new double[latDeg.Count];
            var tK = new double[latDeg.Count * zs.Length];
            var lp = new double[latDeg.Count * zs.Length];
            for (int i = 0; i < latDeg.Count; i++)
            {
                latRad[i] = latDeg[i] * Math.PI / 180.0;
                for (int j = 0; j < zs.Length; j++)
                {
                    tK[i * zs.Length + j] = temperatureK(latRad[i], zs[j]);
                    lp[i * zs.Length + j] = Math.Log(pressureHpa(latRad[i], zs[j]));
                }
            }
            return new GeneratorColumn(latRad, zs, tK, lp);
        }

        // ---------------------------------------------------------------- double reference

        // the cell [i, i + 1] of ascending rows holding x (clamped to the rows) and the fraction in it: the base cell's start, then the steps
        // over the rows inside it (down for a rounding of the base index, up for the breakpoint rows); i = the largest row <= x, i <= n - 2
        private static void Cell(double[] rows, int[] start, double[] cellRows, double inv, double x, out int i, out double f)
        {
            int n = rows.Length;
            double c = x < rows[0] ? rows[0] : (x > rows[n - 1] ? rows[n - 1] : x);
            int b = (int)Math.Floor((c - rows[0]) * inv);
            b = b < 0 ? 0 : (b > start.Length - 1 ? start.Length - 1 : b);
            int k = start[b];
            double r0 = cellRows[3 * b], r1 = cellRows[3 * b + 1], r2 = cellRows[3 * b + 2], a, e;
            if (r0 <= c && c < r2)
            {
                if (c >= r1)
                {
                    k++;
                    a = r1;
                    e = r2;
                }
                else
                {
                    a = r0;
                    e = r1;
                }
            }
            else
            {
                while (k > 0 && rows[k] > c) k--;
                while (k < n - 2 && rows[k + 1] <= c) k++;
                a = rows[k];
                e = rows[k + 1];
            }
            i = k;
            f = (c - a) / (e - a);
        }

        private void LatCell(double latRad, out int i, out double f) { Cell(latRows, latStart, latCellRows, LatInvStep, latRad, out i, out f); }
        private void ZCell(double zE, out int j, out double g) { Cell(zRows, zStart, zCellRows, ZInvStep, zE, out j, out g); }

        private double Bilinear(double[] a, int i, double f, int j, double g)
        {
            int nz = zRows.Length, k0 = i * nz + j, k1 = k0 + nz;
            double lo = a[k0] + (a[k0 + 1] - a[k0]) * g;
            double hi = a[k1] + (a[k1 + 1] - a[k1]) * g;
            return lo + (hi - lo) * f;
        }

        // the environment's temperature (K) at reference height zE (m above sea level), clamped to [0, TopE]
        internal double TemperatureK(double latRad, double zE)
        {
            int i, j;
            double f, g;
            LatCell(latRad, out i, out f);
            ZCell(zE, out j, out g);
            return Bilinear(t, i, f, j, g);
        }

        // the environment's pressure (hPa) at reference height zE, clamped to [0, TopE]
        internal double PressureHpa(double latRad, double zE)
        {
            int i, j;
            double f, g;
            LatCell(latRad, out i, out f);
            ZCell(zE, out j, out g);
            return Math.Exp(Bilinear(lnp, i, f, j, g));
        }

        // the sea-level temperature (K): the game's daily mean at the latitude (A3 anchors the column there)
        internal double SurfaceTemperatureK(double latRad) { return TemperatureK(latRad, 0.0); }

        // the reference height (m above sea level) of a pressure level at a latitude: ln p of the latitude's column, linear per height row,
        // the first or last row's slope continued beyond the grid
        internal double HeightOfPressure(double latRad, double pHpa)
        {
            int i;
            double f;
            LatCell(latRad, out i, out f);
            int nz = zRows.Length;
            double target = Math.Log(pHpa);
            double a = Row(lnp, i, f, 0);
            for (int k = 0; k < nz - 1; k++)
            {
                double b = Row(lnp, i, f, k + 1);
                if (target >= b || k == nz - 2)
                    return zRows[k] + (target - a) / (b - a) * (zRows[k + 1] - zRows[k]);
                a = b;
            }
            return TopE;
        }

        private double Row(double[] arr, int i, double f, int k)
        {
            int nz = zRows.Length;
            double lo = arr[i * nz + k], hi = arr[(i + 1) * nz + k];
            return lo + (hi - lo) * f;
        }

        // ---------------------------------------------------------------- the float twin (RdfTraceCommon.cginc RdfColumnCell / RdfColumn)

        private static void CellF(float[] rows, float[] cells, float inv, float x, out int i, out float f)
        {
            int n = rows.Length, nb = cells.Length / 4;
            float c = x < rows[0] ? rows[0] : (x > rows[n - 1] ? rows[n - 1] : x);
            int b = (int)Math.Floor((c - rows[0]) * inv);
            b = b < 0 ? 0 : (b > nb - 1 ? nb - 1 : b);
            int k = (int)cells[4 * b];
            float r0 = cells[4 * b + 1], r1 = cells[4 * b + 2], r2 = cells[4 * b + 3], a, e;
            if (r0 <= c && c < r2)
            {
                if (c >= r1)
                {
                    k++;
                    a = r1;
                    e = r2;
                }
                else
                {
                    a = r0;
                    e = r1;
                }
            }
            else
            {
                while (k > 0 && rows[k] > c) k--;
                while (k < n - 2 && rows[k + 1] <= c) k++;
                a = rows[k];
                e = rows[k + 1];
            }
            i = k;
            f = (c - a) / (e - a);
        }

        private float BilinearF(float[] a, int i, float f, int j, float g)
        {
            int nz = zRows.Length, k0 = i * nz + j, k1 = k0 + nz;
            float lo = a[k0] + (a[k0 + 1] - a[k0]) * g;
            float hi = a[k1] + (a[k1 + 1] - a[k1]) * g;
            return lo + (hi - lo) * f;
        }

        internal float TemperatureKF(float lat, float zE)
        {
            int i, j;
            float f, g;
            CellF(latRowsF, latCellsF, latInvStepF, lat, out i, out f);
            CellF(zRowsF, zCellsF, zInvStepF, zE, out j, out g);
            return BilinearF(tf, i, f, j, g);
        }

        internal float LnPressureF(float lat, float zE)
        {
            int i, j;
            float f, g;
            CellF(latRowsF, latCellsF, latInvStepF, lat, out i, out f);
            CellF(zRowsF, zCellsF, zInvStepF, zE, out j, out g);
            return BilinearF(lnpf, i, f, j, g);
        }

        // ---------------------------------------------------------------- the GPU copy

        // _RdfColumn: float2 (T, ln p) per node, [lat row x ZRows + z row]
        internal float[] GpuPack()
        {
            var d = new float[2 * tf.Length];
            for (int k = 0; k < tf.Length; k++)
            {
                d[2 * k] = tf[k];
                d[2 * k + 1] = lnpf[k];
            }
            return d;
        }

        // _RdfColumnAxes: the latitude rows (rad) then the height rows (reference m), as float (the search's slow path)
        internal float[] GpuAxes()
        {
            var d = new float[latRowsF.Length + zRowsF.Length];
            Array.Copy(latRowsF, d, latRowsF.Length);
            Array.Copy(zRowsF, 0, d, latRowsF.Length, zRowsF.Length);
            return d;
        }

        // _RdfColumnCells: per base cell the float4 (k0, row k0, row k0 + 1, row k0 + 2), latitude cells then height cells
        internal float[] GpuCells()
        {
            var d = new float[latCellsF.Length + zCellsF.Length];
            Array.Copy(latCellsF, d, latCellsF.Length);
            Array.Copy(zCellsF, 0, d, latCellsF.Length, zCellsF.Length);
            return d;
        }

        // the GPU's _RdfColumnEnds: the first and last latitude row, the first and last height row (float)
        internal float[] GpuEnds()
        {
            return new[] { latRowsF[0], latRowsF[latRowsF.Length - 1], zRowsF[0], zRowsF[zRowsF.Length - 1] };
        }

        // the GPU's _RdfColumnGrid: (latitude 1 / base step (1/rad), height 1 / base step (1/m), latitude base cells, height base cells)
        internal float[] GpuGrid()
        {
            return new[] { latInvStepF, zInvStepF, (float)latStart.Length, (float)zStart.Length };
        }

        internal int Nodes { get { return t.Length; } }

        // the rows and a node's values (tests)
        internal double LatRowRad(int i) { return latRows[i]; }
        internal double ZRowE(int j) { return zRows[j]; }
        internal double NodeT(int latRow, int zRow) { return t[latRow * zRows.Length + zRow]; }
        internal double NodeLnP(int latRow, int zRow) { return lnp[latRow * zRows.Length + zRow]; }
    }
}
