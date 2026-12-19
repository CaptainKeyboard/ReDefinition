using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GF-PKG-2 item 1 CAUSE EXPLORE (no bar; numbers for the cause): k20b 20261219-022205 V8 at 5 000 km realises a mean opacity of .14
    // over the disc against a drawable Cu + deck cover of .46. On the CPU twin (the product field, DensityFieldSliceTests.Field) the mean
    // nadir column alpha (FieldColumnUnion.MarchAlpha, the march rule of the twin) of a uniform forced cover per type, at footprints from the
    // calibrated range (<= 2 048 m, the threshold table's last level) to V8's (~5-10 km), against the forced cover.
    [TestClass]
    public class GfPkg2FarCoverExplore
    {
        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreColumnAlphaAgainstCoverAtFarFootprints()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            var rule = new FieldColumnUnion.Rule();
            float[] before = f.ForcedCover;
            bool mapBefore = f.UseCoverMap;
            try
            {
                f.UseCoverMap = false;
                foreach (FieldType t in f.Types)
                {
                    float[] covers = t.Index == 0 ? new[] { 0.10f, 0.17f, 0.30f, 0.60f } : new[] { 0.10f, 0.30f, 0.60f, 0.90f };
                    foreach (float cover in covers)
                    {
                        f.ForcedCover = new float[f.Types.Length];
                        f.ForcedCover[t.Index] = cover;
                        var line = new System.Text.StringBuilder(t.Name + " cover " + F(cover) + ":");
                        foreach (float w in new[] { 256f, 1024f, 2048f, 3000f, 5300f, 8192f, 16384f })
                        {
                            var r = new Random(7 + (int)w + 100 * t.Index);
                            double a = 0;
                            const int n = 300;
                            for (int i = 0; i < n; i++)
                            {
                                int used;
                                float x = (float)(r.NextDouble() * f.SampleDomainM), y = (float)(r.NextDouble() * f.SampleDomainM);
                                a += FieldColumnUnion.MarchAlpha(f, x, y, w, rule, out used);
                            }
                            line.Append(" w " + w.ToString("0", CultureInfo.InvariantCulture) + " alpha " + F(a / n) + ";");
                        }
                        Console.WriteLine(line.ToString());
                    }
                }
            }
            finally
            {
                f.ForcedCover = before;
                f.UseCoverMap = mapBefore;
            }
        }
    }
}
