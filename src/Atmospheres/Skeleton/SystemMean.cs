using System;
using AtmoSim.Core;

namespace ReDefinition.Atmospheres.Skeleton
{
    // THE SYSTEMS' CLIMATOLOGICAL MEAN WIND OF A BODY (D-GF-134; SURFACE-WIND-CHECK spec 2): the time and zonal mean of the systems' FINAL
    // wind (SystemWinds.At: after the saturation, the friction turn and the TC) per wind row and level, folded over both hemispheres with
    // the poleward sign, and at level 0 the mean of its square. ClimateWindRows removes it from the sourced rows once per body (the basic
    // flow), so the systems' mean is not counted twice; NOT a mean per UT (that would delete the zonal-index variability).
    // THE SAMPLE: SkeletonCatalogue.At (no balance) at Uts fixed UTs (k + 1) x spacing, spacing 1.5 x the longest system life (cyclones,
    // TCs) in body time, so the samples are independent states; Longitudes per row; each row at the season's latitude (the inverse of the
    // rows' jet axis, so the table sits on the annual jet axis like the rows). Pure: a function of (body, seed, code). The UTs run in
    // parallel, each into its own partial sums, which are then added in UT order: bitwise the same for any worker count.
    internal sealed class SystemMean
    {
        internal const int Uts = 80, Longitudes = 36;
        // the catalogue's body index for the mean (Skeleton's default)
        internal const int CanonicalBodyIndex = 1;
        // the spacing in units of the longest system life
        internal const double SpacingLives = 1.5;

        // [row * Levels + k] mean east / poleward (reference m/s); [row] mean |v|^2 at level 0 (reference m^2/s^2)
        private readonly double[] e, p, sq0;

        internal double East(int i, int k) { return e[i * ClimateWindRows.Levels + k]; }
        internal double Pole(int i, int k) { return p[i * ClimateWindRows.Levels + k]; }
        internal double Square0(int i) { return sq0[i]; }

        internal const int PackLength = ClimateWindRows.Rows * (2 * ClimateWindRows.Levels + 1);

        private SystemMean(double[] east, double[] pole, double[] square0)
        {
            e = east;
            p = pole;
            sq0 = square0;
        }

        // the values as one array (the disk store) and back
        internal double[] Pack()
        {
            var a = new double[PackLength];
            Array.Copy(e, 0, a, 0, e.Length);
            Array.Copy(p, 0, a, e.Length, p.Length);
            Array.Copy(sq0, 0, a, 2 * e.Length, sq0.Length);
            return a;
        }

        internal static SystemMean FromPack(double[] a)
        {
            if (a == null || a.Length != PackLength) throw new ArgumentException("a systems' mean pack has " + PackLength + " values", "a");
            int n = ClimateWindRows.Rows * ClimateWindRows.Levels;
            var e = new double[n];
            var p = new double[n];
            var s = new double[ClimateWindRows.Rows];
            Array.Copy(a, 0, e, 0, n);
            Array.Copy(a, n, p, 0, n);
            Array.Copy(a, 2 * n, s, 0, s.Length);
            return new SystemMean(e, p, s);
        }

        // the UT spacing (body s): 1.5 x the longest system life
        internal static double Spacing(SkeletonBody b)
        {
            DynamicsReferenceTable T = b.Ref;
            return SpacingLives * b.BodyTime(Math.Max(T.CycloneLifeMaxE, T.TcLifeMaxE));
        }

        internal static SystemMean Compute(SkeletonBody b, SkeletonCatalogue cat)
        {
            if (b == null) throw new ArgumentNullException("b");
            if (cat == null) throw new ArgumentNullException("cat");
            DynamicsReferenceTable T = b.Ref;
            int rows = ClimateWindRows.Rows, levels = ClimateWindRows.Levels, n = rows * levels;
            double spacing = Spacing(b), sf = b.SpeedFactor;
            var pe = new double[Uts][];
            var pp = new double[Uts][];
            var ps = new double[Uts][];
            System.Threading.Tasks.Parallel.For(0, Uts, u =>
            {
                SkeletonSnapshot snap = cat.At((u + 1) * spacing);
                var se = new double[n];
                var sp = new double[n];
                var ss = new double[rows];
                var sc = new SystemWinds.Scratch();
                for (int h = 0; h < 2; h++)
                {
                    int hs = h == 0 ? 1 : -1;
                    double jetDeg = T.JetLatDeg + T.BeltSeasonFactor * hs * snap.DeclinationLag / SkeletonUnits.Deg;
                    for (int i = 0; i < rows; i++)
                    {
                        // the row's annual-axis latitude -> the season's latitude (the inverse of At's mapping)
                        double d = ClimateWindRows.JetAxis(i * ClimateWindRows.StepDeg, T.JetLatDeg, jetDeg);
                        double lat = hs * d * SkeletonUnits.Deg;
                        for (int x = 0; x < Longitudes; x++)
                        {
                            double lon = -Math.PI + (x + 0.5) * (2.0 * Math.PI / Longitudes);
                            SystemWinds.At(b, snap, lat, lon, sc);
                            for (int k = 0; k < levels; k++)
                            {
                                se[i * levels + k] += sc.E[k] / sf;
                                sp[i * levels + k] += hs * sc.N[k] / sf;
                            }
                            double e0 = sc.E[0] / sf, n0 = sc.N[0] / sf;
                            ss[i] += e0 * e0 + n0 * n0;
                        }
                    }
                }
                pe[u] = se;
                pp[u] = sp;
                ps[u] = ss;
            });
            var me = new double[n];
            var mp = new double[n];
            var ms = new double[rows];
            for (int u = 0; u < Uts; u++)
            {
                for (int j = 0; j < n; j++)
                {
                    me[j] += pe[u][j];
                    mp[j] += pp[u][j];
                }
                for (int i = 0; i < rows; i++) ms[i] += ps[u][i];
            }
            double count = Uts * 2.0 * Longitudes;
            for (int j = 0; j < n; j++)
            {
                me[j] /= count;
                mp[j] /= count;
            }
            for (int i = 0; i < rows; i++) ms[i] /= count;
            return new SystemMean(me, mp, ms);
        }
    }
}
