using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Advection;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using P17I1LayoutTests = ReDefinition.Tests.Atmospheres.WeatherState.P17I1LayoutTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P21 THE WARP TIER (engine-free parts): its grid, the moisture template shared with the cell list, the CPU frame (purity, the head
    // spirals' pack), the double twin, the HLSL twin's text, and Advect()'s map mode under W. The GPU cost, the kernel parity and the map
    // node build are the player's p21-t2.
    [TestClass]
    public class P21WarpTierTests
    {
        // G6: Kerbin's raster lattice (body s)
        private static readonly double KerbinLattice = WeatherLattice.Reference.KeyframeSeconds;

        private static string Shader(string file)
        {
            return File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", file));
        }

        // the tier grid at n = 256 is grid L0 (the same texel centres, bit for bit), and every n covers the sphere in the same face-row order
        [TestMethod]
        public void TheTierGridAt256IsGridL0()
        {
            var rng = new Random(5);
            for (int s = 0; s < 2000; s++)
            {
                int i = rng.Next(L0Cube.Count);
                double a, b, c, d;
                L0Cube.LatLon(i, out a, out b);
                L0Cube.LatLonOnGrid(L0Cube.N, i, out c, out d);
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(a), BitConverter.DoubleToInt64Bits(c), "lat " + i);
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(b), BitConverter.DoubleToInt64Bits(d), "lon " + i);
            }
            // n = 64: each coarse texel centre lies in the fine texel block it covers (the (N / 64)^2 block of the same face)
            const int block = L0Cube.N / 64;
            for (int s = 0; s < 500; s++)
            {
                int i = rng.Next(WarpTierGrid.Count(64));
                double la, lo;
                L0Cube.LatLonOnGrid(64, i, out la, out lo);
                int face = i / (64 * 64), rest = i - face * 64 * 64, row = rest / 64, col = rest - row * 64;
                int fine = L0Cube.TexelAt(la, lo);
                int ff, fr, fc;
                L0Cube.Split(fine, out ff, out fr, out fc);
                Assert.AreEqual(face, ff, "face " + i);
                Assert.AreEqual(row, fr / block, "row " + i);
                Assert.AreEqual(col, fc / block, "col " + i);
            }
        }

        // ONE MOISTURE TEMPLATE for the cell list and the tier: SkeletonMoisture.Low / Mid are the cell list's former inline formulas, bit for bit
        [TestMethod]
        public void TheMoistureTemplateIsTheCellListsLaw()
        {
            var rng = new Random(9);
            SkeletonBody body = P19RdfTests.Kerbin().Body;
            BodyWeather bw = body.RequiredWeather;
            ClimateTable c = body.Climate;
            for (int s = 0; s < 5000; s++)
            {
                double hE = rng.NextDouble() * 20000.0, water = rng.NextDouble() * 1.2 - 0.1, w = (rng.NextDouble() - 0.5) * 0.2, dry = rng.NextDouble() * 1.4 - 0.2;
                double lat = Math.Asin(2.0 * rng.NextDouble() - 1.0);
                double low = RdfReference.ClimateRh(bw, c, lat, hE + RdfReference.LevelRefM(0), water, w);
                double mid = RdfReference.ClimateRh(bw, c, lat, Math.Max(RdfReference.LevelRefM(1), hE + RdfReference.LevelGroundClearE), water, w)
                             * (1.0 - Math.Max(0.0, Math.Min(1.0, dry)));
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(low), BitConverter.DoubleToInt64Bits(SkeletonMoisture.Low(bw, c, lat, hE, water, w)));
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(mid), BitConverter.DoubleToInt64Bits(SkeletonMoisture.Mid(bw, c, lat, hE, water, w, dry)));
                double high = SkeletonMoisture.High(bw, c, lat, hE, water, w, dry);
                Assert.IsTrue(high >= 0.0 && high <= RdfReference.RhClimMax, "high in range");
            }
        }

        // the tier's CPU frame is a pure function of the UT: frames built in another order and by another skeleton instance are equal bit for
        // bit (slot, heads, cells, rotating systems); the heads follow the slot's template order
        [TestMethod]
        public void TheTierFrameIsAPureFunctionOfTheUt()
        {
            Skel s0 = P19RdfTests.Kerbin();
            double ut = P19RdfTests.KeyUts(1, 61)[0] + 1234.5;
            var a = new WarpTierBuilder(new Skel(s0.Body));
            var fa = new WarpTierFrame();
            a.Build(ut, fa);
            var b = new WarpTierBuilder(new Skel(s0.Body));
            var scratch = new WarpTierFrame();
            foreach (double t in new[] { ut + 7200.0, ut - 3000.0, ut + 20833.0 }) b.Build(t, scratch);
            var fb = new WarpTierFrame();
            b.Build(ut, fb);
            CollectionAssert.AreEqual(fa.Slot, fb.Slot, "slot");
            CollectionAssert.AreEqual(fa.Heads, fb.Heads, "heads");
            Assert.AreEqual(fa.Cells, fb.Cells, "cells");
            Assert.AreEqual(fa.Rotating.Count, fb.Rotating.Count, "rotating");
            for (int i = 0; i < fa.Rotating.Count; i++) Assert.AreEqual(fa.Rotating[i].Id, fb.Rotating[i].Id);
            Assert.IsTrue(fa.Fits, "the snapshot fits the slot caps");
            // the heads: one per packed template, K / Phi0 / PhiMax of the snapshot's valid templates in order
            SkeletonSnapshot snap = new Skel(s0.Body).At(ut);
            var valid = snap.Templates.Where(t => t.Valid).Take(RdfPackLayout.TemplateCap).ToArray();
            Assert.AreEqual(valid.Length, (int)fa.Slot[1], "the slot's template count");
            Assert.IsTrue(valid.Length > 0, "Kerbin has cyclones at the UT");
            for (int i = 0; i < valid.Length; i++)
            {
                Assert.AreEqual((float)valid[i].K, fa.Heads[4 * i]);
                Assert.AreEqual((float)valid[i].Phi0, fa.Heads[4 * i + 1]);
                Assert.AreEqual((float)valid[i].PhiMax, fa.Heads[4 * i + 2]);
            }
            for (int i = valid.Length; i < RdfPackLayout.TemplateCap; i++) Assert.AreEqual(0f, fa.Heads[4 * i + 2]);
            Assert.IsTrue(fa.Rotating.Count > 0, "cyclones for Advect's rigid frames");
            Assert.IsTrue(fa.TotalMs > 0.0);
        }

        // D-P21-1 item 2: the tier's closure is the lattice snapshots' interpolated in time; at a lattice UT it is that snapshot's own, bit for
        // bit; between, each coefficient lies between the two bracketing ones
        [TestMethod]
        public void TheTierClosureIsInterpolatedBetweenLatticeSnapshots()
        {
            Skel s0 = P19RdfTests.Kerbin();
            double key = P19RdfTests.KeyUts(1, 63)[0];
            var b = new WarpTierBuilder(new Skel(s0.Body));
            double cm;
            SkeletonSnapshot atKey = b.Snapshot(key, out cm);
            SkeletonSnapshot exact = new Skel(s0.Body).At(key);
            CollectionAssert.AreEqual(exact.WComp, atKey.WComp, "at a lattice UT: the balanced snapshot's own closure");
            SkeletonSnapshot mid = b.Snapshot(key + 250.0, out cm);
            SkeletonSnapshot next = new Skel(s0.Body).At(key + b.LatticeS);
            for (int i = 0; i < mid.WComp.Length; i++)
            {
                double lo = Math.Min(exact.WComp[i], next.WComp[i]), hi = Math.Max(exact.WComp[i], next.WComp[i]);
                Assert.IsTrue(mid.WComp[i] >= lo - 1e-15 && mid.WComp[i] <= hi + 1e-15, "coefficient " + i);
            }
            Assert.AreEqual(2, b.LatticeBuilt, "two lattice snapshots, no balance at the frame's UT");
        }

        // D-P21-1 item 3: the pre-rejection is exact: wherever it says "no drive", Drive is 0; the cell list is unchanged by it (the same
        // list as a list built with every candidate evaluated is checked by P20bCellListTests' purity rows); it skips a share of candidates
        [TestMethod]
        public void ThePreRejectionOnlySkipsCandidatesWithoutDrive()
        {
            Skel sk = P19RdfTests.Kerbin();
            var cl = new WeatherCellList(sk);
            var rng = new Random(11);
            int skipped = 0, n = 3000;
            foreach (double ut in P19RdfTests.KeyUts(3, 64))
            {
                SkeletonSnapshot snap = sk.At(ut);
                for (int s = 0; s < n / 3; s++)
                {
                    double lat = Math.Asin(2.0 * rng.NextDouble() - 1.0), lon = Math.PI * (2.0 * rng.NextDouble() - 1.0);
                    if (cl.MayDrive(snap, lat, lon)) continue;
                    skipped++;
                    // P21D: the drive is an expected value; a skipped candidate's quantised drive is 0 (q = floor(D x Quantum) / Quantum)
                    Assert.AreEqual(0.0, Math.Floor(cl.Drive(snap, lat, lon) * WeatherCellList.Quantum), "a skipped candidate has no quantised drive");
                }
            }
            Console.WriteLine("skipped " + skipped + " of " + n);
            Assert.IsTrue(skipped > 0, "the bound rejects somewhere");
        }

        // D-P21-2: THE ALIVE DEEP-CELL COUNT AGAINST THE SOURCE (Mezuman, Price & Galanti 2014: >= 840..1 150 cells alive on Earth, a lower
        // bound; Brooks 1925 ~1 800 the upper reference), scaled to Kerbin's reference-equivalent area; and no overflow of the buffer at 12
        // random UTs over 240 Kerbin days
        [TestMethod]
        public void TheAliveCellCountLiesInTheSourcedBandWithoutOverflow()
        {
            Skel s0 = P19RdfTests.Kerbin();
            double lo = 0.0, hi = 0.0, sum = 0.0;
            int n = 0, minDeep = int.MaxValue, maxDeep = 0, maxAll = 0;
            foreach (double ut in P19RdfTests.KeyUts(12, 66))
            {
                var sk = new Skel(s0.Body);
                var cl = new WeatherCellList(sk);
                cl.At(ut, sk.At(ut));
                int deep = 0;
                for (int i = 0; i < cl.Count; i++) if (cl.Cells[i].Kind == WeatherCellKind.DeepCell) deep++;
                lo = cl.SourcedCount(WeatherCellList.GlobalCellsMinE);
                hi = cl.SourcedCount(WeatherCellList.GlobalCellsUpperE);
                Assert.AreEqual(0, cl.Overflow, "no cell beyond the buffer at UT " + ut);
                minDeep = Math.Min(minDeep, deep);
                maxDeep = Math.Max(maxDeep, deep);
                maxAll = Math.Max(maxAll, cl.Count);
                sum += deep;
                n++;
            }
            Console.WriteLine("deep cells alive: min " + minDeep + ", mean " + (sum / n).ToString("0") + ", max " + maxDeep + "; list max " + maxAll
                              + "; sourced band " + lo.ToString("0") + " (lower bound, 03 UTC) .. " + hi.ToString("0") + " (Brooks)");
            Assert.IsTrue(minDeep >= lo, "at or above the sourced lower bound");
            Assert.IsTrue(maxDeep <= hi, "at or below the upper reference");
            Assert.IsTrue(maxAll <= WeatherCellList.Capacity);
        }

        // D-P21-4: THE STRIDE RULE: the smallest power of two whose load per frame meets the W share and whose interval holds the GPU slices;
        // else the smallest that keeps pace (one core per frame); the stride never shrinks as the rate grows
        [TestMethod]
        public void TheStrideIsTheSmallestThatMeetsTheShare()
        {
            Assert.AreEqual(600.0, KerbinLattice, "G6: Kerbin keeps the 600 s raster lattice");
            bool within;
            Assert.AreEqual(0, WarpTierPlan.StrideFor(1000.0, 20.0, 7, KerbinLattice, out within));
            Assert.IsTrue(within, "20 ms per 600 s state at 1 000x: 0.69 ms per frame");
            int m = WarpTierPlan.StrideFor(100000.0, 180.0, 7, KerbinLattice, out within);
            Assert.IsTrue(WarpTierPlan.LoadPerFrame(180.0, 100000.0, m, KerbinLattice) <= WarpTierPlan.WShareMs);
            Assert.IsTrue(m == 0 || WarpTierPlan.LoadPerFrame(180.0, 100000.0, m - 1, KerbinLattice) > WarpTierPlan.WShareMs, "the smallest such m");
            int last = 0;
            foreach (double r in new[] { 700.0, 1000.0, 10000.0, 100000.0, 1000000.0 })
            {
                int k = WarpTierPlan.StrideFor(r, 180.0, 7, KerbinLattice, out within);
                Assert.IsTrue(k >= last, "monotone in the rate");
                last = k;
            }
            // a cost that cannot meet the share at the largest stride: the keep-pace stride is returned and flagged
            WarpTierPlan.StrideFor(1.0e9, 180.0, 1, KerbinLattice, out within);
            Assert.IsFalse(within);
        }

        // D-P21-4: THE W-STATE RING: the bracket, then one ahead; a reader sees only complete states; the state being built is never read
        [TestMethod]
        public void TheReaderSeesOnlyCompleteStates()
        {
            var p = new WarpTierPlan(7, KerbinLattice);
            p.SetStride(2);
            double s = p.StrideS, ut = 10.0 * s + 100.0, su;
            int buf, a, b;
            double alpha, lag;
            Assert.IsTrue(p.Next(ut, out su, out buf));
            Assert.AreEqual(10.0 * s, su, "the bracket's lower state first");
            Assert.IsFalse(p.Next(ut, out su, out buf), "one state at a time");
            Assert.IsFalse(p.TryBracket(ut, out a, out b, out alpha, out lag), "nothing complete");
            p.Completed(0);
            Assert.IsTrue(p.Next(ut, out su, out buf));
            Assert.AreEqual(11.0 * s, su);
            Assert.IsFalse(p.TryBracket(ut, out a, out b, out alpha, out lag), "a bracket needs two complete states");
            p.Completed(buf);
            Assert.IsTrue(p.TryBracket(ut, out a, out b, out alpha, out lag));
            Assert.AreEqual(10.0 * s, p.StateUt(a));
            Assert.AreEqual(11.0 * s, p.StateUt(b));
            Assert.AreEqual(100.0 / s, alpha, 1e-12);
            Assert.AreEqual(0.0, lag);
            Assert.IsTrue(p.Next(ut, out su, out buf));
            Assert.AreEqual(12.0 * s, su, "one ahead");
            Assert.AreNotEqual(a, buf);
            Assert.AreNotEqual(b, buf);
            // UT passes 12 s while the ahead state is still building: the reader keeps the complete pair and reports the lag
            double later = 12.0 * s + 50.0;
            Assert.IsTrue(p.TryBracket(later, out a, out b, out alpha, out lag));
            Assert.AreEqual(11.0 * s, p.StateUt(b));
            Assert.AreEqual(1.0, alpha);
            Assert.AreEqual(later - 11.0 * s, lag, 1e-9);
        }

        // D-P21-1 item 4: the pack pool (several threads, each its own skeleton) gives the same packs as one thread
        [TestMethod]
        public void ThePackPoolGivesTheSamePacksAsOneThread()
        {
            Skel s0 = P19RdfTests.Kerbin();
            long l0 = s0.Body.Lattice.PackIndexOf(P19RdfTests.KeyUts(1, 65)[0]);
            var sks = Enumerable.Range(0, RdfSnapshotWorker.PoolThreads).Select(_ => new Skel(s0.Body)).ToArray();
            using (var w = new RdfSnapshotWorker(sks))
            {
                Assert.AreEqual(RdfSnapshotWorker.PoolThreads, w.Threads);
                for (long i = 0; i < 8; i++) w.Request(l0 + i);
                w.WaitIdle();
                var got = new System.Collections.Generic.Dictionary<long, float[]>();
                RdfPackedSnapshot p;
                while (w.TryTake(out p)) got[p.Lattice] = (float[])p.Data.Clone();
                Assert.AreEqual(8, got.Count);
                var refSk = new Skel(s0.Body);
                var r = new RdfPackedSnapshot();
                for (long i = 0; i < 8; i++)
                {
                    RdfSnapshotWorker.Build(refSk, l0 + i, r);
                    CollectionAssert.AreEqual(r.Data, got[l0 + i], "lattice " + (l0 + i));
                }
            }
        }

        // D-P21-1 item 5: the map build's slices cover every node once
        [TestMethod]
        public void TheMapSlicesFollowTheHalfPhase()
        {
            AdvectPhase p0 = AdvectPhase.At(AdvectGroup.Cu, 0, 1.0e7, 4, true);
            Assert.AreEqual(13, AdvectMapGpu.SlicesFor(p0, 100000.0 / 48.0), "57 600 s / 2 over 2 083 s per frame");
            AdvectPhase p1 = AdvectPhase.At(AdvectGroup.Cu, 0, 1.0e7, 0, true);
            Assert.AreEqual(AdvectMapGpu.MaxSlices, AdvectMapGpu.SlicesFor(p1, 1000.0 / 48.0));
            Assert.AreEqual(1, AdvectMapGpu.SlicesFor(p1, 1.0e6 / 48.0));
        }

        // the double twin: the tier's RH is the template on the warp tier's skeleton sample (Skeleton.Sample warpTier); the diagnosis is the
        // full classes' RegimeDiagnosis (the same call; its amounts stay in [0, 1])
        [TestMethod]
        public void TheTierTexelIsTheFullDiagnosisOnTheTemplateRh()
        {
            Skel sk = P19RdfTests.Kerbin();
            double ut = P19RdfTests.KeyUts(1, 62)[0];
            SkeletonSnapshot snap = sk.At(ut);
            var rng = new Random(3);
            var sc = new SkeletonSample();
            var sc2 = new SkeletonSample();
            for (int s = 0; s < 64; s++)
            {
                double lat = Math.Asin(2.0 * rng.NextDouble() - 1.0), lon = Math.PI * (2.0 * rng.NextDouble() - 1.0);
                var o = new I1Record();
                WarpTierTexel.Diagnose(sk, snap, lat, lon, sc, o, 3000.0);
                sk.Sample(snap, lat, lon, sc2, true);
                double hE = Math.Max(0.0, sk.Body.HEffAt(lat, lon) * sk.Body.Sv), water = sk.Body.WaterAt(lat, lon), wf = sk.Body.WFactor;
                BodyWeather bw = sk.Body.RequiredWeather;
                ClimateTable c = sk.Body.Climate;
                // the template, then the emulator calibration (ClimateTable.TierRh)
                double rl = ClimateTable.TierRh(ClimateTable.TierRhOcean, ClimateTable.TierRhLand, lat, water, 0, SkeletonMoisture.Low(bw, c, lat, hE, water, sc2.W[0] / wf));
                double rm = ClimateTable.TierRh(ClimateTable.TierRhOcean, ClimateTable.TierRhLand, lat, water, 1,
                    SkeletonMoisture.Mid(bw, c, lat, hE, water, sc2.W[1] / wf, sc2.DryMid));
                double rh = ClimateTable.TierRh(ClimateTable.TierRhOcean, ClimateTable.TierRhLand, lat, water, 2,
                    SkeletonMoisture.High(bw, c, lat, hE, water, sc2.W[2] / wf, sc2.DryHigh));
                Assert.AreEqual((float)Math.Max(0.0, Math.Min(1.0, rl)), o["rh_low"], 1e-6, "rh low");
                Assert.AreEqual((float)Math.Max(0.0, Math.Min(1.0, rm)), o["rh_mid"], 1e-6, "rh mid");
                Assert.AreEqual((float)Math.Max(0.0, Math.Min(1.0, rh)), o["rh_high"], 1e-6, "rh high");
                for (int g = 0; g < I1Layout.Genera; g++) Assert.IsTrue(o.Amount[g] >= 0f && o.Amount[g] <= 1f, "amount " + g);
                Assert.IsFalse(float.IsNaN(o["total_cover"]));
            }
        }

        // THE EMULATOR CALIBRATION (ClimateTable.TierRhOcean / TierRhLand): on Kerbin key UTs outside the derivation's sample, the tier's mean
        // total cover per 10-degree band against the full classes' (the double gridded RDF + the same diagnosis) on the same texels. Bars
        // [CLAUDE, from the derivation's validation: global gap 0.050, largest band gap 0.110 on 4 key UTs]: the area-weighted global gap
        // <= 0.07 and every band's <= 0.20 (2 key UTs here: a band mean of 80 texels of two synoptic states). TEST POWER (D-GF-115,
        // 2026-12-22): without the calibration the largest band gap is >= 0.15, so the calibration has something to repair in at least one
        // band. It was a global gap >= 0.15 (measured 0.22, then -0.157 / -0.122 / -0.137 as the templates improved); better templates
        // shrink the uncalibrated global gap, which is wanted, so the global form is no quality bar. Measured on wind-table after its re-fit
        // (D-GF-134): uncalibrated global -0.215, largest uncalibrated band gap 0.468; calibrated global -0.061, largest band gap 0.134.
        [TestMethod]
        public void TheCalibratedTierCoverMatchesTheFullClasses()
        {
            Skel k = P19RdfTests.Kerbin();
            double[] uts = P19RdfTests.KeyUts(2, 3434);
            var tx = P21TierCalibrateExplore.Sample(k, uts, 3434, "kerbin", Console.WriteLine, 20);
            int nb = P21TierCalibrateExplore.Bands;
            double[] idO = new double[6 * nb];
            for (int i = 0; i < 3 * nb; i++) idO[i] = 1.0;
            P21TierCalibrateExplore.Tier(k, uts, tx, idO, idO, true);
            double[] before = P21TierCalibrateExplore.Report("tier (template) / full", tx, false, Console.WriteLine);
            P21TierCalibrateExplore.Tier(k, uts, tx, null, null, false);
            double[] after = P21TierCalibrateExplore.Report("tier (calibrated) / full", tx, true, Console.WriteLine);
            Func<double[], double> global = g =>
            {
                double s = 0.0, w = 0.0;
                for (int b = 0; b < nb; b++)
                {
                    double wb = Math.Sin((b + 1) * 10.0 * Math.PI / 180.0) - Math.Sin(b * 10.0 * Math.PI / 180.0);
                    s += wb * g[b];
                    w += wb;
                }
                return s / w;
            };
            Console.WriteLine("global gap before " + global(before).ToString("0.000") + ", after " + global(after).ToString("0.000"));
            Assert.IsTrue(before.Max(Math.Abs) >= 0.15, "test power: the template alone misses the full cover in at least one band");
            Assert.IsTrue(Math.Abs(global(after)) <= 0.07, "global cover gap");
            for (int b = 0; b < nb; b++) Assert.IsTrue(Math.Abs(after[b]) <= 0.20, "band " + b + " cover gap " + after[b].ToString("0.000"));
        }

        // the HLSL twin's text: the tier kernel exists, reads the head spirals only in the warp branch, the moisture template uses the RDF's
        // own start value; no bare arc in the new shader
        [TestMethod]
        public void TheTierKernelAndTheMapKernelAreTheTwinsText()
        {
            string comp = Shader("ReDefinitionAtmospheresRegime.compute"), inc = Shader("I1Regime.cginc"), map = Shader("ReDefinitionAtmospheresAdvectMap.compute");
            StringAssert.Contains(comp, "#pragma kernel WarpTierI1");
            StringAssert.Contains(comp, "SkelRegime(0, pv, lat, lon, false)");
            StringAssert.Contains(comp, "SkelRegime(0, pv, lat, lon, true)");
            StringAssert.Contains(comp, "RdfClimateRh(lat, hE + RdfLevelRef(0), water, wL)");
            // the emulator calibration on each level (WarpTierTexel's ClimateTable.TierRh)
            StringAssert.Contains(comp, "float3(RdfTierRh(lat, water, 0, low), RdfTierRh(lat, water, 1, mid), RdfTierRh(lat, water, 2, high))");
            StringAssert.Contains(inc, "if (warpTier)");
            StringAssert.Contains(inc, "_RegTierHeads[i]");
            StringAssert.Contains(map, "#pragma kernel AdvectMapNodes");
            string code = Regex.Replace(Regex.Replace(map, @"/\*.*?\*/", " ", RegexOptions.Singleline), @"//[^\n]*", " ");
            Assert.AreEqual(0, Regex.Matches(code, @"\b(asin|acos|atan|atan2)\s*\(").Count, "a bare arc intrinsic");
            Assert.AreEqual(AdvectMap.Snapshots, 8, "the map kernel's snapshot count is the host's argument");
        }

        // FEEDING ADVECT()'S MAP MODE: a map group's phase in class W integrates the skeleton steering wind (G-OBJ's wind), in R0-R3 the group's
        // band wind; the two are different maps of the same phase number, and the camera point follows the same wind
        [TestMethod]
        public void UnderTheWarpTierTheMapFollowsTheSkeletonSteeringWind()
        {
            const double r = 600000.0;
            var band = new UniformBandWind(10.0, 0.0, r);
            var steer = new UniformBandWind(0.0, 5.0, r);
            var adv = new Advect(1UL, 1, r, band, band, steer);
            double ut = 1.0e7 + 100.0;
            AdvectPhase w0, w1, f0, f1;
            adv.Phases(AdvectGroup.Cu, ut, RateClass.W, 1000.0, out w0, out w1);
            adv.Phases(AdvectGroup.Cu, ut, RateClass.R3, 600.0, out f0, out f1);
            Assert.IsTrue(w0.Warp && !f0.Warp);
            Assert.AreEqual(w0.Number, f0.Number, "stretch 0 at 1 000x: the same phase lattice");
            Assert.AreSame(steer, adv.WindOf(w0));
            Assert.AreSame(band, adv.WindOf(f0));
            AdvectMap mw = adv.Map(w0), mf = adv.Map(f0);
            Assert.AreNotSame(mw, mf);
            Vec3d x0 = Sphere.FromLatLon(1.0, 20.0);
            double e, n;
            Sphere.ToEastNorth(x0, Sphere.Log(x0, mw.Forward(x0, ut), r), out e, out n);
            Assert.IsTrue(Math.Abs(e) < 1e-3 * Math.Abs(n) && n > 0.0, "W: northward (the steering wind)");
            Sphere.ToEastNorth(x0, Sphere.Log(x0, mf.Forward(x0, ut), r), out e, out n);
            Assert.IsTrue(Math.Abs(n) < 1e-3 * Math.Abs(e) && e > 0.0, "R3: eastward (the band wind)");
            Assert.AreSame(band, adv.WindOf(AdvectPhase.At(AdvectGroup.F8, 0, ut, 0, true)), "G-F8 keeps its camera-height wind in any class");
        }
    }
}
