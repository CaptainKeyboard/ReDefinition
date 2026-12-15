using System;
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
    // S0 P21C: THE COVER MAP of one key UT (category Explore; production code read only). A regular lat-lon grid (P21C_MAP_DEG, default 2
    // deg), each point read at its grid-L0 texel as P21CCoverExplore does (gridded RDF 1/9 double reference, production bilinear, production
    // diagnosis, the GOCCP lidar view). Writes CSV to P21C_MAP_OUT: lat, lon, water, total, lidar low / mid / high, RH low / mid / high.
    [TestClass]
    public class P21CCoverMapExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void TheCoverMapOfOneKeyUt()
        {
            string path = Environment.GetEnvironmentVariable("P21C_MAP_OUT");
            if (string.IsNullOrEmpty(path)) return;
            string ds = Environment.GetEnvironmentVariable("P21C_MAP_DEG");
            double deg = string.IsNullOrEmpty(ds) ? 2.0 : double.Parse(ds, CultureInfo.InvariantCulture);
            Skeleton s = P19RdfTests.Kerbin();
            SkeletonBody b = s.Body;
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            double ut = P19RdfTests.KeyUts(16, 2121)[0];
            int nLat = (int)Math.Round(180.0 / deg), nLon = (int)Math.Round(360.0 / deg);
            var cache = new RdfGridRasterCache(s);
            var cpu = new RdfGridCpu(s, ut, cache.Get);
            SkeletonSnapshot snap = s.At(ut);
            var lines = new string[nLat * nLon];
            Parallel.For(0, nLat * nLon, () => new SkeletonSample(), (i, ls, sc) =>
            {
                int a = i / nLon, c = i % nLon;
                double latDeg = 90.0 - (a + 0.5) * deg, lonDeg = -180.0 + (c + 0.5) * deg;
                int texel = L0Cube.TexelAt(latDeg, lonDeg);
                double la, lo;
                P19RdfTests.Arrival(texel, out la, out lo);
                var rh = new double[3];
                for (int m = 0; m < 3; m++) rh[m] = Math.Max(0.0, Math.Min(1.0, cpu.TexelDouble(texel, m)));
                var rec = new I1Record();
                RegimeTexel.Diagnose(s, snap, la, lo, rh[0], rh[1], rh[2], sc, rec, lv);
                double[] lid = new double[3], na = new double[3], fa = new double[3];
                P21CCoverExplore.LidarView(rec, b.Sv, 3.0, lid, na, fa);
                lines[i] = string.Join(",", new[] { latDeg, lonDeg, b.WaterAt(la, lo), rec["total_cover"], lid[0], lid[1], lid[2], rh[0], rh[1], rh[2] }
                    .Select(v => v.ToString("0.####", CultureInfo.InvariantCulture)));
                return sc;
            }, sc => { });
            var o = new StringBuilder("lat,lon,water,total,low,mid,high,rh_low,rh_mid,rh_high\n");
            foreach (string l in lines) o.AppendLine(l);
            File.WriteAllText(path, o.ToString());
            Console.WriteLine("map " + nLat + " x " + nLon + " at UT " + ut + ", nodes traced " + cpu.NodesTracedDouble);
        }
    }
}
