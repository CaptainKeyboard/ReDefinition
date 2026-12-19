using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GF2 SUN PER PLACE (global-feed DESIGN 2.3 / 4 GF2, D-GF-1 F8, D-GF-2 revised), engine-free:
    //   1. the shader's per-place sun (twin FieldLight.ToLocalAt of CloudFieldLight.cginc FieldSunAt) equals the sun's components in the
    //      local frame of the chart point built from the chart's own inverse (PlaceFrame.Inverse; up, the x and y directions), for an anchor
    //      chart and a geographic one, on Kerbin and a 6 000 km body, out to the far cascade's 1 097 km half window;
    //   2. at the chart's origin it is the identity, and the far cascade's error of one sun for the field (F8) is what the old path made;
    //   3. the re-anchor cross-fade's weight makes the old picture's share fall linearly to 0 at the fade's end;
    //   4. the k20 terminator place: the sun the wanted depth below the place's horizon, the heading toward the sun; the k20 plan keeps
    //      >= 30 s before the hard end with the GF2 cells.
    [TestClass]
    public class Gf2SunTests
    {
        private const double Kerbin = 600000.0, Big = 6000000.0;

        private static IEnumerable<PlaceFrame> Frames(double r)
        {
            yield return new PlaceFrame(-0.0969, -69.78, r);
            yield return new PlaceFrame(52.0, 13.0, r);
            yield return new PlaceFrame(PlaceFrame.Direction(30.0, 100.0), new Double3(0.2, -0.5, 0.8), r);
            yield return new PlaceFrame(PlaceFrame.Direction(-70.0, -40.0), new Double3(0.9, 0.1, 0.3), r);
        }

        // The local frame at chart point (x, y) from the chart's inverse: up, and the unit x / y directions by central differences.
        private static void LocalFrame(PlaceFrame place, double x, double y, out Double3 e, out Double3 n, out Double3 u)
        {
            const double h = 1.0;
            u = place.Inverse(x, y).Normalized;
            e = (place.Inverse(x + h, y) - place.Inverse(x - h, y)).Normalized;
            n = (place.Inverse(x, y + h) - place.Inverse(x, y - h)).Normalized;
        }

        [TestMethod]
        public void ThePerPlaceSunIsTheSunInTheChartPointsOwnFrame()
        {
            var rnd = new Random(7);
            double worst = 0.0;
            foreach (double r in new[] { Kerbin, Big })
            foreach (PlaceFrame place in Frames(r))
            {
                for (int k = 0; k < 200; k++)
                {
                    // a sun anywhere, a chart point within the far cascade's half window (1 097 km at s_v 3.5)
                    Double3 s = new Double3(rnd.NextDouble() - 0.5, rnd.NextDouble() - 0.5, rnd.NextDouble() - 0.5).Normalized;
                    double x = (rnd.NextDouble() * 2.0 - 1.0) * 1097000.0, y = (rnd.NextDouble() * 2.0 - 1.0) * 1097000.0;
                    // the chart's own latitude stays inside (-89, 89) deg (beyond its pole the chart's x direction turns over; the march's
                    // bound, 724 km on Kerbin, is 69 deg)
                    if (Math.Abs(place.LatitudeRad + y / r) > 89.0 * Math.PI / 180.0) continue;
                    float se = (float)Double3.Dot(s, place.East), sn = (float)Double3.Dot(s, place.North), su = (float)Double3.Dot(s, place.Up);
                    float le, ln, lu;
                    FieldLight.ToLocalAt(se, sn, su, (float)place.LatitudeRad, (float)(place.RadiusM * Math.Cos(place.LatitudeRad)), (float)place.RadiusM,
                        (float)x, (float)y, out le, out ln, out lu);
                    Double3 e, n, u;
                    LocalFrame(place, x, y, out e, out n, out u);
                    double de = Math.Abs(le - Double3.Dot(s, e)), dn = Math.Abs(ln - Double3.Dot(s, n)), du = Math.Abs(lu - Double3.Dot(s, u));
                    worst = Math.Max(worst, Math.Max(de, Math.Max(dn, du)));
                }
            }
            Console.WriteLine("GF2 per-place sun vs the chart's own frame: worst component difference " + worst.ToString("E2"));
            Assert.IsTrue(worst < 2e-5, "worst " + worst);
        }

        [TestMethod]
        public void AtTheOriginItIsTheIdentityAndOneSunForTheFieldMissesTheFarCascades()
        {
            var place = new PlaceFrame(PlaceFrame.Direction(10.0, 20.0), new Double3(0.0, 0.0, 1.0), Kerbin);
            float le, ln, lu;
            FieldLight.ToLocalAt(0.3f, -0.4f, (float)Math.Sqrt(0.75), 0f, (float)Kerbin, (float)Kerbin, 0f, 0f, out le, out ln, out lu);
            Assert.AreEqual(0.3f, le, 1e-6f);
            Assert.AreEqual(-0.4f, ln, 1e-6f);
            Assert.AreEqual(Math.Sqrt(0.75), lu, 1e-6);
            // F8: the sun at the zenith of the chart's origin; at the far cascades' half windows (c4 274.5 km, c5 1 097 km on Kerbin) one sun
            // for the field puts it 26 / 105 deg off, the per-place sun stands where the body frame has it
            foreach (double half in new[] { 274500.0, 1097000.0 })
            {
                FieldLight.ToLocalAt(0f, 0f, 1f, 0f, (float)Kerbin, (float)Kerbin, (float)half, 0f, out le, out ln, out lu);
                double elev = Math.Asin(lu) * 180.0 / Math.PI;
                Double3 up = place.Inverse(half, 0.0).Normalized;
                double truth = Math.Asin(Double3.Dot(place.Up, up)) * 180.0 / Math.PI;
                Assert.AreEqual(truth, elev, 1e-3, "per place at " + half + " m");
                Console.WriteLine("GF2 F8: at " + (half / 1000.0) + " km one sun says 90 deg, the place has " + truth.ToString("0.0") + " deg");
            }
            Assert.AreEqual(0f, FieldLight.SkyGate(-0.1f), 1e-6f);
            Assert.AreEqual(1f, FieldLight.SkyGate(0.1f), 1e-6f);
            Assert.AreEqual(0.5f, FieldLight.SkyGate(0f), 1e-6f);
        }

        // D-GF-2 revised: every lattice pixel (one new sample per cell^2 frames) keeps an old share of 1 - u after its update at u, and 0
        // after the fade's end; the weight marks every fade frame (> 0).
        [TestMethod]
        public void TheCrossFadeTakesTheOldPictureOutLinearly()
        {
            const int cell = 3;
            foreach (double frameS in new[] { 1.0 / 60.0, 1.0 / 48.0, 1.0 / 120.0 })
            {
                double worst = 0.0;
                for (int slot = 0; slot < cell * cell; slot++)
                {
                    double share = 1.0;
                    for (int i = slot; ; i += cell * cell)
                    {
                        double t = i * frameS;
                        float w = FieldHostRenderer.FadeWeight(t, frameS, cell);
                        Assert.IsTrue(w > 0f && w <= 1f, "weight " + w);
                        share *= 1.0 - w;
                        if (t >= FieldHostRenderer.FadeSeconds)
                        {
                            Assert.AreEqual(0.0, share, 1e-9, "no old picture after the fade's end");
                            break;
                        }
                        worst = Math.Max(worst, Math.Abs(share - (1.0 - t / FieldHostRenderer.FadeSeconds)));
                    }
                }
                Console.WriteLine("GF2 fade at " + (1.0 / frameS).ToString("0") + " fps: the old share's largest distance from 1 - u " + worst.ToString("0.000"));
                // the first update of a slot that starts late in the first cycle sees du of a whole cycle
                Assert.IsTrue(worst <= cell * cell * frameS / FieldHostRenderer.FadeSeconds + 1e-9, "worst " + worst);
            }
        }

        [TestMethod]
        public void TheTerminatorPlaceHasTheSunBelowItsHorizonAheadOfIt()
        {
            foreach (double[] ss in new[] { new[] { 0.0, -40.0 }, new[] { 12.0, 170.0 }, new[] { -20.0, 5.0 } })
            foreach (double depth in new[] { S0Follow.TerminatorNearSunDeg, S0Follow.TerminatorFarSunDeg })
            {
                double lat, lon, heading;
                S0Follow.TerminatorPlace(ss[0], ss[1], 90.0 + depth, out lat, out lon, out heading);
                Double3 sun = PlaceFrame.Direction(ss[0], ss[1]);
                var here = new PlaceFrame(lat, lon, 1.0);
                double elev = Math.Asin(Double3.Dot(sun, here.Up)) * 180.0 / Math.PI;
                Assert.AreEqual(-depth, elev, 1e-6, "the sun's elevation at the place");
                double h = heading * Math.PI / 180.0;
                Double3 look = here.North * Math.Cos(h) + here.East * Math.Sin(h);
                Double3 sunHorizontal = (sun - here.Up * Double3.Dot(sun, here.Up)).Normalized;
                Assert.AreEqual(1.0, Double3.Dot(look, sunHorizontal), 1e-9, "the heading toward the sun");
            }
        }

        // GF2 fix (k20 20261218-235535 V6 pictures: one straight hard seam; GF2-BATCH-CODE-CHECK fix 4): the sun's visibility is the planet's
        // shadow seen from the sample's own height, softened over the star's disc. (1) It is the exact ray-sphere shadow for a point sun;
        // (2) clouds at 2 / 8 km stay lit until 4.7 / 9.3 deg below their horizontal on Kerbin; (3) along the V6 20 km pose's centre line the
        // set-in is soft (over 2 alpha of arc, ~23 km for Kerbol) and lies at a different place for every cloud height (no one line);
        // (4) the frame holds lit and unlit cloud.
        [TestMethod]
        public void TheSunSetsAtThePlanetsShadowOverTheStarsDisc()
        {
            const float R = 600000f;
            var rnd = new Random(11);
            for (int k = 0; k < 2000; k++)
            {
                float h = (float)(rnd.NextDouble() * 20000.0), sz = (float)(rnd.NextDouble() * 0.4 - 0.3);
                // a point at (0, 0, R + h), the sun (sqrt(1 - sz^2), 0, sz): the ray meets the sphere when its closest approach < R in front
                double cx = Math.Sqrt(1.0 - sz * sz), r = R + h, tc = -r * sz;
                bool shadow = tc > 0.0 && r * r - tc * tc < (double)R * R;
                float v = FieldLight.SunVisible(sz, h, R, 0f);
                Assert.AreEqual(shadow ? 0f : 1f, v, "h " + h + " sz " + sz + " (cx " + cx + ")");
            }
            foreach (double[] hd in new[] { new[] { 2000.0, 4.7 }, new[] { 8000.0, 9.3 } })
            {
                double dip = Math.Acos(R / (R + hd[0])) * 180.0 / Math.PI;
                Assert.AreEqual(hd[1], dip, 0.05, "dip at " + hd[0] + " m");
                Assert.AreEqual(1f, FieldLight.SunVisible((float)Math.Sin(-(dip - 0.5) * Math.PI / 180.0), (float)hd[0], R, 0f));
                Assert.AreEqual(0f, FieldLight.SunVisible((float)Math.Sin(-(dip + 0.5) * Math.PI / 180.0), (float)hd[0], R, 0f));
            }
            // the V6 20 km pose: the camera's nadir S0Follow.TerminatorNearSunDeg past the terminator, looking toward the sun; along the
            // centre line the sun's elevation at ground distance d is -depth + d / R; Kerbol's disc from Kerbin: 261 600 km at 13 599 840 km
            float sinA = (float)(261600.0 / 13599840.0);
            double depth = S0Follow.TerminatorNearSunDeg;
            double[] heights = { 1000.0, 2500.0, 4000.0 };
            var setIn = new double[heights.Length];
            for (int q = 0; q < heights.Length; q++)
            {
                double first = double.NaN, last = double.NaN;
                for (double d = 0.0; d <= 200000.0; d += 100.0)
                {
                    float sz = (float)Math.Sin((-depth + d / R * 180.0 / Math.PI) * Math.PI / 180.0);
                    float v = FieldLight.SunVisible(sz, (float)heights[q], R, sinA);
                    if (v > 0f && double.IsNaN(first)) first = d;
                    if (v >= 1f && double.IsNaN(last)) last = d;
                }
                setIn[q] = 0.5 * (first + last);
                Console.WriteLine("V6 20 km, cloud at " + heights[q] + " m: the sun sets in from " + (first / 1000.0).ToString("0.0") + " to "
                                  + (last / 1000.0).ToString("0.0") + " km ahead (old gate: a step at " + (depth / 180.0 * Math.PI * R / 1000.0).ToString("0.0") + " km)");
                Assert.IsTrue(last - first > 20000.0, "soft over the disc: " + (last - first) + " m");
                // the frame's lower edge (58 deg down: 12.5 km ahead) unlit, its horizon (~155 km) lit
                Assert.IsTrue(first > 12500.0 && last < 155000.0, "lit and unlit cloud in the frame at " + heights[q] + " m");
            }
            Assert.IsTrue(setIn[0] - setIn[2] > 30000.0, "the set-in moves with the cloud's height (" + setIn[0] + " vs " + setIn[2] + " m): no one line");
            // the sky gate has no kink at its ends (smoothstep)
            Assert.AreEqual(0.0, FieldLight.SkyGate(-0.0999f), 1e-6);
            Assert.AreEqual(1.0, FieldLight.SkyGate(0.0999f), 1e-6);
        }

        [TestMethod]
        public void K20KeepsItsMarginWithTheGf2Cells()
        {
            List<S0Cell> cells = S0Cells.ForStart("k20");
            Assert.AreEqual(2, cells.FindAll(c => c.Kind == S0CellKind.FollowTerminator).Count);
            int force = cells.FindIndex(c => c.Kind == S0CellKind.OvercastForce);
            foreach (S0Cell c in cells.FindAll(c => c.Kind == S0CellKind.FollowTerminator))
                Assert.IsTrue(cells.IndexOf(c) > force, c.Id + " under the overcast force");
            double planned = S0Cells.PlannedTotal(cells), hard = S0Clock.ScenarioHardEndSeconds - S0Clock.TailReserveSeconds;
            Console.WriteLine("k20 planned " + planned.ToString("0.0") + " s of " + hard + " s");
            Assert.IsTrue(planned <= hard - 30.0, "planned " + planned + " s: >= 30 s before the hard end");
        }
    }
}
