using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GF-ORBIT (D-GF-50) EXPLORATION, not a gate (production code read only).
    // G  THE WEATHER COVER THE MARCH READS, dumped on the CPU twin: blocks of grid-L0 texels (one face, BlockN^2, 1.84 km) at one key UT,
    //    each texel as the regime pass writes it (gridded RDF 1/9 double reference + RegimeTexel.Diagnose, P21CCoverMapExplore's path) and as
    //    the warp tier writes it (WarpTierTexel.Diagnose at the same centres); the keyframe B one key step later; the chain's advected blend
    //    (FieldChainBake.Texel's rule on the block: A moved by its pattern velocity over dtA, B back over dtB, linear at alpha); the chain's
    //    read at level l (box mips, bilinear; FieldChainRead). Per field: the ramp width of the cover edges (0.8 / |grad c| over the texels
    //    with 0.3 < c < 0.7, km: a linear 10-90 % ramp's width; a tanh ramp's 10-90 % width is 1.37x this) and the variance per octave
    //    (box pyramid, bilinear upsample) against the k^-8/3 law (2^(2/3) per octave).
    // C  THE NOISE'S BANDS with the modulation's one or two octaves (FootprintField.ModTwoOctaves): the layer-mean volume cover of the CPU twin
    //    (DensityFieldSlice.Sample, the product stub field on the chain) on a 256^2 grid at the far footprints of ORBIT-COARSE-CAUSE 1, its sd
    //    and the variance per octave.
    // Environment: GFO_RUN=1 (else the tests return at once); GFO_BLOCK (default 256), GFO_OUT (optional CSV dir).
    [TestClass]
    public class GfOrbitCoverExplore
    {
        private static string Env(string name, string fallback)
        {
            string v = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrEmpty(v) ? fallback : v;
        }

        private static string F(double v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }

        // ---------------------------------------------------------------- G

        internal sealed class Block
        {
            internal int Face, Row0, Col0, N;
            internal double KmPerTexel;
            // per texel: Cu amount, deck amount, total cover, RH low, u_p, v_p (regime A), the same Cu / deck at B, tier Cu / deck / total
            internal double[] CuA, DeckA, TotA, RhA, RhM, Up, Vp, CuB, DeckB, UpB, VpB, CuT, DeckT, TotT;
            // block axes per unit texel in local east / north km (col axis, row axis)
            internal double ColE, ColN, RowE, RowN;
        }

        [TestMethod]
        [TestCategory("Explore")]
        public void WeatherCoverEdgesAndBands()
        {
            if (Env("GFO_RUN", "0") != "1") return;
            int bn = int.Parse(Env("GFO_BLOCK", "256"), CultureInfo.InvariantCulture);
            Skeleton s = P19RdfTests.Kerbin();
            SkeletonBody b = s.Body;
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            double step = b.Lattice.KeyframeSeconds;
            double utA = P19RdfTests.KeyUts(16, 2121)[0], utB = utA + step;
            Console.WriteLine("key UT A " + F(utA) + ", B " + F(utB) + " (step " + F(step) + " s); block " + bn + "^2 grid-L0 texels");
            var cache = new RdfGridRasterCache(s);
            var cpuA = new RdfGridCpu(s, utA, cache.Get);
            var cpuB = new RdfGridCpu(s, utB, cache.Get);
            SkeletonSnapshot snapA = s.At(utA), snapB = s.At(utB);
            double[][] places = { new[] { StubPlace.PadLatitudeDeg, StubPlace.PadLongitudeDeg }, new[] { 40.0, -74.56 }, new[] { -42.0, 100.0 }, new[] { 55.0, 20.0 } };
            string outDir = Env("GFO_OUT", "");
            foreach (double[] p in places)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                Block blk = Dump(s, cpuA, cpuB, snapA, snapB, lv, p[0], p[1], bn);
                Console.WriteLine();
                Console.WriteLine("== block at lat " + F(p[0]) + " lon " + F(p[1]) + " (face " + blk.Face + ", rows " + blk.Row0 + "+, cols " + blk.Col0 + "+), "
                                  + F(blk.KmPerTexel) + " km per texel, " + F(watch.Elapsed.TotalSeconds) + " s");
                Report(blk, step);
                if (outDir.Length > 0) WriteCsv(blk, Path.Combine(outDir, "gfo-block-" + F(p[0]) + "_" + F(p[1]) + ".csv"));
            }
        }

        internal static Block Dump(Skeleton s, RdfGridCpu cpuA, RdfGridCpu cpuB, SkeletonSnapshot snapA, SkeletonSnapshot snapB, double lv, double latDeg,
            double lonDeg, int bn)
        {
            int face, row, col;
            L0Cube.Split(L0Cube.TexelAt(latDeg, lonDeg), out face, out row, out col);
            var blk = new Block
            {
                Face = face, N = bn,
                Row0 = Math.Max(0, Math.Min(L0Cube.N - bn, row - bn / 2)),
                Col0 = Math.Max(0, Math.Min(L0Cube.N - bn, col - bn / 2)),
            };
            int n2 = bn * bn;
            blk.CuA = new double[n2];
            blk.DeckA = new double[n2];
            blk.TotA = new double[n2];
            blk.RhA = new double[n2];
            blk.RhM = new double[n2];
            blk.Up = new double[n2];
            blk.Vp = new double[n2];
            blk.CuB = new double[n2];
            blk.DeckB = new double[n2];
            blk.UpB = new double[n2];
            blk.VpB = new double[n2];
            blk.CuT = new double[n2];
            blk.DeckT = new double[n2];
            blk.TotT = new double[n2];
            Parallel.For(0, n2, () => new SkeletonSample(), (i, ls, sc) =>
            {
                int t = L0Cube.Index(blk.Face, blk.Row0 + i / bn, blk.Col0 + i % bn);
                double la, lo;
                P19RdfTests.Arrival(t, out la, out lo);
                var rec = new I1Record();
                var rh = new double[3];
                for (int m = 0; m < 3; m++) rh[m] = Math.Max(0.0, Math.Min(1.0, cpuA.TexelDouble(t, m)));
                RegimeTexel.Diagnose(s, snapA, la, lo, rh[0], rh[1], rh[2], sc, rec, lv);
                blk.CuA[i] = rec.Amount[OverlapRule.GCu];
                blk.DeckA[i] = Math.Min(1.0, rec.Amount[OverlapRule.GSc] + rec.Amount[OverlapRule.GSt] + rec.Amount[OverlapRule.GNs]);
                blk.TotA[i] = rec["total_cover"];
                blk.RhA[i] = rh[0];
                blk.RhM[i] = rh[1];
                blk.Up[i] = rec["u_p"];
                blk.Vp[i] = rec["v_p"];
                for (int m = 0; m < 3; m++) rh[m] = Math.Max(0.0, Math.Min(1.0, cpuB.TexelDouble(t, m)));
                var recB = new I1Record();
                RegimeTexel.Diagnose(s, snapB, la, lo, rh[0], rh[1], rh[2], sc, recB, lv);
                blk.CuB[i] = recB.Amount[OverlapRule.GCu];
                blk.DeckB[i] = Math.Min(1.0, recB.Amount[OverlapRule.GSc] + recB.Amount[OverlapRule.GSt] + recB.Amount[OverlapRule.GNs]);
                blk.UpB[i] = recB["u_p"];
                blk.VpB[i] = recB["v_p"];
                var recT = new I1Record();
                WarpTierTexel.Diagnose(s, snapA, la, lo, sc, recT, lv);
                blk.CuT[i] = recT.Amount[OverlapRule.GCu];
                blk.DeckT[i] = Math.Min(1.0, recT.Amount[OverlapRule.GSc] + recT.Amount[OverlapRule.GSt] + recT.Amount[OverlapRule.GNs]);
                blk.TotT[i] = recT["total_cover"];
                return sc;
            }, sc => { });
            // the block's metric at its centre: the col / row axes in local east / north km
            int c0 = L0Cube.Index(blk.Face, blk.Row0 + bn / 2, blk.Col0 + bn / 2);
            double x0, y0, z0, x1, y1, z1, x2, y2, z2;
            L0Cube.Direction(c0, out x0, out y0, out z0);
            L0Cube.Direction(c0 + 1, out x1, out y1, out z1);
            L0Cube.Direction(c0 + L0Cube.N, out x2, out y2, out z2);
            double r = b0(s) / 1000.0;
            double lat = Math.Atan2(y0, Math.Sqrt(x0 * x0 + z0 * z0)), lon = Math.Atan2(z0, x0);
            double[] east = { -Math.Sin(lon), 0.0, Math.Cos(lon) };
            double[] north = { -Math.Sin(lat) * Math.Cos(lon), Math.Cos(lat), -Math.Sin(lat) * Math.Sin(lon) };
            double[] dc = { (x1 - x0) * r, (y1 - y0) * r, (z1 - z0) * r }, dr = { (x2 - x0) * r, (y2 - y0) * r, (z2 - z0) * r };
            blk.ColE = Dot(dc, east);
            blk.ColN = Dot(dc, north);
            blk.RowE = Dot(dr, east);
            blk.RowN = Dot(dr, north);
            blk.KmPerTexel = Math.Sqrt(0.5 * (Dot(dc, dc) + Dot(dr, dr)));
            return blk;
        }

        private static double b0(Skeleton s) { return s.Body.RadiusM; }

        private static double Dot(double[] a, double[] b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }

        private static double[] Vis(double[] cu, double[] deck)
        {
            var o = new double[cu.Length];
            for (int i = 0; i < o.Length; i++) o[i] = 1.0 - (1.0 - cu[i]) * (1.0 - deck[i]);
            return o;
        }

        private static void Report(Block blk, double step)
        {
            int n = blk.N;
            double km = blk.KmPerTexel;
            double[] visA = Vis(blk.CuA, blk.DeckA), visB = Vis(blk.CuB, blk.DeckB), visT = Vis(blk.CuT, blk.DeckT);
            Console.WriteLine("means: Cu A " + F(blk.CuA.Average()) + ", deck A " + F(blk.DeckA.Average()) + ", total A " + F(blk.TotA.Average()) + ", low vis A "
                              + F(visA.Average()) + "; tier Cu " + F(blk.CuT.Average()) + " deck " + F(blk.DeckT.Average()) + " total " + F(blk.TotT.Average())
                              + "; |v_p| median " + F(Median(blk.Up.Select((u, i) => Math.Sqrt(u * u + blk.Vp[i] * blk.Vp[i])).ToArray())) + " m/s");
            Console.WriteLine("ramp width 0.8 / |grad c| km (p25 / median / p75, texels counted):");
            Line("  L0 regime A low vis", visA, n, km);
            Line("  L0 regime A Cu", blk.CuA, n, km);
            Line("  L0 regime A deck", blk.DeckA, n, km);
            Line("  L0 regime A total", blk.TotA, n, km);
            Line("  L0 regime B low vis", visB, n, km);
            Line("  L0 warp tier low vis", visT, n, km);
            Line("  L0 warp tier total", blk.TotT, n, km);
            EdgeInputs(blk, visA, n, km);
            foreach (double alpha in new[] { 0.25, 0.5 })
            {
                double[] cu = Blend(blk, blk.CuA, blk.CuB, alpha, step), deck = Blend(blk, blk.DeckA, blk.DeckB, alpha, step);
                Line("  chain advected blend alpha " + F(alpha) + " low vis", Vis(cu, deck), n, km);
            }
            // the chain's read at level l (box mips of the L0 texels, bilinear): what the filtering alone does to the L0 edges
            for (int l = 1; l <= 5; l++)
            {
                Line("  chain read level " + l + " (texel " + F(km * (1 << l)) + " km) of regime A low vis", Up(Mip(visA, n, l), n >> l, n), n, km);
                if (l == 2 || l == 4) Line("  chain read level " + l + " of warp tier low vis", Up(Mip(visT, n, l), n >> l, n), n, km);
            }
            // the step edge through the same read (the filter's own width; an ideal sharp L0 edge)
            var stepEdge = new double[n * n];
            for (int i = 0; i < n * n; i++) stepEdge[i] = (i % n) < n / 2 + 0.37 * (i / n) / 8 ? 0.0 : 1.0;
            for (int l = 0; l <= 5; l++)
                Line("  a sharp edge through level " + l, l == 0 ? stepEdge : Up(Mip(stepEdge, n, l), n >> l, n), n, km);
            Console.WriteLine("variance per octave / the 14.7-29 km band (law k^-8/3: x2^(2/3) per octave):");
            Bands("  regime A low vis", visA, n, km);
            Bands("  regime A total", blk.TotA, n, km);
            Bands("  warp tier low vis", visT, n, km);
            Bands("  RH low A", blk.RhA, n, km);
        }

        // At the cover's edge texels (0.3 < c < 0.7): the RH inputs there and their gradients. If the closure on the RH made the edge, the
        // ramp would be the closure's 10-90 % width in r (2 atanh(0.8) / ClosureA = 0.181) over |grad r|; with r ~ RH (the low level) that is
        // 0.181 / |grad RH_low|, printed beside the cover's own ramp (the same 0.8 / |grad c| estimator, tanh-corrected: x 0.8 / 0.181 x
        // the slope ratio).
        private static void EdgeInputs(Block blk, double[] c, int n, double km)
        {
            var rhLow = new List<double>();
            var rhMid = new List<double>();
            var own = new List<double>();
            var fromLow = new List<double>();
            var fromMid = new List<double>();
            double dr = 2.0 * 1.0986 / RegimeReference.ClosureA;
            for (int j = 2; j < n - 2; j++)
            for (int i = 2; i < n - 2; i++)
            {
                int k = j * n + i;
                if (!(c[k] > 0.3 && c[k] < 0.7)) continue;
                double gc = Grad(c, n, i, j, km), gl = Grad(blk.RhA, n, i, j, km), gm = Grad(blk.RhM, n, i, j, km);
                if (!(gc > 1e-9)) continue;
                rhLow.Add(blk.RhA[k]);
                rhMid.Add(blk.RhM[k]);
                own.Add(0.8 / gc);
                fromLow.Add(gl > 1e-9 ? dr / gl : 1e9);
                fromMid.Add(gm > 1e-9 ? dr / gm : 1e9);
            }
            if (own.Count == 0) return;
            Console.WriteLine("  at the low-vis edge texels: RH low median " + F(Median(rhLow.ToArray())) + ", RH mid median " + F(Median(rhMid.ToArray()))
                              + "; ramp km p25/median/p75 own " + Q(own) + ", closure on RH low alone " + Q(fromLow) + ", on RH mid alone " + Q(fromMid));
        }

        private static double Grad(double[] c, int n, int i, int j, double km)
        {
            double gx = (c[j * n + i + 1] - c[j * n + i - 1]) / (2 * km), gy = (c[(j + 1) * n + i] - c[(j - 1) * n + i]) / (2 * km);
            return Math.Sqrt(gx * gx + gy * gy);
        }

        private static string Q(List<double> v)
        {
            double[] s = v.ToArray();
            Array.Sort(s);
            return F(s[s.Length / 4]) + " / " + F(s[s.Length / 2]) + " / " + F(s[3 * s.Length / 4]);
        }

        // FieldChainBake.Texel's blend on the block: A read at x - v_A dtA, B at x + v_B dtB (the pattern velocity read at x), linear at alpha
        private static double[] Blend(Block blk, double[] a, double[] bArr, double alpha, double step)
        {
            int n = blk.N;
            double dtA = alpha * step, dtB = (1.0 - alpha) * step;
            var o = new double[n * n];
            // east / north km -> (col, row) texels: invert [[ColE, RowE], [ColN, RowN]]
            double det = blk.ColE * blk.RowN - blk.RowE * blk.ColN;
            for (int i = 0; i < n * n; i++)
            {
                double ea = -blk.Up[i] * dtA / 1000.0, na = -blk.Vp[i] * dtA / 1000.0, eb = blk.UpB[i] * dtB / 1000.0, nb = blk.VpB[i] * dtB / 1000.0;
                double ca = (ea * blk.RowN - na * blk.RowE) / det, ra = (na * blk.ColE - ea * blk.ColN) / det;
                double cb = (eb * blk.RowN - nb * blk.RowE) / det, rb = (nb * blk.ColE - eb * blk.ColN) / det;
                double x = i % n, y = i / n;
                o[i] = (1.0 - alpha) * Bil(a, n, x + ca, y + ra) + alpha * Bil(bArr, n, x + cb, y + rb);
            }
            return o;
        }

        private static double Bil(double[] v, int n, double x, double y)
        {
            x = Math.Max(0, Math.Min(n - 1.000001, x));
            y = Math.Max(0, Math.Min(n - 1.000001, y));
            int i = (int)x, j = (int)y;
            double fx = x - i, fy = y - j;
            int i1 = Math.Min(n - 1, i + 1), j1 = Math.Min(n - 1, j + 1);
            return (1 - fx) * (1 - fy) * v[j * n + i] + fx * (1 - fy) * v[j * n + i1] + (1 - fx) * fy * v[j1 * n + i] + fx * fy * v[j1 * n + i1];
        }

        internal static double[] Mip(double[] v, int n, int levels)
        {
            double[] c = v;
            for (int l = 0; l < levels; l++)
            {
                int d = n >> 1;
                var o = new double[d * d];
                for (int j = 0; j < d; j++)
                for (int i = 0; i < d; i++)
                    o[j * d + i] = 0.25 * (c[2 * j * n + 2 * i] + c[2 * j * n + 2 * i + 1] + c[(2 * j + 1) * n + 2 * i] + c[(2 * j + 1) * n + 2 * i + 1]);
                c = o;
                n = d;
            }
            return c;
        }

        // bilinear upsample of an m^2 level to n^2 (texel centres aligned as the GPU's mips)
        internal static double[] Up(double[] v, int m, int n)
        {
            if (m == n) return v;
            var o = new double[n * n];
            double k = (double)m / n;
            for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
                o[j * n + i] = Bil(v, m, (i + 0.5) * k - 0.5, (j + 0.5) * k - 0.5);
            return o;
        }

        // 0.8 / |grad c| (km) over the interior texels with lo < c < hi
        internal static double[] Widths(double[] c, int n, double km, double lo = 0.3, double hi = 0.7, double span = 0.8)
        {
            var w = new List<double>();
            for (int j = 2; j < n - 2; j++)
            for (int i = 2; i < n - 2; i++)
            {
                double v = c[j * n + i];
                if (!(v > lo && v < hi)) continue;
                double gx = (c[j * n + i + 1] - c[j * n + i - 1]) / (2 * km), gy = (c[(j + 1) * n + i] - c[(j - 1) * n + i]) / (2 * km);
                double g = Math.Sqrt(gx * gx + gy * gy);
                if (g > 1e-9) w.Add(span / g);
            }
            w.Sort();
            return w.ToArray();
        }

        private static void Line(string name, double[] c, int n, double km, double lo = 0.3, double hi = 0.7, double span = 0.8)
        {
            double[] w = Widths(c, n, km, lo, hi, span);
            if (w.Length == 0)
            {
                Console.WriteLine(name + ": no edge texels");
                return;
            }
            Console.WriteLine(name + ": " + F(w[w.Length / 4]) + " / " + F(w[w.Length / 2]) + " / " + F(w[3 * w.Length / 4]) + " (" + w.Length + ")");
        }

        private static double Median(double[] v)
        {
            double[] s = (double[])v.Clone();
            Array.Sort(s);
            return s[s.Length / 2];
        }

        // variance of the octave bands (pyramid differences), printed normalised to the band whose short end is >= 14 km
        internal static double[] OctaveVariances(double[] v, int n)
        {
            int levels = (int)Math.Round(Math.Log(n, 2)) - 2;
            var ups = new double[levels + 1][];
            for (int l = 0; l <= levels; l++) ups[l] = Up(Mip(v, n, l), n >> l, n);
            var o = new double[levels];
            for (int l = 0; l < levels; l++)
            {
                double s = 0, s2 = 0;
                int c = 0;
                for (int j = 4; j < n - 4; j++)
                for (int i = 4; i < n - 4; i++)
                {
                    double d = ups[l][j * n + i] - ups[l + 1][j * n + i];
                    s += d;
                    s2 += d * d;
                    c++;
                }
                o[l] = s2 / c - (s / c) * (s / c);
            }
            return o;
        }

        internal static void Bands(string name, double[] v, int n, double km, double refKm = 14.0)
        {
            double[] o = OctaveVariances(v, n);
            int r = 0;
            while (r < o.Length - 1 && km * (1 << r) < refKm * 0.99) r++;
            var sb = new StringBuilder(name + " (ref band " + F(km * (1 << r)) + "-" + F(km * (2 << r)) + " km, var " + o[r].ToString("0.###E0", CultureInfo.InvariantCulture) + "):");
            for (int l = 0; l < o.Length; l++)
                sb.Append(" " + F(km * (1 << l)) + "-" + F(km * (2 << l)) + " " + F(o[l] / Math.Max(o[r], 1e-30)) + " (law " + F(Math.Pow(2.0, 2.0 / 3.0 * (l - r))) + ")");
            double tot = 0, mean = v.Average();
            foreach (double x in v) tot += (x - mean) * (x - mean);
            sb.Append("; sd " + F(Math.Sqrt(tot / v.Length)));
            Console.WriteLine(sb.ToString());
        }

        private static void WriteCsv(Block blk, string path)
        {
            var sb = new StringBuilder("i,j,cuA,deckA,totA,rhA,up,vp,cuB,deckB,cuT,deckT,totT\n");
            for (int k = 0; k < blk.N * blk.N; k++)
                sb.AppendLine(string.Join(",", new double[] { k % blk.N, k / blk.N, blk.CuA[k], blk.DeckA[k], blk.TotA[k], blk.RhA[k], blk.Up[k], blk.Vp[k], blk.CuB[k], blk.DeckB[k], blk.CuT[k], blk.DeckT[k], blk.TotT[k] }
                    .Select(v => v.ToString("0.####", CultureInfo.InvariantCulture))));
            File.WriteAllText(path, sb.ToString());
        }

        // ---------------------------------------------------------------- C

        // C cause analysis: Fs7FieldTests.TheSameFieldServesNearAndFar (b)'s sequence (Random(31) after part (a)'s 800 draws), the five
        // worst |c(w) - c(1.02 w)| pairs with the dome's state at both footprints
        [TestMethod]
        [TestCategory("Explore")]
        public void NearFarJumpPairs()
        {
            if (Env("GFO_RUN", "0") != "1") return;
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldType cu = f.Types[0];
            var r = new Random(31);
            for (int i = 0; i < 800; i++) r.NextDouble();
            var rows = new List<Tuple<double, string>>();
            for (int i = 0; i < 2000; i++)
            {
                float x = (float)r.NextDouble() * 4f * f.Foot.PeriodM, y = (float)r.NextDouble() * 4f * f.Foot.PeriodM;
                float zz = cu.BaseM + (float)r.NextDouble() * (cu.TopM - cu.BaseM), cover = 0.1f + 0.8f * (float)r.NextDouble();
                float w = (float)Math.Pow(2.0, 13.0 * r.NextDouble());
                float a = f.DomeShare(cu, cover, x, y, zz, w, 0f, 0f, true);
                string sa = State(f, cu, w);
                float b = f.DomeShare(cu, cover, x, y, zz, 1.02f * w, 0f, 0f, true);
                string sB = State(f, cu, 1.02f * w);
                rows.Add(Tuple.Create((double)Math.Abs(a - b), "jump " + F(Math.Abs(a - b)) + " w " + F(w) + " cover " + F(cover) + " z-base " + F(zz - cu.BaseM)
                                                               + " | c " + F(a) + " " + sa + " | c " + F(b) + " " + sB));
            }
            foreach (var t in rows.OrderByDescending(t => t.Item1).Take(8)) Console.WriteLine(t.Item2);
            Console.WriteLine("count > 0.05: " + rows.Count(t => t.Item1 > 0.05) + ", > 0.03: " + rows.Count(t => t.Item1 > 0.03));
            // the worst pair scanned in 40 steps of w x 1.0005 (a switch jumps in one step, a slope spreads over all) and the body's lower
            // edge: the share against z in 0.25 m steps at w
            r = new Random(31);
            for (int i = 0; i < 800; i++) r.NextDouble();
            double worst = -1;
            float[] best = null;
            for (int i = 0; i < 2000; i++)
            {
                float x = (float)r.NextDouble() * 4f * f.Foot.PeriodM, y = (float)r.NextDouble() * 4f * f.Foot.PeriodM;
                float zz = cu.BaseM + (float)r.NextDouble() * (cu.TopM - cu.BaseM), cover = 0.1f + 0.8f * (float)r.NextDouble();
                float w = (float)Math.Pow(2.0, 13.0 * r.NextDouble());
                double j = Math.Abs(f.DomeShare(cu, cover, x, y, zz, w, 0f, 0f, false) - f.DomeShare(cu, cover, x, y, zz, 1.02f * w, 0f, 0f, false));
                if (j > worst)
                {
                    worst = j;
                    best = new[] { x, y, zz, cover, w };
                }
            }
            var sb = new StringBuilder("worst pair scan c(w x 1.0005^k), k 0..40:");
            float prev = float.NaN, maxStep = 0f;
            for (int k = 0; k <= 40; k++)
            {
                float c = f.DomeShare(cu, best[3], best[0], best[1], best[2], best[4] * (float)Math.Pow(1.0005, k), 0f, 0f, false);
                sb.Append(" " + F(c));
                if (!float.IsNaN(prev)) maxStep = Math.Max(maxStep, Math.Abs(c - prev));
                prev = c;
            }
            Console.WriteLine(sb + "; largest single step " + F(maxStep));
            sb = new StringBuilder("share against z - z0 (m) at w: ");
            for (int k = -12; k <= 12; k++)
                sb.Append(" " + F(k * 0.5) + ":" + F(f.DomeShare(cu, best[3], best[0], best[1], best[2] + 0.5f * k, best[4], 0f, 0f, false)));
            Console.WriteLine(sb + "; BandM " + F(cu.BandM));
        }

        private static string State(DensityFieldSlice f, FieldType t, float w)
        {
            return "lod " + F(f.LastFootLod) + " beta " + F(DensityFieldSlice.FarWeight(w, f.Foot.TexelM / t.FootScale)) + " soft " + F(f.FarSoftFactor(t, w)) + " g "
                   + F(f.LastFoot[0]) + " m " + F(f.LastFoot[2]) + " a " + F(f.LastFoot[3]) + " q/b " + F(f.LastQOverB) + " qd " + F(f.LastDomeQ) + " S " + F(f.LastSizeS)
                   + " disp " + F(f.LastDisp);
        }

        // one test per state (each Build calibrates for ~4 min; the runner's hang guard is 10 min per test)
        [TestMethod]
        [TestCategory("Explore")]
        public void NoiseBandsWithOneModulationOctave() { NoiseBands(false); }

        [TestMethod]
        [TestCategory("Explore")]
        public void NoiseBandsWithTwoModulationOctaves() { NoiseBands(true); }

        private static void NoiseBands(bool two)
        {
            if (Env("GFO_RUN", "0") != "1") return;
            bool keep = FootprintField.ModTwoOctaves;
            try
            {
                {
                    FootprintField.ModTwoOctaves = two;
                    DensityFieldSlice f = StubField();
                    Console.WriteLine();
                    Console.WriteLine("== modulation " + (two ? "two octaves" : "one octave") + ": band " + F(f.Foot.LambdaMinM) + "-" + F(f.Foot.LambdaMaxM)
                                      + " m, mod texel " + F(f.Foot.ModTexelM) + " m");
                    // the far footprints of ORBIT-COARSE-CAUSE 1 (m): 100 km nadir, 300 km nadir, 300 km limb slant, map
                    foreach (float w in new[] { 100f, 290f, 650f, 990f })
                    {
                        const int n = 128;
                        float dx = Math.Max(w, 250f);
                        var c = new double[n * n];
                        int hz = 6;
                        FieldType t = f.Types[0];
                        for (int j = 0; j < n; j++)
                        for (int i = 0; i < n; i++)
                        {
                            float px = (i - n / 2) * dx, py = (j - n / 2) * dx;
                            double sum = 0;
                            for (int k = 0; k < hz; k++)
                            {
                                float pz = t.BaseM + (k + 0.5f) / hz * (t.TopM - t.BaseM);
                                float clear;
                                sum += f.Sample(px, py, pz, w, 0f, 0f, 0f, 1f, 0f, out clear).CVol;
                            }
                            c[j * n + i] = sum / hz;
                        }
                        Bands("  w " + F(w) + " m (grid " + F(dx) + " m), layer-mean volume cover, mean " + F(c.Average()), c, n, dx / 1000.0, 4.0 * dx / 1000.0);
                    }
                }
            }
            finally
            {
                FootprintField.ModTwoOctaves = keep;
            }
        }

        private static DensityFieldSlice StubField()
        {
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, ScaleSheet.ProductVariant);
            double[] k =
            {
                240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
            };
            StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(k).ColumnAt(StubPlace.LatitudeDeg));
            DensityFieldSlice f = DensityFieldSlice.Build(stub);
            f.Vertical = ReDefinition.Atmospheres.DensityField.Terrain.FieldVerticalMap.TwoBase(f.Map, 0, 0f, 150f, -10000f, f.GroundM,
                ReDefinition.Atmospheres.DensityField.Terrain.FieldVerticalMap.StubBlendDepthM(f.Types, f.GroundM, sheet.Sv));
            f.SetWeather(FieldChainRead.FromChart(f.Map, f.Vertical, S0MarchPoses.Place, L0Cube.N, f.Types[0].BaseM, f.Types[1].BaseM));
            return f;
        }
    }
}
