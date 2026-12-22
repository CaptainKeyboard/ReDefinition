using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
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
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // GF GENLOOK (owner 12-20 question, F2 plan test): THE GENERATOR'S OWN CLOUD COVER, no rendering filter (category Explore; production
    // code read only). Kerbin's skeleton, the gridded RDF float twin (the GPU's arithmetic, RdfGridCpu.TexelFloat), the keyframe's alive
    // cell list and pack, and RegimeTexel.Diagnose per grid-L0 texel = the I1 record the game's regime pass writes (before byte
    // quantisation). Sampled on a lat-lon grid (GENLOOK_DEG, default 0.5 deg) at three key UTs (base, +2 d, +5 d). Writes per UT raw float
    // grids (.f32, row-major north to south, west to east), the system catalogue (.csv) and PNGs (equirectangular per type, discs from
    // 5 000 km) into GENLOOK_OUT (default <main>/.local/work/s0/global-feed/genlook). Runs only with GENLOOK=1.
    // STEP 0 of GENERATOR-DESIGN (GenLookExplore.Step0.cs): the band classes and the MCS anvil w per texel, the new metrics and the
    // back-trajectory diagnostic per key, the catalogue's storm latitudes over 60 keys and the baseline table.
    [TestClass]
    public partial class GenLookExplore
    {
        private static readonly string[] Fields = { "total", "low_strat", "cu", "ns", "mid", "high", "cb", "water", "w_mid", "p_anom", "cold_front", "warm_front", "rh_low", "rh_mid", "rh_high",
            "band_class", "w_mcs_high", "precip", "dsst", "eis" };

        private static string OutDir()
        {
            string o = Environment.GetEnvironmentVariable("GENLOOK_OUT");
            if (!string.IsNullOrEmpty(o)) return o;
            string d = AppContext.BaseDirectory;
            while (d != null && !Directory.Exists(Path.Combine(d, ".local", "work", "s0"))) d = Path.GetDirectoryName(d);
            if (d == null) return null;
            return Path.Combine(d, ".local", "work", "s0", "global-feed", "genlook");
        }

        private static string F(double v, string f = "0.####") { return v.ToString(f, CultureInfo.InvariantCulture); }

        [TestMethod, TestCategory("Explore")]
        public void TheGeneratorsCloudCoverMaps()
        {
            if (Environment.GetEnvironmentVariable("GENLOOK") != "1") return;
            string dir = OutDir();
            if (dir == null) Assert.Inconclusive("no output folder");
            Directory.CreateDirectory(dir);
            string ds = Environment.GetEnvironmentVariable("GENLOOK_DEG");
            double deg = string.IsNullOrEmpty(ds) ? 0.5 : double.Parse(ds, CultureInfo.InvariantCulture);
            string dayList = Environment.GetEnvironmentVariable("GENLOOK_DAYS");
            double[] days = string.IsNullOrEmpty(dayList) ? new[] { 0.0, 2.0, 5.0 } : dayList.Split(',').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            // GENERATOR-DESIGN P0 (GenLookExplore.P0.cs): the prediction run before item 1; only the P0 outputs, no maps. GENLOOK_P0=1: rev 5
            // (p0/), GENLOOK_P0=6: rev 6 (p0-rev6/)
            string p0 = Environment.GetEnvironmentVariable("GENLOOK_P0");
            if (p0 == "1" || p0 == "6")
            {
                RunP0(dir, days, p0 == "6" ? 6 : 5);
                return;
            }

            Skel s = P19RdfTests.Kerbin();
            SkeletonBody b = s.Body;
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            double k = b.Lattice.KeyframeSeconds;
            double base0 = Math.Floor(1e7 / k) * k;
            int nLat = (int)Math.Round(180.0 / deg), nLon = (int)Math.Round(360.0 / deg);
            var summary = new StringBuilder();
            summary.AppendLine("genlook: grid " + nLon + " x " + nLat + " (" + F(deg) + " deg), body lattice keyframe " + F(k) + " s, s_h " + F(b.Sheet.Sh) + ", s_v " + F(b.Sv));
            // GEN-1 item 3: the east-basin dSST raster's construction cost (SkeletonBody.BuildEastBasinDsst, rebuilt 3 times here, the last timed)
            {
                float[] dsst = null;
                var dw = new System.Diagnostics.Stopwatch();
                for (int r = 0; r < 3; r++)
                {
                    dw.Restart();
                    dsst = SkeletonBody.BuildEastBasinDsst(b);
                }
                double dsstMs = dw.Elapsed.TotalMilliseconds;
                int nCold = dsst == null ? 0 : dsst.Count(v => v < -0.5f);
                summary.AppendLine("dSST raster: build " + F(dsstMs, "0.0") + " ms (warm, parallel), texels below -0.5 K " + nCold + " of " + (dsst == null ? 0 : dsst.Length)
                                   + ", min " + F(dsst == null ? 0.0 : dsst.Min(), "0.00") + " K");
                Console.WriteLine(summary.ToString().TrimEnd().Split('\n').Last());
            }
            var metrics = new StringBuilder();
            var traj = new StringBuilder();
            var baseline = new Baseline();
            var metrics0b = new StringBuilder();
            var baseline0b = new Baseline();
            foreach (double day in days)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                double ut = base0 + Math.Round(day * 21600.0 / k) * k;
                string tag = "ut" + F(ut, "0");
                var cache = new SnapRasterCache(s);
                var cpu = new RdfGridCpu(s, ut, cache.Get);
                double tRaster = watch.Elapsed.TotalSeconds;
                SkeletonSnapshot snap = s.At(ut);
                var list = new WeatherCellList(s);
                list.At(ut, snap);
                var pack = new CellSteeringPack();
                pack.Build(list, b, L0Cube.N, ut);
                var grid = new float[Fields.Length][];
                for (int f = 0; f < Fields.Length; f++) grid[f] = new float[nLat * nLon];
                Parallel.For(0, nLat * nLon, () => new SkeletonSample(), (i, ls, sc) =>
                {
                    int a = i / nLon, c = i % nLon;
                    double latDeg = 90.0 - (a + 0.5) * deg, lonDeg = -180.0 + (c + 0.5) * deg;
                    int texel = L0Cube.TexelAt(latDeg, lonDeg);
                    double la, lo;
                    P19RdfTests.Arrival(texel, out la, out lo);
                    var rh = new double[3];
                    for (int m = 0; m < 3; m++) rh[m] = Math.Max(0.0, Math.Min(1.0, cpu.TexelFloat(texel, m)));
                    var rec = new I1Record();
                    RegimeTexel.Diagnose(s, snap, la, lo, rh[0], rh[1], rh[2], sc, rec, lv, null, null, null, pack.Fits ? pack : null);
                    float[] am = rec.Amount;
                    grid[0][i] = rec["total_cover"];
                    grid[1][i] = am[RegimeDiagnosis.Sc] + am[RegimeDiagnosis.St];
                    grid[2][i] = am[RegimeDiagnosis.Cu];
                    grid[3][i] = am[RegimeDiagnosis.Ns];
                    grid[4][i] = am[RegimeDiagnosis.Ac] + am[RegimeDiagnosis.As];
                    grid[5][i] = am[RegimeDiagnosis.Ci] + am[RegimeDiagnosis.Cc] + am[RegimeDiagnosis.Cs];
                    grid[6][i] = am[RegimeDiagnosis.Cb];
                    grid[7][i] = (float)b.WaterAt(la, lo);
                    grid[8][i] = (float)sc.W[1];
                    grid[9][i] = (float)sc.PressurePa;
                    grid[10][i] = (float)sc.ColdFront;
                    grid[11][i] = (float)sc.WarmFront;
                    grid[12][i] = (float)rh[0];
                    grid[13][i] = (float)rh[1];
                    grid[14][i] = (float)rh[2];
                    grid[15][i] = BandClass(snap, b.RadiusM, la, lo, sc.ColdFront);
                    grid[16][i] = (float)sc.WMcs[2];
                    grid[17][i] = rec["precip_rate"];
                    grid[18][i] = (float)b.DsstAt(la, lo);
                    grid[19][i] = rec["eis"];
                    return sc;
                }, sc => { });
                double tAll = watch.Elapsed.TotalSeconds;
                // GEN-1 G8 / N1b (P22's operator on this grid): the area share of texel-mean rate >= 0.2 mm/h, tropical 20 S-20 N and
                // 60 S-60 N, and the global total cover (cos-weighted)
                {
                    double wT = 0.0, aT = 0.0, w6 = 0.0, a6 = 0.0, wG = 0.0, cG = 0.0;
                    for (int i = 0; i < nLat * nLon; i++)
                    {
                        double latDeg = 90.0 - (i / nLon + 0.5) * deg, cw = Math.Cos(latDeg * Math.PI / 180.0);
                        bool wet = grid[17][i] >= 0.2f;
                        wG += cw;
                        cG += cw * grid[0][i];
                        if (Math.Abs(latDeg) <= 20.0) { aT += cw; if (wet) wT += cw; }
                        if (Math.Abs(latDeg) <= 60.0) { a6 += cw; if (wet) w6 += cw; }
                    }
                    summary.AppendLine(tag + ": N1b rain fraction (rate >= 0.2 mm/h) 20S-20N " + F(wT / aT, "0.0000") + ", 60S-60N " + F(w6 / a6, "0.0000") + "; N1 total cover " + F(cG / wG, "0.0000")
                                       + "; alive cells " + pack.Count);
                }
                for (int f = 0; f < Fields.Length; f++)
                {
                    var bytes = new byte[grid[f].Length * 4];
                    Buffer.BlockCopy(grid[f], 0, bytes, 0, bytes.Length);
                    File.WriteAllBytes(Path.Combine(dir, tag + "-" + Fields[f] + ".f32"), bytes);
                }
                // the catalogue
                var cat = new StringBuilder("kind,id,hs,lat_deg,lon_deg,age,window,stage,radius_km\n");
                foreach (SkeletonSystem y in snap.Systems)
                    cat.AppendLine(string.Join(",", y.Kind.ToString(), y.Id.ToString(CultureInfo.InvariantCulture), y.Hs.ToString(CultureInfo.InvariantCulture),
                        F(y.LatRad * 180.0 / Math.PI), F(y.LonRad * 180.0 / Math.PI), F(y.Age), F(y.Window), y.Stage ?? "", F(y.RadiusM / 1000.0)));
                File.WriteAllText(Path.Combine(dir, tag + "-systems.csv"), cat.ToString());
                // PNGs: equirectangular per type (grey = amount; total with coast and cyclone centres)
                string[] png = { "total", "low_strat", "cu", "ns", "mid", "high", "cb" };
                for (int f = 0; f < png.Length; f++)
                    WriteGrey(Path.Combine(dir, tag + "-eq-" + png[f] + ".png"), grid[f], nLon, nLat, f == 0 ? grid[7] : null);
                WriteRgbTypes(Path.Combine(dir, tag + "-eq-types.png"), grid, nLon, nLat);
                WriteAnnotated(Path.Combine(dir, tag + "-eq-total-annot.png"), grid[0], grid[7], nLon, nLat, deg, snap);
                // discs from 5 000 km: over the strongest north and south cyclone and the equator at 0 deg
                SkeletonSystem nC = snap.Systems.Where(y => SkeletonSnapshot.IsCyclone(y.Kind) && y.Hs > 0).OrderByDescending(y => y.Window).FirstOrDefault();
                SkeletonSystem sC = snap.Systems.Where(y => SkeletonSnapshot.IsCyclone(y.Kind) && y.Hs < 0).OrderByDescending(y => y.Window).FirstOrDefault();
                var views = new[]
                {
                    new[] { nC != null ? Math.Max(25.0, nC.LatRad * 180.0 / Math.PI - 10.0) : 35.0, nC != null ? nC.LonRad * 180.0 / Math.PI : 0.0 },
                    new[] { sC != null ? Math.Min(-25.0, sC.LatRad * 180.0 / Math.PI + 10.0) : -35.0, sC != null ? sC.LonRad * 180.0 / Math.PI : 0.0 },
                    new[] { 0.0, 0.0 },
                };
                string[] vn = { "north", "south", "equator" };
                for (int v = 0; v < views.Length; v++)
                    WriteDisc(Path.Combine(dir, tag + "-disc-" + vn[v] + ".png"), grid[0], grid[7], nLon, nLat, deg, views[v][0], views[v][1], b.RadiusM, 5.0e6, 800);
                int cyc = snap.Systems.Count(y => SkeletonSnapshot.IsCyclone(y.Kind));
                summary.AppendLine(tag + " (day " + F(day) + "): rasters " + F(tRaster, "0.0") + " s, all " + F(tAll, "0.0") + " s, systems " + snap.Systems.Count + " (cyclones " + cyc + "), cells " + pack.Count + (pack.Fits ? "" : " (pack overflow: cells off)")
                                   + ", declination lag " + F(snap.DeclinationLag));
                Console.WriteLine(summary.ToString().TrimEnd().Split('\n').Last());
                var w2 = System.Diagnostics.Stopwatch.StartNew();
                Step0Metrics(s, snap, grid, nLon, nLat, deg, tag, metrics, baseline, out int[] streakLabel, out int[] streakIds);
                Step0Trajectories(s, cache, cpu, snap, ut, grid, nLon, nLat, deg, tag, dir, streakLabel, streakIds, traj, baseline);
                summary.AppendLine(tag + ": step 0 metrics + trajectories " + F(w2.Elapsed.TotalSeconds, "0.0") + " s");
                File.WriteAllText(Path.Combine(dir, "metrics-step0.txt"), metrics.ToString());
                File.WriteAllText(Path.Combine(dir, "trajectories.txt"), traj.ToString());
                var w3 = System.Diagnostics.Stopwatch.StartNew();
                Step0b(s, cache, cpu, snap, ut, grid, nLon, nLat, deg, tag, dir, metrics0b, baseline0b);
                summary.AppendLine(tag + ": step 0b " + F(w3.Elapsed.TotalSeconds, "0.0") + " s");
                File.WriteAllText(Path.Combine(dir, "metrics-step0b.txt"), metrics0b.ToString());
            }
            metrics0b.AppendLine();
            metrics0b.AppendLine("## pooled over the keys");
            Step0bStructure(null, metrics0b, baseline0b, sfSum, sfCnt, "pooled");
            metrics0b.AppendLine();
            metrics0b.Append(baseline0b.Table(days.Select(d => "day " + F(d)).ToArray()));
            File.WriteAllText(Path.Combine(dir, "metrics-step0b.txt"), metrics0b.ToString());
            Console.WriteLine(metrics0b.ToString());
            CatalogueLatitudes(s, base0, metrics, baseline);
            metrics.AppendLine();
            metrics.Append(baseline.Table(days.Select(d => "day " + F(d)).ToArray()));
            File.WriteAllText(Path.Combine(dir, "metrics-step0.txt"), metrics.ToString());
            File.WriteAllText(Path.Combine(dir, "trajectories.txt"), traj.ToString());
            Console.WriteLine(metrics.ToString());
            Console.WriteLine(traj.ToString());
            File.WriteAllText(Path.Combine(dir, "summary.txt"), summary.ToString());
            Console.WriteLine(summary.ToString());
        }

        // ---------------------------------------------------------------- pictures

        private static byte G(double v) { return (byte)Math.Max(0, Math.Min(255, Math.Round(v * 255.0))); }

        private static void WriteGrey(string path, float[] v, int w, int h, float[] water)
        {
            var rgb = new byte[w * h * 3];
            for (int i = 0; i < w * h; i++)
            {
                byte g = G(v[i]);
                rgb[3 * i] = g; rgb[3 * i + 1] = g; rgb[3 * i + 2] = g;
                if (water != null)
                {
                    int x = i % w, y = i / w;
                    bool coast = (x + 1 < w && (water[i] > 0.5f) != (water[i + 1] > 0.5f)) || (y + 1 < h && (water[i] > 0.5f) != (water[i + w] > 0.5f));
                    if (coast) { rgb[3 * i] = 200; rgb[3 * i + 1] = 120; rgb[3 * i + 2] = 0; }
                }
            }
            Png.Write(path, rgb, w, h);
        }

        // R = high (Ci/Cc/Cs), G = mid (Ac/As) + Ns, B = low (Sc/St) + Cu + Cb
        private static void WriteRgbTypes(string path, float[][] g, int w, int h)
        {
            var rgb = new byte[w * h * 3];
            for (int i = 0; i < w * h; i++)
            {
                rgb[3 * i] = G(g[5][i]);
                rgb[3 * i + 1] = G(g[4][i] + g[3][i]);
                rgb[3 * i + 2] = G(g[1][i] + g[2][i] + g[6][i]);
            }
            Png.Write(path, rgb, w, h);
        }

        private static void WriteAnnotated(string path, float[] v, float[] water, int w, int h, double deg, SkeletonSnapshot snap)
        {
            var rgb = new byte[w * h * 3];
            for (int i = 0; i < w * h; i++)
            {
                double c = v[i];
                // ocean dark blue, land dark green, cloud white over it
                double r0 = water[i] > 0.5f ? 0.05 : 0.12, g0 = water[i] > 0.5f ? 0.10 : 0.20, b0 = water[i] > 0.5f ? 0.25 : 0.08;
                rgb[3 * i] = G(r0 + (1 - r0) * c); rgb[3 * i + 1] = G(g0 + (1 - g0) * c); rgb[3 * i + 2] = G(b0 + (1 - b0) * c);
            }
            foreach (SkeletonSystem y in snap.Systems)
            {
                byte r = 255, gg = 0, bb = 0;
                if (y.Kind == SystemKind.TropicalCyclone) { r = 255; gg = 0; bb = 255; }
                else if (y.Kind == SystemKind.SubtropicalHigh || y.Kind == SystemKind.MigratoryHigh) { r = 0; gg = 160; bb = 255; }
                else if (!SkeletonSnapshot.IsCyclone(y.Kind)) continue;
                int cx = (int)Math.Floor((y.LonRad * 180.0 / Math.PI + 180.0) / deg), cy = (int)Math.Floor((90.0 - y.LatRad * 180.0 / Math.PI) / deg);
                for (int d = -4; d <= 4; d++)
                {
                    Put(rgb, w, h, cx + d, cy, r, gg, bb);
                    Put(rgb, w, h, cx, cy + d, r, gg, bb);
                }
            }
            Png.Write(path, rgb, w, h);
        }

        private static void Put(byte[] rgb, int w, int h, int x, int y, byte r, byte g, byte b)
        {
            x = ((x % w) + w) % w;
            if (y < 0 || y >= h) return;
            int i = y * w + x;
            rgb[3 * i] = r; rgb[3 * i + 1] = g; rgb[3 * i + 2] = b;
        }

        private static double Bilinear(float[] v, int w, int h, double deg, double latDeg, double lonDeg)
        {
            double fx = (lonDeg + 180.0) / deg - 0.5, fy = (90.0 - latDeg) / deg - 0.5;
            int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
            double tx = fx - x0, ty = fy - y0;
            Func<int, int, double> at = (x, y) =>
            {
                x = ((x % w) + w) % w;
                y = Math.Max(0, Math.Min(h - 1, y));
                return v[y * w + x];
            };
            return (1 - ty) * ((1 - tx) * at(x0, y0) + tx * at(x0 + 1, y0)) + ty * ((1 - tx) * at(x0, y0 + 1) + tx * at(x0 + 1, y0 + 1));
        }

        // a perspective disc: camera at altitude alt above (lat0, lon0) looking at the centre; flat shading (cover only, no light)
        private static void WriteDisc(string path, float[] v, float[] water, int w, int h, double deg, double lat0, double lon0, double radius, double alt, int size)
        {
            double la0 = lat0 * Math.PI / 180.0, lo0 = lon0 * Math.PI / 180.0;
            double[] up = { Math.Cos(la0) * Math.Cos(lo0), Math.Cos(la0) * Math.Sin(lo0), Math.Sin(la0) };
            double[] east = { -Math.Sin(lo0), Math.Cos(lo0), 0 };
            double[] north = { -Math.Sin(la0) * Math.Cos(lo0), -Math.Sin(la0) * Math.Sin(lo0), Math.Cos(la0) };
            double d = radius + alt;
            double halfAng = Math.Asin(radius / d) * 1.04;
            double tanH = Math.Tan(halfAng);
            var rgb = new byte[size * size * 3];
            for (int py = 0; py < size; py++)
            for (int px = 0; px < size; px++)
            {
                double sx = (2.0 * (px + 0.5) / size - 1.0) * tanH, sy = (1.0 - 2.0 * (py + 0.5) / size) * tanH;
                // ray dir = -up + sx east + sy north
                double[] dir = new double[3];
                for (int q = 0; q < 3; q++) dir[q] = -up[q] + sx * east[q] + sy * north[q];
                double n = Math.Sqrt(dir[0] * dir[0] + dir[1] * dir[1] + dir[2] * dir[2]);
                for (int q = 0; q < 3; q++) dir[q] /= n;
                // origin O = d up; |O + t dir| = R
                double bq = 2.0 * d * (up[0] * dir[0] + up[1] * dir[1] + up[2] * dir[2]);
                double cq = d * d - radius * radius;
                double disc = bq * bq - 4.0 * cq;
                int i = py * size + px;
                if (disc < 0) continue;
                double t = (-bq - Math.Sqrt(disc)) / 2.0;
                double x = d * up[0] + t * dir[0], y = d * up[1] + t * dir[1], z = d * up[2] + t * dir[2];
                double lat = Math.Asin(z / radius) * 180.0 / Math.PI, lon = Math.Atan2(y, x) * 180.0 / Math.PI;
                double c = Math.Max(0.0, Math.Min(1.0, Bilinear(v, w, h, deg, lat, lon)));
                bool wet = Bilinear(water, w, h, deg, lat, lon) > 0.5;
                double r0 = wet ? 0.05 : 0.12, g0 = wet ? 0.10 : 0.20, b0 = wet ? 0.25 : 0.08;
                rgb[3 * i] = G(r0 + (1 - r0) * c); rgb[3 * i + 1] = G(g0 + (1 - g0) * c); rgb[3 * i + 2] = G(b0 + (1 - b0) * c);
            }
            Png.Write(path, rgb, size, size);
        }
    }

    // a minimal RGB8 PNG writer (zlib stream = header + deflate + Adler-32; chunk CRC-32 per the PNG specification)
    internal static class Png
    {
        private static readonly uint[] Crc = Enumerable.Range(0, 256).Select(n =>
        {
            uint c = (uint)n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            return c;
        }).ToArray();

        internal static void Write(string path, byte[] rgb, int w, int h)
        {
            var raw = new byte[h * (1 + 3 * w)];
            for (int y = 0; y < h; y++) Buffer.BlockCopy(rgb, y * 3 * w, raw, y * (1 + 3 * w) + 1, 3 * w);
            byte[] z;
            using (var ms = new MemoryStream())
            {
                ms.WriteByte(0x78); ms.WriteByte(0x01);
                using (var df = new DeflateStream(ms, CompressionLevel.Optimal, true)) df.Write(raw, 0, raw.Length);
                uint a = 1, bb = 0;
                foreach (byte x in raw) { a = (a + x) % 65521; bb = (bb + a) % 65521; }
                uint ad = (bb << 16) | a;
                ms.WriteByte((byte)(ad >> 24)); ms.WriteByte((byte)(ad >> 16)); ms.WriteByte((byte)(ad >> 8)); ms.WriteByte((byte)ad);
                z = ms.ToArray();
            }
            using (var fs = File.Create(path))
            {
                fs.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
                var ihdr = new byte[13];
                Be(ihdr, 0, (uint)w); Be(ihdr, 4, (uint)h);
                ihdr[8] = 8; ihdr[9] = 2;
                Chunk(fs, "IHDR", ihdr);
                Chunk(fs, "IDAT", z);
                Chunk(fs, "IEND", new byte[0]);
            }
        }

        private static void Be(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

        private static void Chunk(Stream s, string type, byte[] data)
        {
            var len = new byte[4];
            Be(len, 0, (uint)data.Length);
            s.Write(len, 0, 4);
            byte[] t = Encoding.ASCII.GetBytes(type);
            s.Write(t, 0, 4);
            s.Write(data, 0, data.Length);
            uint c = 0xFFFFFFFFu;
            foreach (byte x in t) c = Crc[(c ^ x) & 0xFF] ^ (c >> 8);
            foreach (byte x in data) c = Crc[(c ^ x) & 0xFF] ^ (c >> 8);
            c ^= 0xFFFFFFFFu;
            var cb = new byte[4];
            Be(cb, 0, c);
            s.Write(cb, 0, 4);
        }
    }
}
