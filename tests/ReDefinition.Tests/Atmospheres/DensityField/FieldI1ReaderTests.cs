using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField.I1Input;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // S0 P20 THE FIELD'S I1 BLEND (FieldI1Reader.Blend / BlendRows, FieldI1Keyframe; D-P20-3 item (1)). Engine-free checks on synthetic I1
    // keyframes written through the GPU record (I1Layout.Pack, 120 B stride, L0Cube order), so the decode is the one the game reads:
    //   1. THE O3 BLEND IS ADVECTION-AWARE: a pattern that moves with u_p from keyframe k to k+1 is reproduced at mid-bracket, where the
    //      plain linear blend (the expectation baseline that must fail) averages two displaced copies;
    //   2. D-P20-4: the deck takes Sc + St + Ns with an amount-weighted base; the rows' S0 cover agrees with the column rule on the true
    //      genera;
    //   3. a recycled keyframe decode equals a fresh one.
    // GPF-1: the CPU map build (FieldI1Reader.Build: the map, the vertical map, the bands, the reused buffers, the alpha clamp) and the feed's
    // decisions (FieldI1FeedCore) are gone with the feed; their tests retired with them. The blend stays as the chain bake's oracle
    // (GpfChainTests).
    [TestClass]
    public class FieldI1ReaderTests
    {
        private const double R = 600000.0;
        private const float Lv = 191f;

        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        // A keyframe whose texel values come from a function of the texel centre's latitude / longitude (deg).
        private static FieldI1Keyframe Keyframe(double ut, Func<double, double, I1Record> at)
        {
            return FieldI1Keyframe.FromBytes(Raw(at), ut);
        }

        private static byte[] Raw(Func<double, double, I1Record> at)
        {
            var raw = new byte[I1Layout.KeyframeBytes()];
            for (int i = 0; i < L0Cube.Count; i++)
            {
                double lat, lon;
                L0Cube.LatLon(i, out lat, out lon);
                I1Layout.Pack(at(lat, lon), raw, i * I1Layout.StrideBytes);
            }
            return raw;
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

        // a low stratiform column: Sc, St, Ns (and Cb) amounts with their bases (D-P20-4)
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
        public void TheDeckSumsScStAndNsWithAnAmountWeightedBaseAndTheRowsAgreeWithTheColumnRule()
        {
            // D-P20-4: deck = Sc + St + Ns (disjoint shares of the low fraction), base = amount-weighted; the rows' S0 cover (the deck in the
            // deck type's slot) equals the shared column rule on the true genera Cu, Sc, St, Ns (OverlapRule.ColumnCover: Ns + low layer)
            const float cu = 0.2f, sc = 0.3f, st = 0.2f, ns = 0.4f, scBase = 171f, stBase = 114f, nsBase = 257f;
            Func<double, double, I1Record> at = (la, lo) => Low(cu, sc, st, ns, 0f, scBase, stBase, nsBase);
            FieldI1Keyframe a = Keyframe(600.0, at), b = Keyframe(1200.0, at);
            float qsc = I1Layout.FromUNorm8(I1Layout.UNorm8(sc)), qst = I1Layout.FromUNorm8(I1Layout.UNorm8(st)), qns = I1Layout.FromUNorm8(I1Layout.UNorm8(ns));
            float deck = qsc + qst + qns;
            float hsc = HalfPrecision.FromBits(HalfPrecision.ToBits(scBase)), hst = HalfPrecision.FromBits(HalfPrecision.ToBits(stBase)),
                hns = HalfPrecision.FromBits(HalfPrecision.ToBits(nsBase));
            float weighted = (qsc * hsc + qst * hst + qns * hns) / deck;
            var o = new float[4];
            FieldI1Reader.Blend(a, b, 0.5, 300.0, 300.0, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, R, o);
            Console.WriteLine("deck " + F(deck) + " (blend " + F(o[1]) + "), weighted base " + F(weighted) + " m (blend " + F(o[3]) + " m)");
            Assert.AreEqual(deck, o[1], 1e-5, "the deck amount is Sc + St + Ns");
            Assert.AreEqual(weighted, o[3], 0.1f, "the deck base is amount-weighted");
            var amount = new float[I1Layout.Genera];
            var baseM = new float[I1Layout.Genera];
            var topM = new float[I1Layout.Genera];
            double total, s0, cuOut, deckOut;
            FieldI1Reader.BlendRows(a, b, 0.5, 300.0, 300.0, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, R, Lv, amount, baseM, topM, out total, out s0,
                out cuOut, out deckOut);
            var trueAmount = new float[I1Layout.Genera];
            var trueBase = new float[I1Layout.Genera];
            var trueTop = new float[I1Layout.Genera];
            trueAmount[OverlapRule.GCu] = I1Layout.FromUNorm8(I1Layout.UNorm8(cu));
            trueAmount[OverlapRule.GSc] = qsc;
            trueAmount[OverlapRule.GSt] = qst;
            trueAmount[OverlapRule.GNs] = qns;
            trueBase[OverlapRule.GSc] = scBase;
            trueTop[OverlapRule.GSc] = scBase + 25f;
            trueBase[OverlapRule.GSt] = stBase;
            trueTop[OverlapRule.GSt] = stBase + 50f;
            trueBase[OverlapRule.GNs] = nsBase;
            trueTop[OverlapRule.GNs] = 1714f;
            double rule = OverlapRule.ColumnCover(trueAmount, trueBase, trueTop, Lv);
            Console.WriteLine("column rule on Cu, Sc, St, Ns: " + F(rule) + " (1 - 0.8 x 0.1 = 0.92); the rows' S0 cover " + F(s0));
            Assert.AreEqual(rule, s0, 1e-4, "the rows' S0 cover = the column rule on the true genera");
            Assert.AreEqual(0.92, rule, 0.01);
        }

        [TestMethod]
        public void TheO3BlendCarriesAMovingPatternWhereALinearBlendSmearsIt()
        {
            // a Cu pattern along longitude (wavelength 20 deg = 209 km on the equator), moved east by u_p 30 m/s over R3's 4 800 s (144 km):
            // keyframe k+1 holds the pattern of keyframe k shifted by u_p dk
            const double up = 30.0, dk = 4800.0, ta = 4800.0 * 2600.0, wave = 20.0;
            Func<double, double, double> pattern = (lat, lon) => 0.5 + 0.4 * Math.Sin(2.0 * Math.PI * lon / wave);
            Func<double, double, double> moved = (lat, lon) =>
                pattern(lat, lon - up * dk / (R * Math.Cos(lat * Math.PI / 180.0)) * 180.0 / Math.PI);
            FieldI1Keyframe a = Keyframe(ta, (la, lo) => Record((float)pattern(la, lo), 0f, 171f, 171f, 286f, (float)up, 0f, 0f));
            FieldI1Keyframe b = Keyframe(ta + dk, (la, lo) => Record((float)moved(la, lo), 0f, 171f, 171f, 286f, (float)up, 0f, 0f));
            double t = ta + 0.5 * dk;
            double worst = 0.0, worstLinear = 0.0, sum = 0.0;
            int n = 0;
            var o = new float[4];
            // the points of the old test map (1 024 km about StubPlace, every 24 km)
            for (int j = 0; j < 43; j++)
            for (int i = 0; i < 43; i++)
            {
                double lat = StubPlace.LatitudeDeg + (-512000.0 + 24000.0 * j) / R * 180.0 / Math.PI;
                double lon = StubPlace.LongitudeDeg + (-512000.0 + 24000.0 * i) / (R * Math.Cos(StubPlace.LatitudeDeg * Math.PI / 180.0)) * 180.0 / Math.PI;
                // the pattern at t: keyframe k's pattern moved by u_p (t - t_k)
                double truth = pattern(lat, lon - up * (t - ta) / (R * Math.Cos(lat * Math.PI / 180.0)) * 180.0 / Math.PI);
                double linear = 0.5 * pattern(lat, lon) + 0.5 * moved(lat, lon);
                FieldI1Reader.Blend(a, b, 0.5, t - ta, ta + dk - t, lat, lon, R, o);
                worst = Math.Max(worst, Math.Abs(o[0] - truth));
                worstLinear = Math.Max(worstLinear, Math.Abs(linear - truth));
                sum += Math.Abs(o[0] - truth);
                n++;
            }
            Console.WriteLine("moving pattern (u_p 30 m/s, dk 4 800 s, a 0.5): O3 blend |blend - truth| max " + F(worst) + ", mean " + F(sum / n)
                              + "; linear blend max " + F(worstLinear) + " (" + n + " points)");
            // the O3 blend: within the bilinear read of a 20 deg wave on the 0.35 deg texels (0.4 x (2 pi x 0.35 / 20)^2 / 8 = 0.0006), the
            // UNorm8 step of the keyframes (0.002) and the first-order u_p (exact here: u_p is uniform)
            Assert.IsTrue(worst <= 0.01, "the O3 blend reproduces the moved pattern: " + worst);
            // the expectation baseline: a plain linear blend of the two keyframes
            Assert.IsTrue(worstLinear > 0.1, "the linear blend smears the pattern: " + worstLinear);
        }

        [TestMethod]
        public void ARecycledKeyframeDecodeEqualsAFreshOne()
        {
            Func<double, double, I1Record> one = (la, lo) => Low(0.1f, (float)(0.5 + 0.4 * Math.Sin(lo / 3.0)), 0.1f, 0f, 0f, 171f + (float)la, 114f, 257f);
            Func<double, double, I1Record> two = (la, lo) => Low(0.3f, (float)(0.5 + 0.4 * Math.Cos(la / 2.0)), 0f, 0.3f, 0f, 190f, 114f, 257f + (float)lo);
            FieldI1Keyframe a = Keyframe(600.0, one);
            byte[] raw = Raw(two);
            FieldI1Keyframe recycled = FieldI1Keyframe.FromBytes(raw, 1800.0, a);
            FieldI1Keyframe decoded = FieldI1Keyframe.FromBytes(raw, 1800.0);
            Assert.AreSame(a, recycled);
            Assert.AreEqual(1800.0, recycled.Ut);
            CollectionAssert.AreEqual(decoded.DeckAmount, recycled.DeckAmount);
            CollectionAssert.AreEqual(decoded.DeckBase, recycled.DeckBase);
            CollectionAssert.AreEqual(decoded.CuBase, recycled.CuBase);
        }
    }
}
