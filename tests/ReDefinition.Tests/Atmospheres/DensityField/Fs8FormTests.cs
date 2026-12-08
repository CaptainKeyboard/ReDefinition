using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Stub;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // S0-PLAN FS8 (2): the dome's underside and edges (FS7-CHECK 3b, 3c, 6.2): no base plane, no shelf, no density in free air, a
    // translucent rim. Product (DensityFieldSliceTests.Field) against the knob fs7form (Fs7FieldTests.Fs7FormField, the FS7 dome on the same
    // footprint field) and the knob fs5form (Fs6FieldTests.Fs5Field, the FS5 N on the same footprint field), same columns.
    // BARS (written before the measurement, 2026-12-06):
    //   BASE PLANE: over cloudy Cu columns whose lowest cloud lies in the layer's lower quarter (not an overhang), the share whose lowest
    //     cloudy height (c > 0.5, fine footprint, 0.25 m resolution) lies within 1 m of the column's region base (BaseM + BaseLumpM lump):
    //     product <= 0.2 at forced cover 0.3 and 0.6. The FS7 dome's base plane puts every such column there (expected ~1).
    //   SHELF: the cloudy share of the columns at 1 m above their region base over the largest cloudy share at any height above it (2 m steps
    //     up to half the layer): product <= 0.6 (the widest section above the base; the FS7 dome is widest at the base: ~1).
    //   FREE AIR (proof in DensityFieldSlice.CeilingM / BillowDisp: the erosion d <= 0 and the rim share > 0 only where q_h + d > -bn / 2):
    //     at near footprints (far weight 0) no point has c > 0 where the smooth hull (no erosion, no rim ramp) has c = 0: 0 violations of
    //     60 000 points. Printed: points outside the bare dome, product (within the hull's M_U shell) and fs7form (its additive billows).
    //     Amended 2026-12-06 after the first measurement (the hull of DensityFieldSlice.ErosionUnit was added): the reference is the hull,
    //     not the bare dome.
    [TestClass]
    public class Fs8FormTests
    {
        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        private static DensityFieldSlice Field { get { return DensityFieldSliceTests.Field; } }

        // The region base of a Cu column at (x, y) (no warp: the samples read the footprint where FootAt does).
        private static float RegionBase(DensityFieldSlice f, FieldType t, float x, float y)
        {
            var fp = new float[4];
            f.FootAt(t, x, y, 0.1f, fp);
            return t.BaseM + t.BaseLumpM * Math.Max(-DensityFieldSlice.LumpClamp, Math.Min(DensityFieldSlice.LumpClamp, fp[3]));
        }

        private static bool Cloudy(DensityFieldSlice f, float x, float y, float z)
        {
            float clear;
            return f.Sample(x, y, z, 0.1f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f;
        }

        // The base-plane share and the shelf ratio of type Cu at forced cover `cover` over `columns` hashed columns of a 6 km square.
        internal static void BaseStats(DensityFieldSlice f, float cover, int columns, out double planeShare, out double shelf, out int counted)
        {
            FieldType t = f.Types[0];
            float layer = t.TopM - t.BaseM;
            const float Step = 2f;
            int heights = (int)(0.5f * layer / Step) + 1;
            var cloudyAt = new int[heights];
            int atBase = 0, inPlane = 0, n = 0;
            counted = 0;
            bool warp = f.Warp;
            f.Warp = false;
            f.ForcedCover = new[] { cover, 0f };
            try
            {
                var r = new Random(53);
                for (int i = 0; i < columns; i++)
                {
                    float x = -9000f + 6000f * (float)r.NextDouble(), y = -9000f + 6000f * (float)r.NextDouble();
                    float b = RegionBase(f, t, x, y);
                    // the lowest cloudy height: 1 m scan from below the base, then two bisection steps (0.25 m)
                    float low = float.NaN;
                    for (float z = b - 6f; z <= b + 0.25f * layer; z += 1f)
                        if (Cloudy(f, x, y, z))
                        {
                            float lo = z - 1f, hi = z;
                            for (int k = 0; k < 2; k++)
                            {
                                float m = 0.5f * (lo + hi);
                                if (Cloudy(f, x, y, m)) hi = m;
                                else lo = m;
                            }
                            low = hi;
                            break;
                        }
                    if (!float.IsNaN(low))
                    {
                        counted++;
                        if (Math.Abs(low - b) <= 1f) inPlane++;
                    }
                    // the shelf profile: cloudy at b + 1 m and at b + 1 m + j Step
                    bool any = false;
                    for (int j = 0; j < heights; j++)
                        if (Cloudy(f, x, y, b + 1f + j * Step))
                        {
                            cloudyAt[j]++;
                            any = true;
                        }
                    if (any) n++;
                    if (Cloudy(f, x, y, b + 1f)) atBase++;
                }
            }
            finally
            {
                f.ForcedCover = null;
                f.Warp = warp;
            }
            int max = 1;
            foreach (int c in cloudyAt) max = Math.Max(max, c);
            planeShare = counted > 0 ? inPlane / (double)counted : 0;
            shelf = atBase / (double)max;
        }

        [TestMethod]
        public void TheDomeHasNoBasePlaneAndNoShelf()
        {
            bool ok = true;
            foreach (float cover in new[] { 0.3f, 0.6f })
            {
                var names = new[] { "product", "fs7form", "fs5form" };
                var fields = new[] { Field, Fs7FieldTests.Fs7FormField, Fs6FieldTests.Fs5Field };
                for (int k = 0; k < 3; k++)
                {
                    double plane, shelf;
                    int counted;
                    BaseStats(fields[k], cover, 2000, out plane, out shelf, out counted);
                    Console.WriteLine("cover " + F(cover) + " " + names[k] + ": columns with a base " + counted + ", base-plane share " + F(plane) + ", shelf ratio "
                                      + F(shelf));
                    if (k == 0)
                    {
                        ok &= counted > 100 && plane <= 0.2 && shelf <= 0.6;
                    }
                }
            }
            FieldType cu = Field.Types[0];
            Console.WriteLine("Cu layer " + F(cu.BaseM) + " .. " + F(cu.TopM) + " m, lump " + F(cu.BaseLumpM) + " m, lower share " + F(cu.LowerShare) + ", rim knee "
                              + F(cu.RimKnee) + ", top fill " + F(cu.TopFill) + ", billow period " + F(cu.BillowPeriodM) + " m");
            Assert.IsTrue(ok, "product: base-plane share <= 0.2 and shelf ratio <= 0.6 at both covers (and > 100 columns)");
        }

        // FREE AIR: the product has c > 0 only where its smooth HULL (the bare dome inflated by M_U, uncarved: ErosionReadsOff, RimKnee 0) has
        // c > 0, at near footprints 0.1, 0.5 and 2 m (far weight 0 there: w < half a footprint texel on the body), 20 000 points each in and
        // around the Cu and Sc layers: 0 violations. Printed: the points with c > 0 outside the BARE dome (BillowAmp 0) for the product (inside
        // its hull's M_U shell) and fs7form (its additive billows).
        [TestMethod]
        public void NoDensityOutsideTheHull()
        {
            int product = Outside(Field, true, out int cloudyP), bareP = Outside(Field, false, out cloudyP), fs7 = Outside(Fs7FieldTests.Fs7FormField, false, out int cloudy7);
            Console.WriteLine("points with c > 0 outside the hull: product " + product + " of " + cloudyP + " cloudy; outside the bare dome: product " + bareP
                              + ", fs7form " + fs7 + " of " + cloudy7);
            Assert.IsTrue(cloudyP > 1000, "enough cloudy points: " + cloudyP);
            Assert.AreEqual(0, product, "no density outside the hull");
        }

        // hull: the reference is the uncarved hull (ErosionReadsOff, RimKnee 0); else the bare dome (BillowAmp 0, RimKnee 0).
        private static int Outside(DensityFieldSlice f, bool hull, out int cloudy)
        {
            var r = new Random(61);
            int outside = 0;
            cloudy = 0;
            foreach (float w in new[] { 0.1f, 0.5f, 2f })
                for (int i = 0; i < 20000; i++)
                {
                    FieldType t = f.Types[r.Next(2)];
                    float cover = 0.2f + 0.6f * (float)r.NextDouble();
                    float x = -20000f + 20000f * (float)r.NextDouble(), y = -20000f + 20000f * (float)r.NextDouble();
                    float z = t.BaseM - 20f + (t.TopM - t.BaseM + 40f) * (float)r.NextDouble();
                    float hz = (float)r.NextDouble();
                    float c = f.DomeShare(t, cover, x, y, z, w, 0f, hz, false);
                    if (!(c > 0f)) continue;
                    cloudy++;
                    float amp = t.BillowAmp, knee = t.RimKnee;
                    float bare;
                    try
                    {
                        if (hull) f.ErosionReadsOff = true;
                        else t.BillowAmp = 0f;
                        t.RimKnee = 0f;
                        bare = f.DomeShare(t, cover, x, y, z, w, 0f, hz, false);
                    }
                    finally
                    {
                        f.ErosionReadsOff = false;
                        t.BillowAmp = amp;
                        t.RimKnee = knee;
                    }
                    if (!(bare > 0f)) outside++;
                }
            return outside;
        }

        // DIAGNOSIS: the threshold-cover tables and the projected cover (CoverIsEqualAcrossFootprintLevels' estimator, 4000 columns) of
        // cu_field and sc_deck at w 0.1 / 16 / 128 m, product vs fs7form (both calibrated by the same CalibrateThreshold), and the product
        // with the far levels' table replaced by the level-0 row (the calibration's far share separated from the form's).
        [TestMethod, TestCategory("Explore")]
        public void ExploreCoverByFormAndCalibration()
        {
            foreach (var pair in new[] { new { N = "product", F = Field }, new { N = "fs7form", F = Fs7FieldTests.Fs7FormField } })
            {
                foreach (FieldType t in pair.F.Types)
                {
                    string s = pair.N + " " + t.Name + " threshold cover per level at f 0.27 / 0.53 / 0.87:";
                    for (int k = 0; k < FieldType.ThresholdCoverLevels; k++)
                    {
                        float w = FieldType.ThresholdLevelW(k);
                        s += " [" + F(w) + " m: " + F(t.ThresholdCoverOf(0.27f, w)) + " " + F(t.ThresholdCoverOf(0.53f, w)) + " " + F(t.ThresholdCoverOf(0.87f, w)) + "]";
                    }
                    Console.WriteLine(s);
                }
                float gain0 = pair.F.Billow.ErosionGain;
                foreach (float gain in pair.N == "product" ? new[] { gain0, 1f, 0f } : new[] { gain0 })
                foreach (var reg in new[] { new { N = "cu_field", X = -30000f, Y = -30000f, S = 20000f, T = 0 },
                             new { N = "sc_deck", X = FieldWeatherMap.DeckX - 2500f, Y = FieldWeatherMap.DeckY - 2500f, S = 5000f, T = 1 } })
                {
                    pair.F.Billow.ErosionGain = gain;
                    string s = pair.N + " erosion gain " + F(gain) + " " + reg.N + " projected:";
                    foreach (float w in new[] { 0.1f, 16f, 128f })
                    {
                        var r = new Random(17);
                        double p = 0, tau;
                        for (int c = 0; c < 4000; c++)
                            p += DensityFieldSliceTests.ProjectedShare(pair.F, pair.F.Types[reg.T], reg.X + reg.S * (float)r.NextDouble(), reg.Y + reg.S * (float)r.NextDouble(), w, out tau);
                        s += " w " + w + " " + F(p / 4000);
                    }
                    double[] shape = DensityFieldSliceTests.ColumnShape(pair.F, pair.F.Types[0]);
                    Console.WriteLine(s + "; Cu tops p10-p90 " + F(shape[0]));
                    pair.F.Billow.ErosionGain = gain0;
                }
            }
        }

        // THE TRANSLUCENT RIM, printed (no bar; the pictures decide): the share of cloudy near points (c > 0, w 0.1 m) with 0.05 < c < 0.95,
        // product vs fs7form.
        [TestMethod, TestCategory("Explore")]
        public void ExploreRimTranslucency()
        {
            foreach (var pair in new[] { new { N = "product", F = Field }, new { N = "fs7form", F = Fs7FieldTests.Fs7FormField } })
            {
                var r = new Random(67);
                int cloudy = 0, part = 0;
                FieldType t = pair.F.Types[0];
                for (int i = 0; i < 40000; i++)
                {
                    float x = -20000f + 20000f * (float)r.NextDouble(), y = -20000f + 20000f * (float)r.NextDouble();
                    float z = t.BaseM + (t.TopM - t.BaseM) * (float)r.NextDouble();
                    float c = pair.F.DomeShare(t, 0.4f, x, y, z, 0.1f, 0f, 0.5f, false);
                    if (!(c > 0f)) continue;
                    cloudy++;
                    if (c > 0.05f && c < 0.95f) part++;
                }
                Console.WriteLine(pair.N + ": cloudy points " + cloudy + ", partial (0.05 .. 0.95) " + F(part / (double)Math.Max(cloudy, 1)));
            }
        }
    }
}
