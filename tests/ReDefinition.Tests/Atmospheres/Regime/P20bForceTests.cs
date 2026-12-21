using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;
using G = ReDefinition.Atmospheres.Regime.RegimeDiagnosis;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P20b I11-FORCE ON THE GENERATOR (S0-PLAN P20 Done "forced regime cover within 5 % (P9 T6)"; P9-v4 3.9 T6).
    [TestClass]
    public class P20bForceTests
    {
        private const double KscLatDeg = -0.0972, KscLonDeg = -74.5577;

        private static double Lv(Skel s) { return CoverUnion.DecorrelationLengthM(s.Body.Sheet); }

        [TestMethod]
        public void CumulusAloneReplacesOrganisedConvectionAcrossTheCore()
        {
            Skel sk = P19RdfTests.Kerbin();
            var snap = sk.At(12447600.0);
            double lv = Lv(sk);
            var cu = new I11Force
            {
                Kind = I11RegimeKind.CumulusAlone, RadiusM = 200000, Ut0 = snap.Ut, Cover = 0.3,
                LatRad = KscLatDeg * Math.PI / 180, LonRad = KscLonDeg * Math.PI / 180 + 370000 / sk.Body.RadiusM
            };
            cu.Solve(sk, snap, lv);
            var forces = new[] { cu };
            var sample = new SkeletonSample();
            var rec = new I1Record();
            int count = 0, storms = 0;
            double cover = 0;
            for (int i = 0; i < L0Cube.Count; i++)
            {
                double la, lo;
                L0Cube.LatLon(i, out la, out lo);
                double lat = (float)(la * Math.PI / 180), lon = (float)(lo * Math.PI / 180);
                if (cu.Weight(lat, lon, sk.Body.RadiusM) != 1) continue;
                RegimeTexel.Diagnose(sk, snap, lat, lon, .5, .4, .3, sample, rec, lv, null, forces);
                count++;
                cover += rec["total_cover"];
                for (int g = 0; g < 10; g++)
                    if (g != G.Cu) Assert.AreEqual(0f, rec.Amount[g], "Non-Cu genus " + g + " at " + i);
                Assert.AreEqual(0f, rec["organisation"]);
                Assert.AreEqual(0f, rec["cirrus_origin"]);
                if (!(sample.WMcs[1] + sample.WTc[1] > 0)) continue;
                RegimeTexel.Diagnose(sk, snap, lat, lon, .5, .4, .3, sample, rec, lv);
                if (rec.Amount[G.Cb] < .6f) continue;
                storms++;
                if (storms != 1) continue;
                // Both force orders at a naturally stormy point, with partial weights.
                var ns = new I11Force { Kind = I11RegimeKind.NsSc, LatRad = lat, LonRad = lon,
                    RadiusM = 200000, Ut0 = snap.Ut, Cover = .8 };
                ns.Solve(sk, snap, lv);
                double oldLat = cu.LatRad, oldLon = cu.LonRad;
                cu.LatRad = lat;
                cu.LonRad = lon + 160000 / sk.Body.RadiusM;
                double h = cu.Weight(lat, lon, sk.Body.RadiusM);
                foreach (bool warp in new[] { false, true })
                {
                    double Cb(I11Force[] pair)
                    {
                        if (warp) WarpTierTexel.Diagnose(sk, snap, lat, lon, sample, rec, lv, pair);
                        else RegimeTexel.Diagnose(sk, snap, lat, lon, .5, .4, .3, sample, rec, lv, null, pair);
                        return rec.Amount[G.Cb];
                    }
                    double natural = Cb(null);
                    ns.LonRad = lon;
                    double organised = Cb(new[] { ns });
                    Assert.IsTrue(organised > .5);
                    ns.LonRad = lon - 150000 / sk.Body.RadiusM;
                    double g = ns.Weight(lat, lon, sk.Body.RadiusM);
                    Assert.IsTrue(g > 0 && g < 1 && h > 0 && h < 1);
                    Assert.AreEqual((natural * (1-g) + organised * g) * (1-h), Cb(new[] { ns, cu }), 1e-7);
                    Assert.AreEqual(natural * (1-h) * (1-g) + organised * g, Cb(new[] { cu, ns }), 1e-7);
                }
                cu.LatRad = oldLat;
                cu.LonRad = oldLon;
            }
            Assert.IsTrue(count > 0 && storms > 0);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Cu-alone core: {0} texels, mean cover {1:0.0000} (requested {2:0.00})", count, cover / count, cu.Cover));
            Assert.AreEqual(cu.Cover, cover / count, .05, "I2 core mean");
        }


        // Recover the three fractions from the genus split. Cb suppresses Cu and adds anvil Ci, so recover
        // the low amount before Cu suppression and use the uncontaminated Cc share for the high level.
        // GEN-1 item 3: Cu = C_s (1 - exp(-x / C_s)) (1 - Cb) saturates, so the closure's cumuliform share x (the part of the low
        // fraction the forces mix linearly, D-P21D-8) is the law's inverse x = -C_s ln(1 - Cu / ((1 - Cb) C_s)).
        private static double[] States(I1Record record)
        {
            float[] a = record.Amount;
            double cs = RegimeReference.CuSatCover;
            return new[]
            {
                a[G.Ns] + a[G.Sc] + a[G.St] - cs * Math.Log(1.0 - a[G.Cu] / (1.0 - a[G.Cb]) / cs),
                (double)a[G.Ns] + a[G.As] + a[G.Ac],
                a[G.Cs] + a[G.Cc] / RegimeReference.CcShare,
                (double)a[G.Cb],
            };
        }

        [TestMethod]
        public void OverlappingRegimesMixEachLevelInForceOrder()
        {
            Skel sk = P19RdfTests.Kerbin();
            SkeletonSnapshot snap = sk.At(P19RdfTests.KeyUts(1, 61)[0]);
            double lv = Lv(sk), lat = KscLatDeg * Math.PI / 180.0, lon = KscLonDeg * Math.PI / 180.0 + 250000.0 / sk.Body.RadiusM;
            var ns = new I11Force { Kind = I11RegimeKind.NsSc, LatRad = lat, LonRad = lon, RadiusM = 200000.0, Ut0 = snap.Ut, Cover = 0.8 };
            var cu = new I11Force { Kind = I11RegimeKind.CumulusAlone, LatRad = lat, LonRad = lon, RadiusM = 200000.0, Ut0 = snap.Ut, Cover = 0.3 };
            ns.Solve(sk, snap, lv);
            cu.Solve(sk, snap, lv);
            var scratch = new SkeletonSample();
            foreach (bool warp in new[] { false, true })
            {
                I1Record Sample(I11Force[] forces)
                {
                    var rec = new I1Record();
                    if (warp) WarpTierTexel.Diagnose(sk, snap, lat, lon, scratch, rec, lv, forces);
                    else
                    {
                        var rain = new RainParts();
                        RegimeTexel.Diagnose(sk, snap, lat, lon, 0.7, 0.8, 0.95, scratch, rec, lv, rain, forces);
                        double[] rate = rain.InCloudRate;
                        // P22 round 2: the Cb rate is the organised share's (rain.CbShare); free Cb does not rain, no cells here
                        double totalRate = rate.Select((v, i) => v * (i == G.Cb ? rain.CbShare : rec.Amount[i])).Sum();
                        Assert.AreEqual(totalRate, rec["precip_rate"], 1e-6 * Math.Max(1.0, totalRate));
                        double conv = rate[G.Cb] * rain.CbShare + rate[G.Cu] * rec.Amount[G.Cu];
                        Assert.AreEqual(conv, totalRate * rec["convective_fraction"], 1e-6 * Math.Max(1.0, totalRate));
                    }
                    double cover = OverlapRule.ColumnCoverRef(rec.Amount.Select(v => (double)v).ToArray(),
                        rec.BaseM.Select(v => (double)v).ToArray(), rec.TopM.Select(v => (double)v).ToArray(), lv);
                    Assert.AreEqual(cover, rec["total_cover"], 1e-7);
                    Assert.AreEqual(rec["precip_rate"] > 0 ? 1.0 : 0.0, rec["rain_fraction"] + rec["snow_fraction"] + rec["sleet_fraction"], 1e-6);
                    return rec;
                }

                I1Record natural = Sample(null);
                ns.LonRad = cu.LonRad = lon;
                double[] n = States(natural), a = States(Sample(new[] { ns })), b = States(Sample(new[] { cu }));
                foreach (double offset in new[] { 0.0, 130000.0, 210000.0 })
                {
                    ns.LonRad = lon + offset / sk.Body.RadiusM;
                    cu.LonRad = lon - 165000.0 / sk.Body.RadiusM;
                    double g = ns.Weight(lat, lon, sk.Body.RadiusM), h = cu.Weight(lat, lon, sk.Body.RadiusM);
                    double[] forward = States(Sample(new[] { ns, cu })), reverse = States(Sample(new[] { cu, ns }));
                    for (int i = 0; i < n.Length; i++)
                    {
                        Assert.AreEqual((n[i] * (1 - g) + a[i] * g) * (1 - h) + b[i] * h, forward[i], 5e-7, "NsSc then Cu, level " + i);
                        Assert.AreEqual((n[i] * (1 - h) + b[i] * h) * (1 - g) + a[i] * g, reverse[i], 5e-7, "Cu then NsSc, level " + i);
                    }
                }
                I1Record outside = Sample(new[] { null, ns });
                CollectionAssert.AreEqual(natural.Amount, outside.Amount);
                CollectionAssert.AreEqual(natural.Halves, outside.Halves);
                CollectionAssert.AreEqual(natural.Bytes, outside.Bytes);
            }
        }

        // D-P21D-6. At fixed location and UT the organised Cb share is independent of the NsSc force. The total Cb amount
        // must therefore interpolate between the unforced and fully forced diagnoses, even for overlapping ramps.
        [TestMethod]
        public void DeepConvectionBlendsStatesAcrossTheForceEdge()
        {
            Skel sk = P19RdfTests.Kerbin();
            SkeletonSnapshot snap = sk.At(P19RdfTests.KeyUts(1, 61)[0]);
            double lv = Lv(sk), lat = KscLatDeg * Math.PI / 180.0;
            double centre = KscLonDeg * Math.PI / 180.0 + 250000.0 / sk.Body.RadiusM;
            var f = new I11Force { Kind = I11RegimeKind.NsSc, LatRad = lat, LonRad = centre, RadiusM = 200000.0, Ut0 = snap.Ut, Cover = 0.8 };
            f.Solve(sk, snap, lv);
            var scratch = new SkeletonSample();
            var rec = new I1Record();
            foreach (bool warp in new[] { false, true })
            {
                for (int i = 1; i < 10; i++)
                {
                    double lon = centre + f.RadiusM * (I11Force.EdgeShare + (1.0 - I11Force.EdgeShare) * i / 10.0) / sk.Body.RadiusM;
                    double g = f.Weight(lat, lon, sk.Body.RadiusM);
                    Func<I11Force[], double> cb = forces =>
                    {
                        if (warp) WarpTierTexel.Diagnose(sk, snap, lat, lon, scratch, rec, lv, forces);
                        else RegimeTexel.Diagnose(sk, snap, lat, lon, 0.5, 0.4, 0.3, scratch, rec, lv, null, forces);
                        return rec.Amount[RegimeDiagnosis.Cb];
                    };
                    double natural = cb(null);
                    f.LonRad = lon;
                    double core = cb(new[] { f });
                    f.LonRad = centre;
                    double mixed = natural * (1.0 - g) + core * g;
                    Assert.AreEqual(mixed, cb(new[] { f }), 1e-7, "one ramp, warp=" + warp + ", g=" + g);
                    Assert.AreEqual(mixed * (1.0 - g) + core * g, cb(new[] { f, f }), 1e-7, "two ramps, warp=" + warp + ", g=" + g);
                }
            }
        }

        // Isolate the radial response from a natural storm boundary. At each end of
        // each step, evaluate both weights on the same column with the same solution.
        // The separate spatial T6 test below includes changes in the natural field.
        [TestMethod]
        public void AdjacentForceWeightsStaySmoothOnTheSameWeatherColumn()
        {
            var sk = P19RdfTests.Kerbin();
            var snap = sk.At(P19RdfTests.KeyUts(1, 61)[0]);
            double radius = sk.Body.RadiusM, step = sk.Body.GridL0TexelM, lv = Lv(sk);
            double lat0 = KscLatDeg * Math.PI / 180, lon0 = KscLonDeg * Math.PI / 180 + 250000 / radius;
            var force = new I11Force
            {
                Kind = I11RegimeKind.NsSc, LatRad = lat0, LonRad = lon0, RadiusM = 200000, Ut0 = snap.Ut, Cover = .8
            };
            force.Solve(sk, snap, lv);
            Assert.IsTrue(force.Reachable);
            var forces = new[] { force };
            var sample = new SkeletonSample();
            var record = new I1Record();
            double start = I11Force.EdgeShare * force.RadiusM;
            foreach (var rh in new[] { new[] { .5, .4, .3 }, new[] { .3, .2, .1 }, new[] { .85, .7, .5 } })
            {
                double worst = 0;
                int pairs = 0;
                for (int ray = 0; ray < 32; ++ray)
                {
                    double bearing = 2 * Math.PI * ray / 32;
                    for (double d = start; d <= force.RadiusM + step; d += step)
                    for (int end = 0; end < 2; ++end)
                    {
                        double arc = (d - end * step) / radius;
                        double lat = Math.Asin(Math.Sin(lat0) * Math.Cos(arc) + Math.Cos(lat0) * Math.Sin(arc) * Math.Cos(bearing));
                        double lon = lon0 + Math.Atan2(Math.Sin(bearing) * Math.Sin(arc) * Math.Cos(lat0),
                            Math.Cos(arc) - Math.Sin(lat0) * Math.Sin(lat));
                        double CoverAt(double distance)
                        {
                            // Offset along the local meridian to reproduce the exact great-circle distance.
                            force.LatRad = lat - distance / radius;
                            force.LonRad = lon;
                            RegimeTexel.Diagnose(sk, snap, lat, lon, rh[0], rh[1], rh[2], sample, record, lv, null, forces);
                            return record["total_cover"];
                        }
                        worst = Math.Max(worst, Math.Abs(CoverAt(d) - CoverAt(d - step)));
                        ++pairs;
                    }
                }
                Console.WriteLine(FormattableString.Invariant($"Low RH {rh[0]}, {pairs} fixed-column pairs, largest step {worst:F6}"));
                Assert.IsTrue(worst > 0 && worst <= .10, "T6 radial response for a single grid-L0 step");
            }
        }

        // T6's forced Ns + Sc regime (radius 200 km, 250 km east of KSC) at a requested cover of 0.8: the solved inputs give that cover at the
        // centre; the generator's I1 over the force's core (weight 1) has a mean total cover within 5 % absolute of it (P9 T6 bar), with both
        // genera present; across the edge ramp no grid-L0 texel step of the cover exceeds 10 % (T6's edge bar, on texels coarser than an F3
        // cell); outside the radius the natural state is untouched
        [TestMethod]
        public void TheForcedNsScRegimeMeetsItsCoverWithinFivePercent()
        {
            Skel s = P19RdfTests.Kerbin();
            double ut = P19RdfTests.KeyUts(1, 61)[0];
            SkeletonSnapshot snap = s.At(ut);
            double lv = Lv(s);
            double lonC = KscLonDeg + 250000.0 / s.Body.RadiusM * 180.0 / Math.PI;
            var f = new I11Force
            {
                Kind = I11RegimeKind.NsSc, LatRad = KscLatDeg * Math.PI / 180.0, LonRad = lonC * Math.PI / 180.0, RadiusM = 200000.0, Ut0 = ut, Cover = 0.8,
            };
            f.Solve(s, snap, lv);
            Assert.IsTrue(f.Reachable, "0.8 is within the Ns + Sc regime's reach");
            Assert.AreEqual(0.8, f.ReachedCover, 1e-3, "solved at the centre");
            var forces = new[] { f };
            var sc = new SkeletonSample();
            var rec = new I1Record();
            var core = new List<double>();
            double ns = 0.0, scA = 0.0;
            int outside = 0, outsideDiffer = 0;
            var natural = new I1Record();
            for (int t = 0; t < L0Cube.Count; t += 1)
            {
                double la, lo;
                L0Cube.LatLon(t, out la, out lo);
                double lat = la * Math.PI / 180.0, lon = lo * Math.PI / 180.0;
                double c = Math.Sin(lat) * Math.Sin(f.LatRad) + Math.Cos(lat) * Math.Cos(f.LatRad) * Math.Cos(lon - f.LonRad);
                double d = Math.Acos(Math.Max(-1.0, Math.Min(1.0, c))) * s.Body.RadiusM;
                if (d <= I11Force.EdgeShare * f.RadiusM)
                {
                    RegimeTexel.Diagnose(s, snap, lat, lon, 0.5, 0.4, 0.3, sc, rec, lv, null, forces);
                    core.Add(rec["total_cover"]);
                    ns += rec.Amount[RegimeDiagnosis.Ns];
                    scA += rec.Amount[RegimeDiagnosis.Sc] + rec.Amount[RegimeDiagnosis.St];
                }
                else if (d > f.RadiusM && d < 1.2 * f.RadiusM && (t % 7) == 0)
                {
                    outside++;
                    RegimeTexel.Diagnose(s, snap, lat, lon, 0.5, 0.4, 0.3, sc, rec, lv, null, forces);
                    RegimeTexel.Diagnose(s, snap, lat, lon, 0.5, 0.4, 0.3, sc, natural, lv);
                    if (rec["total_cover"] != natural["total_cover"]) outsideDiffer++;
                }
            }
            double mean = core.Average();
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "Ns+Sc force: x {0:0.0000} (RH {1:0.000} / {2:0.000} / {3:0.000}); core {4} texels, mean cover {5:0.0000} (min {6:0.000}, max {7:0.000}), mean Ns {8:0.000}, Sc+St {9:0.000}",
                f.X, f.RhLow, f.RhMid, f.RhHigh, core.Count, mean, core.Min(), core.Max(), ns / core.Count, scA / core.Count));
            Assert.IsTrue(core.Count > 100);
            Assert.AreEqual(0.8, mean, 0.05, "P9 T6: the regime's cover within 5 % absolute");
            Assert.IsTrue(ns / core.Count > 0.05 && scA / core.Count > 0.05, "both genera of the regime are present");
            Assert.AreEqual(0, outsideDiffer, "outside the radius nothing is forced (" + outside + " texels)");
            // the edge ramp along the ray east from the centre, one grid-L0 texel (Body.GridL0TexelM) per step: the FORCE's own step, i.e. the
            // step of (forced - natural) cover (the natural field's own fronts and storms are not the force's edge)
            // only across the ramp (EdgeShare x radius .. radius), where the force's weight changes: inside the core the forced cover is the
            // regime's, and the natural field's own steps (organised Cb, TC) are not replaced by this force
            double step = s.Body.GridL0TexelM, worst = 0.0, worstAt = 0.0, prev = double.NaN, worstNatural = 0.0, prevN = double.NaN;
            for (double d = I11Force.EdgeShare * f.RadiusM - step; d <= f.RadiusM + step; d += step)
            {
                double lon = f.LonRad + d / (s.Body.RadiusM * Math.Cos(f.LatRad));
                RegimeTexel.Diagnose(s, snap, f.LatRad, lon, 0.5, 0.4, 0.3, sc, rec, lv, null, forces);
                RegimeTexel.Diagnose(s, snap, f.LatRad, lon, 0.5, 0.4, 0.3, sc, natural, lv);
                double v = rec["total_cover"] - natural["total_cover"];
                if (!double.IsNaN(prev) && Math.Abs(v - prev) > worst)
                {
                    worst = Math.Abs(v - prev);
                    worstAt = d;
                }
                if (!double.IsNaN(prevN)) worstNatural = Math.Max(worstNatural, Math.Abs(natural["total_cover"] - prevN));
                prev = v;
                prevN = natural["total_cover"];
            }
            Console.WriteLine("largest step of the forced - natural cover per grid-L0 texel along the ray: " + worst.ToString("0.0000", CultureInfo.InvariantCulture)
                              + " at " + (worstAt / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " km (the natural field's own largest step "
                              + worstNatural.ToString("0.0000", CultureInfo.InvariantCulture) + ")");
            Assert.IsTrue(worst <= 0.10, "P9 T6: no cover jump > 10 % at the force edge");
        }

        // the single-genus cumulus regime: the force never pushes the diagnosis past its own rules; a cover beyond the regime's reach is
        // refused (Reachable false, the cover it reaches reported) and the forced state is the diagnosis' own at x = 1
        [TestMethod]
        public void TheCumulusRegimeIsLimitedByTheDiagnosisItself()
        {
            Skel s = P19RdfTests.Kerbin();
            double ut = P19RdfTests.KeyUts(1, 67)[0];
            SkeletonSnapshot snap = s.At(ut);
            double lv = Lv(s);
            double lonC = KscLonDeg + 250000.0 / s.Body.RadiusM * 180.0 / Math.PI;
            var f = new I11Force
            {
                Kind = I11RegimeKind.CumulusAlone, LatRad = KscLatDeg * Math.PI / 180.0, LonRad = lonC * Math.PI / 180.0, RadiusM = 200000.0, Ut0 = ut, Cover = 0.3,
            };
            f.Solve(s, snap, lv);
            var sc = new SkeletonSample();
            var rec = new I1Record();
            RegimeTexel.Diagnose(s, snap, f.LatRad, f.LonRad, 0.5, 0.4, 0.3, sc, rec, lv, null, new[] { f });
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "Cu force: reachable {0}, x {1:0.000}, cover reached {2:0.000}; amounts at the centre: {3}",
                f.Reachable, f.X, f.ReachedCover, string.Join(" ", Enumerable.Range(0, 10).Select(g => rec.Amount[g].ToString("0.000", CultureInfo.InvariantCulture)))));
            Assert.AreEqual(f.ReachedCover, rec["total_cover"], 1e-6, "the reported cover is the diagnosis' own");
            if (!f.Reachable) Assert.IsTrue(f.ReachedCover < f.Cover);
            else Assert.AreEqual(f.Cover, f.ReachedCover, 1e-3);
            Assert.IsTrue(rec.Amount[RegimeDiagnosis.Cu] > 0f, "the regime makes cumulus");
            double others = Enumerable.Range(0, 10).Where(g => g != RegimeDiagnosis.Cu).Sum(g => (double)rec.Amount[g]);
            Console.WriteLine("Cu regime: Cu " + rec.Amount[RegimeDiagnosis.Cu].ToString("0.000", CultureInfo.InvariantCulture) + ", every other genus together "
                              + others.ToString("0.000", CultureInfo.InvariantCulture) + " (water share at the centre "
                              + s.Body.WaterAt(f.LatRad, f.LonRad).ToString("0.00", CultureInfo.InvariantCulture) + ")");
        }
    }
}
