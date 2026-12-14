using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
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
    // S0 P21C MERGE CHECK item 3: THE CUMULUS AT THE FIELD-I1 SITE (category Explore; production code read only). The field-i1 scene's
    // place (StubPlace) and weather UT (-fiUt 12445200, -fiAlpha 0.5: the keyframe at or below it on the 600 s lattice), the same body seed;
    // the gridded RDF (double reference) on a 0.5-degree grid of texels +-5 deg around the place, the production diagnosis; per texel the I1
    // record's Cu / Sc / St / Cb / Ns amounts, the Cu base / top / depth (reference m), CAPE, EIS, rh_low; means and the Cu-weighted depth.
    // Reads only the I1 record, so it runs unchanged on the base commit. Output: the console and P21C_SITE_OUT.
    [TestClass]
    public class P21CSiteCuExplore
    {
        private static string F(double v, string fmt = "0.000") { return v.ToString(fmt, CultureInfo.InvariantCulture); }

        [TestMethod, TestCategory("Explore")]
        public void TheCumulusAtTheFieldSite()
        {
            Skeleton s = P19RdfTests.Kerbin();
            SkeletonBody b = s.Body;
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            double sv = b.Sv;
            double weatherUt = Math.Floor(12445200.0 / 150.0) * 150.0 + 0.5 * 150.0;
            double keyUt = Math.Floor(weatherUt / 600.0) * 600.0;
            var cache = new RdfGridRasterCache(s);
            var cpu = new RdfGridCpu(s, keyUt, cache.Get);
            SkeletonSnapshot snap = s.At(keyUt);
            var sc = new SkeletonSample();
            var o = new StringBuilder();
            Action<string> W = line =>
            {
                Console.WriteLine(line);
                o.AppendLine(line);
            };
            W("P21C site Cu: place " + F(StubPlace.LatitudeDeg, "0.000") + " / " + F(StubPlace.LongitudeDeg, "0.000") + " deg, key UT " + keyUt + ", s_v " + F(sv, "0.00"));
            W("lat lon | Cu Sc St Cb Ns | Cu base top depth (ref m) | cape eis rh_low | total");
            int n = 0;
            double sCu = 0, sSc = 0, sSt = 0, sCb = 0, sNs = 0, sTot = 0, sDepthW = 0, sCuW = 0, sCape = 0;
            for (double dla = -5.0; dla <= 5.0001; dla += 0.5)
                for (double dlo = -5.0; dlo <= 5.0001; dlo += 0.5)
                {
                    double latDeg = StubPlace.LatitudeDeg + dla, lonDeg = StubPlace.LongitudeDeg + dlo;
                    int texel = L0Cube.TexelAt(latDeg, lonDeg);
                    double la, lo;
                    P19RdfTests.Arrival(texel, out la, out lo);
                    var rh = new double[3];
                    for (int m = 0; m < 3; m++) rh[m] = Math.Max(0.0, Math.Min(1.0, cpu.TexelDouble(texel, m)));
                    var r = new I1Record();
                    RegimeTexel.Diagnose(s, snap, la, lo, rh[0], rh[1], rh[2], sc, r, lv);
                    const int Ns = 5, Sc = 6, St = 7, Cu = 8, Cb = 9;
                    double baseE = r.BaseM[Cu] * sv, topE = r.TopM[Cu] * sv, depth = topE - baseE;
                    n++;
                    sCu += r.Amount[Cu];
                    sSc += r.Amount[Sc];
                    sSt += r.Amount[St];
                    sCb += r.Amount[Cb];
                    sNs += r.Amount[Ns];
                    sTot += r["total_cover"];
                    sCape += r["cape"];
                    if (r.Amount[Cu] > 0f)
                    {
                        sDepthW += r.Amount[Cu] * depth;
                        sCuW += r.Amount[Cu];
                    }
                    if (Math.Abs(dla) < 1e-9 || Math.Abs(dlo) < 1e-9)
                        W(F(la * 180 / Math.PI, "0.0") + " " + F(lo * 180 / Math.PI, "0.0") + " | " + F(r.Amount[Cu], "0.00") + " " + F(r.Amount[Sc], "0.00") + " "
                          + F(r.Amount[St], "0.00") + " " + F(r.Amount[Cb], "0.00") + " " + F(r.Amount[Ns], "0.00") + " | " + F(baseE, "0") + " " + F(topE, "0") + " "
                          + F(depth, "0") + " | " + F(r["cape"], "0") + " " + F(r["eis"], "0.0") + " " + F(r["rh_low"], "0.00") + " | " + F(r["total_cover"], "0.00"));
                }
            // the BL column along the site's meridian (P21C state only): z_i, LCL, D, the surface wind, LHF, r at the low evaluation height, B_low
            W("BL column along the site's meridian: lat | z_i LCL (ref m above ground) | D LHF(W/m2) wind0 | surface RH | r_low(eval) B_low fL");
            for (double dla = -5.0; dla <= 5.0001; dla += 1.0)
            {
                double latDeg = StubPlace.LatitudeDeg + dla, lonDeg = StubPlace.LongitudeDeg;
                int texel = L0Cube.TexelAt(latDeg, lonDeg);
                double la, lo;
                P19RdfTests.Arrival(texel, out la, out lo);
                var rh = new double[3];
                for (int m = 0; m < 3; m++) rh[m] = Math.Max(0.0, Math.Min(1.0, cpu.TexelDouble(texel, m)));
                s.Sample(snap, la, lo, sc);
                BodyWeather bw = b.RequiredWeather;
                double hE = Math.Max(0.0, b.HEffAt(la, lo) * sv), water = b.WaterAt(la, lo);
                double t0 = RegimeDiagnosis.ColumnT(bw, la, hE, sc.TAnomK, Math.Max(0.0, Math.Min(1.0, sc.WarmFront)));
                double wind0 = Math.Sqrt(sc.WindE[0] * sc.WindE[0] + sc.WindN[0] * sc.WindN[0]) / (b.SpeedFactor > 0.0 ? b.SpeedFactor : 1.0);
                RegimeDiagnosis.BlColumn bl = RegimeDiagnosis.Bl(bw, b.Climate, la, hE, water, t0, sc.TAnomK, Math.Max(0.0, Math.Min(1.0, sc.WarmFront)), rh[0], rh[1], wind0, 0.0, 0.0);
                double p0 = bw.Column.PressureHpa(la, hE);
                double lhf = p0 * 100.0 / (bw.Composition.Rd * t0) * bw.Condensable.LatentHeatJKg * RegimeReference.BulkCe * wind0
                             * Math.Max(0.0, RegimeReference.SeaQsFactor * RegimeDiagnosis.QsRef(bw, t0, p0) - bl.QBl);
                double zEval = Math.Min(hE + RdfReference.LevelRefM(0), bl.ZiE - 1.0), rL = bl.Ratio(zEval), bLow = b.Climate.CoverB(la, 0);
                W(F(la * 180 / Math.PI, "0.0") + " | " + F(bl.ZiE - hE, "0") + " " + F(bl.ZLclE - hE, "0") + " | " + F(bl.Decoupled, "0.00") + " " + F(lhf, "0") + " "
                  + F(wind0, "0.0") + " | " + F(bl.SurfaceRh, "0.00") + " | " + F(rL, "0.000") + " " + F(bLow, "0.000") + " " + F(RegimeDiagnosis.Fraction(rL, bLow), "0.00"));
            }
            W("MEANS over " + n + " texels: Cu " + F(sCu / n) + ", Sc " + F(sSc / n) + ", St " + F(sSt / n) + ", Cb " + F(sCb / n) + ", Ns " + F(sNs / n)
              + ", total " + F(sTot / n) + ", CAPE " + F(sCape / n, "0") + " J/kg; Cu-weighted Cu depth " + F(sCuW > 0 ? sDepthW / sCuW : 0.0, "0")
              + " m reference = " + F(sCuW > 0 ? sDepthW / sCuW / sv : 0.0, "0") + " m body");
            string path = Environment.GetEnvironmentVariable("P21C_SITE_OUT");
            if (!string.IsNullOrEmpty(path)) File.WriteAllText(path, o.ToString());
        }
    }
}
