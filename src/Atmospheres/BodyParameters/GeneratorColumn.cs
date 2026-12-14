using System;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // THE GENERATOR'S TEMPERATURE COLUMN OF A BODY (D-MOD-1 G2; P1-v3 2.3 "I6 carries ... the reference column for cloud physics. Earth-
    // composition bodies: the reference column converted by s_v, anchored at the game's surface temperature"; I6 "column"). The A3 column
    // (ReferenceColumn, anchored per latitude at the game's daily-mean sea-level temperature, SurfaceTemperatureProfile) tabulated on a
    // latitude x reference-height grid, so the CPU double reference, its float twins and the GPU (_RdfColumn, RdfTraceCommon.cginc) read
    // the SAME numbers with the same bilinear rule. Replaces the Earth zonal stand-in of RdfReference (T_s = 300 - 45 sin^2(lat), 6.5 K/km,
    // 1013.25 hPa barometric), which ignored the body's air. Heights are reference-equivalent metres above sea level (body = / s_v).
    // Grid [CLAUDE]: latitude every 1 deg (-90..90, 181 rows: the profile's 10-degree nodes and the AFGL blend between them; 2 deg rows
    // left up to 0.60 K / 0.29 % against the A3 column at the exact latitude, ModColumnTests), height every 500 m from 0 to the dynamics
    // reference's troposphere top (11 km: the parcel ceiling of the RDF and the regime, as before). The AFGL members are piecewise linear on
    // 1 km nodes (AfglColumns), so the height axis is exact but for the A3 taper's knee; ln p is linear in height per AFGL segment, so ln p
    // is exact on the nodes. Pure and immutable.
    internal sealed class GeneratorColumn
    {
        internal const int LatRows = 181;
        internal const double LatStepDeg = 1.0;
        internal const double DzE = 500.0;

        // the height rows (0 .. TopE) and the top (reference m)
        internal readonly int ZRows;
        internal readonly double TopE;
        // [lat row x ZRows + z row]: T (K) and ln p (p in hPa)
        private readonly double[] t, lnp;
        // the float copies the twins and the GPU read
        private readonly float[] tf, lnpf;

        private GeneratorColumn(int zRows, double topE, double[] tK, double[] lnPHpa)
        {
            ZRows = zRows;
            TopE = topE;
            t = tK;
            lnp = lnPHpa;
            tf = new float[t.Length];
            lnpf = new float[t.Length];
            for (int i = 0; i < t.Length; i++)
            {
                tf[i] = (float)t[i];
                lnpf[i] = (float)lnp[i];
            }
        }

        // The column of a body from its game surface temperature profile (A3 per latitude); topE: the parcel ceiling (reference m).
        internal static GeneratorColumn From(SurfaceTemperatureProfile surface, double topE)
        {
            if (surface == null) throw new ArgumentNullException("surface");
            if (!(topE >= DzE)) throw new ArgumentOutOfRangeException("topE");
            int zr = (int)Math.Round(topE / DzE) + 1;
            if (Math.Abs((zr - 1) * DzE - topE) > 1e-6) throw new ArgumentException("the top must lie on the 500 m grid", "topE");
            var tK = new double[LatRows * zr];
            var lp = new double[LatRows * zr];
            for (int i = 0; i < LatRows; i++)
            {
                ReferenceColumn c = surface.ColumnAt(-90.0 + LatStepDeg * i);
                for (int j = 0; j < zr; j++)
                {
                    double z = j * DzE;
                    tK[i * zr + j] = c.TemperatureK(z);
                    lp[i * zr + j] = Math.Log(c.PressureHpa(z));
                }
            }
            return new GeneratorColumn(zr, topE, tK, lp);
        }

        // A column sampled from any temperature (K) and pressure (hPa) function of (latitude rad, reference height m) on the same grid (a body
        // override, or a test's fixed column).
        internal static GeneratorColumn FromFunctions(Func<double, double, double> temperatureK, Func<double, double, double> pressureHpa, double topE)
        {
            if (temperatureK == null) throw new ArgumentNullException("temperatureK");
            if (pressureHpa == null) throw new ArgumentNullException("pressureHpa");
            int zr = (int)Math.Round(topE / DzE) + 1;
            if (!(topE >= DzE) || Math.Abs((zr - 1) * DzE - topE) > 1e-6) throw new ArgumentOutOfRangeException("topE");
            var tK = new double[LatRows * zr];
            var lp = new double[LatRows * zr];
            for (int i = 0; i < LatRows; i++)
            {
                double lat = (-90.0 + LatStepDeg * i) * Math.PI / 180.0;
                for (int j = 0; j < zr; j++)
                {
                    tK[i * zr + j] = temperatureK(lat, j * DzE);
                    lp[i * zr + j] = Math.Log(pressureHpa(lat, j * DzE));
                }
            }
            return new GeneratorColumn(zr, topE, tK, lp);
        }

        // ---------------------------------------------------------------- double reference

        private void Locate(double latRad, double zE, out int i, out double f, out int j, out double g)
        {
            double x = (latRad * (180.0 / Math.PI) + 90.0) / LatStepDeg;
            if (x < 0.0) x = 0.0;
            if (x > LatRows - 1) x = LatRows - 1;
            i = (int)Math.Floor(x);
            if (i > LatRows - 2) i = LatRows - 2;
            f = x - i;
            double zz = zE < 0.0 ? 0.0 : (zE > TopE ? TopE : zE);
            double y = zz / DzE;
            j = (int)Math.Floor(y);
            if (j > ZRows - 2) j = ZRows - 2;
            g = y - j;
        }

        private double Bilinear(double[] a, int i, double f, int j, double g)
        {
            int k0 = i * ZRows + j, k1 = k0 + ZRows;
            double lo = a[k0] + (a[k0 + 1] - a[k0]) * g;
            double hi = a[k1] + (a[k1 + 1] - a[k1]) * g;
            return lo + (hi - lo) * f;
        }

        // the environment's temperature (K) at reference height zE (m above sea level), clamped to [0, TopE]
        internal double TemperatureK(double latRad, double zE)
        {
            int i, j;
            double f, g;
            Locate(latRad, zE, out i, out f, out j, out g);
            return Bilinear(t, i, f, j, g);
        }

        // the environment's pressure (hPa) at reference height zE, clamped to [0, TopE]
        internal double PressureHpa(double latRad, double zE)
        {
            int i, j;
            double f, g;
            Locate(latRad, zE, out i, out f, out j, out g);
            return Math.Exp(Bilinear(lnp, i, f, j, g));
        }

        // the sea-level temperature (K): the game's daily mean at the latitude (A3 anchors the column there)
        internal double SurfaceTemperatureK(double latRad) { return TemperatureK(latRad, 0.0); }

        // the reference height (m above sea level) of a pressure level at a latitude: ln p of the latitude's column, linear per height row,
        // the first or last row's slope continued beyond the grid
        internal double HeightOfPressure(double latRad, double pHpa)
        {
            int i, j;
            double f, g;
            Locate(latRad, 0.0, out i, out f, out j, out g);
            double target = Math.Log(pHpa);
            double a = Row(lnp, i, f, 0);
            for (int k = 0; k < ZRows - 1; k++)
            {
                double b = Row(lnp, i, f, k + 1);
                if (target >= b || k == ZRows - 2)
                    return (k + (target - a) / (b - a)) * DzE;
                a = b;
            }
            return TopE;
        }

        private double Row(double[] arr, int i, double f, int k)
        {
            double lo = arr[i * ZRows + k], hi = arr[(i + 1) * ZRows + k];
            return lo + (hi - lo) * f;
        }

        // ---------------------------------------------------------------- the float twin (RdfTraceCommon.cginc RdfColumnT / RdfColumnLnP)

        private void LocateF(float lat, float zE, out int i, out float f, out int j, out float g)
        {
            float x = (lat * 57.2957795f + 90f) * (1f / (float)LatStepDeg);
            x = x < 0f ? 0f : (x > LatRows - 1 ? LatRows - 1 : x);
            i = (int)Math.Floor(x);
            if (i > LatRows - 2) i = LatRows - 2;
            f = x - i;
            float zz = zE < 0f ? 0f : (zE > (float)TopE ? (float)TopE : zE);
            float y = zz * (1f / (float)DzE);
            j = (int)Math.Floor(y);
            if (j > ZRows - 2) j = ZRows - 2;
            g = y - j;
        }

        private float BilinearF(float[] a, int i, float f, int j, float g)
        {
            int k0 = i * ZRows + j, k1 = k0 + ZRows;
            float lo = a[k0] + (a[k0 + 1] - a[k0]) * g;
            float hi = a[k1] + (a[k1 + 1] - a[k1]) * g;
            return lo + (hi - lo) * f;
        }

        internal float TemperatureKF(float lat, float zE)
        {
            int i, j;
            float f, g;
            LocateF(lat, zE, out i, out f, out j, out g);
            return BilinearF(tf, i, f, j, g);
        }

        internal float LnPressureF(float lat, float zE)
        {
            int i, j;
            float f, g;
            LocateF(lat, zE, out i, out f, out j, out g);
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

        internal int Nodes { get { return t.Length; } }

        // a node's values (tests)
        internal double NodeT(int latRow, int zRow) { return t[latRow * ZRows + zRow]; }
        internal double NodeLnP(int latRow, int zRow) { return lnp[latRow * ZRows + zRow]; }
    }
}
