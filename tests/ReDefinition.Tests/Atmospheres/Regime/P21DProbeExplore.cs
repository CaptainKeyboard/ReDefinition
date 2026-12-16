using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P21D (D-P21D-1..3) measurement runs (category Explore):
    //  - TheGeneratorsOwnTriggerSpread: the generator's RESOLVED part of the trigger inputs (the parcel's excess Delta h and the column RH r
    //    of WeatherCellList.TriggerInputs, skeleton level) per |lat| band and surface class, on the definition of tools/p21d_trigger_spread.py
    //    (deviation about the 2.5-degree latitude row's class mean, per hemisphere; class offset = row class mean - row mean): subtracted from
    //    NCEP R1's (ClimateTable.TriggerOceanDerived). Log: P21D/skeleton_spread.txt.
    //  - TheT0Probe: the CPU pre-probe of the alive deep cells per band against the WWLLN MAM+SON thunder-hour shares (test data only,
    //    P21DBandShareTests.Target), UT count, effective cells (N / MuOffspring), the quantum-floor share per band.
    [TestClass]
    public class P21DProbeExplore
    {
        private static string F(double v, string f = "0.000") { return v.ToString(f, CultureInfo.InvariantCulture); }

        [TestMethod, TestCategory("Explore")]
        public void TheGeneratorsOwnTriggerSpread()
        {
            Skel s0 = P19RdfTests.Kerbin();
            const int bands = ClimateTable.Bands, rows = 72;   // 2.5-degree rows, signed latitude
            // per (row, class): n, sum dh, sum r, and per (row, class) lists for the second pass
            var vals = new System.Collections.Generic.List<double[]>[rows, 2];
            for (int i = 0; i < rows; i++) for (int c = 0; c < 2; c++) vals[i, c] = new System.Collections.Generic.List<double[]>();
            var rng = new Random(2121);
            double[] uts = P19RdfTests.KeyUts(96, 77);
            var sw = Stopwatch.StartNew();
            foreach (double ut in uts)
            {
                var sk = new Skel(s0.Body);
                var cl = new WeatherCellList(sk);
                SkeletonSnapshot snap = sk.At(ut);
                for (int k = 0; k < 3000; k++)
                {
                    double lat = Math.Asin(2.0 * rng.NextDouble() - 1.0), lon = Math.PI * (2.0 * rng.NextDouble() - 1.0);
                    RegimeDiagnosis.DeepInput di;
                    double r;
                    cl.TriggerInputs(snap, lat, lon, out di, out r);
                    double water = s0.Body.WaterAt(lat, lon);
                    int row = Math.Min(rows - 1, (int)Math.Floor((lat * 180.0 / Math.PI + 90.0) / 2.5));
                    vals[row, water > 0.5 ? 0 : 1].Add(new[] { di.ExcessJ, r });
                }
            }
            // pooled per band and class: the deviation moments about the row's class mean, the offset row class mean - row mean (area weight:
            // the samples are equal-area already)
            var w = new double[bands, 2];
            var oh = new double[bands, 2];
            var or = new double[bands, 2];
            var hh = new double[bands, 2];
            var rr = new double[bands, 2];
            for (int i = 0; i < rows; i++)
            {
                double latC = -90.0 + 2.5 * (i + 0.5);
                int b = Math.Min(bands - 1, (int)Math.Floor(Math.Abs(latC) / 10.0));
                int nAll = vals[i, 0].Count + vals[i, 1].Count;
                if (nAll == 0) continue;
                double mhAll = vals[i, 0].Concat(vals[i, 1]).Average(v => v[0]), mrAll = vals[i, 0].Concat(vals[i, 1]).Average(v => v[1]);
                for (int c = 0; c < 2; c++)
                {
                    var L = vals[i, c];
                    if (L.Count < 2) continue;
                    double mh = L.Average(v => v[0]), mr = L.Average(v => v[1]);
                    w[b, c] += L.Count;
                    oh[b, c] += L.Count * (mh - mhAll);
                    or[b, c] += L.Count * (mr - mrAll);
                    hh[b, c] += L.Sum(v => (v[0] - mh) * (v[0] - mh));
                    rr[b, c] += L.Sum(v => (v[1] - mr) * (v[1] - mr));
                }
            }
            var sb = new StringBuilder();
            sb.AppendLine("# P21DProbeExplore.TheGeneratorsOwnTriggerSpread: Kerbin skeleton-level trigger inputs (WeatherCellList.TriggerInputs), 96 UTs");
            sb.AppendLine("# (P19RdfTests.KeyUts(96, 77)), 3 000 equal-area points per UT (seed 2121); deviation about the 2.5-deg row's class mean; class");
            sb.AppendLine("# water > 0.5 = ocean; columns |lat| bands 0-10 .. 80-90; " + F(sw.Elapsed.TotalSeconds, "0") + " s");
            sb.AppendLine("# samples ocean/land: " + string.Join("; ", Enumerable.Range(0, bands).Select(b => w[b, 0] + "/" + w[b, 1])));
            string[] names = { "Ocean", "Land" };
            for (int c = 0; c < 2; c++)
            {
                int cc = c;
                Func<int, double> n = b => Math.Max(1.0, w[b, cc]);
                sb.AppendLine(names[c] + " Oh: " + string.Join(", ", Enumerable.Range(0, bands).Select(b => F(oh[b, cc] / n(b), "0.0"))));
                sb.AppendLine(names[c] + " Sh: " + string.Join(", ", Enumerable.Range(0, bands).Select(b => F(Math.Sqrt(hh[b, cc] / n(b)), "0.0"))));
                sb.AppendLine(names[c] + " Or: " + string.Join(", ", Enumerable.Range(0, bands).Select(b => F(or[b, cc] / n(b), "0.0000"))));
                sb.AppendLine(names[c] + " Sr: " + string.Join(", ", Enumerable.Range(0, bands).Select(b => F(Math.Sqrt(rr[b, cc] / n(b)), "0.0000"))));
            }
            // the generator's zonal mean of the trigger inputs per band (all surfaces), beside NCEP R1's (the thermal mismatch, report only)
            for (int b = 0; b < bands; b++)
            {
                var all = Enumerable.Range(0, rows).Where(i => Math.Min(bands - 1, (int)Math.Floor(Math.Abs(-90.0 + 2.5 * (i + 0.5)) / 10.0)) == b)
                    .SelectMany(i => vals[i, 0].Concat(vals[i, 1])).ToArray();
                if (all.Length == 0) continue;
                sb.AppendLine("# band " + (10 * b) + "-" + (10 * b + 10) + ": mean Delta h " + F(all.Average(v => v[0]), "0") + " J/kg, mean r " + F(all.Average(v => v[1]))
                              + ", share Delta h > 0 " + F(all.Count(v => v[0] > 0.0) / (double)all.Length, "0.0000"));
            }
            Console.WriteLine(sb.ToString());
        }

        // the T0 probe (report only): the alive deep cells per band over many UTs 2 h apart against the WWLLN MAM+SON shares; environment
        // P21D_UTS = the UT count (default 160)
        [TestMethod, TestCategory("Explore")]
        public void TheT0Probe()
        {
            int n = int.TryParse(Environment.GetEnvironmentVariable("P21D_UTS"), out int nu) ? nu : 160;
            Skel s0 = P19RdfTests.Kerbin();
            var sw = Stopwatch.StartNew();
            P21DBandShareTests.Result res = P21DBandShareTests.Count(s0, n, true);
            var target = new P21DBandShareTests.Target(P21DBandShareTests.LandFraction(s0.Body));
            Console.WriteLine(P21DBandShareTests.Report(res, sw.Elapsed.TotalSeconds, target));
        }
    }
}
