using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // P22 round 2 GPU attempt 2: the round-1 observation operator (archive/p22-round1-probes P22CoverExplore, player body of 1704) on the
    // NEW capture (scene p22-round2). The sample rows (key, band, lat, lon, texel, water: columns 0-5) are the round-1 rows of
    // build/WeatherPlayer/p22-batchNN-keys/cover-player.f64 of the main checkout; columns 6-38 are recomputed from the new <i>-a.i1.
    // Writes cover-player.f64 (39 columns) and rate.f64 (precip_rate per row) into each new batchNN folder. Folder: env P22R2_CAPTURE.
    [TestClass]
    public class P22Round2GpuExplore
    {
        private const int PerBand = 60, Columns = 39, Rows = 18 * PerBand;

        [TestMethod, TestCategory("Explore")]
        public void MeasureTheNewCapture()
        {
            string capture = Environment.GetEnvironmentVariable("P22R2_CAPTURE");
            if (capture == null || !Directory.Exists(capture)) Assert.Inconclusive("P22R2_CAPTURE not set");
            string d = AppContext.BaseDirectory;
            while (d != null && !Directory.Exists(Path.Combine(d, ".local", "work", "s0", "p22-1703"))) d = Path.GetDirectoryName(d);
            Assert.IsNotNull(d);
            string build = Path.Combine(d, "build", "WeatherPlayer");
            string path = TerrainRasterCache.HomeFile(Path.Combine(d, ".local", "work", "s0", "terrain"));
            TerrainRasterCache.Entry entry;
            string why;
            Assert.IsTrue(TerrainRasterCache.TryLoad(path, out entry, out why), why);
            Assert.AreEqual(P22RainE2Explore.TerrainKey, entry.Key);
            var sheet = ScaleSheet.ForHomeBody(600000, 21549.425, true, true, 101.325, ScaleSheet.ProductVariant);
            entry.Raster.Derive(sheet);
            var body = new Skel(new SkeletonBody(sheet, 600000, 0, 9203544.6, 0x5EEDUL, entry.Raster, true,
                Modularity.StockBodies.Weather("Kerbin"))).Body;
            double lv = CoverUnion.DecorrelationLengthM(body.Sheet);
            for (int chunk = 0; chunk < 8; chunk++)
            {
                string dir = Path.Combine(capture, "batch" + chunk.ToString("00"));
                var index = File.ReadLines(Path.Combine(dir, "capture.csv")).Skip(1).Select(line => line.Split(','))
                    .ToDictionary(row => int.Parse(row[1]), row => row[0]);
                byte[] old = File.ReadAllBytes(Path.Combine(build, "p22-batch" + chunk.ToString("00") + "-keys", "cover-player.f64"));
                Assert.AreEqual(60L * Rows * Columns * 8, old.LongLength);
                var sample = new double[60 * Rows * Columns];
                Buffer.BlockCopy(old, 0, sample, 0, old.Length);
                var rates = new double[60 * Rows];
                for (int k = 0; k < 60; k++)
                {
                    int ut = (int)sample[(long)k * Rows * Columns];
                    byte[] bytes = File.ReadAllBytes(Path.Combine(dir, index[ut] + "-a.i1"));
                    Assert.AreEqual(I1Layout.KeyframeBytes(), (long)bytes.Length);
                    int kk = k;
                    Parallel.For(0, Rows, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i =>
                    {
                        long o = ((long)kk * Rows + i) * Columns;
                        Assert.AreEqual(ut, (int)sample[o]);
                        int offset = (int)sample[o + 4] * I1Layout.StrideBytes;
                        var rec = I1Layout.Unpack(bytes, offset);
                        double water = sample[o + 5];
                        double agl = (rec.BaseM[9] - rec["h_eff"]) * body.Sv;
                        double expected = RegimeReference.CbBaseLand * (1 - water) + RegimeReference.CbBaseOcean * water;
                        if (Math.Abs(agl - expected) > 10) Assert.Fail("Cloud base / water mismatch at UT " + ut + ", texel " + sample[o + 4]);
                        var lidar = new double[3];
                        var noAtt = new double[3];
                        var fullAtt = new double[3];
                        P21CCoverExplore.LidarView(rec, body.Sv, 3.0, lidar, noAtt, fullAtt);
                        sample[o + 6] = rec["total_cover"];
                        sample[o + 7] = rec["fog_visibility"];
                        var amount = new double[10];
                        var bases = new double[10];
                        var tops = new double[10];
                        for (int g = 0; g < 10; g++)
                        {
                            sample[o + 8 + g] = amount[g] = rec.Amount[g];
                            sample[o + 18 + g] = rec.TauE[g];
                            bases[g] = rec.BaseM[g];
                            tops[g] = rec.TopM[g];
                        }
                        sample[o + 28] = OverlapRule.ColumnCoverRef(amount, bases, tops, lv);
                        for (int g = 0; g < 10; g++)
                            if (bytes[offset + I1Layout.TauOffset + g] <= 1) amount[g] = 0;
                        sample[o + 29] = OverlapRule.ColumnCoverRef(amount, bases, tops, lv);
                        for (int j = 0; j < 3; j++)
                        {
                            sample[o + 30 + j] = lidar[j];
                            sample[o + 33 + j] = noAtt[j];
                            sample[o + 36 + j] = fullAtt[j];
                        }
                        rates[kk * Rows + i] = rec["precip_rate"];
                    });
                }
                foreach (double x in sample)
                    if (double.IsInfinity(x) || double.IsNaN(x)) Assert.Fail("Invalid sample in chunk " + chunk);
                var outBytes = new byte[old.Length];
                Buffer.BlockCopy(sample, 0, outBytes, 0, outBytes.Length);
                File.WriteAllBytes(Path.Combine(dir, "cover-player.f64"), outBytes);
                var rateBytes = new byte[rates.Length * 8];
                Buffer.BlockCopy(rates, 0, rateBytes, 0, rateBytes.Length);
                File.WriteAllBytes(Path.Combine(dir, "rate.f64"), rateBytes);
                Console.WriteLine("Measured chunk " + chunk);
            }
        }
    }
}
