using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P21C COVER PACKAGE: THE PER-BAND COVER TABLE against CALIPSO-GOCCP (D-REAL-1 (1); P2-v4 T1 "low/mid/high cover per 10-degree band
    // (CALIPSO-GOCCP classes) > 0.05 off"; P14-TARGETS T1-2 band values). Measurement only (category Explore, not gated); production code
    // is read, never changed. Output: the console and, when P21C_OUT is set, that file.
    // THE PRODUCT MEASURED: the gridded RDF at trajectory density 1/9 (D-RDF-3), its DOUBLE reference (RdfTrace over RdfGridField over CPU
    //   rasters), upsampled to the grid-L0 texel by the production bilinear (RdfGrid.Upsample), then RegimeTexel.Diagnose at the texel
    //   centre. So the 1/9 density cover bias (D-RDF-3) is inside the numbers.
    // THE SAMPLE: per key UT, per 10-degree |lat| band and hemisphere, PerBand points uniform in AREA inside the band (sin(lat) uniform,
    //   lon uniform), each read at its grid-L0 texel (L0Cube.TexelAt). Band means are therefore area means (L0Cube texels are not equal-area).
    // THE MEASURE (G3-CHECK 2): CALIPSO-GOCCP counts a profile in EVERY class in which the lidar DETECTS a cloudy bin (Chepfer et al. 2010,
    //   preprint p. 6 section 2b (i)); the lidar is "fully attenuated" below a cumulative optical depth "on the order of 3" from the top
    //   (ibid. p. 15). So the column's independent parts (Cb, Cu, the high layer, Ns or else the low and mid layers at random: the column
    //   rule's parts, G3-COVER-SPLIT 1) are enumerated; per configuration the cloudy bins are read from the top down until the cumulative
    //   in-cloud optical depth (I1 tau_E, spread evenly over each part's depth) reaches AttenuationTau; a class is cloudy if a detected
    //   cloudy bin lies in it (class bounds 3.2 / 6.5 km reference: the GOCCP page, P14 T1-2). Both ends are printed beside it (no
    //   attenuation = layer presence; full attenuation below the topmost part).
    [TestClass]
    public class P21CCoverExplore
    {
        private const int Keys = 4, PerBand = 60, Bands = 9;
        // CH10 p. 15: "the lidar signal is fully attenuated below 8 km ..., meaning that the mean cloud optical depth between 8 and 17 km is
        // typically on the order of 3" [SRC]
        private const double AttenuationTau = 3.0;
        private const double ClassLowTopE = 3200.0, ClassMidTopE = 6500.0, BinE = 50.0, ColumnTopE = 12000.0;
        private const int Ci = 0, Cc = 1, Cs = 2, Ac = 3, As = 4, Ns = 5, Sc = 6, St = 7, Cu = 8, Cb = 9;
        private static readonly string[] Genus = { "Ci", "Cc", "Cs", "Ac", "As", "Ns", "Sc", "St", "Cu", "Cb" };

        // P14-TARGETS T1-2 band values (GOCCP v3.1.2 MAM+SON, symmetrised): total, low, mid, high
        private static readonly double[,] Goccp =
        {
            { 0.680, 0.271, 0.159, 0.452 }, { 0.589, 0.304, 0.112, 0.321 }, { 0.553, 0.319, 0.114, 0.256 }, { 0.651, 0.367, 0.147, 0.326 },
            { 0.751, 0.445, 0.219, 0.348 }, { 0.820, 0.523, 0.300, 0.322 }, { 0.795, 0.521, 0.320, 0.277 }, { 0.654, 0.432, 0.275, 0.220 },
            { 0.580, 0.383, 0.238, 0.174 },
        };

        private static string F(double v, string fmt = "0.000") { return v.ToString(fmt, CultureInfo.InvariantCulture); }

        private static double Clamp01(double x) { return x < 0.0 ? 0.0 : (x > 1.0 ? 1.0 : x); }

        private sealed class Row
        {
            internal int Band, Key;
            internal double LatDeg, Water;
            internal readonly double[] Rh = new double[3];
            internal I1Record Rec;
            internal double Total;
            internal readonly double[] Lidar = new double[3], NoAtt = new double[3], FullAtt = new double[3];
        }

        private static int ClassOf(double zE) { return zE < ClassLowTopE ? 0 : (zE < ClassMidTopE ? 1 : 2); }

        // THE LIDAR VIEW of one record (see the class comment). Parts: 0 Cb, 1 Cu, 2 high layer, 3 Ns, 4 low layer, 5 mid layer; the low and
        // mid layers only outside Ns (their amounts / (1 - Ns), as the column rule), the rest independent.
        internal static void LidarView(I1Record r, double sv, double tauAtt, double[] lidar, double[] noAtt, double[] fullAtt)
        {
            double[] a = r.Amount.Select(x => (double)x).ToArray();
            double ns = Clamp01(a[Ns]), outside = 1.0 - ns;
            Func<int[], double[]> layer = gs =>
            {
                double am = 0.0, b = double.MaxValue, t = double.MinValue, tau = 0.0;
                foreach (int g in gs)
                {
                    if (!(a[g] > 0.0)) continue;
                    am += a[g];
                    b = Math.Min(b, r.BaseM[g] * sv);
                    t = Math.Max(t, r.TopM[g] * sv);
                    tau += a[g] * r.TauE[g];
                }
                return am > 0.0 ? new[] { Math.Min(1.0, am), b, t, tau / am } : new[] { 0.0, 0.0, 0.0, 0.0 };
            };
            double[] hi = layer(new[] { Ci, Cc, Cs }), lo = layer(new[] { St, Sc }), mi = layer(new[] { Ac, As });
            double[] p = { Clamp01(a[Cb]), Clamp01(a[Cu]), hi[0], ns, outside > 1e-9 ? Math.Min(1.0, lo[0] / outside) : 0.0, outside > 1e-9 ? Math.Min(1.0, mi[0] / outside) : 0.0 };
            double[] pb = { r.BaseM[Cb] * sv, r.BaseM[Cu] * sv, hi[1], r.BaseM[Ns] * sv, lo[1], mi[1] };
            double[] pt = { r.TopM[Cb] * sv, r.TopM[Cu] * sv, hi[2], r.TopM[Ns] * sv, lo[2], mi[2] };
            double[] ptau = { r.TauE[Cb], r.TauE[Cu], hi[3], r.TauE[Ns], lo[3], mi[3] };
            Array.Clear(lidar, 0, 3);
            Array.Clear(noAtt, 0, 3);
            Array.Clear(fullAtt, 0, 3);
            int nb = (int)(ColumnTopE / BinE);
            var ext = new double[nb];
            for (int mask = 0; mask < 64; mask++)
            {
                bool nsOn = (mask & 8) != 0;
                if (nsOn && ((mask & 16) != 0 || (mask & 32) != 0)) continue;
                double pr = 1.0;
                for (int q = 0; q < 6; q++)
                {
                    bool on = (mask & (1 << q)) != 0;
                    double pq = p[q];
                    if (q == 4 || q == 5)
                    {
                        if (nsOn) continue;
                        pr *= on ? pq : 1.0 - pq;
                    }
                    else if (q == 3) pr *= on ? pq : 1.0 - pq;
                    else pr *= on ? pq : 1.0 - pq;
                }
                if (!(pr > 0.0)) continue;
                Array.Clear(ext, 0, nb);
                bool any = false;
                int topPart = -1;
                var seen = new bool[3];
                for (int q = 0; q < 6; q++)
                {
                    if ((mask & (1 << q)) == 0 || !(p[q] > 0.0) || !(pt[q] > pb[q])) continue;
                    any = true;
                    if (topPart < 0 || pt[q] > pt[topPart]) topPart = q;
                    double perM = ptau[q] / (pt[q] - pb[q]);
                    for (int k = 0; k < nb; k++)
                    {
                        double z0 = k * BinE, z1 = z0 + BinE;
                        double ov = Math.Min(z1, pt[q]) - Math.Max(z0, pb[q]);
                        if (ov > 0.0) ext[k] += perM * ov;
                    }
                    for (int c = 0; c < 3; c++)
                    {
                        double lo0 = c == 0 ? double.MinValue : (c == 1 ? ClassLowTopE : ClassMidTopE), hi0 = c == 0 ? ClassLowTopE : (c == 1 ? ClassMidTopE : double.MaxValue);
                        if (pt[q] > lo0 && pb[q] < hi0) seen[c] = true;
                    }
                }
                if (!any) continue;
                for (int c = 0; c < 3; c++) if (seen[c]) noAtt[c] += pr;
                fullAtt[ClassOf(pt[topPart] - 1e-6)] += pr;
                var det = new bool[3];
                double cum = 0.0;
                for (int k = nb - 1; k >= 0 && cum < tauAtt; k--)
                {
                    if (ext[k] > 0.0) det[ClassOf(k * BinE + 0.5 * BinE)] = true;
                    cum += ext[k];
                }
                for (int c = 0; c < 3; c++) if (det[c]) lidar[c] += pr;
            }
        }

        [TestMethod, TestCategory("Explore")]
        public void TheCoverPerBandAgainstGoccp()
        {
            Skeleton s = P19RdfTests.Kerbin();
            SkeletonBody b = s.Body;
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            double sv = b.Sv;
            double[] keyUts = P19RdfTests.KeyUts(Keys, 2121);
            var rows = new List<Row>();
            var o = new StringBuilder();
            Action<string> W = line =>
            {
                Console.WriteLine(line);
                o.AppendLine(line);
            };
            for (int k = 0; k < Keys; k++)
            {
                double ut = keyUts[k];
                var rng = new Random(2121 + k);
                var pts = new List<Row>();
                for (int bnd = 0; bnd < Bands; bnd++)
                    for (int hemi = 0; hemi < 2; hemi++)
                        for (int i = 0; i < PerBand; i++)
                        {
                            double s0 = Math.Sin(bnd * 10.0 * Math.PI / 180.0), s1 = Math.Sin((bnd + 1) * 10.0 * Math.PI / 180.0);
                            double lat = Math.Asin(s0 + rng.NextDouble() * (s1 - s0)) * 180.0 / Math.PI * (hemi == 0 ? 1.0 : -1.0);
                            double lon = rng.NextDouble() * 360.0 - 180.0;
                            pts.Add(new Row { Band = bnd, Key = k, LatDeg = lat, Rec = new I1Record() });
                            pts[pts.Count - 1].Water = lon; // temporarily the longitude
                        }
                var cache = new RdfGridRasterCache(s);
                var cpu = new RdfGridCpu(s, ut, cache.Get);
                SkeletonSnapshot snap = s.At(ut);
                Parallel.For(0, pts.Count, () => new SkeletonSample(), (i, ls, sc) =>
                {
                    Row r = pts[i];
                    int texel = L0Cube.TexelAt(r.LatDeg, r.Water);
                    double la, lo;
                    P19RdfTests.Arrival(texel, out la, out lo);
                    for (int m = 0; m < 3; m++) r.Rh[m] = Clamp01(cpu.TexelDouble(texel, m));
                    RegimeTexel.Diagnose(s, snap, la, lo, r.Rh[0], r.Rh[1], r.Rh[2], sc, r.Rec, lv);
                    r.LatDeg = la * 180.0 / Math.PI;
                    r.Water = b.WaterAt(la, lo);
                    r.Total = r.Rec["total_cover"];
                    LidarView(r.Rec, sv, AttenuationTau, r.Lidar, r.NoAtt, r.FullAtt);
                    return sc;
                }, sc => { });
                rows.AddRange(pts);
                Console.WriteLine("key " + k + " UT " + ut + ": rasters " + cache.Count + ", nodes traced " + cpu.NodesTracedDouble);
                cache.Clear();
            }

            W("P21C cover per band: " + rows.Count + " texels (" + Keys + " key UTs, seed 2121, " + PerBand + " per band and hemisphere, area-uniform), gridded RDF 1/9 double "
              + "reference, production diagnosis; s_v " + F(sv, "0.00") + ", L_v body " + F(lv, "0") + " m; lidar attenuation tau " + F(AttenuationTau, "0.0"));
            W("band   | total  GOCCP  d     | low    GOCCP  d     | mid    GOCCP  d     | high   GOCCP  d     | low no-att/full | mid no-att/full | RH l/m/h        | Sc    St    Cu    Cb    Ns   | water");
            int pass = 0, judged = 0;
            var fails = new List<string>();
            double gT = 0, gL = 0, gM = 0, gH = 0, wsum = 0;
            for (int bnd = 0; bnd < Bands; bnd++)
            {
                Row[] br = rows.Where(r => r.Band == bnd).ToArray();
                double t = br.Average(r => r.Total), l = br.Average(r => r.Lidar[0]), m = br.Average(r => r.Lidar[1]), h = br.Average(r => r.Lidar[2]);
                double[] v = { t, l, m, h };
                var d = new double[4];
                for (int q = 0; q < 4; q++) d[q] = v[q] - Goccp[bnd, q];
                bool judge = bnd < 7;
                string flags = "";
                for (int q = 0; q < 4; q++)
                {
                    bool ok = Math.Abs(d[q]) <= 0.05;
                    if (judge)
                    {
                        judged++;
                        if (ok) pass++;
                        else fails.Add((bnd * 10) + "-" + (bnd * 10 + 10) + " " + new[] { "total", "low", "mid", "high" }[q] + " " + F(d[q], "+0.000;-0.000"));
                    }
                    flags += ok ? " " : "*";
                }
                Func<int, double> gm = g => br.Average(r => (double)r.Rec.Amount[g]);
                W(((bnd * 10) + "-" + (bnd * 10 + 10)).PadRight(6) + " | " + F(t) + "  " + F(Goccp[bnd, 0]) + " " + F(d[0], "+0.00;-0.00") + flags[0] + " | " + F(l) + "  " + F(Goccp[bnd, 1]) + " "
                  + F(d[1], "+0.00;-0.00") + flags[1] + " | " + F(m) + "  " + F(Goccp[bnd, 2]) + " " + F(d[2], "+0.00;-0.00") + flags[2] + " | " + F(h) + "  " + F(Goccp[bnd, 3]) + " "
                  + F(d[3], "+0.00;-0.00") + flags[3] + " | " + F(br.Average(r => r.NoAtt[0]), "0.00") + " / " + F(br.Average(r => r.FullAtt[0]), "0.00") + "     | "
                  + F(br.Average(r => r.NoAtt[1]), "0.00") + " / " + F(br.Average(r => r.FullAtt[1]), "0.00") + "     | " + F(br.Average(r => r.Rh[0]), "0.00") + "/" + F(br.Average(r => r.Rh[1]), "0.00")
                  + "/" + F(br.Average(r => r.Rh[2]), "0.00") + "  | " + F(gm(Sc)) + " " + F(gm(St)) + " " + F(gm(Cu)) + " " + F(gm(Cb)) + " " + F(gm(Ns)) + " | " + F(br.Average(r => r.Water), "0.00")
                  + (judge ? "" : "  (not judged: P2 T1 70-90 'not resolved')"));
                double wb = Math.Sin((bnd + 1) * 10.0 * Math.PI / 180.0) - Math.Sin(bnd * 10.0 * Math.PI / 180.0);
                gT += wb * t;
                gL += wb * l;
                gM += wb * m;
                gH += wb * h;
                wsum += wb;
            }
            W("global (band means area-weighted): total " + F(gT / wsum) + " (T1-1 0.68), low " + F(gL / wsum) + " (0.372), mid " + F(gM / wsum) + " (0.182), high " + F(gH / wsum) + " (0.329)");
            W("judged 0-70 deg: " + pass + " of " + judged + " within 0.05; misses: " + (fails.Count == 0 ? "none" : string.Join(", ", fails)));
            // the low regimes over water: Cu-dominated (Cu > Sc + St and low cloud > 0.05) and Sc/St-dominated texels per band
            W("low regime over water (water > 0.5): share of texels Cu-dominated / Sc+St-dominated (low cloud > 0.05)");
            for (int bnd = 0; bnd < Bands; bnd++)
            {
                Row[] br = rows.Where(r => r.Band == bnd && r.Water > 0.5).ToArray();
                if (br.Length == 0) continue;
                double cuDom = br.Count(r => r.Rec.Amount[Cu] + r.Rec.Amount[Sc] + r.Rec.Amount[St] > 0.05f && r.Rec.Amount[Cu] > r.Rec.Amount[Sc] + r.Rec.Amount[St]) / (double)br.Length;
                double scDom = br.Count(r => r.Rec.Amount[Cu] + r.Rec.Amount[Sc] + r.Rec.Amount[St] > 0.05f && r.Rec.Amount[Cu] <= r.Rec.Amount[Sc] + r.Rec.Amount[St]) / (double)br.Length;
                W("  " + ((bnd * 10) + "-" + (bnd * 10 + 10)).PadRight(6) + " n " + br.Length + ": Cu-dominated " + F(cuDom, "0.00") + ", Sc/St-dominated " + F(scDom, "0.00")
                  + "; mean EIS " + F(br.Average(r => (double)r.Rec["eis"]), "0.0") + " K, BL depth " + F(br.Average(r => (double)r.Rec["bl_depth"]) * sv, "0") + " m ref");
            }
            W("genus means (area-weighted by band): " + string.Join(", ", Enumerable.Range(0, 10).Select(g =>
            {
                double acc = 0;
                for (int bnd = 0; bnd < Bands; bnd++)
                {
                    double wb = Math.Sin((bnd + 1) * 10.0 * Math.PI / 180.0) - Math.Sin(bnd * 10.0 * Math.PI / 180.0);
                    acc += wb * rows.Where(r => r.Band == bnd).Average(r => (double)r.Rec.Amount[g]);
                }
                return Genus[g] + " " + F(acc / wsum);
            })));
            string path = Environment.GetEnvironmentVariable("P21C_OUT");
            if (!string.IsNullOrEmpty(path)) File.WriteAllText(path, o.ToString());
        }
    }
}
