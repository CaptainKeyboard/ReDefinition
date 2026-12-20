using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Tests.Atmospheres.B09;
using ReDefinition.Tests.Atmospheres.S0Host;

namespace ReDefinition.Tests.Atmospheres.BodyParameters
{
    // S0 P11 (D9-WP2 P-3, D10, P1-v3 2.4): the grid-L0 cube, the PQS fingerprint, the disk cache, the slicing, P1's h_eff and the raster
    // hash in the weather definition. The game's PQS is not reachable here: the home body's terrain comes from the 1 deg dump of the game's
    // own PQS (tests/data/recon/dumps/run1-heights-Kerbin.json, the raster G-SV used), sampled at the L0 texel centres.
    [TestClass]
    public class P11TerrainRasterTests
    {
        private const double HomeRadiusM = 600000.0;
        private const double HomeSiderealDayS = 21549.425183089825;
        private const double HomeSurfacePressureKpa = 101.324996948242;

        private static float[] homeHeights;

        private static ScaleSheet Sheet
        {
            get { return ScaleSheet.ForHomeBody(HomeRadiusM, HomeSiderealDayS, true, true, HomeSurfacePressureKpa, ScaleSheet.ProductVariant); }
        }

        private static string RepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "ReDefinition.sln"))) dir = Path.GetDirectoryName(dir);
            Assert.IsNotNull(dir, "repository root");
            return dir;
        }

        // The game's 1 deg heights of the home body (row 0 = south, column 0 = longitude -180, texel centres) at the L0 texel centres
        // (nearest 1 deg cell).
        internal static float[] HomeHeights()
        {
            if (homeHeights != null) return homeHeights;
            string path = Path.Combine(RepoRoot(), "tests", "data", "recon", "dumps", "run1-heights-Kerbin.json");
            var d = (Dictionary<string, object>)MiniJson.Parse(File.ReadAllText(path));
            int w = (int)(double)d["width"], h = (int)(double)d["height"];
            var list = (List<object>)d["heights_m"];
            var h1 = new double[list.Count];
            for (int i = 0; i < h1.Length; i++) h1[i] = (double)list[i];
            var r = new float[L0Cube.Count];
            for (int i = 0; i < r.Length; i++)
            {
                double lat, lon;
                L0Cube.LatLon(i, out lat, out lon);
                int row = Math.Min(h - 1, (int)Math.Floor((lat + 90.0) / 180.0 * h));
                int col = Math.Min(w - 1, (int)Math.Floor((lon + 180.0) / 360.0 * w));
                r[i] = (float)h1[row * w + col];
            }
            return homeHeights = r;
        }

        private static int Bits(float v)
        {
            return BitConverter.ToInt32(BitConverter.GetBytes(v), 0);
        }

        internal static TerrainRaster HomeRaster()
        {
            return new TerrainRaster("Home", true, (float[])HomeHeights().Clone());
        }

        private static double[] Fingerprint(double offset)
        {
            var f = new double[TerrainFingerprint.Count];
            for (int k = 0; k < f.Length; k++)
            {
                double lat, lon;
                TerrainFingerprint.Point(k, out lat, out lon);
                f[k] = 1000.0 * Math.Sin(lat * 0.1) * Math.Cos(lon * 0.07) + offset;
            }
            return f;
        }

        // --- the cube -----------------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheCubesTexelsCoverTheSphereOnceAndFindTheirOwnCentres()
        {
            Assert.AreEqual(1572864, L0Cube.Count, "6 x 512^2 (GPF-1 item 1, D-GF-11; was 6 x 256^2, P2-v4 I1)");
            double sum = 0.0, min = double.MaxValue, max = 0.0;
            foreach (double w in L0Cube.FaceSolidAngles())
            {
                sum += w;
                min = Math.Min(min, w);
                max = Math.Max(max, w);
            }
            Assert.AreEqual(4.0 * Math.PI, 6.0 * sum, 1e-9, "the texels' solid angles sum to 4 pi");
            Assert.AreEqual(1.41, max / min, 0.01, "equiangular area ratio max/min 1.41 (P2-v4 I1)");
            for (int i = 0; i < L0Cube.Count; i += 997)
            {
                double lat, lon;
                L0Cube.LatLon(i, out lat, out lon);
                Assert.AreEqual(i, L0Cube.TexelAt(lat, lon), "texel " + i + " at its own centre");
            }
            foreach (int i in new[] { 0, L0Cube.N - 1, L0Cube.Count - 1, L0Cube.Index(2, 0, 0), L0Cube.Index(3, 255, 255), L0Cube.Index(5, 128, 0) })
            {
                double lat, lon;
                L0Cube.LatLon(i, out lat, out lon);
                Assert.AreEqual(i, L0Cube.TexelAt(lat, lon), "edge texel " + i);
            }
            Assert.AreEqual(2, L0Cube.TexelAt(90.0, 0.0) / (L0Cube.N * L0Cube.N), "the north pole is on face +y");
            Assert.AreEqual(3, L0Cube.TexelAt(-90.0, 0.0) / (L0Cube.N * L0Cube.N), "the south pole on face -y");
            Assert.AreEqual(0, L0Cube.TexelAt(0.0, 0.0) / (L0Cube.N * L0Cube.N), "lat 0 / lon 0 on face +x");
        }

        // --- the fingerprint ---------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheFingerprintIsBitExactAndCountsEveryDifferingPoint()
        {
            var seen = new HashSet<string>();
            for (int k = 0; k < TerrainFingerprint.Count; k++)
            {
                double lat, lon;
                TerrainFingerprint.Point(k, out lat, out lon);
                Assert.IsTrue(lat > -90.0 && lat < 90.0 && lon >= -180.0 && lon < 180.0, "point " + k);
                Assert.IsTrue(seen.Add(lat.ToString("R") + "/" + lon.ToString("R")), "points are distinct");
            }
            double[] a = Fingerprint(0.0), b = (double[])a.Clone();
            Assert.AreEqual(TerrainFingerprint.Hash(a), TerrainFingerprint.Hash(b), "the same heights, the same hash");
            Assert.AreEqual(0, TerrainFingerprint.Mismatches(a, b));
            b[517] = BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(b[517]) ^ 1L);
            Assert.AreNotEqual(TerrainFingerprint.Hash(a), TerrainFingerprint.Hash(b), "one bit of one height changes the hash");
            Assert.AreEqual(1, TerrainFingerprint.Mismatches(a, b), "and is one mismatch");
            b[3] = 0.0;
            a[3] = -0.0;
            Assert.AreEqual(2, TerrainFingerprint.Mismatches(a, b), "bit-exact: -0 and +0 differ");
            Assert.AreEqual(TerrainFingerprint.Count, TerrainFingerprint.Mismatches(a, null), "a missing previous fingerprint counts as all");
        }

        // --- the cache ---------------------------------------------------------------------------------------------------------------------

        private static string TempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "p11-terrain-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        [TestMethod]
        public void TheCacheRoundTripsTheRasterBitForBit()
        {
            string dir = TempDir();
            try
            {
                TerrainRaster r = HomeRaster();
                double[] f = Fingerprint(0.0);
                ulong key = TerrainRasterCache.Key("1.12.5", r.BodyName, TerrainFingerprint.Hash(f));
                string path = TerrainRasterCache.PathFor(dir, r.BodyName);
                TerrainRasterCache.Write(path, key, r, true, f);
                Assert.IsTrue(new FileInfo(path).Length < 7 * 1024 * 1024, "about 6.3 MB per body at grid L0 512 (float32 heights + fingerprint)");
                TerrainRasterCache.Entry e;
                string why;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                Assert.IsTrue(TerrainRasterCache.TryRead(path, key, out e, out why), why);
                Console.WriteLine("cache read (this machine, .NET): " + watch.Elapsed.TotalMilliseconds.ToString("0.0") + " ms");
                Assert.AreEqual("hit", why);
                Assert.AreEqual(r.BodyName, e.BodyName);
                Assert.IsTrue(e.Home && e.Ocean);
                Assert.AreEqual(0, TerrainFingerprint.Mismatches(f, e.Fingerprint), "the fingerprint comes back bit for bit");
                for (int i = 0; i < L0Cube.Count; i++)
                    Assert.AreEqual(Bits(r.Heights[i]), Bits(e.Raster.Heights[i]), "height " + i);
                Assert.AreEqual(r.ContentHash(), e.Raster.ContentHash(), "the raster hash survives the round trip");
                Assert.AreEqual(path, TerrainRasterCache.HomeFile(dir), "the home flag finds the home body's file");
                string note;
                Assert.AreEqual(r.ContentHash(), TerrainRasterCache.HomeRasterHash(dir, out note), note);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [TestMethod]
        public void ACorruptTruncatedOrMissingFileIsRefused()
        {
            string dir = TempDir();
            try
            {
                TerrainRaster r = HomeRaster();
                double[] f = Fingerprint(0.0);
                ulong key = TerrainRasterCache.Key("1.12.5", r.BodyName, TerrainFingerprint.Hash(f));
                string path = TerrainRasterCache.PathFor(dir, r.BodyName);
                TerrainRasterCache.Entry e;
                string why;
                Assert.IsFalse(TerrainRasterCache.TryRead(path, key, out e, out why));
                Assert.AreEqual("no file", why);
                TerrainRasterCache.Write(path, key, r, true, f);
                byte[] good = File.ReadAllBytes(path);

                byte[] bad = (byte[])good.Clone();
                bad[bad.Length / 2] ^= 0x10;
                File.WriteAllBytes(path, bad);
                Assert.IsFalse(TerrainRasterCache.TryRead(path, key, out e, out why), "one flipped bit in the heights");
                Assert.AreEqual("corrupt (checksum)", why);

                var cut = new byte[good.Length - 1000];
                Array.Copy(good, cut, cut.Length);
                File.WriteAllBytes(path, cut);
                Assert.IsFalse(TerrainRasterCache.TryRead(path, key, out e, out why), "a truncated file");

                File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
                Assert.IsFalse(TerrainRasterCache.TryRead(path, key, out e, out why));
                Assert.AreEqual("truncated", why);
                string note;
                Assert.AreEqual(0UL, TerrainRasterCache.HomeRasterHash(dir, out note), "no readable home file: raster hash 0 (" + note + ")");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [TestMethod]
        public void AnotherGameVersionBodyOrFingerprintIsAKeyMismatch()
        {
            string dir = TempDir();
            try
            {
                TerrainRaster r = HomeRaster();
                double[] f = Fingerprint(0.0);
                ulong fh = TerrainFingerprint.Hash(f);
                ulong key = TerrainRasterCache.Key("1.12.5", r.BodyName, fh);
                Assert.AreNotEqual(key, TerrainRasterCache.Key("1.12.4", r.BodyName, fh), "game version");
                Assert.AreNotEqual(key, TerrainRasterCache.Key("1.12.5", "Other", fh), "body");
                double[] moved = Fingerprint(0.0);
                moved[0] += 0.001;
                ulong otherTerrain = TerrainRasterCache.Key("1.12.5", r.BodyName, TerrainFingerprint.Hash(moved));
                Assert.AreNotEqual(key, otherTerrain, "terrain (one fingerprint height)");
                string path = TerrainRasterCache.PathFor(dir, r.BodyName);
                TerrainRasterCache.Write(path, key, r, true, f);
                TerrainRasterCache.Entry e;
                string why;
                Assert.IsFalse(TerrainRasterCache.TryRead(path, otherTerrain, out e, out why), "the cache of other terrain is not taken");
                StringAssert.StartsWith(why, "key mismatch");
                Assert.IsTrue(TerrainRasterCache.Peek(path, out e, out why), "the previous start's fingerprint is still readable");
                Assert.AreEqual(1, TerrainFingerprint.Mismatches(e.Fingerprint, moved), "and counts the one differing point");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        // --- slicing -----------------------------------------------------------------------------------------------------------------------

        // A fake clock: every call costs costUs; the slicer sees the clock only.
        private static void Slices(double costUs, double budgetMs, int total, bool oneCallOver)
        {
            double now = 0.0;
            var stored = new int[total];
            int expectNext = 0;
            var s = new RasterSlicer(total, k =>
            {
                now += costUs / 1000.0;
                return k;
            }, (k, v) =>
            {
                Assert.AreEqual(expectNext++, k, "texels in order");
                stored[k]++;
            }, () => now);
            int slices = 0, maxCalls = 0;
            while (!s.Complete)
            {
                int calls = s.Run(budgetMs);
                slices++;
                maxCalls = Math.Max(maxCalls, calls);
                Assert.IsTrue(calls >= 1, "every slice progresses");
                if (!oneCallOver)
                    Assert.IsTrue(calls * costUs / 1000.0 <= budgetMs + 1e-9, "slice " + slices + ": " + calls + " calls x " + costUs + " us = "
                                                                              + (calls * costUs / 1000.0) + " ms > " + budgetMs + " ms");
                else
                    Assert.AreEqual(1, calls, "a call costlier than the budget: one call per slice");
                Assert.IsTrue(slices < 100000, "no endless loop");
            }
            foreach (int n in stored) Assert.AreEqual(1, n, "every texel once");
            if (!oneCallOver)
            {
                int full = (int)Math.Floor(budgetMs * 1000.0 / costUs + 1e-9);
                Assert.IsTrue(maxCalls >= full - RasterSlicer.BlockCalls, "slices are used (" + maxCalls + " of " + full + " calls)");
            }
            Assert.AreEqual(total * costUs / 1000.0, s.WorkMs, 1e-6, "the Stopwatch total is the work");
        }

        [TestMethod]
        public void NoSliceDoesMoreThanItsBudgetOfWorkByCount()
        {
            // WP2-REST 4's per-call times (Eve 4.21 / 3.49, Laythe 7.73, Duna 8.92, Kerbin 11.03 us), P1-v3's assumed 30 us, a slow 900 us
            foreach (double us in new[] { 3.49, 4.21, 7.73, 8.92, 11.03, 30.0, 900.0 })
            {
                Slices(us, TerrainRasterModuleBudget.MenuMs, 20000, false);
                Slices(us, TerrainRasterModuleBudget.SceneMs, 5000, false);
            }
            Slices(5000.0, TerrainRasterModuleBudget.MenuMs, 10, true);
            // the fingerprint: 1 024 calls at Kerbin's 11.03 us = 11.3 ms (WP2-REST) in 3 menu slices
            double now = 0.0;
            var f = new RasterSlicer(TerrainFingerprint.Count, k =>
            {
                now += 0.01103;
                return 0.0;
            }, (k, v) => { }, () => now);
            int n = 0;
            while (!f.Complete)
            {
                f.Run(4.0);
                n++;
            }
            Assert.AreEqual(3, n, "11.3 ms of fingerprint in three 4 ms slices");
        }

        // The game module's budgets (TerrainRasterModule is in the game DLL's KSP part; its two constants are mirrored here and checked
        // against the plan's numbers: D9-WP2 P-3 "4 ms slices" in the main menu, "1 ms slices in the next scene").
        private static class TerrainRasterModuleBudget
        {
            internal const double MenuMs = 4.0, SceneMs = 1.0;
        }

        [TestMethod]
        public void TheGameModulesSliceBudgetsAreThePlans()
        {
            Assert.AreEqual(TerrainRasterModuleBudget.MenuMs, ReDefinition.Atmospheres.TerrainRasterModule.MenuSliceMs);
            Assert.AreEqual(TerrainRasterModuleBudget.SceneMs, ReDefinition.Atmospheres.TerrainRasterModule.SceneSliceMs);
        }

        // --- h_eff (P1-v3 2.4) -------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheReferenceHypsometryIsEtopoAsWp3aComputedIt()
        {
            Assert.AreEqual(418.0, ReferenceHypsometry.Quantile(DynamicsReference.Earth, 0.5), 1e-9, "WP3A-SOURCES 1 Q50");
            Assert.AreEqual(2119.0, ReferenceHypsometry.Quantile(DynamicsReference.Earth, 0.9), 1e-9, "Q90");
            Assert.AreEqual(4638.0, ReferenceHypsometry.Quantile(DynamicsReference.Earth, 0.99), 1e-9, "Q99");
            Assert.AreEqual(5455.0, ReferenceHypsometry.Quantile(DynamicsReference.Earth, 0.999), 1e-9, "Q99.9");
            Assert.AreEqual(7526.0, ReferenceHypsometry.Quantile(DynamicsReference.Earth, 1.0), 1e-9, "the sample's maximum");
            Assert.AreEqual(0.0, ReferenceHypsometry.Quantile(DynamicsReference.Earth, 0.0), 1e-9);
            double prev = -1.0;
            for (int i = 0; i <= 1000; i++)
            {
                double q = ReferenceHypsometry.Quantile(DynamicsReference.Earth, i / 1000.0);
                Assert.IsTrue(q >= prev, "monotone at q " + i / 1000.0);
                prev = q;
            }
            Assert.IsFalse(ReferenceHypsometry.Has(DynamicsReference.Mars), "Mars open (WP3A-CHECK F1)");
        }

        [TestMethod]
        public void HEffMapsTheHomeBodysLandOntoEarthsHypsometryOverSv()
        {
            TerrainRaster r = HomeRaster();
            ScaleSheet sheet = Sheet;
            Assert.AreEqual(3.5, sheet.Sv, 1e-12, "the product's s_v (D-S0-BASE)");
            r.Derive(sheet);
            Assert.IsNotNull(r.HEff, r.HEffNote);
            // the body's own hypsometry on the L0 resample of the 1 deg dump against G-SV 2 (land share 0.479, Q90 1517 m on the 1 deg grid)
            Assert.AreEqual(0.479, r.LandShare, 0.01, "land share");
            double q90 = r.BodyQuantile(0.9);
            Assert.AreEqual(1517.0, q90, 1517.0 * 0.03, "Q_body(0.9)");
            // G-SV 3: c = Q_body(0.9) / Q_dynref(0.9) = 0.716 for "all land incl. ice"
            Assert.AreEqual(0.716, q90 / ReferenceHypsometry.Quantile(DynamicsReference.Earth, 0.9), 0.03, "c (G-SV 3.1)");
            float max = 0f;
            int seaChecked = 0, landChecked = 0;
            var order = new List<int>();
            for (int i = 0; i < L0Cube.Count; i++)
            {
                if (r.Water[i] != 0)
                {
                    Assert.AreEqual(0f, r.HEff[i], "sea: h_eff 0 (P1-v3 2.4)");
                    Assert.IsTrue(r.Heights[i] <= 0f);
                    seaChecked++;
                    continue;
                }
                Assert.IsTrue(r.Heights[i] > 0f && r.HEff[i] > 0f, "land: above sea level, h_eff > 0");
                landChecked++;
                max = Math.Max(max, r.HEff[i]);
                if (i % 37 == 0) order.Add(i);
            }
            Assert.IsTrue(seaChecked > 0 && landChecked > 0);
            Assert.AreEqual(7526.0 / 3.5, max, 0.01, "the highest land maps onto the reference's highest / s_v");
            order.Sort((a, b) => r.Heights[a].CompareTo(r.Heights[b]));
            for (int k = 1; k < order.Count; k++)
                Assert.IsTrue(r.HEff[order[k]] >= r.HEff[order[k - 1]], "h_eff rises with the height (a quantile map)");
            // P1-v3 2.4 h_eff = Q_dynref(q) / s_v at the body's Q90 texel: ~2119 / 3.5 = 605 m
            int at90 = -1;
            double best = double.MaxValue;
            for (int i = 0; i < L0Cube.Count; i++)
            {
                if (r.Water[i] != 0) continue;
                double dq = Math.Abs(r.Heights[i] - q90);
                if (dq < best)
                {
                    best = dq;
                    at90 = i;
                }
            }
            Assert.AreEqual(2119.0 / 3.5, r.HEff[at90], 2119.0 / 3.5 * 0.02, "h_eff at Q_body(0.9) = Q_dynref(0.9) / s_v");
        }

        [TestMethod]
        public void HEffFeedsTheBodyColumnsGround()
        {
            TerrainRaster r = HomeRaster();
            ScaleSheet sheet = Sheet;
            r.Derive(sheet);
            var surface = new SurfaceTemperatureProfile(new[]
            {
                240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
            });
            // a land place: the highest texel of the equatorial band
            int place = -1;
            for (int i = 0; i < L0Cube.Count; i++)
            {
                double lat, lon;
                L0Cube.LatLon(i, out lat, out lon);
                if (Math.Abs(lat) > 10.0 || r.Water[i] != 0) continue;
                if (place < 0 || r.Heights[i] > r.Heights[place]) place = i;
            }
            Assert.IsTrue(place >= 0);
            double plat, plon;
            L0Cube.LatLon(place, out plat, out plon);
            var column = new BodyColumn(surface.ColumnAt(plat), sheet);
            double hEff = r.HEffAt(plat, plon);
            Assert.AreEqual(r.HEff[place], hEff, 0.0, "the query finds the texel");
            Assert.AreEqual(column.TemperatureK(hEff), r.GroundTemperatureK(column, plat, plon), 1e-9, "A3 rule 3: ground at h_eff x s_v");
            Assert.IsTrue(r.GroundTemperatureK(column, plat, plon) < column.TemperatureK(0.0), "high ground is colder than the sea's");
            double freeze = column.LevelM(ReferenceColumn.FreezingK, hEff);
            Assert.IsTrue(freeze >= hEff, "the freezing level over this ground is at or above it");
        }

        [TestMethod]
        public void ABodyWithoutTableOrSeaGetsNoHEff()
        {
            var r = new TerrainRaster("Dry", false, (float[])HomeHeights().Clone());
            r.Derive(Sheet);
            Assert.IsNull(r.HEff);
            StringAssert.Contains(r.HEffNote, "no sea level");
            var m = new TerrainRaster("MarsLike", true, (float[])HomeHeights().Clone());
            m.Derive(new ScaleSheet(Sheet.Sh, 3.5, Sheet.St, 1.0, WidthRule.Vertical, DynamicsReference.Mars));
            Assert.IsNull(m.HEff);
            StringAssert.Contains(m.HEffNote, "Mars");
        }

        // --- the raster hash in the weather definition (D10) and the tables key (D-TABLES-1) ------------------------------------------------

        [TestMethod]
        public void TheWeatherDefinitionHashFollowsTheRasterHash()
        {
            TerrainRaster a = HomeRaster(), b = HomeRaster();
            Assert.AreEqual(a.ContentHash(), b.ContentHash(), "the same heights, the same raster hash");
            b.Heights[123456] = BitConverter.ToSingle(BitConverter.GetBytes(Bits(b.Heights[123456]) ^ 1), 0);
            Assert.AreNotEqual(a.ContentHash(), b.ContentHash(), "one bit of one height");
            var noSea = new TerrainRaster("Home", false, a.Heights);
            Assert.AreNotEqual(a.ContentHash(), noSea.ContentHash(), "the ocean flag");
            ScaleSheet sheet = Sheet;
            var surface = new SurfaceTemperatureProfile(new[]
            {
                240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
            });
            ulong da = WeatherDefinitionPart.Compute(sheet, surface, a.ContentHash());
            ulong db = WeatherDefinitionPart.Compute(sheet, surface, b.ContentHash());
            Assert.AreNotEqual(da, db, "the weather definition hash changes with the raster hash (D10)");
            Assert.AreEqual(da, WeatherDefinitionPart.Compute(sheet, surface, HomeRaster().ContentHash()), "and is reproducible");
            Assert.AreNotEqual(WeatherDefinitionPart.Compute(sheet, surface, 0UL), da, "a real raster is not the raster-less 0");
            // D-TABLES-1: the field tables' key includes the definition hash, so another raster gives other tables
            DensityFieldSlice f = P07FieldTablesTests.Uncalibrated;
            Assert.AreNotEqual(FieldTables.Key(f, P07FieldTablesTests.Stub, da), FieldTables.Key(f, P07FieldTablesTests.Stub, db),
                "the tables key follows the raster through the definition hash");
        }
    }
}
