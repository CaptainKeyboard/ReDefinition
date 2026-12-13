using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.I1Input;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.DensityField.Terrain;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // S0 P20 THE FIELD READS THE GENERATOR'S I1 (FieldI1Reader, FieldI1FeedCore; D-P20-3 item (1)). Engine-free checks on synthetic I1
    // keyframes written through the GPU record (I1Layout.Pack, 120 B stride, L0Cube order), so the decode is the one the game reads:
    //   1. the map takes I1's Cu and Sc amounts as its cover (R, G) and keeps its warp (B, A); the vertical map takes I1's bases as the
    //      per-type offsets over the terrain map's h_eff / Delta; the rows' S0 cover is the shared column rule (OverlapRule.ColumnCover);
    //   2. THE O3 BLEND IS ADVECTION-AWARE: a pattern that moves with u_p from keyframe k to k+1 is reproduced at mid-bracket, where the
    //      plain linear blend (the expectation baseline that must fail) averages two displaced copies;
    //   3. no extrapolation beyond t_{k+1};
    //   4. the feed's decisions: the stub fallback without a bracket (with its status, never silent), the build, the stub back after a
    //      cut, the build on a new bracket, the weight step and the real-time floor.
    [TestClass]
    public class FieldI1ReaderTests
    {
        private const double R = 600000.0;
        private const float Lv = 191f;

        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        // two S0 types (Cu index 0, Sc index 1) with the product's flat heights of the stub (body m; only BaseM / TopM / BandM / BaseLumpM
        // reach the reader and the lift tiles)
        private static FieldType[] Types()
        {
            return new[]
            {
                new FieldType { Name = "Cu", Index = 0, BaseM = 133f, TopM = 383f, BandM = 2f },
                new FieldType { Name = "Sc", Index = 1, BaseM = 197f, TopM = 286f, BandM = 2f },
            };
        }

        // a small stub map on the field's chart (128^2 texels of 8 km: the same 1 024 km square about StubPlace)
        private static FieldWeatherMap Map()
        {
            return FieldWeatherMap.Build(128, 8000f, true, true);
        }

        // A keyframe whose texel values come from a function of the texel centre's latitude / longitude (deg).
        private static FieldI1Keyframe Keyframe(double ut, Func<double, double, I1Record> at)
        {
            var raw = new byte[I1Layout.KeyframeBytes()];
            for (int i = 0; i < L0Cube.Count; i++)
            {
                double lat, lon;
                L0Cube.LatLon(i, out lat, out lon);
                I1Layout.Pack(at(lat, lon), raw, i * I1Layout.StrideBytes);
            }
            return FieldI1Keyframe.FromBytes(raw, ut);
        }

        private static I1Record Record(float cu, float sc, float cuBase, float scBase, float scTop, float up, float vp, float total)
        {
            var r = new I1Record();
            r.Amount[OverlapRule.GCu] = cu;
            r.Amount[OverlapRule.GSc] = sc;
            r.BaseM[OverlapRule.GCu] = cuBase;
            r.TopM[OverlapRule.GCu] = cuBase + 300f;
            r.BaseM[OverlapRule.GSc] = scBase;
            r.TopM[OverlapRule.GSc] = scTop;
            r["u_p"] = up;
            r["v_p"] = vp;
            r["total_cover"] = total;
            return r;
        }

        [TestMethod]
        public void TheMapTakesI1sCuAndScAndTheVerticalMapTakesTheirBases()
        {
            FieldType[] types = Types();
            FieldWeatherMap map = Map();
            byte[] before = (byte[])map.Rgba.Clone();
            FieldVerticalMap terrain = FieldVerticalMap.Identity(map, 0f, 900f);
            FieldI1Keyframe a = Keyframe(600.0, (la, lo) => Record(0.3f, 0.6f, 171f, 171f, 286f, 0f, 0f, 0.8f));
            FieldI1Keyframe b = Keyframe(1200.0, (la, lo) => Record(0.3f, 0.6f, 171f, 171f, 286f, 0f, 0f, 0.8f));
            FieldI1Reader.Result r = FieldI1Reader.Build(map, terrain, types, 0f, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, R, a, b, 900.0, Lv);
            byte cu = I1Layout.UNorm8(0.3f), sc = I1Layout.UNorm8(0.6f);
            int wrong = 0, warpChanged = 0;
            for (int k = 0; k < map.Nx * map.Ny; k++)
            {
                if (map.Rgba[4 * k] != cu || map.Rgba[4 * k + 1] != sc) wrong++;
                if (map.Rgba[4 * k + 2] != before[4 * k + 2] || map.Rgba[4 * k + 3] != before[4 * k + 3]) warpChanged++;
            }
            Console.WriteLine("uniform I1 Cu 0.3 Sc 0.6: map texels off " + wrong + ", warp texels changed " + warpChanged + "; alpha " + F(r.Alpha) + "; build " + F(r.Seconds) + " s");
            Assert.AreEqual(0, wrong, "the map's R, G are I1's Cu and Sc amounts");
            Assert.AreEqual(0, warpChanged, "the warp channels (B, A) are kept");
            Assert.AreEqual(0.5, r.Alpha, 1e-12);
            // the vertical map: delta_t = I1 base - BaseM (halves), h_eff and Delta from the terrain map
            var s4 = new float[4];
            r.Vertical.Sample(1234f, -5678f, s4);
            Assert.AreEqual(171f - types[0].BaseM, s4[0], 0.05f, "delta Cu");
            Assert.AreEqual(171f - types[1].BaseM, s4[1], 0.05f, "delta Sc");
            Assert.AreEqual(0f, s4[FieldVerticalMap.ChH]);
            Assert.AreEqual(0f, s4[FieldVerticalMap.ChD]);
            Assert.AreEqual(900f, r.Vertical.BlendDepthM);
            Assert.IsNotNull(r.Vertical.Lift, "the lift tiles are prepared");
            // Sc's base 171 m lies below Sc's flat 197 m but above the shell's bottom (Cu's 133 m): no texel below the shell
            Assert.AreEqual(0, r.BaseBelowShellTexels);
            // the rows: the S0 cover is the shared column rule on Cu and Sc (independent: 1 - 0.7 x 0.4 = 0.72), I1's total its own byte
            var amount = new float[I1Layout.Genera];
            var baseM = new float[I1Layout.Genera];
            var topM = new float[I1Layout.Genera];
            amount[OverlapRule.GCu] = I1Layout.FromUNorm8(cu);
            amount[OverlapRule.GSc] = I1Layout.FromUNorm8(sc);
            baseM[OverlapRule.GSc] = 171f;
            topM[OverlapRule.GSc] = 286f;
            double rule = OverlapRule.ColumnCover(amount, baseM, topM, Lv);
            int bands = 0;
            foreach (FieldI1Band band in r.Bands)
            {
                if (band.Samples == 0) continue;
                bands++;
                Assert.AreEqual(rule, band.I1S0, 1e-4, "S0 cover by I1ColumnCover in band " + band.LatLoDeg);
                Assert.AreEqual(I1Layout.FromUNorm8(I1Layout.UNorm8(0.8f)), band.I1Total, 1e-4);
                Assert.AreEqual(cu / 255.0, band.MapCu, 1e-9);
            }
            foreach (string line in FieldI1Reader.BandLines(r.Bands)) Console.WriteLine("  " + line);
            Assert.AreEqual(0.72, rule, 0.005);
            // the chart spans +-48.9 deg of latitude (512 km / 600 km): 10 bands from -50 to 50
            Assert.AreEqual(10, bands, "bands with samples");
            // the stub back: the painted bytes exactly
            FieldI1Reader.RestoreStub(map, before);
            CollectionAssert.AreEqual(before, map.Rgba);
        }

        [TestMethod]
        public void TheO3BlendCarriesAMovingPatternWhereALinearBlendSmearsIt()
        {
            FieldType[] types = Types();
            // a Cu pattern along longitude (wavelength 20 deg = 209 km on the equator), moved east by u_p 30 m/s over R3's 4 800 s (144 km):
            // keyframe k+1 holds the pattern of keyframe k shifted by u_p dk
            const double up = 30.0, dk = 4800.0, ta = 4800.0 * 2600.0, wave = 20.0;
            Func<double, double, double> pattern = (lat, lon) => 0.5 + 0.4 * Math.Sin(2.0 * Math.PI * lon / wave);
            Func<double, double, double> moved = (lat, lon) =>
                pattern(lat, lon - up * dk / (R * Math.Cos(lat * Math.PI / 180.0)) * 180.0 / Math.PI);
            FieldI1Keyframe a = Keyframe(ta, (la, lo) => Record((float)pattern(la, lo), 0f, 171f, 171f, 286f, (float)up, 0f, 0f));
            FieldI1Keyframe b = Keyframe(ta + dk, (la, lo) => Record((float)moved(la, lo), 0f, 171f, 171f, 286f, (float)up, 0f, 0f));
            FieldWeatherMap map = Map();
            double t = ta + 0.5 * dk;
            FieldI1Reader.Build(map, FieldVerticalMap.Identity(map, 0f, 900f), types, 0f, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, R, a, b, t, Lv);
            double cosLat0 = Math.Cos(StubPlace.LatitudeDeg * Math.PI / 180.0);
            double worst = 0.0, worstLinear = 0.0, sum = 0.0;
            int n = 0;
            for (int j = 0; j < map.Ny; j += 3)
            for (int i = 0; i < map.Nx; i += 3)
            {
                double x = map.OriginXM + (i + 0.5) * map.TexelM, y = map.OriginYM + (j + 0.5) * map.TexelM;
                double lat = StubPlace.LatitudeDeg + y / R * 180.0 / Math.PI;
                double lon = StubPlace.LongitudeDeg + x / (R * cosLat0) * 180.0 / Math.PI;
                // the pattern at t: keyframe k's pattern moved by u_p (t - t_k)
                double truth = pattern(lat, lon - up * (t - ta) / (R * Math.Cos(lat * Math.PI / 180.0)) * 180.0 / Math.PI);
                double linear = 0.5 * pattern(lat, lon) + 0.5 * moved(lat, lon);
                double got = map.Rgba[(j * map.Nx + i) * 4] / 255.0;
                worst = Math.Max(worst, Math.Abs(got - truth));
                worstLinear = Math.Max(worstLinear, Math.Abs(linear - truth));
                sum += Math.Abs(got - truth);
                n++;
            }
            Console.WriteLine("moving pattern (u_p 30 m/s, dk 4 800 s, a 0.5): O3 blend |map - truth| max " + F(worst) + ", mean " + F(sum / n)
                              + "; linear blend max " + F(worstLinear) + " (" + n + " texels)");
            // the O3 blend: within the bilinear read of a 20 deg wave on the 0.35 deg texels (0.4 x (2 pi x 0.35 / 20)^2 / 8 = 0.0006), the UNorm8
            // step (0.002) and the first-order u_p (exact here: u_p is uniform)
            Assert.IsTrue(worst <= 0.01, "the O3 blend reproduces the moved pattern: " + worst);
            // the expectation baseline: a plain linear blend of the two keyframes
            Assert.IsTrue(worstLinear > 0.1, "the linear blend smears the pattern: " + worstLinear);
        }

        [TestMethod]
        public void TheBlendNeverExtrapolatesBeyondTheSecondKeyframe()
        {
            FieldType[] types = Types();
            FieldI1Keyframe a = Keyframe(600.0, (la, lo) => Record(0.2f, 0f, 171f, 171f, 286f, 0f, 0f, 0f));
            FieldI1Keyframe b = Keyframe(1200.0, (la, lo) => Record(0.4f, 0f, 171f, 171f, 286f, 0f, 0f, 0f));
            FieldWeatherMap map = Map();
            FieldI1Reader.Result r = FieldI1Reader.Build(map, null, types, 0f, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, R, a, b, 1500.0, Lv);
            Assert.AreEqual(1.0, r.Alpha);
            Assert.AreEqual(I1Layout.UNorm8(0.4f), map.Rgba[0]);
            r = FieldI1Reader.Build(map, null, types, 0f, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, R, a, b, 750.0, Lv);
            Assert.AreEqual(0.25, r.Alpha, 1e-12);
            Assert.AreEqual(I1Layout.UNorm8(0.25f), map.Rgba[0]);
        }

        [TestMethod]
        public void TheFeedFallsBackToTheStubWithItsReasonAndBuildsFromEveryReadyBracket()
        {
            var core = new FieldI1FeedCore();
            FieldI1Keyframe a, b;
            // cold start: no bracket, the stub shows, the status says why
            Assert.AreEqual(FieldI1Step.None, core.Decide(false, 0, 0, 100.0, 0.0, false, "no I1 keyframe ready yet (cold start)", out a, out b));
            Assert.AreEqual(FieldI1Shown.Stub, core.Shown);
            StringAssert.StartsWith(core.Status, "stub fallback: no I1 keyframe ready yet");
            // the bracket on the GPU, not yet read back: still the stub, with that reason
            Assert.AreEqual(FieldI1Step.None, core.Decide(true, 0.0, 600.0, 100.0, 0.0, false, "x", out a, out b));
            StringAssert.Contains(core.Status, "being read back");
            FieldI1Keyframe k0 = Keyframe(0.0, (la, lo) => Record(0.1f, 0f, 171f, 171f, 286f, 0f, 0f, 0f));
            FieldI1Keyframe k1 = Keyframe(600.0, (la, lo) => Record(0.1f, 0f, 171f, 171f, 286f, 0f, 0f, 0f));
            core.Add(k0);
            core.Add(k1);
            Assert.AreEqual(FieldI1Step.BuildGenerator, core.Decide(true, 0.0, 600.0, 100.0, 0.0, false, "x", out a, out b));
            Assert.AreSame(k0, a);
            Assert.AreSame(k1, b);
            core.AppliedGenerator(0.0, 600.0, 100.0 / 600.0);
            Assert.AreEqual(FieldI1Shown.Generator, core.Shown);
            StringAssert.StartsWith(core.Status, "generator I1: bracket 0 .. 600");
            // busy: nothing new
            Assert.AreEqual(FieldI1Step.None, core.Decide(true, 0.0, 600.0, 400.0, 10.0, true, "x", out a, out b));
            // the weight moved by less than BlendStep: nothing
            Assert.AreEqual(FieldI1Step.None, core.Decide(true, 0.0, 600.0, 100.0 + 0.5 * FieldI1FeedCore.BlendStep * 600.0, 10.0, false, "x", out a, out b));
            // by BlendStep but within the real-time floor: nothing; after it: a build
            double t2 = 100.0 + 1.01 * FieldI1FeedCore.BlendStep * 600.0;
            Assert.AreEqual(FieldI1Step.None, core.Decide(true, 0.0, 600.0, t2, 0.5 * FieldI1FeedCore.MinRebuildRealS, false, "x", out a, out b));
            Assert.AreEqual(FieldI1Step.BuildGenerator, core.Decide(true, 0.0, 600.0, t2, FieldI1FeedCore.MinRebuildRealS + 0.1, false, "x", out a, out b));
            core.AppliedGenerator(0.0, 600.0, t2 / 600.0);
            // a cut: the generator drops its keyframes (Keep with none), no bracket: the stub comes back, with the reason
            core.Keep(u => false);
            Assert.AreEqual(0, core.KeptCount);
            Assert.AreEqual(FieldI1Step.RestoreStub, core.Decide(false, 0, 0, t2, 20.0, false, "no bracket at WeatherUt (a cut or a pace miss)", out a, out b));
            core.AppliedStub();
            Assert.AreEqual(FieldI1Shown.Stub, core.Shown);
            Assert.AreEqual(1, core.Fallbacks);
            StringAssert.StartsWith(core.Status, "stub fallback: no bracket at WeatherUt");
            // a new bracket read back: a build at once (a fresh bracket ignores the weight step and the floor)
            FieldI1Keyframe k2 = Keyframe(1200.0, (la, lo) => Record(0.1f, 0f, 171f, 171f, 286f, 0f, 0f, 0f));
            core.Add(k1);
            core.Add(k2);
            Assert.AreEqual(FieldI1Step.BuildGenerator, core.Decide(true, 600.0, 1200.0, 700.0, 20.05, false, "x", out a, out b));
            // at most MaxKept keyframes, the oldest goes
            core.Add(k0);
            core.Add(Keyframe(1800.0, (la, lo) => Record(0f, 0f, 171f, 171f, 286f, 0f, 0f, 0f)));
            Assert.AreEqual(FieldI1FeedCore.MaxKept, core.KeptCount);
            Assert.IsFalse(core.Has(0.0));
        }
    }
}
