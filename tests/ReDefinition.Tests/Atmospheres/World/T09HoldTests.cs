using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.World
{
    // The hold of a placed vessel (T09Hold, driven by KspT09World for G0Probe and S0Probe) against what K-T2's start 44 showed the game does: the centre of mass sits 9.35 m under
    // the transform SetPosition moves (each placement attempt then sank by that much: the stale read of the old hold was inside its 60 m radius), the vessel is released with gravity
    // on, the surface turns under it (175 m/s, 3.5 m a physics step) and the game hitches for 0.4 to 1 s. The fake vessel models each.
    // Harness: tests a probe's vessel hold, not the product.
    [TestClass, TestCategory("Harness")]
    public class T09HoldTests
    {
        private const double Target = 264.8, Frame = 1.0 / 60.0;

        // The game's vessel over a site. SetPosition shows in the read of the centre of mass only after a physics step: the true altitude changes PlaceDelayFrames frames after the
        // placement, the read lags it by ReadLagFrames. The vessel is read at its centre of mass but SetPosition moves the transform, ComOffsetM higher; it falls until KeepVelocity zeroes
        // the velocity; the surface turns under it, so a held vessel still moves ResidualEastMS (175 m/s at 600 km) east relative to the surface between two sets; and the game hitches (a
        // frame of HitchS seconds every HitchEveryS seconds, the physics running its steps meanwhile, no per-frame tick in between). The hold's FixedTick runs before each physics step.
        private sealed class FakeVessel : IHoldVessel
        {
            private const double ComOffsetM = 9.35, GravityMS2 = 9.8, ResidualEastMS = 175.0, PhysicsDt = 0.02, MetresPerDegree = 600000.0 * Math.PI / 180.0;
            internal const double SiteLat = 0.0, SiteLon = -74.0;
            internal int PlaceDelayFrames = 3, ReadLagFrames = 5, ReadFreezeAtFrame = -1, ReadFreezeFrames, PhysicsSteps;
            internal double HitchEveryS, HitchS = 0.7, ComAlt = 70.0;
            // What each placement turns into: the wanted altitude, or another.
            internal Func<double, double> PlaceResult = wanted => wanted;
            internal readonly T09Hold Hold;
            internal bool Held = true;

            private const double ReadFreezeBiasM = 12.0;
            private bool frozenRead;
            private double frozenAlt, frozenEast, comEastM, vAlt, physicsAccumulator, nextHitchAtS = double.NaN, realS;
            private int frames;
            // The sets the game has not applied yet: the frame from which each counts, the transform altitude and east position it moves to.
            private readonly List<double[]> pendingSets = new List<double[]>();
            // The centre of mass at each of the last frames.
            private readonly List<double[]> history = new List<double[]>();

            internal FakeVessel()
            {
                Hold = new T09Hold(this, null);
            }

            // The distance of the true centre of mass from the target over the site (metres).
            internal double OffM { get { return Math.Sqrt(comEastM * comEastM + (ComAlt - Target) * (ComAlt - Target)); } }

            internal void Place()
            {
                pendingSets.Add(new[] { frames + PlaceDelayFrames, PlaceResult(Target), 0.0 });
                Hold.Begin(SiteLat, SiteLon, Target);
            }

            public void Read(out double lat, out double lon, out double alt)
            {
                lat = SiteLat;
                double east = comEastM;
                alt = ComAlt;
                if (history.Count > 0)
                {
                    double[] h = history[Math.Max(0, history.Count - 1 - ReadLagFrames)];
                    alt = h[0];
                    east = h[1];
                }
                // K-T2 start 46 (above, plain): the hold's read stood within 2 m of the point for 470 frames while the command wandered to 278 m off the target, so the read did not
                // follow the vessel. From ReadFreezeAtFrame on the read stays where it was, ReadFreezeBiasM higher.
                if (ReadFreezeAtFrame >= 0 && frames >= ReadFreezeAtFrame && frames < ReadFreezeAtFrame + ReadFreezeFrames)
                {
                    if (!frozenRead) { frozenRead = true; frozenAlt = alt + ReadFreezeBiasM; frozenEast = east; }
                    alt = frozenAlt;
                    east = frozenEast;
                }
                else frozenRead = false;
                lon = SiteLon + east / MetresPerDegree;
            }

            public void Set(double lat, double lon, double alt)
            {
                pendingSets.Add(new[] { frames, PlaceResult(alt), (lon - SiteLon) * MetresPerDegree });
            }

            public double Distance(double lat1, double lon1, double alt1, double lat2, double lon2, double alt2)
            {
                double dx = (lon1 - lon2) * MetresPerDegree, dy = (lat1 - lat2) * MetresPerDegree, dz = alt1 - alt2;
                return Math.Sqrt(dx * dx + dy * dy + dz * dz);
            }

            // The game zeroes the vertical velocity; the surface's turning stays (it is the frame, not the velocity that was wrong).
            public void KeepVelocity() { vAlt = 0.0; }

            // One physics step: the hold's command first (the game's FixedUpdate), then the sets that are due, then gravity and the surface turning.
            private void PhysicsStep()
            {
                PhysicsSteps++;
                if (Held) Hold.FixedTick();
                for (int i = pendingSets.Count - 1; i >= 0; i--)
                {
                    double[] s = pendingSets[i];
                    if (frames < (int)s[0]) continue;
                    ComAlt = s[1] - ComOffsetM;
                    comEastM = s[2];
                    pendingSets.RemoveAt(i);
                }
                ComAlt += vAlt * PhysicsDt;
                vAlt -= GravityMS2 * PhysicsDt;
                comEastM += ResidualEastMS * PhysicsDt;
            }

            internal void Advance(double dt)
            {
                realS += dt;
                frames++;
                if (double.IsNaN(nextHitchAtS)) nextHitchAtS = HitchEveryS > 0.0 ? realS + HitchEveryS : double.PositiveInfinity;
                physicsAccumulator += dt;
                if (HitchEveryS > 0.0 && realS >= nextHitchAtS)
                {
                    physicsAccumulator += HitchS;
                    nextHitchAtS = realS + HitchEveryS;
                }
                while (physicsAccumulator >= PhysicsDt)
                {
                    physicsAccumulator -= PhysicsDt;
                    PhysicsStep();
                }
                history.Add(new[] { ComAlt, comEastM });
                if (history.Count > ReadLagFrames + 2) history.RemoveAt(0);
                if (Held) Hold.Tick();
            }
        }

        // Places the vessel the way the probe does and runs the frames; returns the worst distance of the true centre of mass from the target over
        // the frames from the moment the hold reports itself stable (stableAt, -1: never).
        private static double PlaceAndRun(FakeVessel v, int frames, out int stableAt, double frameSeconds = Frame)
        {
            v.Place();
            double worst = 0.0;
            stableAt = -1;
            for (int i = 0; i < frames; i++)
            {
                v.Advance(frameSeconds);
                if (stableAt < 0 && v.Hold.Stable) stableAt = i;
                if (stableAt >= 0) worst = Math.Max(worst, v.OffM);
            }
            return worst;
        }

        [TestMethod]
        public void FourPlacementsInARowEachLandTheCentreOfMassOnTheTargetAndNeverSink()
        {
            var v = new FakeVessel();
            for (int attempt = 0; attempt < 4; attempt++)
            {
                int stableAt;
                double worst = PlaceAndRun(v, 150, out stableAt);
                Assert.IsTrue(v.Hold.Reached && v.Hold.Stable, "attempt " + attempt + ": the hold is stable (" + v.Hold.Status + ")");
                Assert.IsTrue(stableAt >= 0 && stableAt < 120, "attempt " + attempt + ": stable after " + stableAt + " frames");
                Assert.IsTrue(v.OffM <= 5.0, "attempt " + attempt + ": the centre of mass is " + v.OffM.ToString("0.0") + " m from the target (altitude " + v.ComAlt.ToString("0.0") + ")");
                Assert.IsTrue(worst <= 6.0, "attempt " + attempt + ": worst distance once stable " + worst.ToString("0.0") + " m");
                Assert.AreEqual(Target, v.ComAlt, 5.0, "attempt " + attempt + ": no sinking");
            }
        }

        [TestMethod]
        public void AHitchOfAboutASecondDoesNotCarryTheVesselAway()
        {
            // Precondition: the fake's hitch is strong enough to matter. Without the per-step command the same hitch carries an unheld vessel off by the
            // surface's turning (175 m/s over the hitch); otherwise the bound below would hold without the hold.
            var unheld = new FakeVessel { HitchEveryS = 2.0, HitchS = 1.0 };
            unheld.Place();
            for (int i = 0; i < 200; i++) unheld.Advance(Frame);
            Assert.IsTrue(unheld.OffM <= 6.0, "settled before the hitch: " + unheld.OffM.ToString("0.0"));
            unheld.Held = false;
            double carried = 0.0;
            for (int i = 0; i < 180; i++)
            {
                unheld.Advance(Frame);
                carried = Math.Max(carried, unheld.OffM);
            }
            Assert.IsTrue(carried > 100.0, "precondition: an unheld vessel is carried away: " + carried.ToString("0") + " m");

            var v = new FakeVessel { HitchEveryS = 2.0, HitchS = 1.0 };
            int stableAt;
            double worst = PlaceAndRun(v, 60 * 12, out stableAt);
            Assert.IsTrue(stableAt >= 0, "the hold became stable");
            Assert.IsTrue(v.PhysicsSteps > 12 * 50, "hitches ran their physics steps: " + v.PhysicsSteps);
            Assert.IsTrue(worst <= 8.0, "worst distance over a dwell with hitches: " + worst.ToString("0.0") + " m (start 44: 209 to 541 m)");
        }

        [TestMethod]
        public void TheAnchorIsNeverAcceptedFromTheOldPositionThatHappensToBeNear()
        {
            // The vessel stands 10 m under the target (the previous attempt's end), well inside the old 60 m radius: the old read must not become the anchor.
            var v = new FakeVessel { ComAlt = Target - 10.0 };
            int stableAt;
            PlaceAndRun(v, 150, out stableAt);
            Assert.IsTrue(v.OffM <= 5.0, "ends on the target: " + v.OffM.ToString("0.0") + " m");
            Assert.IsTrue(v.Hold.Reached);
        }

        [TestMethod]
        public void AVesselThatNeverMovesIsReportedUnreachedAndTheHoldKeepsTrying()
        {
            var v = new FakeVessel { PlaceResult = wanted => 85.35 };
            int stableAt;
            PlaceAndRun(v, 400, out stableAt);
            Assert.IsFalse(v.Hold.Reached, "not reached: " + v.Hold.Status);
            Assert.IsFalse(v.Hold.Stable);
            Assert.IsTrue(v.Hold.Status.Contains("not reached"), v.Hold.Status);
        }

        [TestMethod]
        public void SlowFramesWithTwoPhysicsStepsEachKeepTheVesselOnTheTarget()
        {
            // K-T2 start 46: the windows with the own pass ran at 45 to 52 fps, a frame about as long as a physics step (20 ms) or two of them.
            foreach (double frame in new[] { 0.0222, 0.03, 0.04 })
            {
                var v = new FakeVessel { ReadLagFrames = 1, PlaceDelayFrames = 1 };
                int stableAt;
                double worst = PlaceAndRun(v, 600, out stableAt, frame);
                Assert.IsTrue(stableAt >= 0, "frame " + frame + ": stable");
                Assert.IsTrue(worst <= 6.0 && v.OffM <= 6.0, "frame " + frame + ": worst " + worst.ToString("0.0") + " m, final " + v.OffM.ToString("0.0") + " m");
            }
        }

        [TestMethod]
        public void AReadThatStopsFollowingTheVesselDoesNotWindTheCommandUpOffTheTarget()
        {
            // K-T2 start 46, above, plain: the read stood within 2 m of the point for 470 frames while corrections moved the command to 278 m off the target and the vessel
            // went with it. The fake freezes the read 12 m off for 400 frames: the hold may try, then must not go on adding to the command beyond its limit (plus the centre of mass's 9 m).
            var v = new FakeVessel { ReadLagFrames = 1, PlaceDelayFrames = 1, ReadFreezeAtFrame = 150, ReadFreezeFrames = 400 };
            v.Place();
            double worst = 0.0;
            for (int i = 0; i < 700; i++)
            {
                v.Advance(0.0222);
                if (i > 150) worst = Math.Max(worst, v.OffM);
            }
            Assert.IsTrue(worst <= T09Hold.CommandLimitM + 15.0, "the vessel left the target by " + worst.ToString("0.0") + " m while the read stood still; corrections " + v.Hold.Corrections);
            Assert.IsTrue(v.OffM <= 6.0, "and is back on it after the read follows again: " + v.OffM.ToString("0.0") + " m");
        }
    }
}
