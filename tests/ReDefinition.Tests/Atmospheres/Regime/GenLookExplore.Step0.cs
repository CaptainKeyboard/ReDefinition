using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // GENERATOR-DESIGN STEP 0 (test only, production code read only): (a) the G1-0 back-trajectory diagnostic - the gridded float trace
    // (RdfGridTraceFloat.Advance one iteration at a time) recorded per applied step, the RH history rebuilt forward from the trace's own
    // affine source / cap terms (checked against the trace's arrival RH), each point placed in the arrival template's frame at its own UT
    // (system-relative: along / n of the cold front); (b) the tropical streaks: objects, genus, MCS anvil share and their back-trajectories;
    // (c) the design's metrics (N4-N15) with today's values as the baseline (no pass bars).
    public partial class GenLookExplore
    {
        private const double KmDeg = 111.2;
        private const int MaxPerCategory = 240;

        // ---------------------------------------------------------------- the snapshot + raster cache (snapshots kept for the frames)

        private sealed class SnapRasterCache
        {
            private readonly Skel sk;
            private readonly object gate = new object();
            private readonly Dictionary<long, SkeletonSnapshot> snaps = new Dictionary<long, SkeletonSnapshot>();
            private readonly ConcurrentDictionary<long, Lazy<RdfGridRaster>> map = new ConcurrentDictionary<long, Lazy<RdfGridRaster>>();

            internal SnapRasterCache(Skel s) { sk = s; }

            internal SkeletonSnapshot Snap(long i)
            {
                lock (gate)
                {
                    SkeletonSnapshot x;
                    if (snaps.TryGetValue(i, out x)) return x;
                    x = sk.At(i * sk.Body.Lattice.KeyframeSeconds);
                    snaps[i] = x;
                    return x;
                }
            }

            internal RdfGridRaster Get(long index)
            {
                return map.GetOrAdd(index, i => new Lazy<RdfGridRaster>(() => RdfGridRaster.Build(sk, Snap(i), i))).Value;
            }
        }

        // ---------------------------------------------------------------- the baseline table

        private sealed class Baseline
        {
            private readonly List<string> order = new List<string>();
            private readonly Dictionary<string, List<double>> v = new Dictionary<string, List<double>>();

            internal void Add(string k, double x)
            {
                List<double> l;
                if (!v.TryGetValue(k, out l))
                {
                    l = new List<double>();
                    v[k] = l;
                    order.Add(k);
                }
                l.Add(x);
            }

            internal string Table(string[] cols)
            {
                var sb = new StringBuilder("## BASELINE (today's values; no pass bars)\n| metric | " + string.Join(" | ", cols) + " | mean |\n|---|" + string.Concat(cols.Select(c => "---|")) + "---|\n");
                foreach (string k in order)
                {
                    List<double> l = v[k];
                    var cells = new string[cols.Length];
                    for (int i = 0; i < cols.Length; i++) cells[i] = i < l.Count && l.Count == cols.Length ? Fx(l[i]) : (i == 0 && l.Count == 1 ? Fx(l[0]) : "");
                    var fin = l.Where(x => !double.IsNaN(x)).ToList();
                    sb.AppendLine("| " + k + " | " + string.Join(" | ", cells) + " | " + (fin.Count > 0 ? Fx(fin.Average()) : "nan") + " |");
                }
                return sb.ToString();
            }
        }

        private static string Fx(double x) { return double.IsNaN(x) ? "nan" : x.ToString(Math.Abs(x) >= 100 ? "0" : "0.###", CultureInfo.InvariantCulture); }

        private static double Median(IEnumerable<double> xs)
        {
            var a = xs.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToArray();
            if (a.Length == 0) return double.NaN;
            return a.Length % 2 == 1 ? a[a.Length / 2] : 0.5 * (a[a.Length / 2 - 1] + a[a.Length / 2]);
        }

        private static double Quantile(IEnumerable<double> xs, double q)
        {
            var a = xs.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToArray();
            if (a.Length == 0) return double.NaN;
            double p = q * (a.Length - 1);
            int i = (int)Math.Floor(p);
            return i + 1 < a.Length ? a[i] + (p - i) * (a[i + 1] - a[i]) : a[i];
        }

        private static double Share(IEnumerable<bool> xs)
        {
            int n = 0, t = 0;
            foreach (bool x in xs)
            {
                n++;
                if (x) t++;
            }
            return n > 0 ? (double)t / n : double.NaN;
        }

        // ---------------------------------------------------------------- the cold-front frame

        private static void BandFrame(in CycloneTemplate s, double lat, double lon, out double along, out double n, out double rho)
        {
            double x, y;
            CycloneTemplates.LatLonToFrame(s, lat, lon, out x, out y);
            along = -x * s.SinTc - y * s.CosTc;
            double nRaw = x * s.CosTc - y * s.SinTc;
            n = nRaw - s.Kappa * along * along;
            rho = Math.Sqrt(x * x + y * y);
        }

        private static double SlabWarmEdge(in CycloneTemplate s) { return 0.25 * s.Wc + Math.Max(0.25 * s.Wc, s.MinW); }
        private static double SlabColdEdge(in CycloneTemplate s) { return 0.5 * s.Wc + Math.Max(0.5 * s.Wc, s.MinW); }

        // 1 on the band (ColdFront >= 0.5), 2 / 3 at 4-5 deg (~500 km Eq) off a band on its cold / warm side (along 0.15-0.85 Lc, ColdFront < 0.2)
        internal static float BandClass(SkeletonSnapshot snap, double R, double lat, double lon, double coldFront)
        {
            if (coldFront >= 0.5) return 1f;
            if (coldFront >= 0.2) return 0f;
            double sinLat = Math.Sin(lat), cosLat = Math.Cos(lat);
            double lo4 = 4.0 * Math.PI / 180.0 * R, hi5 = 5.0 * Math.PI / 180.0 * R;
            CycloneTemplate[] t = snap.Templates;
            if (t == null) return 0f;
            for (int i = 0; i < t.Length; i++)
            {
                if (!t[i].Valid || t[i].HeadOnly || t[i].GD > 0.5 || !CycloneTemplates.InReach(t[i], sinLat, cosLat, lon)) continue;
                double along, n, rho;
                BandFrame(t[i], lat, lon, out along, out n, out rho);
                if (along < 0.15 * t[i].Lc || along > 0.85 * t[i].Lc) continue;
                double an = Math.Abs(n);
                if (an >= lo4 && an <= hi5) return n < 0.0 ? 2f : 3f;
            }
            return 0f;
        }

        // ---------------------------------------------------------------- grid helpers

        private static double LatOf(int row, double deg) { return 90.0 - (row + 0.5) * deg; }
        private static double LonOf(int col, double deg) { return -180.0 + (col + 0.5) * deg; }

        private static int[] Label(Func<int, bool> mask, int w, int h, out int n)
        {
            var lab = new int[w * h];
            n = 0;
            var q = new Queue<int>();
            var nb = new int[4];
            for (int i = 0; i < w * h; i++)
            {
                if (lab[i] != 0 || !mask(i)) continue;
                n++;
                lab[i] = n;
                q.Enqueue(i);
                while (q.Count > 0)
                {
                    int c = q.Dequeue();
                    int x = c % w, y = c / w;
                    nb[0] = y * w + (x + 1) % w;
                    nb[1] = y * w + (x + w - 1) % w;
                    nb[2] = y > 0 ? c - w : -1;
                    nb[3] = y < h - 1 ? c + w : -1;
                    foreach (int d in nb)
                        if (d >= 0 && lab[d] == 0 && mask(d))
                        {
                            lab[d] = n;
                            q.Enqueue(d);
                        }
                }
            }
            return lab;
        }

        private sealed class Obj
        {
            internal int Id, Px;
            internal double AreaKm2, Lat, Lon, Length, Width, Aspect, AxisDeg;
            internal List<int> Pix = new List<int>();
        }

        private static List<Obj> Objects(int[] lab, int n, int w, int h, double deg)
        {
            var objs = new Obj[n + 1];
            for (int i = 0; i < lab.Length; i++)
            {
                if (lab[i] == 0) continue;
                Obj o = objs[lab[i]] ?? (objs[lab[i]] = new Obj { Id = lab[i] });
                o.Pix.Add(i);
            }
            var res = new List<Obj>();
            foreach (Obj o in objs)
            {
                if (o == null) continue;
                o.Px = o.Pix.Count;
                double sx = 0, sy = 0, sw = 0, a = 0;
                foreach (int i in o.Pix)
                {
                    double la = LatOf(i / w, deg), lo = LonOf(i % w, deg) * Math.PI / 180.0, cw = Math.Cos(la * Math.PI / 180.0);
                    sx += Math.Cos(lo);
                    sy += Math.Sin(lo);
                    sw += la;
                    a += cw * deg * KmDeg * deg * KmDeg;
                }
                o.AreaKm2 = a;
                o.Lat = sw / o.Px;
                o.Lon = Math.Atan2(sy, sx) * 180.0 / Math.PI;
                // PCA in km about the mean (genlook_metrics.py's length = 4 sd of the major axis)
                double mx = 0, my = 0;
                var X = new double[o.Px];
                var Y = new double[o.Px];
                for (int k = 0; k < o.Px; k++)
                {
                    int i = o.Pix[k];
                    double la = LatOf(i / w, deg), lo = LonOf(i % w, deg);
                    double dl = ((lo - o.Lon + 540.0) % 360.0) - 180.0;
                    X[k] = dl * Math.Cos(la * Math.PI / 180.0) * KmDeg;
                    Y[k] = (la - o.Lat) * KmDeg;
                    mx += X[k];
                    my += Y[k];
                }
                mx /= o.Px;
                my /= o.Px;
                double cxx = 0, cyy = 0, cxy = 0;
                for (int k = 0; k < o.Px; k++)
                {
                    double dx = X[k] - mx, dy = Y[k] - my;
                    cxx += dx * dx;
                    cyy += dy * dy;
                    cxy += dx * dy;
                }
                int dn = Math.Max(1, o.Px - 1);
                cxx /= dn;
                cyy /= dn;
                cxy /= dn;
                double tr = cxx + cyy, det = cxx * cyy - cxy * cxy;
                double l1 = 0.5 * tr + Math.Sqrt(Math.Max(0.0, 0.25 * tr * tr - det));
                o.Length = 4.0 * Math.Sqrt(Math.Max(l1, 0.0));
                o.Width = o.AreaKm2 / Math.Max(o.Length, 1.0);
                o.Aspect = o.Length / Math.Max(o.Width, 1.0);
                o.AxisDeg = 0.5 * Math.Atan2(2.0 * cxy, cxx - cyy) * 180.0 / Math.PI;
                res.Add(o);
            }
            return res;
        }

        private static double WMean(float[] v, float[] water, int w, int h, double deg, Func<int, double, bool> sel)
        {
            double s = 0, sw = 0;
            for (int i = 0; i < w * h; i++)
            {
                double la = LatOf(i / w, deg);
                if (!sel(i, la)) continue;
                double cw = Math.Cos(la * Math.PI / 180.0);
                s += v[i] * cw;
                sw += cw;
            }
            return sw > 0 ? s / sw : double.NaN;
        }

        private static double L50(List<Obj> objs)
        {
            if (objs.Count == 0) return double.NaN;
            var d = objs.Select(o => new { D = 2.0 * Math.Sqrt(o.AreaKm2 / Math.PI), A = o.AreaKm2 }).OrderByDescending(x => x.D).ToList();
            double tot = d.Sum(x => x.A), acc = 0;
            foreach (var x in d)
            {
                acc += x.A;
                if (acc >= 0.5 * tot) return x.D;
            }
            return d.Last().D;
        }

        private static double[] Ring(float[] c, int w, int h, double deg, double la0, double lo0, double rDeg, int nAz = 24)
        {
            var o = new double[nAz];
            double p1 = la0 * Math.PI / 180.0, r = rDeg * Math.PI / 180.0;
            for (int k = 0; k < nAz; k++)
            {
                double az = k * 2.0 * Math.PI / nAz;
                double p2 = Math.Asin(Math.Sin(p1) * Math.Cos(r) + Math.Cos(p1) * Math.Sin(r) * Math.Cos(az));
                double l2 = lo0 * Math.PI / 180.0 + Math.Atan2(Math.Sin(az) * Math.Sin(r) * Math.Cos(p1), Math.Cos(r) - Math.Sin(p1) * Math.Sin(p2));
                int y = Math.Max(0, Math.Min(h - 1, (int)Math.Round((90.0 - p2 * 180.0 / Math.PI) / deg - 0.5)));
                double lx = ((l2 * 180.0 / Math.PI + 180.0) % 360.0 + 360.0) % 360.0;
                int x = ((int)Math.Round(lx / deg - 0.5) % w + w) % w;
                o[k] = c[y * w + x];
            }
            return o;
        }

        private static double Sd(double[] a)
        {
            double m = a.Average();
            return Math.Sqrt(a.Select(x => (x - m) * (x - m)).Average());
        }

        // ---------------------------------------------------------------- (c) the metrics

        private void Step0Metrics(Skel s, SkeletonSnapshot snap, float[][] g, int w, int h, double deg, string tag, StringBuilder o, Baseline bl, out int[] streakLabel,
            out int[] streakIds)
        {
            float[] c = g[0], low = g[1], cu = g[2], ns = g[3], mid = g[4], high = g[5], cb = g[6], water = g[7], wmid = g[8], rhm = g[13], band = g[15], wmcs = g[16];
            o.AppendLine();
            o.AppendLine("## " + tag);
            var shield = new float[w * h];
            for (int i = 0; i < w * h; i++) shield[i] = mid[i] + high[i] + ns[i];
            Func<int, bool> wet = i => water[i] > 0.5f;

            // N1
            double glob = WMean(c, water, w, h, deg, (i, la) => true);
            o.AppendLine("N1 global total cover " + Fx(glob));
            bl.Add("N1 global total cover", glob);
            // GEN-1 item 3: total cover, Sc+St and Cu per 10-deg band (both hemispheres, all surfaces; the key's own grid, not the GOCCP lidar
            // view of N1c)
            var bandLine = new StringBuilder("GEN1 per 10-deg band (|lat|) total / Sc+St / Cu:");
            for (int bnd = 0; bnd < 9; bnd++)
            {
                double l0 = bnd * 10.0, l1 = l0 + 10.0;
                Func<int, double, bool> inBand = (i, la) => Math.Abs(la) >= l0 && Math.Abs(la) < l1;
                double tb = WMean(c, water, w, h, deg, inBand), sb = WMean(low, water, w, h, deg, inBand), cb2 = WMean(cu, water, w, h, deg, inBand);
                bandLine.Append(" " + (int)l0 + "-" + (int)l1 + " " + Fx(tb) + "/" + Fx(sb) + "/" + Fx(cb2));
                bl.Add("GEN1 total " + (int)l0 + "-" + (int)l1, tb);
            }
            o.AppendLine(bandLine.ToString());

            // N4 / G1 front bands: on band (ColdFront >= 0.5) vs 4-5 deg off it on the cold / warm side
            Func<float, Func<int, double, bool>> cls = k => (i, la) => Math.Abs(band[i] - k) < 0.01f;
            double rhB = WMean(rhm, water, w, h, deg, cls(1f)), rhC = WMean(rhm, water, w, h, deg, cls(2f)), rhW = WMean(rhm, water, w, h, deg, cls(3f));
            double shB = WMean(shield, water, w, h, deg, cls(1f)), shC = WMean(shield, water, w, h, deg, cls(2f)), shW = WMean(shield, water, w, h, deg, cls(3f));
            double nsB = WMean(ns, water, w, h, deg, cls(1f)), nsC = WMean(ns, water, w, h, deg, cls(2f)), nsW = WMean(ns, water, w, h, deg, cls(3f));
            double tB = WMean(c, water, w, h, deg, cls(1f)), tC = WMean(c, water, w, h, deg, cls(2f)), tW = WMean(c, water, w, h, deg, cls(3f));
            double wB = WMean(wmid, water, w, h, deg, cls(1f)), wC = WMean(wmid, water, w, h, deg, cls(2f)), wW = WMean(wmid, water, w, h, deg, cls(3f));
            int nB = band.Count(x => Math.Abs(x - 1f) < 0.01f), nC = band.Count(x => Math.Abs(x - 2f) < 0.01f), nW = band.Count(x => Math.Abs(x - 3f) < 0.01f);
            double shOff = 0.5 * (shC + shW), rhOff = 0.5 * (rhC + rhW);
            o.AppendLine("N4/G1 front bands (px on / cold-off / warm-off " + nB + " / " + nC + " / " + nW + "): rh_mid " + Fx(rhB) + " / " + Fx(rhC) + " / " + Fx(rhW)
                         + "; mid+high+Ns " + Fx(shB) + " / " + Fx(shC) + " / " + Fx(shW) + "; Ns " + Fx(nsB) + " / " + Fx(nsC) + " / " + Fx(nsW) + "; total " + Fx(tB) + " / "
                         + Fx(tC) + " / " + Fx(tW) + "; w_mid body m/s " + F(wB, "0.00000") + " / " + F(wC, "0.00000") + " / " + F(wW, "0.00000"));
            o.AppendLine("   band contrast (band minus mean of the two off sides): rh_mid " + Fx(rhB - rhOff) + ", mid+high+Ns " + Fx(shB - shOff));
            bl.Add("N4 rh_mid band", rhB);
            bl.Add("N4 rh_mid off (cold/warm mean)", rhOff);
            bl.Add("N4 rh_mid band - off", rhB - rhOff);
            bl.Add("N4 mid+high+Ns band", shB);
            bl.Add("N4 mid+high+Ns band - off", shB - shOff);
            bl.Add("N4 Ns on band", nsB);

            // N5 / G2 shields: mid+high+Ns >= 0.75 objects
            int nSh;
            int[] labSh = Label(i => shield[i] >= 0.75f, w, h, out nSh);
            List<Obj> sh = Objects(labSh, nSh, w, h, deg);
            var big = sh.Where(x => x.AreaKm2 >= 1e6).OrderByDescending(x => x.AreaKm2).ToList();
            var bigEx = big.Where(x => Math.Abs(x.Lat) >= 25.0).ToList();
            double largest = sh.Count > 0 ? sh.Max(x => x.AreaKm2) / 1e6 : 0.0;
            double medBig = Median(big.Select(x => x.AreaKm2 / 1e6));
            o.AppendLine("N5/G2 shields (mid+high+Ns >= 0.75): objects " + sh.Count + ", >= 1 Mkm2 " + big.Count + " (extratropical centroid " + bigEx.Count + "); largest "
                         + Fx(largest) + " Mkm2 Eq; median of >= 1 Mkm2 " + Fx(medBig) + " Mkm2; top 6: "
                         + string.Join(", ", big.Take(6).Select(x => Fx(x.AreaKm2 / 1e6) + "@" + F(x.Lat, "0") + "/" + F(x.Lon, "0"))));
            bl.Add("N5 shield objects >= 1 Mkm2", big.Count);
            bl.Add("N5 largest shield Mkm2", largest);
            bl.Add("N5 median shield (>= 1 Mkm2) Mkm2", medBig);

            // N6 / G2b L50 of cover >= 0.5 objects per region (objects cut at the region's edge)
            bool[] landE, landW;
            LandWithin(water, w, h, deg, 25.0, out landE, out landW);
            Func<int, double> latI = i => Math.Abs(LatOf(i / w, deg));
            int nMl, nTr;
            int[] labMl = Label(i => c[i] >= 0.5f && wet(i) && latI(i) >= 30 && latI(i) < 60, w, h, out nMl);
            int[] labTr = Label(i => c[i] >= 0.5f && wet(i) && latI(i) >= 10 && latI(i) < 30 && !landE[i], w, h, out nTr);
            double l50Ml = L50(Objects(labMl, nMl, w, h, deg)), l50Tr = L50(Objects(labTr, nTr, w, h, deg));
            o.AppendLine("N6/G2b L50 (cover >= 0.5 objects, equivalent diameter km Eq): midlatitude ocean 30-60 " + Fx(l50Ml) + " (" + nMl + " objects); trade ocean 10-30 outside east basins "
                         + Fx(l50Tr) + " (" + nTr + " objects)");
            bl.Add("N6 L50 midlat ocean km", l50Ml);
            bl.Add("N6 L50 trade ocean km", l50Tr);

            // N7 / N8 / G3 dry slots and spirals per cyclone
            int matN = 0, matDry = 0, matSpiral = 0, allN = 0, allDry = 0;
            var ringLines = new StringBuilder();
            foreach (SkeletonSystem y in snap.Systems)
            {
                if (!SkeletonSnapshot.IsCyclone(y.Kind)) continue;
                double la0 = y.LatRad * 180.0 / Math.PI, lo0 = y.LonRad * 180.0 / Math.PI;
                double[] r2 = Ring(c, w, h, deg, la0, lo0, 2), r5 = Ring(c, w, h, deg, la0, lo0, 5), r9 = Ring(c, w, h, deg, la0, lo0, 9);
                int clearDeg = r5.Count(x => x < 0.3) * 15;
                bool dry = clearDeg >= 60;
                int a2 = Array.IndexOf(r2, r2.Max()) * 15, a5 = Array.IndexOf(r5, r5.Max()) * 15, a9 = Array.IndexOf(r9, r9.Max()) * 15;
                Func<int, int, int> wrap = (p, q) => ((p - q + 540) % 360) - 180;
                int d1 = wrap(a5, a9), d2 = wrap(a2, a5);
                int sgn = y.Hs > 0 ? -1 : 1; // cyclonic inward = azimuth (clockwise from north) decreasing in the north, increasing in the south
                bool spiral = Sd(r5) > 0.1 && Sd(r9) > 0.1 && d1 * sgn > 0 && d2 * sgn > 0;
                string st = y.Stage ?? "";
                bool mature = st == "mature" || st == "occluded" || st == "bent-back" || st == "seclusion";
                allN++;
                if (dry) allDry++;
                if (mature)
                {
                    matN++;
                    if (dry) matDry++;
                    if (spiral) matSpiral++;
                }
                ringLines.AppendLine("   " + y.Kind + " " + st + " " + F(la0, "0.0") + "/" + F(lo0, "0.0") + " clear@5deg " + clearDeg + " deg, max-az 9/5/2 " + a9 + "/" + a5 + "/" + a2
                                     + ", sd5 " + F(Sd(r5), "0.00") + ", spiral " + (spiral ? "yes" : "no"));
            }
            o.AppendLine("N7/N8/G3 comma and dry slot: mature+ cyclones " + matN + ", dry slot (clear sector >= 60 deg at 5 deg) " + matDry + ", cyclonic inward spiral " + matSpiral
                         + "; all cyclones " + allN + ", dry slot " + allDry);
            o.Append(ringLines);
            bl.Add("N7 dry-slot share (mature+)", matN > 0 ? (double)matDry / matN : double.NaN);
            bl.Add("N8 spiral share (mature+)", matN > 0 ? (double)matSpiral / matN : double.NaN);
            bl.Add("N7 dry-slot share (all cyclones)", allN > 0 ? (double)allDry / allN : double.NaN);

            // N9 / G4 edges: the normal-profile metric + the old pixel metric
            var widths = EdgeProfiles(c, w, h, deg);
            double eMed = Median(widths), eP25 = Quantile(widths, 0.25), eP75 = Quantile(widths, 0.75);
            double eSharp = Share(widths.Select(x => x < 111.0)), e200 = Share(widths.Select(x => x <= 200.0));
            double oldMed = OldEdgeMedian(c, w, h, deg);
            o.AppendLine("N9/G4 edge profiles (normal to c = 0.5, reaching < 0.2 and > 0.8 within 1500 km on each side; " + widths.Count + " profiles): width km Eq median " + Fx(eMed)
                         + ", p25 " + Fx(eP25) + ", p75 " + Fx(eP75) + ", share < 111 km " + Fx(eSharp) + ", share <= 200 km " + Fx(e200) + "; old pixel metric median " + Fx(oldMed) + " km Eq");
            o.AppendLine("   width histogram km Eq: " + string.Join(", ", new[] { 0, 111, 200, 300, 500, 800, 1200, 3000 }.Zip(new[] { 111, 200, 300, 500, 800, 1200, 3000, 99999 },
                (a, b2) => a + "-" + b2 + " " + Fx(Share(widths.Select(x => x >= a && x < b2))))));
            bl.Add("N9 edge width median km", eMed);
            bl.Add("N9 edge sharp share (<111 km)", eSharp);
            bl.Add("N9 old edge metric median km", oldMed);

            // N10 / N11 / N12 / G5 Sc / Cu
            Func<double, double, Func<int, double, bool>> deck = (lo, hi) => (i, la) => wet(i) && Math.Abs(la) >= lo && Math.Abs(la) < hi && landE[i];
            Func<double, double, Func<int, double, bool>> open = (lo, hi) => (i, la) => wet(i) && Math.Abs(la) >= lo && Math.Abs(la) < hi && !landE[i] && !landW[i];
            double sc1530 = WMean(low, water, w, h, deg, deck(15, 30)), op1530 = WMean(low, water, w, h, deg, open(15, 30));
            double sc1030 = WMean(low, water, w, h, deg, deck(10, 30)), op1030 = WMean(low, water, w, h, deg, open(10, 30));
            double tradeCu = WMean(cu, water, w, h, deg, (i, la) => wet(i) && Math.Abs(la) >= 5 && Math.Abs(la) < 30 && !landE[i]);
            var clear = new float[w * h];
            for (int i = 0; i < w * h; i++) clear[i] = c[i] < 0.2f ? 1f : 0f;
            double clr = WMean(clear, water, w, h, deg, (i, la) => wet(i) && Math.Abs(la) >= 15 && Math.Abs(la) < 35);
            o.AppendLine("N10/G5 Sc+St in east-basin seas (ocean, land within 25 deg to the east): 15-30 deg " + Fx(sc1530) + " vs open ocean " + Fx(op1530) + " (diff " + Fx(sc1530 - op1530)
                         + "); 10-30 deg " + Fx(sc1030) + " vs open " + Fx(op1030));
            o.AppendLine("N11 trade Cu cover (ocean 5-30 deg outside east basins) " + Fx(tradeCu) + "; N12 clear share (cover < 0.2) ocean 15-35 deg " + Fx(clr));
            bl.Add("N10 Sc+St east basins 15-30", sc1530);
            bl.Add("N10 Sc+St east basins - open ocean", sc1530 - op1530);
            bl.Add("N10 Sc+St east basins 10-30", sc1030);
            bl.Add("N11 trade Cu cover", tradeCu);
            bl.Add("N12 clear share ocean 15-35", clr);

            // N13 / G6 ITCZ: per 10-deg sector, |lat| < 15; ocean sectors = water >= 0.8
            var secAll = new List<double[]>();
            var secOcean = new List<double[]>();
            int sw = (int)Math.Round(10.0 / deg);
            var rows = Enumerable.Range(0, h).Where(r => Math.Abs(LatOf(r, deg)) < 15.0).ToArray();
            for (int x0 = 0; x0 < w; x0 += sw)
            {
                var prof = new double[rows.Length];
                double wsum = 0;
                for (int k = 0; k < rows.Length; k++)
                {
                    double s0 = 0;
                    for (int x = x0; x < x0 + sw; x++)
                    {
                        s0 += c[rows[k] * w + x];
                        wsum += water[rows[k] * w + x];
                    }
                    prof[k] = s0 / sw;
                }
                wsum /= rows.Length * sw;
                int pk = Array.IndexOf(prof, prof.Max());
                double mean = prof.Average(), peak = prof[pk], half = mean + 0.5 * (peak - mean);
                int lo2 = pk, hi2 = pk;
                while (lo2 > 0 && prof[lo2 - 1] >= half) lo2--;
                while (hi2 < prof.Length - 1 && prof[hi2 + 1] >= half) hi2++;
                var rec = new[] { LatOf(rows[pk], deg), peak - mean, (hi2 - lo2 + 1) * deg, peak };
                secAll.Add(rec);
                if (wsum >= 0.8) secOcean.Add(rec);
            }
            Func<List<double[]>, int, double> sdOf = (l, k) => l.Count > 1 ? Math.Sqrt(l.Select(x => (x[k] - l.Average(z => z[k])) * (x[k] - l.Average(z => z[k]))).Average()) : double.NaN;
            o.AppendLine("N13/G6 ITCZ ocean sectors " + secOcean.Count + "/" + secAll.Count + ": peak-lat mean " + Fx(secOcean.Count > 0 ? secOcean.Average(x => x[0]) : double.NaN) + " sd " + Fx(sdOf(secOcean, 0))
                         + ", peak minus sector mean median " + Fx(Median(secOcean.Select(x => x[1]))) + ", half-contrast width median " + Fx(Median(secOcean.Select(x => x[2]))) + " deg"
                         + "; all sectors: sd " + Fx(sdOf(secAll, 0)) + ", contrast " + Fx(Median(secAll.Select(x => x[1]))) + ", width " + Fx(Median(secAll.Select(x => x[2]))) + " deg");
            bl.Add("N13 ITCZ ocean peak-lat sd deg", sdOf(secOcean, 0));
            bl.Add("N13 ITCZ ocean contrast", Median(secOcean.Select(x => x[1])));
            bl.Add("N13 ITCZ ocean width deg", Median(secOcean.Select(x => x[2])));
            bl.Add("N13 ITCZ all-sector peak-lat sd deg", sdOf(secAll, 0));

            // N14 / N15 storm latitudes in this key's catalogue
            StormLine(snap, o, bl, "key ");

            // (b) the tropical streaks: overcast (>= 0.75) objects with centroid |lat| <= 20, aspect >= 6, length >= 1000 km Eq
            int nOv;
            int[] labOv = Label(i => c[i] >= 0.75f, w, h, out nOv);
            var streaks = Objects(labOv, nOv, w, h, deg).Where(x => Math.Abs(x.Lat) <= 20.0 && x.Aspect >= 6.0 && x.Length >= 1000.0).OrderByDescending(x => x.Length).ToList();
            o.AppendLine("(b) tropical streaks (cover >= 0.75, centroid |lat| <= 20, aspect >= 6, length >= 1000 km Eq): " + streaks.Count);
            foreach (Obj x in streaks.Take(8))
            {
                Func<float[], double> m = f => x.Pix.Average(i => (double)f[i]);
                o.AppendLine("   " + F(x.Lat, "0.0") + "/" + F(x.Lon, "0.0") + " length " + F(x.Length, "0") + " width " + F(x.Width, "0") + " aspect " + F(x.Aspect, "0.0") + " axis "
                             + F(x.AxisDeg, "0") + " deg from east | total " + F(m(c), "0.00") + " cu " + F(m(cu), "0.00") + " high " + F(m(high), "0.00") + " mid " + F(m(mid), "0.00")
                             + " cb " + F(m(cb), "0.000") + " low " + F(m(low), "0.00") + " | rh low/mid/high " + F(m(g[12]), "0.00") + "/" + F(m(rhm), "0.00") + "/" + F(m(g[14]), "0.00")
                             + " | MCS anvil w>1 mm/s share " + F(x.Pix.Average(i => wmcs[i] > 1e-3f ? 1.0 : 0.0), "0.00") + " | water " + F(m(water), "0.00"));
                // the surroundings: 1.5-4 deg from the object (square in pixels)
                var near = new HashSet<int>();
                var buf = new HashSet<int>();
                int r1 = (int)Math.Round(1.5 / deg), r2 = (int)Math.Round(4.0 / deg);
                foreach (int i in x.Pix)
                {
                    int px = i % w, py = i / w;
                    for (int dy = -r2; dy <= r2; dy++)
                    for (int dx = -r2; dx <= r2; dx++)
                    {
                        int yy = py + dy;
                        if (yy < 0 || yy >= h) continue;
                        int j = yy * w + ((px + dx) % w + w) % w;
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) <= r1) near.Add(j);
                        else buf.Add(j);
                    }
                }
                buf.ExceptWith(near);
                if (buf.Count > 0)
                {
                    Func<float[], double> mb = f => buf.Average(i => (double)f[i]);
                    o.AppendLine("      surroundings 1.5-4 deg: total " + F(mb(c), "0.00") + " cu " + F(mb(cu), "0.00") + " high " + F(mb(high), "0.00") + " | rh low/mid/high " + F(mb(g[12]), "0.00")
                                 + "/" + F(mb(rhm), "0.00") + "/" + F(mb(g[14]), "0.00") + " | w_mid body " + F(mb(wmid), "0.0000") + " vs streak " + F(m(wmid), "0.0000"));
                }
            }
            bl.Add("(b) tropical streaks count", streaks.Count);
            streakLabel = labOv;
            streakIds = streaks.Take(2).Select(x => x.Id).ToArray();
        }

        private static void LandWithin(float[] water, int w, int h, double deg, double spanDeg, out bool[] landE, out bool[] landW)
        {
            landE = new bool[w * h];
            landW = new bool[w * h];
            int k = (int)Math.Round(spanDeg / deg);
            for (int y = 0; y < h; y++)
            {
                // land counts over the row repeated three times (wrap)
                var cum = new int[3 * w + 1];
                for (int x = 0; x < 3 * w; x++) cum[x + 1] = cum[x] + (water[y * w + x % w] > 0.5f ? 0 : 1);
                for (int x = 0; x < w; x++)
                {
                    int xe = x + w;
                    // east: columns x+1 .. x+k; west: columns x-k .. x-1
                    landE[y * w + x] = cum[xe + k + 1] - cum[xe + 1] > 0;
                    landW[y * w + x] = cum[xe] - cum[xe - k] > 0;
                }
            }
        }

        private static List<double> EdgeProfiles(float[] c, int w, int h, double deg)
        {
            var res = new ConcurrentBag<double>();
            Parallel.For(0, h, y =>
            {
                double la0 = LatOf(y, deg);
                if (Math.Abs(la0) > 70.0 || y == 0 || y == h - 1) return;
                double cl = Math.Cos(la0 * Math.PI / 180.0);
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    double v = c[i];
                    bool cross = (v - 0.5) * (c[y * w + (x + 1) % w] - 0.5) <= 0.0 || (v - 0.5) * (c[i + w] - 0.5) <= 0.0;
                    if (!cross) continue;
                    double gx = (c[y * w + (x + 1) % w] - c[y * w + (x + w - 1) % w]) / (2.0 * deg * KmDeg * cl);
                    double gy = (c[i - w] - c[i + w]) / (2.0 * deg * KmDeg);
                    double gm = Math.Sqrt(gx * gx + gy * gy);
                    if (gm < 1e-9) continue;
                    double ux = gx / gm, uy = gy / gm;
                    double lo0 = LonOf(x, deg);
                    double s8 = Walk(c, w, h, deg, la0, lo0, cl, ux, uy, +1, 0.8), s2 = Walk(c, w, h, deg, la0, lo0, cl, ux, uy, -1, 0.2);
                    if (!double.IsNaN(s8) && !double.IsNaN(s2)) res.Add(s8 + s2);
                }
            });
            return res.ToList();
        }

        // distance (km Eq) along +-u to the first crossing of the level (>= for up, <= for down), NaN beyond 1500 km
        private static double Walk(float[] c, int w, int h, double deg, double la0, double lo0, double cl, double ux, double uy, int dir, double level)
        {
            const double step = 11.12;
            double prev = Bilinear(c, w, h, deg, la0, lo0);
            if (dir > 0 ? prev >= level : prev <= level) return 0.0;
            for (double s = step; s <= 1500.0; s += step)
            {
                double la = la0 + dir * uy * s / KmDeg, lo = lo0 + dir * ux * s / (KmDeg * cl);
                if (la > 89.0 || la < -89.0) return double.NaN;
                double v = Bilinear(c, w, h, deg, la, lo);
                if (dir > 0 ? v >= level : v <= level)
                {
                    double f = Math.Abs(v - prev) > 1e-9 ? (level - prev) / (v - prev) : 1.0;
                    return s - step + Math.Max(0.0, Math.Min(1.0, f)) * step;
                }
                prev = v;
            }
            return double.NaN;
        }

        private static double OldEdgeMedian(float[] c, int w, int h, double deg)
        {
            var ws = new List<double>();
            for (int y = 1; y < h - 1; y++)
            {
                double cl = Math.Max(Math.Cos(LatOf(y, deg) * Math.PI / 180.0), 0.05);
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (!(c[i] > 0.2f && c[i] < 0.8f)) continue;
                    double gy = (c[i - w] - c[i + w]) / (2.0 * deg);
                    double gx = (c[y * w + (x + 1) % w] - c[y * w + (x + w - 1) % w]) / (2.0 * deg) / cl;
                    double g = Math.Sqrt(gx * gx + gy * gy);
                    ws.Add(0.6 / Math.Max(g, 1e-6) * KmDeg);
                }
            }
            return Median(ws);
        }

        private static void StormLine(SkeletonSnapshot snap, StringBuilder o, Baseline bl, string prefix)
        {
            Func<SystemKind, double[]> lats = k => snap.Systems.Where(y => y.Kind == k).Select(y => Math.Abs(y.LatRad * 180.0 / Math.PI)).OrderBy(x => x).ToArray();
            double[] pl = lats(SystemKind.PolarLow), sw = lats(SystemKind.SecondaryWave);
            double[] par = snap.Systems.Where(y => y.Kind == SystemKind.CycloneNorwegian || y.Kind == SystemKind.CycloneShapiroKeyser).Select(y => Math.Abs(y.LatRad * 180.0 / Math.PI)).ToArray();
            double[] tc = lats(SystemKind.TropicalCyclone);
            Func<double[], string> d = a => a.Length == 0 ? "none" : "n " + a.Length + " min " + F(a.Min(), "0.0") + " median " + F(Median(a), "0.0") + " max " + F(a.Max(), "0.0");
            o.AppendLine("N14/N15 storm |lat| deg (" + prefix.Trim() + "): polar lows " + d(pl) + "; secondary waves " + d(sw) + "; parents " + d(par) + "; TC " + d(tc));
        }

        // N14 / N15 / G7 over 60 key UTs (catalogue only, 1 day apart from the base key)
        private static void CatalogueLatitudes(Skel s, double base0, StringBuilder o, Baseline bl)
        {
            var pl = new List<double[]>();
            var sw = new List<double>();
            var par = new List<double>();
            var sc = new SkeletonSample();
            // GEN-1 item 4 (N14b / N15): per child its birth anchor's water and |lat| against the subtropical-high latitude at its birth UT
            var plBirthWater = new List<double>();
            var swBirthPole = new List<bool>();
            var mcs = new List<double>();
            for (int d = 0; d < 60; d++)
            {
                SkeletonSnapshot snap = s.At(base0 + d * 21600.0);
                int nMcs = 0;
                foreach (SkeletonSystem y in snap.Systems)
                {
                    double la = Math.Abs(y.LatRad * 180.0 / Math.PI);
                    if (y.Kind == SystemKind.Mcs || y.Kind == SystemKind.SquallLine) nMcs++;
                    if (y.Kind == SystemKind.PolarLow || y.Kind == SystemKind.SecondaryWave)
                    {
                        var ba = y.Entity.BirthAnchor;
                        double bLat = Math.Atan2(ba.Z, Math.Sqrt(ba.X * ba.X + ba.Y * ba.Y)), bLon = Math.Atan2(ba.Y, ba.X);
                        if (y.Kind == SystemKind.PolarLow) plBirthWater.Add(s.Body.WaterAt(bLat, bLon));
                        else swBirthPole.Add(y.Hs * bLat >= y.Hs * Belts.HighLatitude(s.Body, y.Hs, s.Body.DeclinationLag(y.Entity.BirthUt)) - 1e-12);
                    }
                    if (y.Kind == SystemKind.PolarLow)
                    {
                        s.Sample(snap, y.LatRad, y.LonRad, sc);
                        pl.Add(new[] { la, s.Body.WaterAt(y.LatRad, y.LonRad), sc.TAnomK, y.RadiusM * s.Body.Sh / 1000.0 });
                    }
                    else if (y.Kind == SystemKind.SecondaryWave) sw.Add(la);
                    else if (y.Kind == SystemKind.CycloneNorwegian || y.Kind == SystemKind.CycloneShapiroKeyser) par.Add(la);
                }
                mcs.Add(nMcs);
            }
            o.AppendLine();
            o.AppendLine("## GEN-1 item 4 catalogue rows over 60 key UTs");
            o.AppendLine("N14b polar-low count " + pl.Count + " (RECORD, expected 60-165, below 60 = stop); share born over water >= 0.9 " + Fx(Share(plBirthWater.Select(x => x >= 0.9))));
            o.AppendLine("N15 secondary-wave count " + sw.Count + "; share born poleward of Belts.HighLatitude " + Fx(Share(swBirthPole)));
            o.AppendLine("MCS + squall systems per key: mean " + Fx(mcs.Count > 0 ? mcs.Average() : double.NaN) + " min " + Fx(mcs.Count > 0 ? mcs.Min() : double.NaN) + " max " + Fx(mcs.Count > 0 ? mcs.Max() : double.NaN));
            bl.Add("N14b polar-low count (60 keys)", pl.Count);
            bl.Add("N14 polar low share born over water (60 keys)", Share(plBirthWater.Select(x => x >= 0.9)));
            bl.Add("N15 secondary-wave count (60 keys)", sw.Count);
            bl.Add("N15 secondary share born poleward of phi_H (60 keys)", Share(swBirthPole));
            bl.Add("MCS + squall per key mean (60 keys)", mcs.Count > 0 ? mcs.Average() : double.NaN);
            o.AppendLine();
            o.AppendLine("## catalogue over 60 key UTs (1 day apart)");
            o.AppendLine("N14 polar lows " + pl.Count + ": |lat| min " + Fx(pl.Count > 0 ? pl.Min(x => x[0]) : double.NaN) + " median " + Fx(Median(pl.Select(x => x[0]))) + "; share |lat| >= 55 "
                         + Fx(Share(pl.Select(x => x[0] >= 55.0))) + "; share over water >= 0.9 " + Fx(Share(pl.Select(x => x[1] >= 0.9))) + "; share TAnom < -2 K at the centre (all templates) "
                         + Fx(Share(pl.Select(x => x[2] < -2.0))) + "; radius km Eq median " + Fx(Median(pl.Select(x => x[3]))));
            o.AppendLine("N15 secondary waves " + sw.Count + ": |lat| min " + Fx(sw.Count > 0 ? sw.Min() : double.NaN) + " median " + Fx(Median(sw)) + "; share |lat| >= 30 " + Fx(Share(sw.Select(x => x >= 30.0))));
            o.AppendLine("parents " + par.Count + ": |lat| min " + Fx(par.Count > 0 ? par.Min() : double.NaN) + " median " + Fx(Median(par)));
            bl.Add("N14 polar low |lat| median (60 keys)", Median(pl.Select(x => x[0])));
            bl.Add("N14 polar low share |lat| >= 55 (60 keys)", Share(pl.Select(x => x[0] >= 55.0)));
            bl.Add("N15 secondary wave |lat| min (60 keys)", sw.Count > 0 ? sw.Min() : double.NaN);
            bl.Add("N15 secondary wave share |lat| >= 30 (60 keys)", Share(sw.Select(x => x >= 30.0)));
        }

        // ---------------------------------------------------------------- (a) the back-trajectory probe

        private sealed class Pt
        {
            internal double T; // body seconds back from the arrival
            internal float Lat, Lon, Z, A, Bb, QsCap, H;
            internal float Rh; // rebuilt forward
        }

        private static void LatLonV(RdfGridTraceFloat.V p, out float lat, out float lon)
        {
            lat = (float)Math.Atan2(p.Z, Math.Sqrt(p.X * p.X + p.Y * p.Y));
            lon = (float)Math.Atan2(p.Y, p.X);
        }

        // One trajectory, recorded per applied step; the RH history rebuilt forward from the trace's own step terms
        private static List<Pt> TracePath(RdfGridCpu cpu, SkeletonBody body, float[] bc, float latA, float lonA, int m, out float rhTrace, out float rhStart)
        {
            RdfGridTraceFloat tr = cpu.Float;
            RdfSchedule sch = cpu.Schedule;
            float sv = bc[2], st = bc[3], lattice = bc[25];
            Func<float, float, float> qs = (la, z) => RdfReference.SaturationQF(body.RequiredWeather, la, z);
            RdfGridTraceFloat.State s;
            tr.Init(out s, latA, lonA, m);
            var pts = new List<Pt> { new Pt { T = 0, Lat = s.Lat, Lon = s.Lon, Z = s.Z } };
            double t = 0;
            for (int guard = 0; guard < RdfGridTraceFloat.Guard + 4; guard++)
            {
                int ph0 = s.Phase, j0 = s.J, i0 = s.I;
                float lat0 = s.Lat, z0 = s.Z;
                bool done = tr.Advance(ref s, m, 1);
                if (ph0 == 4 || ph0 == RdfGridTraceFloat.PhaseDone || (done && ph0 != 3 && ph0 != 1 && ph0 != 7)) break;
                bool applied = ph0 == 3 || ((ph0 == 1 || ph0 == 7) && s.Phase != 3 && s.Phase != 5);
                if (applied)
                {
                    float hStep = s.H;
                    float awe, awn;
                    if (ph0 == 3)
                    {
                        float we, wn, wv, zv;
                        tr.Stage(sch.StartOffset[j0] * lattice + i0 * hStep + 0.5f * hStep, s.Pm, m, out we, out wn, out wv, out zv);
                        awe = we;
                        awn = wn;
                    }
                    else
                    {
                        awe = s.W2Fe;
                        awn = s.W2Fn;
                    }
                    float latM, lonM;
                    LatLonV(s.Pm, out latM, out lonM);
                    float hM = (float)body.HEffAt(latM, lonM) * sv;
                    float waterM = (float)body.WaterAt(latM, lonM);
                    float zi = ClimateTable.ZiF(latM, waterM);
                    float zMid = 0.5f * (z0 + s.Z);
                    float beta = 1f - Fm.SmoothStep(zi, zi + (float)RdfReference.BlEdgeE, zMid - hM);
                    float kBl, qStar;
                    RdfTraceFloat.BlSource(body.RequiredWeather, latM, hM, waterM, zi, Fm.Sqrt(awe * awe + awn * awn) / bc[4], out kBl, out qStar);
                    float a = Fm.Exp(-beta * kBl * st * hStep);
                    t += hStep;
                    pts.Add(new Pt { T = t, Lat = s.Lat, Lon = s.Lon, Z = s.Z, A = a, Bb = (1f - a) * qStar, QsCap = qs(lat0, z0), H = hStep });
                }
                if (done) break;
            }
            rhTrace = s.Rh;
            // the origin's start RH (the phase-4 stage at the window's end)
            int nS = sch.Steps;
            float we4, wn4, wv4, zv4;
            tr.Stage(sch.StartOffset[nS - 1] * lattice + (float)sch.Dt[nS - 1], s.P, m, out we4, out wn4, out wv4, out zv4);
            Pt o = pts[pts.Count - 1];
            rhStart = RdfTraceFloat.StartRh(body.RequiredWeather, o.Lat, o.Z, (float)body.WaterAt(o.Lat, o.Lon), wv4, sv, st);
            float q = rhStart * qs(o.Lat, o.Z);
            o.Rh = rhStart;
            for (int k = pts.Count - 1; k >= 1; k--)
            {
                q = Math.Min(pts[k].QsCap, pts[k].A * q + pts[k].Bb);
                pts[k - 1].Rh = q / qs(pts[k - 1].Lat, pts[k - 1].Z);
            }
            return pts;
        }

        private sealed class PathStat
        {
            internal int Side = 9; // -1 cold, 0 band, 1 warm, 2 unborn at the origin; 9 n/a
            internal bool Far, AlongFront;
            internal double DwellSlabH = double.NaN, ContAscentH, Rise1H, ZGain, ZGain24, RhStart, RhEntry = double.NaN, RhMax, RhArr, RhRecon, VnAbs = double.NaN, VnSigned = double.NaN;
            internal double MaxW, MaxWBackH, ColdSectorH = double.NaN, OriginNWc = double.NaN, OriginAlongLc = double.NaN, OriginDistRh = double.NaN;
            internal double MaxWMcs, MaxWBelts, MaxWFrontal, MaxWTc, ArrMcs, SkAscentH;
            internal int SideEarliest = 9; // the side at the earliest point where the system exists
            internal double BornBackH = double.NaN; // reference hours back to the earliest point where the system exists
            internal float LatA, LonA, LatO, LonO;
            internal double ZO;
        }

        private sealed class Cat
        {
            internal string Name;
            internal int M;
            internal List<int> Nodes = new List<int>();
            internal List<int> Tmpl = new List<int>();
        }

        private void Step0Trajectories(Skel s, SnapRasterCache cache, RdfGridCpu cpu, SkeletonSnapshot snap, double ut, float[][] g, int w, int h, double deg, string tag, string dir,
            int[] streakLabel, int[] streakIds, StringBuilder o, Baseline bl)
        {
            SkeletonBody body = s.Body;
            float[] bc = RdfPack.Body(body);
            double R = body.RadiusM, kSec = body.Lattice.KeyframeSeconds, st = body.St, sf = body.SpeedFactor;
            double hourRef = 3600.0 / st; // body seconds per reference hour
            CycloneTemplate[] tp = snap.Templates;
            // node classes at the key
            var bags = new ConcurrentDictionary<string, ConcurrentBag<int[]>>();
            Action<string, int, int> put = (k, node, ti) => bags.GetOrAdd(k, x => new ConcurrentBag<int[]>()).Add(new[] { node, ti });
            Parallel.For(0, 6 * RdfGrid.NodeN, () => new SkeletonSample(), (fr, ls, sc) =>
            {
                int face = fr / RdfGrid.NodeN, row = fr % RdfGrid.NodeN;
                for (int col = 0; col < RdfGrid.NodeN; col++)
                {
                    int node = RdfGrid.NodeIndex(face, row, col);
                    float la, lo;
                    cpu.Arrival(node, out la, out lo);
                    double lat = la, lon = lo, sinLat = Math.Sin(lat), cosLat = Math.Cos(lat);
                    // streak membership (grid pixel)
                    int py = Math.Max(0, Math.Min(h - 1, (int)Math.Floor((90.0 - lat * 180.0 / Math.PI) / deg)));
                    int px = ((int)Math.Floor((lon * 180.0 / Math.PI + 180.0) / deg) % w + w) % w;
                    int lab = streakLabel[py * w + px];
                    for (int q = 0; q < streakIds.Length; q++)
                        if (lab == streakIds[q])
                            put("streak" + (char)('A' + q), node, -1);
                    if (tp == null) continue;
                    s.Sample(snap, lat, lon, sc);
                    double bestN = double.MaxValue;
                    int bandT = -1, offT = -1, wsT = -1, headT = -1, offSide = 0;
                    for (int i = 0; i < tp.Length; i++)
                    {
                        if (!tp[i].Valid || !CycloneTemplates.InReach(tp[i], sinLat, cosLat, lon)) continue;
                        double x, y;
                        CycloneTemplates.LatLonToFrame(tp[i], lat, lon, out x, out y);
                        double along, n, rho;
                        BandFrame(tp[i], lat, lon, out along, out n, out rho);
                        if (!tp[i].HeadOnly && along > -tp[i].Wc && along < tp[i].Lc + tp[i].Wc && Math.Abs(n) < bestN)
                        {
                            bestN = Math.Abs(n);
                            bandT = i;
                        }
                        if (!tp[i].HeadOnly && tp[i].GD <= 0.5 && along >= 0.15 * tp[i].Lc && along <= 0.85 * tp[i].Lc)
                        {
                            double an = Math.Abs(n) / R * 180.0 / Math.PI;
                            if (an >= 4.0 && an <= 5.0 && sc.ColdFront < 0.2)
                            {
                                offT = i;
                                offSide = n < 0 ? -1 : 1;
                            }
                        }
                        // warm sector (CycloneTemplate's ws > 0 core): n > Wc, south of the warm-front rim, within 1.5 L
                        double ewx = -tp[i].CosTw, ewy = tp[i].SinTw;
                        double xw = x * tp[i].SinTw + y * tp[i].CosTw, d = x * ewx + y * ewy;
                        double dc = d - 0.25 * (xw - 0.45 * tp[i].Lw) * (xw - 0.45 * tp[i].Lw) / tp[i].L;
                        if (!tp[i].HeadOnly && n > tp[i].Wc && -dc > Math.Max(0.35 * tp[i].Ds, 3.0 * tp[i].MinW) && rho < 1.5 * tp[i].L && sc.ColdFront < 0.2 && sc.WarmFront < 0.2)
                            wsT = i;
                        // comma head: within 0.6 Rh of C at a head-weighted stage
                        double hx = x - tp[i].Cx, hy = y - tp[i].Cy;
                        if ((tp[i].HeadOnly || tp[i].GM + tp[i].GO + tp[i].GD > 0.5) && Math.Sqrt(hx * hx + hy * hy) < 0.6 * tp[i].Rh) headT = i;
                    }
                    if (sc.ColdFront >= 0.5 && bandT >= 0)
                    {
                        put("band", node, bandT);
                    }
                    if (offT >= 0) put(offSide < 0 ? "off-cold" : "off-warm", node, offT);
                    if (wsT >= 0) put("warm-sector", node, wsT);
                    if (headT >= 0) put("head", node, headT);
                }
                return sc;
            }, sc => { });

            var cats = new List<Cat>();
            Action<string, string, int> addCat = (src, name, m) =>
            {
                ConcurrentBag<int[]> bag;
                if (!bags.TryGetValue(src, out bag)) return;
                var all = bag.OrderBy(x => x[0]).ToList();
                int stride = Math.Max(1, (int)Math.Ceiling(all.Count / (double)MaxPerCategory));
                var c = new Cat { Name = name + " (of " + all.Count + ")", M = m };
                for (int i = 0; i < all.Count; i += stride)
                {
                    c.Nodes.Add(all[i][0]);
                    c.Tmpl.Add(all[i][1]);
                }
                cats.Add(c);
            };
            addCat("band", "band m1", 1);
            addCat("band", "band m2", 2);
            addCat("off-cold", "off-cold m1", 1);
            addCat("off-warm", "off-warm m1", 1);
            addCat("warm-sector", "warm-sector m1", 1);
            addCat("head", "head m1", 1);
            addCat("streakA", "streakA m2", 2);
            addCat("streakA", "streakA m0", 0);
            addCat("streakB", "streakB m2", 2);
            addCat("streakB", "streakB m0", 0);

            o.AppendLine();
            o.AppendLine("## " + tag + " back-trajectories (gridded float trace, recorded per applied step; hours are REFERENCE hours = body x s_t " + F(st, "0.00")
                         + "; w ref = dz / dt_ref; frame = the arrival template's cold-front frame at each point's own UT, n < 0 cold side)");
            o.AppendLine("columns: n | origin side cold/band/warm/unborn | far (beyond the cull) | along-front (|d along| > |d n|) | slab dwell h | contiguous ascent before arrival h | h with w >= 1 cm/s ref"
                         + " | z gain m (window / last 24 h) | RH start / at slab entry / path max / arrival | |v_n| rel. to the template m/s ref (signed: + toward warm) | cold-sector h | origin n/Wc, along/Lc"
                         + " | recon err");
            var csv = new StringBuilder("cat,node,lat_a,lon_a,lat_o,lon_o,z_o,side,far,along_front,dwell_h,cont_ascent_h,rise1_h,zgain,zgain24,rh_start,rh_entry,rh_max,rh_arr,rh_recon,vn_abs,vn_signed,"
                                        + "cold_sector_h,origin_n_wc,origin_along_lc,origin_dist_rh,max_w_ref,max_w_back_h,max_w_mcs,max_w_belts,max_w_frontal,max_w_tc,arr_mcs\n");
            foreach (Cat cat in cats)
            {
                var stats = new PathStat[cat.Nodes.Count];
                Parallel.For(0, cat.Nodes.Count, () => new SkeletonSample(), (ii, ls, sc) =>
                {
                    int node = cat.Nodes[ii], ti = cat.Tmpl[ii];
                    float la, lo;
                    cpu.Arrival(node, out la, out lo);
                    float rhT, rhS;
                    List<Pt> p = TracePath(cpu, body, bc, la, lo, cat.M, out rhT, out rhS);
                    var ps = new PathStat { RhArr = rhT, RhRecon = p[0].Rh, RhStart = rhS, LatA = la, LonA = lo };
                    Pt og = p[p.Count - 1];
                    ps.LatO = og.Lat;
                    ps.LonO = og.Lon;
                    ps.ZO = og.Z;
                    ps.RhMax = p.Max(x => (double)x.Rh);
                    ps.ZGain = p[0].Z - og.Z;
                    int k24 = p.FindIndex(x => x.T >= 24.0 * hourRef);
                    ps.ZGain24 = p[0].Z - p[k24 >= 0 ? k24 : p.Count - 1].Z;
                    // w per segment k (between point k and the later point k - 1), reference m/s
                    var wRef = new double[p.Count];
                    for (int k = 1; k < p.Count; k++) wRef[k] = (p[k - 1].Z - p[k].Z) / (p[k].H * st);
                    double cont = 0;
                    for (int k = 1; k < p.Count && wRef[k] > 1e-3; k++) cont += p[k].H;
                    ps.ContAscentH = cont / hourRef;
                    ps.Rise1H = Enumerable.Range(1, p.Count - 1).Where(k => wRef[k] >= 0.01).Sum(k => (double)p[k].H) / hourRef;
                    // the skeleton's w at the trajectory's level along the path (the snapshot at each point's UT): the strongest ascent, its parts
                    // and the hours in skeleton ascent (also for level 0, whose z follows the BL)
                    int lv = Math.Min(cat.M, 2), km = 0;
                    double wMax = double.MinValue, skAsc = 0;
                    for (int k = 0; k < p.Count; k++)
                    {
                        SkeletonSnapshot sk = k == 0 ? snap : cache.Snap((long)Math.Round((ut - p[k].T) / kSec));
                        s.Sample(sk, p[k].Lat, p[k].Lon, sc);
                        double wr = sc.W[lv] / body.WFactor;
                        if (k > 0 && wr >= 0.01) skAsc += p[k].H;
                        if (wr > wMax)
                        {
                            wMax = wr;
                            km = k;
                            ps.MaxWMcs = sc.WMcs[lv];
                            ps.MaxWBelts = sc.WBelts[lv];
                            ps.MaxWFrontal = sc.WFrontal[lv];
                            ps.MaxWTc = sc.WTc[lv];
                        }
                    }
                    ps.MaxW = wMax;
                    ps.MaxWBackH = p[km].T / hourRef;
                    ps.SkAscentH = skAsc / hourRef;
                    s.Sample(snap, la, lo, sc);
                    ps.ArrMcs = sc.WMcs[2];
                    if (ti >= 0)
                    {
                        long id = -1;
                        foreach (SkeletonSystem y in snap.Systems)
                            if (y.Template == ti)
                                id = y.Id;
                        // per point: along, n, slab flag, cold-sector flag (frame at the point's UT); unborn where the system does not exist
                        var along = new double[p.Count];
                        var nn = new double[p.Count];
                        var inSlab = new bool[p.Count];
                        var born = new bool[p.Count];
                        var cold = new bool[p.Count];
                        var far = new bool[p.Count];
                        var wcOf = new double[p.Count];
                        var lcOf = new double[p.Count];
                        double distRhO = double.NaN;
                        for (int k = 0; k < p.Count; k++)
                        {
                            SkeletonSnapshot sk = k == 0 ? snap : cache.Snap((long)Math.Round((ut - p[k].T) / kSec));
                            SkeletonSystem sy = null;
                            foreach (SkeletonSystem y in sk.Systems)
                                if (y.Id == id && y.Template >= 0)
                                    sy = y;
                            if (sy == null || sk.Templates == null || !sk.Templates[sy.Template].Valid) continue;
                            CycloneTemplate t0 = sk.Templates[sy.Template];
                            double rho;
                            BandFrame(t0, p[k].Lat, p[k].Lon, out along[k], out nn[k], out rho);
                            born[k] = true;
                            wcOf[k] = t0.Wc;
                            lcOf[k] = t0.Lc;
                            far[k] = rho > CycloneTemplates.CullRho(t0);
                            inSlab[k] = along[k] >= 0.0 && along[k] <= t0.Lc && nn[k] >= -SlabColdEdge(t0) && nn[k] <= SlabWarmEdge(t0);
                            cold[k] = nn[k] < -SlabColdEdge(t0);
                            if (k == p.Count - 1)
                            {
                                double x, y2;
                                CycloneTemplates.LatLonToFrame(t0, p[k].Lat, p[k].Lon, out x, out y2);
                                distRhO = Math.Sqrt((x - t0.Cx) * (x - t0.Cx) + (y2 - t0.Cy) * (y2 - t0.Cy)) / Math.Max(t0.Rh, 1.0);
                            }
                        }
                        int last = p.Count - 1;
                        int ob = last;
                        while (ob > 0 && !born[ob]) ob--;
                        if (!born[last]) ps.Side = 2;
                        else if (cold[last]) ps.Side = -1;
                        else if (inSlab[last] || (nn[last] >= -SlabColdEdge(snap.Templates[ti]) && nn[last] <= SlabWarmEdge(snap.Templates[ti]))) ps.Side = 0;
                        else ps.Side = nn[last] < 0 ? -1 : 1;
                        // side by sign of n at the earliest born point (also for unborn origins)
                        ps.Far = born[last] && far[last];
                        if (born[ob])
                        {
                            ps.BornBackH = p[ob].T / hourRef;
                            ps.SideEarliest = cold[ob] ? -1 : (nn[ob] <= SlabWarmEdge(snap.Templates[ti]) ? 0 : 1);
                            ps.AlongFront = Math.Abs(along[0] - along[ob]) > Math.Abs(nn[0] - nn[ob]);
                            ps.OriginNWc = nn[ob] / Math.Max(wcOf[ob], 1.0);
                            ps.OriginAlongLc = along[ob] / Math.Max(lcOf[ob], 1.0);
                        }
                        ps.OriginDistRh = distRhO;
                        double dwell = 0, coldH = 0;
                        var vn = new List<double>();
                        for (int k = 1; k < p.Count; k++)
                        {
                            if (inSlab[k]) dwell += p[k].H;
                            if (cold[k]) coldH += p[k].H;
                            if (inSlab[k] && inSlab[k - 1] && born[k] && born[k - 1]) vn.Add((nn[k - 1] - nn[k]) / p[k].H / sf);
                        }
                        ps.DwellSlabH = dwell / hourRef;
                        ps.ColdSectorH = coldH / hourRef;
                        if (vn.Count > 0)
                        {
                            ps.VnAbs = Median(vn.Select(Math.Abs));
                            ps.VnSigned = vn.Average();
                        }
                        for (int k = last; k >= 0; k--)
                            if (inSlab[k])
                            {
                                ps.RhEntry = p[k].Rh;
                                break;
                            }
                    }
                    stats[ii] = ps;
                    return sc;
                }, sc => { });
                var l = stats.ToList();
                Func<int, double> side = v => Share(l.Where(x => x.Side != 9).Select(x => x.Side == v));
                double errMax = l.Max(x => Math.Abs(x.RhRecon - x.RhArr));
                o.AppendLine(cat.Name + " | n " + l.Count + " | " + Fx(side(-1)) + "/" + Fx(side(0)) + "/" + Fx(side(1)) + "/" + Fx(side(2)) + " | " + Fx(Share(l.Where(x => x.Side != 9).Select(x => x.Far)))
                             + " | " + Fx(Share(l.Where(x => x.Side != 9).Select(x => x.AlongFront))) + " | " + Fx(Median(l.Select(x => x.DwellSlabH))) + " | " + Fx(Median(l.Select(x => x.ContAscentH)))
                             + " | " + Fx(Median(l.Select(x => x.Rise1H))) + " | " + Fx(Median(l.Select(x => x.ZGain))) + " / " + Fx(Median(l.Select(x => x.ZGain24))) + " | "
                             + Fx(Median(l.Select(x => x.RhStart))) + " / " + Fx(Median(l.Select(x => x.RhEntry))) + " / " + Fx(Median(l.Select(x => x.RhMax))) + " / " + Fx(Median(l.Select(x => x.RhArr)))
                             + " | " + Fx(Median(l.Select(x => x.VnAbs))) + " (" + Fx(Median(l.Select(x => x.VnSigned))) + ") | " + Fx(Median(l.Select(x => x.ColdSectorH))) + " | "
                             + Fx(Median(l.Select(x => x.OriginNWc))) + ", " + Fx(Median(l.Select(x => x.OriginAlongLc))) + " | " + F(errMax, "0.00000"));
                o.AppendLine("      max ascent on the path: w ref median " + F(Median(l.Select(x => x.MaxW)), "0.0000") + " m/s, " + Fx(Median(l.Select(x => x.MaxWBackH)))
                             + " h before arrival; at that point the dominant w part: MCS " + Fx(Share(l.Select(x => Dominant(x) == 0))) + ", belts " + Fx(Share(l.Select(x => Dominant(x) == 1)))
                             + ", frontal " + Fx(Share(l.Select(x => Dominant(x) == 2))) + ", TC " + Fx(Share(l.Select(x => Dominant(x) == 3))) + ", other " + Fx(Share(l.Select(x => Dominant(x) == 4)))
                             + "; MCS anvil (WMcs high > 1 mm/s body) at the arrival " + Fx(Share(l.Select(x => x.ArrMcs > 1e-3))) + "; origin distance from C median " + Fx(Median(l.Select(x => x.OriginDistRh))) + " Rh");
                Func<int, double> sideE = v => Share(l.Where(x => x.SideEarliest != 9).Select(x => x.SideEarliest == v));
                o.AppendLine("      side at the earliest point where the system exists cold/band/warm " + Fx(sideE(-1)) + "/" + Fx(sideE(0)) + "/" + Fx(sideE(1)) + " (that point "
                             + Fx(Median(l.Select(x => x.BornBackH))) + " h ref back, median; window " + F(cpu.Schedule.Window * st / 3600.0, "0") + " h ref); hours in skeleton ascent >= 1 cm/s ref "
                             + Fx(Median(l.Select(x => x.SkAscentH))));
                if (!cat.Name.StartsWith("streak", StringComparison.Ordinal))
                {
                    string k0 = cat.Name.Substring(0, cat.Name.IndexOf(" (", StringComparison.Ordinal));
                    bl.Add("G1-0 " + k0 + " cold-side share at earliest born point", sideE(-1));
                    bl.Add("G1-0 " + k0 + " warm-side share at earliest born point", sideE(1));
                    bl.Add("G1-0 " + k0 + " skeleton ascent h ref", Median(l.Select(x => x.SkAscentH)));
                }
                // the spread of the arrivals and the origins (sd along the major / minor axis, km Eq): a filament drawn out of a compact source has compact origins
                double aMaj, aMin, oMaj, oMin;
                Spread(l.Select(x => new[] { (double)x.LatA, x.LonA }).ToList(), out aMaj, out aMin);
                Spread(l.Select(x => new[] { (double)x.LatO, x.LonO }).ToList(), out oMaj, out oMin);
                o.AppendLine("      spread sd major/minor km Eq: arrivals " + F(aMaj, "0") + "/" + F(aMin, "0") + ", origins " + F(oMaj, "0") + "/" + F(oMin, "0"));
                string key = cat.Name.Substring(0, cat.Name.IndexOf(" (", StringComparison.Ordinal));
                if (!key.StartsWith("streak", StringComparison.Ordinal))
                {
                    bl.Add("G1-0 " + key + " cold-side origin share", side(-1));
                    bl.Add("G1-0 " + key + " along-front share", Share(l.Where(x => x.Side != 9).Select(x => x.AlongFront)));
                    bl.Add("G1-0 " + key + " slab dwell h ref", Median(l.Select(x => x.DwellSlabH)));
                    bl.Add("G1-0 " + key + " contiguous ascent h ref", Median(l.Select(x => x.ContAscentH)));
                    bl.Add("G1-0 " + key + " RH start", Median(l.Select(x => x.RhStart)));
                    bl.Add("G1-0 " + key + " RH arrival", Median(l.Select(x => x.RhArr)));
                    bl.Add("G1-0 " + key + " |v_n| m/s ref", Median(l.Select(x => x.VnAbs)));
                }
                foreach (PathStat x in l)
                    csv.AppendLine(string.Join(",", key, "", F(x.LatA * 180 / Math.PI, "0.00"), F(x.LonA * 180 / Math.PI, "0.00"), F(x.LatO * 180 / Math.PI, "0.00"), F(x.LonO * 180 / Math.PI, "0.00"),
                        F(x.ZO, "0"), x.Side.ToString(CultureInfo.InvariantCulture), x.Far ? "1" : "0", x.AlongFront ? "1" : "0", Fx(x.DwellSlabH), Fx(x.ContAscentH), Fx(x.Rise1H), Fx(x.ZGain), Fx(x.ZGain24),
                        Fx(x.RhStart), Fx(x.RhEntry), Fx(x.RhMax), Fx(x.RhArr), Fx(x.RhRecon), Fx(x.VnAbs), Fx(x.VnSigned), Fx(x.ColdSectorH), Fx(x.OriginNWc), Fx(x.OriginAlongLc), Fx(x.OriginDistRh),
                        F(x.MaxW, "0.00000"), Fx(x.MaxWBackH), F(x.MaxWMcs, "0.00000"), F(x.MaxWBelts, "0.00000"), F(x.MaxWFrontal, "0.00000"), F(x.MaxWTc, "0.00000"), F(x.ArrMcs, "0.00000")));
            }
            File.WriteAllText(Path.Combine(dir, tag + "-trajectories.csv"), csv.ToString());
        }

        // 0 MCS, 1 belts, 2 frontal, 3 TC, 4 other (Ekman / orographic / highs / balance) by the largest positive part
        private static int Dominant(PathStat x)
        {
            double[] a = { x.MaxWMcs, x.MaxWBelts, x.MaxWFrontal, x.MaxWTc };
            int k = Array.IndexOf(a, a.Max());
            return a[k] > 1e-4 ? k : 4;
        }

        private static void Spread(List<double[]> ll, out double maj, out double min)
        {
            maj = min = double.NaN;
            if (ll.Count < 3) return;
            double sx = 0, sy = 0;
            foreach (double[] p in ll)
            {
                sx += Math.Cos(p[1]);
                sy += Math.Sin(p[1]);
            }
            double lon0 = Math.Atan2(sy, sx), lat0 = ll.Average(p => p[0]);
            var X = ll.Select(p => Math.IEEERemainder(p[1] - lon0, 2 * Math.PI) * Math.Cos(p[0]) * 180 / Math.PI * KmDeg).ToArray();
            var Y = ll.Select(p => (p[0] - lat0) * 180 / Math.PI * KmDeg).ToArray();
            double mx = X.Average(), my = Y.Average(), cxx = 0, cyy = 0, cxy = 0;
            for (int i = 0; i < X.Length; i++)
            {
                cxx += (X[i] - mx) * (X[i] - mx);
                cyy += (Y[i] - my) * (Y[i] - my);
                cxy += (X[i] - mx) * (Y[i] - my);
            }
            cxx /= X.Length;
            cyy /= X.Length;
            cxy /= X.Length;
            double tr = cxx + cyy, det = cxx * cyy - cxy * cxy, dd = Math.Sqrt(Math.Max(0, 0.25 * tr * tr - det));
            maj = Math.Sqrt(Math.Max(0, 0.5 * tr + dd));
            min = Math.Sqrt(Math.Max(0, 0.5 * tr - dd));
        }
    }
}
