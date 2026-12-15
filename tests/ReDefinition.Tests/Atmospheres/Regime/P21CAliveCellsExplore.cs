using System;
using System.Globalization;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // P21C round 6 (D-P21C-6 (A)): the alive deep-cell count of P21WarpTierTests.TheAliveCellCountLiesInTheSourcedBandWithoutOverflow per
    // UT, and at the UT of the maximum its make-up: latitude bands, life stage (the sin stage and the age share), drive, and the cells
    // inside an organised system's radius (TC, MCS / squall line, extratropical cyclone).
    [TestClass]
    public class P21CAliveCellsExplore
    {
        private static string F(double v, string f = "0.000") { return v.ToString(f, CultureInfo.InvariantCulture); }

        [TestMethod, TestCategory("Explore")]
        public void TheAliveCellsMakeUp()
        {
            Skel s0 = P19RdfTests.Kerbin();
            double[] uts = P19RdfTests.KeyUts(12, 66);
            int best = -1, bestCount = -1;
            for (int u = 0; u < uts.Length; u++)
            {
                var sk = new Skel(s0.Body);
                var cl = new WeatherCellList(sk);
                cl.At(uts[u], sk.At(uts[u]));
                int deep = 0;
                for (int i = 0; i < cl.Count; i++) if (cl.Cells[i].Kind == WeatherCellKind.DeepCell) deep++;
                Console.WriteLine("UT " + F(uts[u], "0") + ": deep cells " + deep + ", list " + cl.Count);
                if (deep > bestCount) { bestCount = deep; best = u; }
            }
            double ut = uts[best];
            var skB = new Skel(s0.Body);
            var clB = new WeatherCellList(skB);
            SkeletonSnapshot snap = skB.At(ut);
            clB.At(ut, snap);
            var cells = Enumerable.Range(0, clB.Count).Select(i => clB.Cells[i]).Where(c => c.Kind == WeatherCellKind.DeepCell).ToArray();
            Console.WriteLine("MAXIMUM at UT " + F(ut, "0") + ": " + cells.Length + " deep cells");
            for (int b = 0; b < 9; b++)
            {
                int n = cells.Count(c => Math.Abs(c.LatRad) * 180.0 / Math.PI >= 10 * b && Math.Abs(c.LatRad) * 180.0 / Math.PI < 10 * (b + 1));
                Console.WriteLine("  |lat| " + (10 * b) + "-" + (10 * b + 10) + ": " + n);
            }
            foreach (double lim in new[] { 0.1, 0.25, 0.5, 0.75, 1.0 })
                Console.WriteLine("  stage <= " + F(lim, "0.00") + ": " + cells.Count(c => c.Stage <= lim + 1e-12));
            for (int q = 0; q < 4; q++)
                Console.WriteLine("  age share " + F(0.25 * q, "0.00") + "-" + F(0.25 * q + 0.25, "0.00") + ": "
                                  + cells.Count(c => { double a = (ut - c.BirthUt) / c.LifeS; return a >= 0.25 * q && a < 0.25 * q + 0.25; }));
            foreach (double lim in new[] { 0.1, 0.25, 0.5, 0.75, 1.0 })
                Console.WriteLine("  drive <= " + F(lim, "0.00") + ": " + cells.Count(c => c.Drive <= lim + 1e-12));
            double r = s0.Body.RadiusM;
            foreach (var kinds in new[] { new[] { SystemKind.TropicalCyclone }, new[] { SystemKind.Mcs, SystemKind.SquallLine },
                         new[] { SystemKind.CycloneNorwegian, SystemKind.CycloneShapiroKeyser, SystemKind.SecondaryWave, SystemKind.PolarLow } })
            {
                var sys = snap.Systems.Where(y => kinds.Contains(y.Kind)).ToArray();
                int inside = cells.Count(c => sys.Any(y =>
                {
                    double cc = Math.Sin(c.LatRad) * Math.Sin(y.LatRad) + Math.Cos(c.LatRad) * Math.Cos(y.LatRad) * Math.Cos(c.LonRad - y.LonRad);
                    return Math.Acos(Math.Max(-1.0, Math.Min(1.0, cc))) * r <= y.RadiusM;
                }));
                Console.WriteLine("  inside " + string.Join("/", kinds.Select(k => k.ToString())) + " (" + sys.Length + " systems): " + inside);
            }
            var lo = (WeatherCellList)clB;
            Console.WriteLine("sourced band " + F(lo.SourcedCount(WeatherCellList.GlobalCellsMinE), "0") + " .. " + F(lo.SourcedCount(WeatherCellList.GlobalCellsUpperE), "0")
                              + "; life " + F(WeatherCellList.LifeMinE, "0") + "-" + F(WeatherCellList.LifeMaxE, "0") + " s reference");
        }
    }
}
