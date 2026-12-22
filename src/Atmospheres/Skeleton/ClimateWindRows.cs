using System;
using System.Globalization;
using ReDefinition.Atmospheres.BodyParameters;

namespace ReDefinition.Atmospheres.Skeleton
{
    // THE SOURCED ZONAL-MEAN WIND OF A DYNAMICS REFERENCE (D-GF-123): ClimateWindSource parsed into rows. Immutable; the arrays are private.
    // Rows at source latitudes 0, 2.5, ..., 90 deg; u east, v POLEWARD (m/s, reference = Earth).
    internal sealed class WindClimatology
    {
        internal const int LatRows = 37;
        internal const double LatStepDeg = 2.5;
        // the level whose maximum defines the source's jet latitude: 700 hPa, the steering level the table names (StormSteerLevel)
        internal const double JetLevelHpa = 700.0;

        // pressure levels (hPa, descending) and their rows [level * LatRows + row]; the 10 m rows (u, v and the scalar speed s)
        private readonly double[] levels, u, v, u10, v10, s10;
        // THE SOURCE'S JET LATITUDE (deg): the vertex of the parabola through the 700 hPa row's largest value and its two neighbours
        // (47.94 deg for the NCEP rows)
        internal readonly double JetLatDeg;

        internal int Levels { get { return levels.Length; } }
        internal double LevelHpa(int j) { return levels[j]; }

        internal WindClimatology(string rows)
        {
            string[] lines = rows.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            var lv = new System.Collections.Generic.List<double>();
            var uRows = new System.Collections.Generic.List<double[]>();
            var vRows = new System.Collections.Generic.List<double[]>();
            double[] su = null, sv = null, ss = null;
            foreach (string line in lines)
            {
                string[] t = line.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (t.Length != LatRows + 2) throw new FormatException("wind row '" + t[0] + " " + t[1] + "': " + (t.Length - 2) + " values");
                var r = new double[LatRows];
                for (int i = 0; i < LatRows; i++) r[i] = double.Parse(t[i + 2], CultureInfo.InvariantCulture);
                if (t[0] == "s")
                {
                    if (t[1] != "10m") throw new FormatException("a speed row only at 10 m");
                    ss = r;
                    continue;
                }
                bool isU = t[0] == "u";
                if (!isU && t[0] != "v") throw new FormatException("wind row component " + t[0]);
                if (t[1] == "10m")
                {
                    if (isU) su = r;
                    else sv = r;
                    continue;
                }
                double p = double.Parse(t[1], CultureInfo.InvariantCulture);
                if (isU)
                {
                    lv.Add(p);
                    uRows.Add(r);
                }
                else
                {
                    if (vRows.Count >= lv.Count || lv[vRows.Count] != p) throw new FormatException("v row " + p + " out of the u rows' order");
                    vRows.Add(r);
                }
            }
            if (su == null || sv == null || ss == null || vRows.Count != lv.Count || lv.Count < 2) throw new FormatException("incomplete wind rows");
            for (int i = 0; i < LatRows; i++)
                if (ss[i] * ss[i] < su[i] * su[i] + sv[i] * sv[i]) throw new FormatException("10 m speed below the mean vector's at row " + i);
            s10 = ss;
            for (int j = 1; j < lv.Count; j++)
                if (!(lv[j] < lv[j - 1])) throw new FormatException("pressure levels must descend");
            levels = lv.ToArray();
            u = new double[levels.Length * LatRows];
            v = new double[levels.Length * LatRows];
            for (int j = 0; j < levels.Length; j++)
            {
                Array.Copy(uRows[j], 0, u, j * LatRows, LatRows);
                Array.Copy(vRows[j], 0, v, j * LatRows, LatRows);
            }
            u10 = su;
            v10 = sv;
            int jj = Array.IndexOf(levels, JetLevelHpa);
            if (jj < 0) throw new FormatException("no " + JetLevelHpa + " hPa row");
            int m = 1;
            for (int i = 2; i < LatRows - 1; i++)
                if (u[jj * LatRows + i] > u[jj * LatRows + m]) m = i;
            double a = u[jj * LatRows + m - 1], b = u[jj * LatRows + m], c = u[jj * LatRows + m + 1];
            JetLatDeg = LatStepDeg * (m + 0.5 * (a - c) / (a - 2.0 * b + c));
        }

        // the row index and weight of source latitude sDeg (0 .. 90), linear between the rows
        private static void Cell(double sDeg, out int i, out double f)
        {
            if (!(sDeg >= 0.0 && sDeg <= 90.0)) throw new ArgumentOutOfRangeException("sDeg", sDeg, "source latitude outside 0..90 deg");
            double x = sDeg / LatStepDeg;
            i = (int)x;
            if (i > LatRows - 2) i = LatRows - 2;
            f = x - i;
        }

        private static double Lerp(double[] a, int o, int i, double f) { return a[o + i] + (a[o + i + 1] - a[o + i]) * f; }

        // the 10 m wind (m/s, east and poleward) at source latitude sDeg
        internal void At10m(double sDeg, out double east, out double pole)
        {
            int i;
            double f;
            Cell(sDeg, out i, out f);
            east = Lerp(u10, 0, i, f);
            pole = Lerp(v10, 0, i, f);
        }

