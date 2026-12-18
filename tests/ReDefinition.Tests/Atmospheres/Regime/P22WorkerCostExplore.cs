using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // P22 round 2 (GPU-ATTEMPT-2, t2.wh load per frame 1.50-2.07 ms vs 1.3): the warp tier worker's state cost by part, at the strides the
    // W host uses (states 600 s x 2^m apart, every state a new UT): catalogue, balance, slot pack, cell list, and the round-2 cell pack.
    [TestClass]
    public class P22WorkerCostExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void TheWarpTierStateCostByPart()
        {
            Skel s0 = P19RdfTests.Kerbin();
            foreach (int m in new[] { 2, 5, 8 })
            {
                var b = new WarpTierBuilder(new Skel(s0.Body), L0Cube.N);
                var f = new WarpTierFrame();
                double ut = P19RdfTests.KeyUts(1, 31)[0];
                int n = 24;
                double cat = 0, bal = 0, pack = 0, cells = 0, cellPack = 0, total = 0;
                for (int i = 0; i < n + 2; i++)
                {
                    var w = Stopwatch.StartNew();
                    b.Build(ut, f);
                    double all = w.Elapsed.TotalMilliseconds;
                    var w2 = Stopwatch.StartNew();
                    f.CellPack.Build(b.CellList, s0.Body, L0Cube.N, ut);
                    double cp = w2.Elapsed.TotalMilliseconds;
                    if (i >= 2)
                    {
                        cat += f.CatalogueMs; bal += f.BalanceMs; pack += f.PackMs; cells += f.CellsMs; cellPack += cp; total += all;
                    }
                    ut += 600.0 * (1 << m);
                }
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "stride 2^{0}: state {1:0.00} ms = catalogue {2:0.00} + balance {3:0.00} + pack {4:0.00} + cells (list + cell pack) {5:0.00}; cell pack alone {6:0.000} ms",
                    m, total / n, cat / n, bal / n, pack / n, cells / n, cellPack / n));
            }
        }
    }
}
