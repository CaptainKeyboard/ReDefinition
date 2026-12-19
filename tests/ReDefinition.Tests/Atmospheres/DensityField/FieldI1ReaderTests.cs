using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.I1Input;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.DensityField.Terrain;
using ReDefinition.Atmospheres.FieldQuery;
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
    //      cut, the build on a new bracket, the weight step and the real-time floor;
    //   5. D-P20-4: the deck type takes Sc + St + Ns with an amount-weighted base (an Ns core is overcast, not a hole); the rows agree with
    //      the column rule on the true genera;
    //   6. M1: a build into reused buffers equals a fresh build; a recycled keyframe decode equals a fresh one;
    //   7. M3: the overflow reason, the bracket kept on a decode error, the floor after a failed build.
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

        // a record with the low stratiform genera set one by one (D-P20-4 cases)
        private static I1Record Low(float cu, float sc, float st, float ns, float cb, float scBase, float stBase, float nsBase)
        {
            I1Record r = Record(cu, sc, 171f, scBase, scBase + 25f, 0f, 0f, 1f);
            r.Amount[OverlapRule.GSt] = st;
            r.BaseM[OverlapRule.GSt] = stBase;
            r.TopM[OverlapRule.GSt] = stBase + 50f;
            r.Amount[OverlapRule.GNs] = ns;
            r.BaseM[OverlapRule.GNs] = nsBase;
            r.TopM[OverlapRule.GNs] = 1714f;
            r.Amount[OverlapRule.GCb] = cb;
            return r;
        }

        [TestMethod]
        public void TheDeckTakesTheWholeLowStratiformLayerSoAnNsCoreIsOvercastNotAHole()
        {
            // D-P20-4 (ROUND-HOLE-DIAGNOSIS: a dissipating MCS gives Ns 1, Sc 0 in its core): a square of half-width 8 deg (84 km on the
            // 600 km body; the test map's texels are 8 km) about the chart centre holds Ns 1, Sc 0, St 0, Cb 0.76 (the MCS core of the
            // diagnosis); around it an Sc deck 0.9. The field's deck type must stay overcast across the core (map G = 1 there), with the
            // core's base the Ns base.
            FieldType[] types = Types();
            FieldWeatherMap map = Map();
            const float scBase = 171f, nsBase = 257f;
            Func<double, double, bool> inCore = (la, lo) =>
                Math.Abs(la - StubPlace.LatitudeDeg) < 8.0 && Math.Abs(lo - StubPlace.LongitudeDeg) < 8.0;
            Func<double, double, I1Record> at = (la, lo) => inCore(la, lo)
                ? Low(0f, 0f, 0f, 1f, 0.76f, scBase, 114f, nsBase)
                : Low(0f, 0.9f, 0f, 0f, 0f, scBase, 114f, nsBase);
            FieldI1Keyframe a = Keyframe(600.0, at), b = Keyframe(1200.0, at);
            FieldI1Reader.Result r = FieldI1Reader.Build(map, FieldVerticalMap.Identity(map, 0f, 900f), types, 0f, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, R, a, b, 900.0, Lv);
            double cosLat0 = Math.Cos(StubPlace.LatitudeDeg * Math.PI / 180.0);
            int core = 0, coreFull = 0, holeOld = 0;
            byte minG = 255;
            var s4 = new float[4];
            for (int j = 0; j < map.Ny; j++)
            for (int i = 0; i < map.Nx; i++)
            {
                double x = map.OriginXM + (i + 0.5) * map.TexelM, y = map.OriginYM + (j + 0.5) * map.TexelM;
                double lat = StubPlace.LatitudeDeg + y / R * 180.0 / Math.PI, lon = StubPlace.LongitudeDeg + x / (R * cosLat0) * 180.0 / Math.PI;
                byte g = map.Rgba[(j * map.Nx + i) * 4 + 1];
                minG = Math.Min(minG, g);
                // well inside the core (1 deg, about three L0 texels, from its edge): the old Sc-only mapping drew 0 here
                if (Math.Abs(lat - StubPlace.LatitudeDeg) < 7.0 && Math.Abs(lon - StubPlace.LongitudeDeg) < 7.0)
                {
                    core++;
                    if (g == 255) coreFull++;
                    if (at(lat, lon).Amount[OverlapRule.GSc] < 0.5f) holeOld++;
                    r.Vertical.Sample((float)x, (float)y, s4);
                    Assert.AreEqual(nsBase - types[1].BaseM, s4[1], 0.1f, "the core's deck base is the Ns base");
                }
            }
            Console.WriteLine("Ns core (Ns 1, Sc 0, Cb 0.76) in an Sc deck 0.9: core texels " + core + ", full deck " + coreFull + "; map deck min " + minG
                              + " (UNorm8); the old Sc-only mapping: " + holeOld + " core texels below 0.5");
            Assert.IsTrue(core > 100, "the core covers texels: " + core);
            // the expectation baseline: Sc alone is a hole in the core
            Assert.AreEqual(core, holeOld, "Sc alone would draw the core clear");
            Assert.AreEqual(core, coreFull, "the deck is full across the Ns core");
            // nowhere a hole: the deck never falls below the surrounding Sc 0.9 (the bilinear ramp between 0.9 and 1)
            Assert.IsTrue(minG >= I1Layout.UNorm8(0.9f) - 1, "no clear hole anywhere: " + minG);
        }

        [TestMethod]
        public void TheDeckSumsScStAndNsWithAnAmountWeightedBaseAndTheRowsAgreeWithTheColumnRule()
        {
            // D-P20-4: deck = Sc + St + Ns (disjoint shares of the low fraction), base = amount-weighted; the rows' S0 cover (the deck in the
            // deck type's slot) equals the shared column rule on the true genera Cu, Sc, St, Ns (OverlapRule.ColumnCover: Ns + low layer)
            FieldType[] types = Types();
            FieldWeatherMap map = Map();
            const float cu = 0.2f, sc = 0.3f, st = 0.2f, ns = 0.4f, scBase = 171f, stBase = 114f, nsBase = 257f;
            Func<double, double, I1Record> at = (la, lo) => Low(cu, sc, st, ns, 0f, scBase, stBase, nsBase);
            FieldI1Reader.Result r = FieldI1Reader.Build(map, FieldVerticalMap.Identity(map, 0f, 900f), types, 0f, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, R,
                Keyframe(600.0, at), Keyframe(1200.0, at), 900.0, Lv);
            float qsc = I1Layout.FromUNorm8(I1Layout.UNorm8(sc)), qst = I1Layout.FromUNorm8(I1Layout.UNorm8(st)), qns = I1Layout.FromUNorm8(I1Layout.UNorm8(ns));
            float deck = qsc + qst + qns;
            Assert.AreEqual(I1Layout.UNorm8(deck), map.Rgba[1], "map G = Sc + St + Ns");
            float hsc = HalfPrecision.FromBits(HalfPrecision.ToBits(scBase)), hst = HalfPrecision.FromBits(HalfPrecision.ToBits(stBase)),
                hns = HalfPrecision.FromBits(HalfPrecision.ToBits(nsBase));
            float weighted = (qsc * hsc + qst * hst + qns * hns) / deck;
            var s4 = new float[4];
            r.Vertical.Sample(0f, 0f, s4);
            Console.WriteLine("deck " + F(deck) + ", weighted base " + F(weighted) + " m, delta " + F(s4[1]) + " m");
            Assert.AreEqual(weighted - types[1].BaseM, s4[1], 0.1f, "the deck base is amount-weighted");
            var amount = new float[I1Layout.Genera];
            var baseM = new float[I1Layout.Genera];
            var topM = new float[I1Layout.Genera];
            amount[OverlapRule.GCu] = I1Layout.FromUNorm8(I1Layout.UNorm8(cu));
            amount[OverlapRule.GSc] = qsc;
            amount[OverlapRule.GSt] = qst;
            amount[OverlapRule.GNs] = qns;
            baseM[OverlapRule.GSc] = scBase;
            topM[OverlapRule.GSc] = scBase + 25f;
            baseM[OverlapRule.GSt] = stBase;
            topM[OverlapRule.GSt] = stBase + 50f;
            baseM[OverlapRule.GNs] = nsBase;
            topM[OverlapRule.GNs] = 1714f;
            double rule = OverlapRule.ColumnCover(amount, baseM, topM, Lv);
            foreach (FieldI1Band band in r.Bands)
            {
                if (band.Samples == 0) continue;
                Assert.AreEqual(rule, band.I1S0, 1e-4, "rows' S0 cover = the column rule on the true genera, band " + band.LatLoDeg);
            }
            Console.WriteLine("column rule on Cu, Sc, St, Ns: " + F(rule) + " (1 - 0.8 x 0.1 = 0.92)");
            Assert.AreEqual(0.92, rule, 0.01);
        }

        [TestMethod]
        public void ABuildIntoReusedBuffersEqualsAFreshBuild()
        {
            // M1 (FIELD-I1-CHECK deviation 10): the feed's reused vertical map and value scratch give the same map, bit for bit, as new arrays;
            // the reused map is the one returned (no new vertical map per build)
            FieldType[] types = Types();
            FieldWeatherMap map = Map();
            FieldVerticalMap terrain = FieldVerticalMap.Identity(map, 0f, 900f);
            Func<double, double, I1Record> one = (la, lo) => Low(0.1f, (float)(0.5 + 0.4 * Math.Sin(lo / 3.0)), 0.1f, 0f, 0f, 171f + (float)la, 114f, 257f);
            Func<double, double, I1Record> two = (la, lo) => Low(0.3f, (float)(0.5 + 0.4 * Math.Cos(la / 2.0)), 0f, 0.3f, 0f, 190f, 114f, 257f + (float)lo);
            FieldI1Keyframe a = Keyframe(600.0, one), b = Keyframe(1200.0, two);
            var buffers = new FieldI1Reader.Buffers();
            FieldI1Reader.Result first = FieldI1Reader.Build(map, terrain, types, 0f, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, R, a, b, 700.0, Lv, 0, buffers);
            buffers.Into = first.Vertical;
            float[] values = buffers.Values;
            FieldI1Reader.Result reused = FieldI1Reader.Build(map, terrain, types, 0f, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, R, a, b, 1100.0, Lv, 0, buffers);
            byte[] reusedRgba = (byte[])map.Rgba.Clone();
            FieldI1Reader.Result fresh = FieldI1Reader.Build(map, terrain, types, 0f, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, R, a, b, 1100.0, Lv);
            Assert.AreSame(first.Vertical, reused.Vertical, "the reused map is returned");
            Assert.AreSame(values, buffers.Values, "the value scratch is kept");
            CollectionAssert.AreEqual(fresh.Vertical.Half, reused.Vertical.Half, "the reused map equals a fresh one");
            CollectionAssert.AreEqual(fresh.Vertical.Lift, reused.Vertical.Lift, "the lift tiles too");
            CollectionAssert.AreEqual(map.Rgba, reusedRgba);
            Assert.AreEqual(fresh.Vertical.SpreadLoM, reused.Vertical.SpreadLoM);
            Assert.AreEqual(fresh.Vertical.SpreadHiM, reused.Vertical.SpreadHiM);
            Assert.AreEqual(fresh.Vertical.MaxLiftM, reused.Vertical.MaxLiftM);
            Assert.AreEqual(fresh.Vertical.Note, reused.Vertical.Note);
            // a keyframe decoded into a recycled one equals a fresh decode
            var raw = new byte[I1Layout.KeyframeBytes()];
            for (int i = 0; i < L0Cube.Count; i++)
            {
                double lat, lon;
                L0Cube.LatLon(i, out lat, out lon);
                I1Layout.Pack(two(lat, lon), raw, i * I1Layout.StrideBytes);
            }
            FieldI1Keyframe recycled = FieldI1Keyframe.FromBytes(raw, 1800.0, a);
            FieldI1Keyframe decoded = FieldI1Keyframe.FromBytes(raw, 1800.0);
            Assert.AreSame(a, recycled);
            Assert.AreEqual(1800.0, recycled.Ut);
            CollectionAssert.AreEqual(decoded.DeckAmount, recycled.DeckAmount);
            CollectionAssert.AreEqual(decoded.DeckBase, recycled.DeckBase);
            CollectionAssert.AreEqual(decoded.CuBase, recycled.CuBase);
        }

        [TestMethod]
        public void TheFeedNamesAnOverflowAndKeepsItsBracketOnADecodeError()
        {
            // M3 (FIELD-I1-CHECK A2): (b) an overflowed key snapshot before the first Ready keyframe is named, not "cold start";
            Assert.AreEqual("no I1 keyframe ready yet (cold start)", FieldI1FeedCore.NoBracketReason(0, 0));
            StringAssert.StartsWith(FieldI1FeedCore.NoBracketReason(0, 3), "no I1 keyframe ready: 3 regime frame(s) refused for an overflowed key snapshot");
            Assert.AreEqual("no bracket at WeatherUt (a cut or a pace miss)", FieldI1FeedCore.NoBracketReason(2, 0));
            StringAssert.Contains(FieldI1FeedCore.NoBracketReason(2, 1), "; 1 regime frame(s) refused for an overflowed key snapshot");
            // (a) a decode error leaves the drawn bracket: the core still shows the generator and says what failed
            var core = new FieldI1FeedCore();
            FieldI1Keyframe a, b;
            FieldI1Keyframe k0 = Keyframe(0.0, (la, lo) => Record(0.1f, 0f, 171f, 171f, 286f, 0f, 0f, 0f));
            FieldI1Keyframe k1 = Keyframe(600.0, (la, lo) => Record(0.1f, 0f, 171f, 171f, 286f, 0f, 0f, 0f));
            core.Add(k0);
            core.Add(k1);
            Assert.AreEqual(FieldI1Step.BuildGenerator, core.Decide(true, 0.0, 600.0, 100.0, 0.0, false, "x", out a, out b));
            core.AppliedGenerator(0.0, 600.0, 100.0 / 600.0);
            core.DecodeFailed(1200.0, "IndexOutOfRangeException: x");
            Assert.AreEqual(FieldI1Shown.Generator, core.Shown, "the drawn bracket stays");
            Assert.AreEqual(1, core.DecodeErrors);
            StringAssert.StartsWith(core.Status, "generator I1: bracket 0 .. 600");
            StringAssert.Contains(core.Status, "the keyframe 1200 read back failed to decode");
            Assert.AreEqual(FieldI1Step.None, core.Decide(true, 0.0, 600.0, 110.0, 1.0, false, "x", out a, out b), "nothing to rebuild");
            // a failed BUILD: the stub status, and the next build only after the real-time floor (also for a fresh bracket)
            core.BuildFailed("NullReferenceException: y");
            core.AppliedStub();
            StringAssert.StartsWith(core.Status, "stub fallback: the field input failed");
            Assert.AreEqual(1, core.BuildErrors);
            Assert.AreEqual(FieldI1Step.BuildGenerator, core.Decide(true, 0.0, 600.0, 120.0, 10.0, false, "x", out a, out b), "the floor counts from the last build (0 s)");
            core.BuildFailed("NullReferenceException: y");
            Assert.AreEqual(FieldI1Step.None, core.Decide(true, 0.0, 600.0, 120.0, 10.0 + 0.5 * FieldI1FeedCore.MinRebuildRealS, false, "x", out a, out b),
                "within the floor after a failed build: no build");
            Assert.AreEqual(FieldI1Step.BuildGenerator, core.Decide(true, 0.0, 600.0, 120.0, 10.0 + 1.01 * FieldI1FeedCore.MinRebuildRealS, false, "x", out a, out b));
            // M1: a keyframe the core drops is the spare of the next decode, once
            core.Keep(u => u != 0.0);
            Assert.AreSame(k0, core.TakeSpare());
            Assert.IsNull(core.TakeSpare());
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

        // GF-BUGS-1 item 1 THE SOURCE SWITCH (full classes <-> warp tier): every kept keyframe goes (the two sources' I1 at one UT differ),
        // the field holds its last build while the new source's bracket is read back (no stub pop), the same UTs from the new source build
        // anew (fresh), and the hold ends after SwitchHoldRealS with the stub fallback as before.
        [TestMethod]
        public void ASourceSwitchDropsTheKeyframesHoldsTheLastBuildAndRebuildsTheSameUts()
        {
            var core = new FieldI1FeedCore();
            FieldI1Keyframe a, b;
            core.Add(Keyframe(0.0, (la, lo) => Record(0.1f, 0f, 171f, 171f, 286f, 0f, 0f, 0f)));
            core.Add(Keyframe(600.0, (la, lo) => Record(0.1f, 0f, 171f, 171f, 286f, 0f, 0f, 0f)));
            Assert.AreEqual(FieldI1Step.BuildGenerator, core.Decide(true, 0.0, 600.0, 300.0, 0.0, false, "x", out a, out b));
            core.AppliedGenerator(0.0, 600.0, 0.5);
            core.SourceChanged(10.0);
            Assert.AreEqual(0, core.KeptCount);
            Assert.AreEqual(1, core.SourceSwitches);
            // the new source's bracket on the GPU, not yet read back: the last build stays (no restore)
            Assert.AreEqual(FieldI1Step.None, core.Decide(true, 0.0, 600.0, 300.0, 11.0, false, "x", out a, out b));
            Assert.AreEqual(FieldI1Shown.Generator, core.Shown);
            StringAssert.StartsWith(core.Status, "holding the last build after a source switch");
            // read back: the same UTs and weight build anew (the shown keyframes were the other source's)
            core.Add(Keyframe(0.0, (la, lo) => Record(0.3f, 0f, 171f, 171f, 286f, 0f, 0f, 0f)));
            core.Add(Keyframe(600.0, (la, lo) => Record(0.3f, 0f, 171f, 171f, 286f, 0f, 0f, 0f)));
            Assert.AreEqual(FieldI1Step.BuildGenerator, core.Decide(true, 0.0, 600.0, 300.0, 12.0, false, "x", out a, out b));
            core.AppliedGenerator(0.0, 600.0, 0.5);
            // a second switch whose bracket never comes: held until SwitchHoldRealS, then the stub fallback
            core.SourceChanged(20.0);
            Assert.AreEqual(FieldI1Step.None, core.Decide(false, 0, 0, 300.0, 20.0 + 0.9 * FieldI1FeedCore.SwitchHoldRealS, false, "y", out a, out b));
            Assert.AreEqual(FieldI1Step.RestoreStub, core.Decide(false, 0, 0, 300.0, 20.0 + 1.01 * FieldI1FeedCore.SwitchHoldRealS, false, "y", out a, out b));
            StringAssert.StartsWith(core.Status, "stub fallback: y");
            // check F1 SWITCH WHILE BUSY: a build of the previous source running at the switch applies afterwards; it is drawn but neither
            // ends the hold nor counts as the new source's bracket
            core.AppliedGenerator(0.0, 600.0, 0.5);
            core.SourceChanged(50.0);
            Assert.AreEqual(FieldI1Step.None, core.Decide(false, 0, 0, 300.0, 50.5, true, "w", out a, out b));
            core.AppliedGenerator(0.0, 600.0, 0.5, false);
            Assert.AreEqual(FieldI1Step.None, core.Decide(false, 0, 0, 300.0, 52.0, false, "w", out a, out b));
            StringAssert.StartsWith(core.Status, "holding the last build after a source switch");
            core.Add(Keyframe(0.0, (la, lo) => Record(0.2f, 0f, 171f, 171f, 286f, 0f, 0f, 0f)));
            core.Add(Keyframe(600.0, (la, lo) => Record(0.2f, 0f, 171f, 171f, 286f, 0f, 0f, 0f)));
            Assert.AreEqual(FieldI1Step.BuildGenerator, core.Decide(true, 0.0, 600.0, 300.0, 53.0, false, "x", out a, out b), "the new source's same UTs build anew");
            core.AppliedGenerator(0.0, 600.0, 0.5);
            // check F2: a new bracket of the same source on the GPU, being read back: the last build stays up to SwitchHoldRealS, then the stub
            Assert.AreEqual(FieldI1Step.None, core.Decide(true, 600.0, 1200.0, 700.0, 60.0, false, "x", out a, out b));
            StringAssert.StartsWith(core.Status, "holding the last build while the bracket 600 .. 1200");
            Assert.AreEqual(FieldI1Step.None, core.Decide(true, 600.0, 1200.0, 700.0, 60.0 + 0.9 * FieldI1FeedCore.SwitchHoldRealS, false, "x", out a, out b));
            Assert.AreEqual(FieldI1Step.RestoreStub, core.Decide(true, 600.0, 1200.0, 700.0, 60.0 + 1.01 * FieldI1FeedCore.SwitchHoldRealS, false, "x", out a, out b));
            core.AppliedStub();
            // a switch while the stub shows holds nothing
            core.AppliedStub();
            core.SourceChanged(40.0);
            Assert.AreEqual(FieldI1Step.None, core.Decide(false, 0, 0, 300.0, 40.5, false, "z", out a, out b));
            StringAssert.StartsWith(core.Status, "stub fallback: z");
        }

        // S0 P20 R3 THE RINGS (k20 orbit_slant, FIELD-I1-R3-REPORT 2): around an Ns core the deck base rises smoothly from the Sc to the Ns
        // base; the light volume's slices stood in type 0's frame (Cu's delta_0), so the deck slid through them by delta_1 - delta_0 and the
        // slices' interpolation error, periodic in that slide, drew one ring per slice height. A CPU twin profile along a radius through the
        // core: (1) the real deck base is smooth (no step above P17's two-base limit: the ramp over a 100 m strip + 2 height steps of 5 m);
        // (2) the deck's height IN THE LIGHT VOLUME'S FRAME (FieldVerticalMap.FrameZ, the slices' coordinate) moves by less than one P17
        // height step over the whole profile, i.e. less than one slice: no ring can form. Expectation baseline that must fail: type 0's frame
        // moves the deck by the full Sc-to-Ns rise (86 m, about seven slices of the k20 volume).
        [TestMethod]
        public void TheLightFrameFollowsTheDeckSoAnNsCoreDrawsNoRings()
        {
            FieldType[] types = Types();
            FieldWeatherMap map = Map();
            const float scBase = 171f, nsBase = 257f;
            const double inner = 1.0, outer = 5.0;   // deg: Ns 1 inside, 0 outside, smoothstep between (the dissipating core's ramp)
            const float stripM = 100f, dzM = 5f;     // P17TwoBaseTests' strip and height step
            double cosLat0 = Math.Cos(StubPlace.LatitudeDeg * Math.PI / 180.0);
            Func<double, double, I1Record> at = (la, lo) =>
            {
                double d = Math.Sqrt((la - StubPlace.LatitudeDeg) * (la - StubPlace.LatitudeDeg) +
                                     (lo - StubPlace.LongitudeDeg) * cosLat0 * (lo - StubPlace.LongitudeDeg) * cosLat0);
                double u = Math.Max(0.0, Math.Min(1.0, (outer - d) / (outer - inner)));
                float ns = (float)(u * u * (3.0 - 2.0 * u));
                return Low(0f, 0.9f * (1f - ns), 0f, ns, 0f, scBase, 114f, nsBase);
            };
            FieldI1Reader.Result r = FieldI1Reader.Build(map, FieldVerticalMap.Identity(map, 0f, 900f), types, 0f, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, R,
                Keyframe(600.0, at), Keyframe(1200.0, at), 900.0, Lv);
            FieldVerticalMap vm = r.Vertical;
            Assert.AreSame(map, vm.Covers, "the frame is weighted by the build's covers");
            var s4 = new float[4];
            float realLo = float.MaxValue, realHi = float.MinValue, frameLo = float.MaxValue, frameHi = float.MinValue, oldLo = float.MaxValue, oldHi = float.MinValue;
            double worstStep = 0.0, prev = double.NaN;
            int n = 0;
            // the radius east from the core's centre to beyond the ramp (70 km), 100 m strips
            for (float x = 0f; x <= 70000f; x += stripM, n++)
            {
                vm.Sample(x, 0f, s4);
                float real = TerrainTransform.Forward(types[1].BaseM + s4[1], s4[FieldVerticalMap.ChH], s4[FieldVerticalMap.ChD], vm.BlendDepthM);
                float frame = vm.FrameZ(x, 0f, real);
                float old = TerrainTransform.Inverse(real, s4[FieldVerticalMap.ChH], s4[FieldVerticalMap.ChD], vm.BlendDepthM) - s4[0];
                realLo = Math.Min(realLo, real);
                realHi = Math.Max(realHi, real);
                frameLo = Math.Min(frameLo, frame);
                frameHi = Math.Max(frameHi, frame);
                oldLo = Math.Min(oldLo, old);
                oldHi = Math.Max(oldHi, old);
                if (!double.IsNaN(prev)) worstStep = Math.Max(worstStep, Math.Abs(real - prev));
                prev = real;
            }
            // P17's two-base limit: the ramp over one strip + 2 height steps (the ramp: the Sc-to-Ns rise over the ramp's width)
            double rampWidthM = (outer - inner) * Math.PI / 180.0 * R;
            double allowedStep = (nsBase - scBase) / rampWidthM * stripM + 2.0 * dzM;
            Console.WriteLine("Ns core ramp (Sc " + scBase + " -> Ns " + nsBase + " m over " + F(rampWidthM / 1000.0) + " km), " + n + " strips of " + stripM + " m:");
            Console.WriteLine("  real deck base " + F(realLo) + " .. " + F(realHi) + " m; strip-to-strip step max " + F(worstStep) + " m (P17 limit " + F(allowedStep) + " m)");
            Console.WriteLine("  the deck base in the light volume's frame: cover-weighted " + F(frameLo) + " .. " + F(frameHi) + " m (moves " + F(frameHi - frameLo) +
                              " m); type 0's frame (before R3) " + F(oldLo) + " .. " + F(oldHi) + " m (moves " + F(oldHi - oldLo) + " m)");
            Console.WriteLine("  frame spreads: Cu " + F(vm.FrameLoM(0)) + " .. " + F(vm.FrameHiM(0)) + " m, deck " + F(vm.FrameLoM(1)) + " .. " + F(vm.FrameHiM(1)) +
                              " m (delta_1 - delta_0 " + F(vm.SpreadLoM) + " .. " + F(vm.SpreadHiM) + " m)");
            Assert.IsTrue(realHi - realLo > 80f, "the profile crosses the whole Sc-to-Ns rise: " + (realHi - realLo));
            Assert.IsTrue(worstStep <= allowedStep, "the real deck base has no step above P17's limit: " + worstStep);
            Assert.IsTrue(frameHi - frameLo <= dzM, "the deck stays within one P17 height step in the light volume's frame: " + (frameHi - frameLo));
            Assert.IsTrue(oldHi - oldLo > 80f, "type 0's frame (the baseline) slides the deck by the whole rise: " + (oldHi - oldLo));
            // the light volume's range: with no Cu cover the deck's slab does not move in the frame, so its widening is (almost) 0
            Assert.IsTrue(vm.FrameHiM(1) - vm.FrameLoM(1) <= dzM, "the deck's frame spread: " + vm.FrameLoM(1) + " .. " + vm.FrameHiM(1));
        }
    }
}