        // the mean scalar 10 m wind speed (m/s) at source latitude sDeg
        internal double Speed10m(double sDeg)
        {
            int i;
            double f;
            Cell(sDeg, out i, out f);
            return Lerp(s10, 0, i, f);
        }

        // the wind (m/s, east and poleward) at source latitude sDeg and pressure pHpa: linear in latitude, then linear in ln p between the two
        // levels that bracket p. A pressure outside the rows' range is refused (no extrapolation).
        internal void AtPressure(double sDeg, double pHpa, out double east, out double pole)
        {
            if (!(pHpa <= levels[0] && pHpa >= levels[levels.Length - 1]))
                throw new ArgumentOutOfRangeException("pHpa", pHpa, "outside the source's " + levels[levels.Length - 1] + "-" + levels[0] + " hPa");
            int i;
            double f;
            Cell(sDeg, out i, out f);
            int j = 0;
            while (j < levels.Length - 2 && pHpa < levels[j + 1]) j++;
            double g = (Math.Log(pHpa) - Math.Log(levels[j])) / (Math.Log(levels[j + 1]) - Math.Log(levels[j]));
            double ua = Lerp(u, j * LatRows, i, f), ub = Lerp(u, (j + 1) * LatRows, i, f);
            double va = Lerp(v, j * LatRows, i, f), vb = Lerp(v, (j + 1) * LatRows, i, f);
            east = ua + (ub - ua) * g;
            pole = va + (vb - va) * g;
        }
    }

    // THE CLIMATOLOGICAL WIND OF A BODY AT ITS FOUR I1 WIND HEIGHTS (D-GF-123; replaces the [CLAUDE] trade / westerly / polar-easterly / jet
    // shapes and their level factors). Rows on the body's latitudes 0, 2.5, ..., 90 deg at the annual jet (table JetLatDeg), four levels each,
    // reference m/s, east and POLEWARD; the skeleton (Skeleton.ClimateWind), its float twin (PackedSkeleton) and the GPU (_RdfWind,
    // RdfSkeleton.cginc RdfClimateWind) read the same rows with the same rule (ClimateWindRows.At).
    // THE HEIGHTS -> THE SOURCE: wind level 0 is the 10 m wind (I1Layout.WindHeightsRefM[0] = 10 m, the WMO surface-wind height: the source's
    // own 10 m rows; the column puts 10 m at ~1012 hPa, below the lowest pressure row). Levels 1-3 (1 000 / 3 000 / 9 000 m reference): the
    // BODY'S OWN COLUMN (GeneratorColumn, A3 anchored at the game's surface temperature) gives the pressure at that reference height above sea
    // level at the row's latitude (Kerbin: ~900 / ~700 / ~300 hPa, colder columns lower), and the source is read there, linear in ln p.
    // Body-generic: heights and speeds are reference-equivalent (body speed = BodySpeed(row)), the column is the body's.
    // Without a column (the skeleton-only path, Weather null) the reference's standard column stands in: A3 at the standard sea-level
    // temperature 288.15 K [SRC: ISO 2533:1975 / US Standard Atmosphere 1976 sea-level temperature], the same at every latitude.
    // THE LATITUDE AXIS IS TIED TO THE JET: the source latitude of body latitude d is piecewise linear, 0 -> 0, the table's JetLatDeg -> the
    // source's jet latitude (WindClimatology.JetLatDeg), 90 -> 90; a season-shifted jet maps onto the annual rows the same way (JetAxis).
    internal sealed class ClimateWindRows
    {
        internal const int Rows = WindClimatology.LatRows, Levels = 4;
        internal const double StepDeg = WindClimatology.LatStepDeg;
        // the body latitude rows' inverse step (the GPU and the float twin multiply by the same float)
        internal const float InvStepF = 0.4f;
        // _RdfWind: per row one float4 east (levels 0-3), one float4 poleward and one float4 (the mean scalar 10 m speed, 0, 0, 0)
        internal const int RowFloat4 = 3, GpuFloat4 = RowFloat4 * Rows;
        internal const double StandardSeaLevelK = 288.15;

        // [row * Levels + k], reference m/s; the column's pressure per row and level (hPa; level 0: the column's 10 m pressure, not used);
        // speed10 [row]: the mean SCALAR 10 m wind speed (reference m/s; D-GF-127 F1, the bulk surface flux's climatological speed)
        private readonly double[] east, pole, pressure, speed10;
        private readonly float[] gpu;

