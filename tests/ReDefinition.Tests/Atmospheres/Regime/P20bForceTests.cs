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

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P20b I11-FORCE ON THE GENERATOR (S0-PLAN P20 Done "forced regime cover within 5 % (P9 T6)"; P9-v4 3.9 T6).
    [TestClass]
    public class P20bForceTests
    {
        private const double KscLatDeg = -0.0972, KscLonDeg = -74.5577;

        private static double Lv(Skel s) { return CoverUnion.DecorrelationLengthM(s.Body.Sheet); }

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
