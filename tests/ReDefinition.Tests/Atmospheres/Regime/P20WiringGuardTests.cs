using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P20a THE CONDITIONS BEFORE GAME WIRING (S0-PLAN P20 ADDED 12-12; D-P19-3 addendum (c); D-P18-2): snapshots on a worker; the P18
    // fold bound over 240 UTs plus its runtime guard; the off-lattice guard and the overflow recovery of the GPU host (its engine-free slot
    // table); the keyframe plan without per-call allocation. (The warm probe and the timed slice are the player's p20-rdf-timing.)
    [TestClass]
    public class P20WiringGuardTests
    {
        // D-P18-2: "the fold bound is checked on 12 UTs only -> 240 UTs or a runtime check in Balance before game wiring". Both: the guard
        // in Balance (WCompClamped) and this sweep, which asserts the guard never acts and prints the margin.
        [TestMethod]
        public void TheFoldGuardNeverActsOver240KerbinDays()
        {
            Skeleton s = P19RdfTests.Kerbin();
            double bound = s.Body.Ref.BalanceAscentE * s.Body.WFactor / 1.5;
            double minC = double.MaxValue;
            int clamped = 0;
            foreach (double ut in P19RdfTests.KeyUts(240, 18))
            {
                SkeletonSnapshot snap = s.At(ut);
                clamped += snap.WCompClamped;
                foreach (double c in snap.WComp) minC = Math.Min(minC, c);
            }
            Console.WriteLine("240 UTs: smallest cell coefficient " + (minC / s.Body.WFactor).ToString("+0.00000;-0.00000", CultureInfo.InvariantCulture)
                              + " m/s ref; fold at -" + (bound / s.Body.WFactor).ToString("0.00000", CultureInfo.InvariantCulture) + "; guard acted " + clamped + " times");
            Assert.AreEqual(0, clamped, "the fold guard never acts on Kerbin");
            Assert.IsTrue(minC > -bound, "no coefficient at the fold bound");
        }

        // the guard itself, through Balance's real clamp path (P20A-CHECK C5b): with the guard's share lowered below the snapshots' own
        // coefficients (seam Balance(snap, share)), the guard must act, count, hold every coefficient at the bound, and leave the closure map
        // w -> w - C weight(w) monotone
        [TestMethod]
        public void TheFoldGuardRaisesACoefficientPastTheBound()
        {
            Skeleton s = P19RdfTests.Kerbin();
            int acted = 0;
            foreach (double ut in P19RdfTests.KeyUts(12, 4))
            {
                SkeletonSnapshot snap = s.At(ut);
                Assert.AreEqual(0, snap.WCompClamped, "production share: no act");
                double minC = snap.WComp.Min();
                if (!(minC < 0.0)) continue;
                double share = 0.5 * -minC / s.FoldBound;
                s.Balance(snap, share);
                double bound = share * s.FoldBound;
                Assert.IsTrue(snap.WCompClamped > 0, "the guard acts below the snapshot's own coefficient");
                acted += snap.WCompClamped;
                foreach (double c in snap.WComp) Assert.IsTrue(c >= -bound - 1e-15, "every coefficient at or above the guarded bound");
                // monotone map for the most negative coefficient
                double cMin = snap.WComp.Min(), prev = double.NegativeInfinity;
                for (int i = -2000; i <= 2000; i++)
                {
                    double w = i * 1e-5 * s.Body.WFactor;
                    double mapped = w - cMin * s.BalanceWeight(w);
                    Assert.IsTrue(mapped >= prev - 1e-15, "monotone closure map");
                    prev = mapped;
                }
            }
            Assert.IsTrue(acted > 0, "the clamp path ran");
        }

        // P20A-CHECK C5a: the worker is the skeleton's only user, enforced: Skeleton.At from another thread throws while a worker owns it
        [TestMethod]
        public void TheWorkerIsTheSkeletonsOnlyUser()
        {
            Skeleton s = P19RdfTests.Kerbin();
            var own = new Skeleton(s.Body);
            double ut = P19RdfTests.KeyUts(1, 13)[0];
            using (var w = new RdfSnapshotWorker(own))
            {
                Assert.ThrowsException<InvalidOperationException>(() => own.At(ut), "At from the test thread while the worker owns the skeleton");
                Assert.ThrowsException<InvalidOperationException>(() => new RdfSnapshotWorker(own), "a second owner");
                w.Request(WeatherLattice.Reference.PackIndexOf(ut));
                w.WaitIdle();
            }
            Assert.IsNull(own.Owner, "released at Dispose");
            Assert.IsNotNull(own.At(ut));
        }

        // D-P19-1 / D-P19-3 (c): snapshots built on the worker are the same bits as on the calling thread, in any request order, from a
        // fresh skeleton (the worker owns its skeleton)
        [TestMethod]
        public void TheWorkerBuildsTheSameBitsInAnyOrder()
        {
            Skeleton s = P19RdfTests.Kerbin();
            var own = new Skeleton(s.Body);
            long key = WeatherLattice.Reference.PackIndexOf(P19RdfTests.KeyUts(1, 9)[0]);
            var idx = Enumerable.Range(0, 24).Select(i => key - 3 * i).ToList();
            var expected = new Dictionary<long, float[]>();
            foreach (long li in idx)
            {
                var p = new RdfPackedSnapshot();
                RdfSnapshotWorker.Build(s, li, p);
                Assert.IsTrue(p.Fits);
                expected[li] = (float[])p.Data.Clone();
            }
            var rng = new Random(5);
            var shuffled = idx.OrderBy(i => rng.Next()).ToList();
            var got = new Dictionary<long, float[]>();
            using (var w = new RdfSnapshotWorker(own))
            {
                foreach (long li in shuffled)
                {
                    w.Request(li);
                    w.Request(li);
                }
                w.WaitIdle();
                RdfPackedSnapshot pack;
                while (w.TryTake(out pack))
                {
                    got[pack.Lattice] = (float[])pack.Data.Clone();
                    w.Recycle(pack);
                }
                Assert.AreEqual(idx.Count, w.Built, "each requested index built once");
            }
            Assert.AreEqual(idx.Count, got.Count);
            foreach (long li in idx) CollectionAssert.AreEqual(expected[li], got[li], "lattice " + li);
        }

        private static RdfPackedSnapshot Pack(long li, bool fits)
        {
            return new RdfPackedSnapshot { Lattice = li, Fits = fits, Templates = fits ? 10 : 60, Highs = 6, Tcs = 1, Mcs = 20 };
        }

        // P19-FINAL-CHECK C3: the off-lattice guard in the GPU host; the sticky overflow replaced by per-slot marks with a log and recovery
        [TestMethod]
        public void TheSlotTableRefusesOffLatticeAndRecoversFromAnOverflow()
        {
            Skeleton s = P19RdfTests.Kerbin();
            RdfSchedule sch = RdfSchedule.GridL0(s.Body.St);
            var log = new List<string>();
            var t = new RdfSlotTable(sch, log.Add);
            double keyUt = P19RdfTests.KeyUts(1, 7)[0];
            Assert.ThrowsException<ArgumentException>(() => t.Ready(keyUt + 50.0), "off the 150 s lattice");
            Assert.ThrowsException<ArgumentException>(() => t.CheckedLattice(keyUt + 0.001));
            long key = t.CheckedLattice(keyUt);
            var missing = new List<long>();
            t.Missing(keyUt, missing);
            Assert.AreEqual(sch.Offsets().Length, missing.Count);
            Assert.IsFalse(t.Ready(keyUt));
            // fill the window; one snapshot overflows
            long bad = key - sch.Offsets()[5];
            foreach (long li in missing) t.Filled(Pack(li, li != bad));
            Assert.IsTrue(t.KeyframeOverflows(keyUt));
            Assert.IsFalse(t.Ready(keyUt), "a keyframe with an overflowed snapshot is not dispatched");
            Assert.IsFalse(t.Ready(keyUt));
            Assert.AreEqual(1, t.OverflowsLogged);
            Assert.AreEqual(2, log.Count, "one line for the snapshot, one for the refused keyframe: " + string.Join(" | ", log));
            StringAssert.Contains(log[0], "templates 60/" + RdfPackLayout.TemplateCap);
            // a keyframe whose window does not hold the bad index is ready (the overflow is not sticky)
            double later = keyUt + (sch.OriginOffset + 2) * sch.Lattice;
            t.Missing(later, missing);
            foreach (long li in missing) t.Filled(Pack(li, true));
            Assert.IsTrue(t.Ready(later), "later keyframes are built");
            // the slot refilled with a fitting pack clears the mark
            t.Filled(Pack(bad, true));
            t.Missing(keyUt, missing);
            foreach (long li in missing) t.Filled(Pack(li, true));
            Assert.IsTrue(t.Ready(keyUt), "recovered");
            Assert.IsFalse(t.AnyOverflow);
            t.Reset();
            Assert.IsFalse(t.Ready(keyUt));
        }

        // P19-FINAL-CHECK 4d: RdfKeyframePlan.Update / TryBracket allocate nothing per call
        [TestMethod]
        public void TheKeyframePlanAllocatesNothingPerCall()
        {
            var plan = new RdfKeyframePlan(WeatherLattice.Reference);
            var rec = new TimeRecord { WeatherUt = 1e7 + 1.0, RateClass = RateClass.R0, PrefetchClass = RateClass.R0 };
            int a, b;
            double alpha;
            for (int i = 0; i < 100; i++)
            {
                plan.Update(rec);
                plan.TryBracket(rec.WeatherUt, out a, out b, out alpha);
            }
            AppDomain.MonitoringIsEnabled = true;
            long before = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
            for (int i = 0; i < 100000; i++)
            {
                RdfSliceWork w = plan.Update(rec);
                plan.TryBracket(rec.WeatherUt, out a, out b, out alpha);
            }
            long after = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
            Console.WriteLine("allocated over 100 000 Update + TryBracket: " + (after - before) + " bytes (two double[3] per pair were 9.6 MB)");
            Assert.IsTrue(after - before < 1000000, "no per-call allocation");
        }
    }
}