        internal ClimateWindRows(DynamicsReferenceTable t, GeneratorColumn column)
        {
            if (t == null) throw new ArgumentNullException("t");
            WindClimatology w = t.Wind;
            ReferenceColumn std = column == null ? ReferenceColumn.ForSurfaceTemperature(StandardSeaLevelK) : null;
            east = new double[Rows * Levels];
            pole = new double[Rows * Levels];
            pressure = new double[Rows * Levels];
            speed10 = new double[Rows];
            for (int i = 0; i < Rows; i++)
            {
                double d = i * StepDeg, s = JetAxis(d, t.JetLatDeg, w.JetLatDeg);
                speed10[i] = w.Speed10m(s);
                for (int k = 0; k < Levels; k++)
                {
                    double z = WeatherState.I1Layout.WindHeightsRefM[k];
                    double p = column != null ? column.PressureHpa(d * SkeletonUnits.Deg, z) : std.PressureHpa(z);
                    pressure[i * Levels + k] = p;
                    double e, n;
                    if (k == 0) w.At10m(s, out e, out n);
                    else w.AtPressure(s, p, out e, out n);
                    east[i * Levels + k] = e;
                    pole[i * Levels + k] = n;
                }
            }
            gpu = new float[GpuFloat4 * 4];
            for (int i = 0; i < Rows; i++)
            {
                for (int k = 0; k < Levels; k++)
                {
                    gpu[12 * i + k] = (float)east[i * Levels + k];
                    gpu[12 * i + 4 + k] = (float)pole[i * Levels + k];
                }
                gpu[12 * i + 8] = (float)speed10[i];
            }
        }

        // latitude d (deg, 0..90) on the axis whose jet sits at jetFrom -> the axis whose jet sits at jetTo: 0 -> 0, jetFrom -> jetTo, 90 -> 90
        internal static double JetAxis(double d, double jetFrom, double jetTo)
        {
            return d <= jetFrom ? d * (jetTo / jetFrom) : jetTo + (d - jetFrom) * ((90.0 - jetTo) / (90.0 - jetFrom));
        }

        internal static float JetAxisF(float d, float jetFrom, float jetTo)
        {
            return d <= jetFrom ? d * (jetTo / jetFrom) : jetTo + (d - jetFrom) * ((90f - jetTo) / (90f - jetFrom));
        }

        // the row and weight of annual-axis latitude a (deg): x = a / 2.5 (as InvStepF), row clamped to the last pair
        private static void Cell(double a, out int i, out double f)
        {
            double x = a * (1.0 / StepDeg);
            i = (int)x;
            if (i > Rows - 2) i = Rows - 2;
            f = x - i;
        }

        // the climatological wind (reference m/s; east, POLEWARD) at level k, |latitude| absLatDeg (deg) and the season's jet latitude jetDeg
        // (annualJetDeg: the table's JetLatDeg, the rows' axis)
        internal void At(int k, double absLatDeg, double jetDeg, double annualJetDeg, out double eastE, out double poleE)
        {
            int i;
            double f;
            Cell(JetAxis(absLatDeg, jetDeg, annualJetDeg), out i, out f);
            double e0 = east[i * Levels + k], e1 = east[(i + 1) * Levels + k];
            double p0 = pole[i * Levels + k], p1 = pole[(i + 1) * Levels + k];
            eastE = e0 + (e1 - e0) * f;
            poleE = p0 + (p1 - p0) * f;
        }

        // the mean scalar 10 m wind speed (reference m/s) at |latitude| absLatDeg under the season's jet jetDeg (the rows' rule of At)
        internal double Speed10(double absLatDeg, double jetDeg, double annualJetDeg)
        {
            int i;
            double f;
            Cell(JetAxis(absLatDeg, jetDeg, annualJetDeg), out i, out f);
            return speed10[i] + (speed10[i + 1] - speed10[i]) * f;
        }

        // THE BULK SURFACE-FLUX WIND SPEED (reference m/s; D-GF-127 F1): U^2 = S^2 + |V|^2 - |Vc|^2 with S the mean scalar 10 m speed, Vc the
        // climatological 10 m vector (both at the place, Speed10 / At level 0) and V the sampled level-0 wind (Vc + the systems' own wind).
        // Without a system (V = Vc) U is the sourced mean speed S: the flux's table part is the mean SPEED, not the speed of the mean vector.
        // A system adds 2 Vc . v + |v|^2 on top: the cross term averages out over systems, |v|^2 is the system's own wind. The scalar mean S
        // already contains the transient (daily) variance of the real atmosphere, so in the long-term mean the systems' variance E|v|^2 is
        // counted a second time to that extent: the residual double count is the systems' second moment, not the table part (the test
        // TheFluxSpeedIsTheMeanScalarSpeedWithoutASystem reports its size against S^2). U^2 >= S^2 - |Vc|^2 >= 0 by the data (s >= |(u, v)|).
        internal static double FluxSpeed(double s10, double vcE, double vcN, double vE, double vN)
        {
            return Math.Sqrt(s10 * s10 + vE * vE + vN * vN - vcE * vcE - vcN * vcN);
        }

        // the row values (tests, reports)
        internal double Speed10Row(int i) { return speed10[i]; }
        internal double EastRow(int i, int k) { return east[i * Levels + k]; }
        internal double PoleRow(int i, int k) { return pole[i * Levels + k]; }
        internal double PressureRow(int i, int k) { return pressure[i * Levels + k]; }

        // the GPU copy (_RdfWind): GpuFloat4 x 4 floats; float4 3i = east at levels 0-3 of row i, 3i + 1 = poleward, 3i + 2 = (speed, 0, 0, 0)
        internal float[] GpuPack() { return (float[])gpu.Clone(); }
    }
}
