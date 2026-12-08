using System;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Stub;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // FS16 measurement only (no product code): the Cu bodies' height against their width. On an n x n column grid (spacing m, the product
    // field of Fs14Explore.Build under Fs14Explore.Apply) per column: the highest and the lowest height whose 1 m footprint cover share is
    // >= 0.5 (nz levels through the Cu layer incl. the base lump; NaN = clear column), the set's size S and the size law's height
    // SizeHeightM(S) at the column (the last dome of a mid-layer sample), FS16b the layer's lid height there. Output
    // <FS12_OUT>/<FS16_TAG>_aspect.{top,base,s,law,cap}.f32 and
    // .txt (n spacing x0 y0 dz). Python (scratchpad fs16/aspect.py) labels the bodies and bins H / D by size.
    // Environment: FS12_OUT, FS16_TAG, FS16_N (640), FS16_SPACING (5), FS16_X0 (-14000), FS16_Y0 (-2000), FS16_NZ (64) and Apply's switches.
    [TestClass]
    public class Fs16Explore
    {
        private static string Env(string name, string fallback)
        {
            string v = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrEmpty(v) ? fallback : v;
        }

        private static float F(string name, string fallback)
        {
            return float.Parse(Env(name, fallback), CultureInfo.InvariantCulture);
        }

        // FS16 (5) the stub weather map's Cu cover (FieldWeatherMap.Paint as DensityFieldSlice.Build: mesoscale and deck cells on) over a
        // square of FS16_MAPKM (200) km at 1 km around (0, 0): the cover histogram, the share of the area where the meso factor is ~1 (the
        // unorganised field), the share with cover in 0.25-0.35, and the 10 km box means' spread. Output <FS16_TAG>_mapcover.txt (+ .f32).
        [TestMethod, TestCategory("Explore")]
        public void ExploreMapCover()
        {
            string tag = Env("FS16_TAG", "m0");
            int n = int.Parse(Env("FS16_MAPKM", "200"), CultureInfo.InvariantCulture);
            var cu = new float[n * n];
            int flat = 0, band = 0, any = 0;
            var hist = new int[11];
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    float x = (i - 0.5f * n + 0.5f) * 1000f, y = (j - 0.5f * n + 0.5f) * 1000f, c, sc, wx, wy;
                    FieldWeatherMap.Paint(x, y, out c, out sc, out wx, out wy, true, true);
                    cu[j * n + i] = c;
                    if (c > 0f) any++;
                    if (Math.Abs(FieldWeatherMap.Mesoscale(x, y) - 1f) < 0.05f) flat++;
                    if (c >= 0.25f && c <= 0.35f) band++;
                    hist[Math.Min(10, (int)(c * 10f))]++;
                }
            int nb = n / 10;
            double s1 = 0, s2 = 0;
            for (int bj = 0; bj < nb; bj++)
                for (int bi = 0; bi < nb; bi++)
                {
                    double m = 0;
                    for (int j = 0; j < 10; j++)
                        for (int i = 0; i < 10; i++) m += cu[(bj * 10 + j) * n + bi * 10 + i];
                    m /= 100.0;
                    s1 += m;
                    s2 += m * m;
                }
            double mean = s1 / (nb * nb), sd = Math.Sqrt(Math.Max(s2 / (nb * nb) - mean * mean, 0.0));
            string line = string.Format(CultureInfo.InvariantCulture,
                "map {0} km at 1 km: cu>0 {1:0.000}, meso factor within 0.05 of 1 {2:0.000}, cover 0.25-0.35 {3:0.000}, 10 km box mean {4:0.000} sd {5:0.000}; hist (0.1 bins) {6}",
                n, any / (double)(n * n), flat / (double)(n * n), band / (double)(n * n), mean, sd, string.Join(" ", hist));
            Console.WriteLine(line);
            File.WriteAllText(Path.Combine(Fs12Explore.Out, tag + "_mapcover.txt"), line + "\n");
            Fs11Explore.Write(Path.Combine(Fs12Explore.Out, tag + "_mapcover.f32"), cu);
        }

        [TestMethod, TestCategory("Explore")]
        public void ExploreBodyAspect()
        {
            string tag = Env("FS16_TAG", "a0");
            int n = int.Parse(Env("FS16_N", "640"), CultureInfo.InvariantCulture), nz = int.Parse(Env("FS16_NZ", "64"), CultureInfo.InvariantCulture);
            float sp = F("FS16_SPACING", "5"), x0 = F("FS16_X0", "-14000"), y0 = F("FS16_Y0", "-2000");
            Action restore = Fs14Explore.Apply("prod");
            try
            {
                DensityFieldSlice f = Fs14Explore.Build("prod");
                FieldType cu = f.Types[0];
                float zb = cu.BaseM - DensityFieldSlice.LumpClamp * cu.BaseLumpM, zt = cu.TopM + 2f, dz = (zt - zb) / nz;
                var top = new float[n * n];
                var bas = new float[n * n];
                var ss = new float[n * n];
                var law = new float[n * n];
                var cap = new float[n * n];
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        float x = x0 + i * sp, y = y0 + j * sp, clr;
                        int o = j * n + i;
                        f.Sample(x, y, 0.5f * (cu.BaseM + cu.TopM), 1f, 0f, 0f, 0f, 1f, 0f, out clr);
                        ss[o] = f.LastSizeS;
                        law[o] = f.SizeDomeOn ? f.SizeHeightM(cu, f.LastSizeS) : float.NaN;
                        // FS16b: the layer's height at the column (Dome's TopShare TopFill (TopM - base), the lid; the map cover from Paint,
                        // the modulation from the last dome's footprint read): the column is lid-capped where it is below the size law's
                        float mc, msc, mwx, mwy;
                        FieldWeatherMap.Paint(x, y, out mc, out msc, out mwx, out mwy, true, true);
                        float lm = f.LastFoot[2], lb = cu.BaseM + cu.BaseLumpM * Math.Max(-DensityFieldSlice.LumpClamp, Math.Min(DensityFieldSlice.LumpClamp, -lm));
                        cap[o] = DensityFieldSlice.TopShare(cu, mc, -lm) / (1f + 2f * cu.BillowAmp * f.LastErosionUnit) * (cu.TopM - lb);
                        float hi = float.NaN, lo = float.NaN;
                        for (int k = 0; k < nz; k++)
                        {
                            float z = zb + (k + 0.5f) * dz;
                            ReDefinition.Atmospheres.MarchLibrary.CoverageSample s = f.Sample(x, y, z, 1f, 0f, 0f, 0f, 1f, 0f, out clr);
                            if (s.CVol >= 0.5f)
                            {
                                if (float.IsNaN(lo)) lo = z;
                                hi = z;
                            }
                        }
                        top[o] = hi;
                        bas[o] = lo;
                    }
                string o0 = Path.Combine(Fs12Explore.Out, tag + "_aspect");
                Fs11Explore.Write(o0 + ".top.f32", top);
                Fs11Explore.Write(o0 + ".base.f32", bas);
                Fs11Explore.Write(o0 + ".s.f32", ss);
                Fs11Explore.Write(o0 + ".law.f32", law);
                Fs11Explore.Write(o0 + ".cap.f32", cap);
                File.WriteAllText(o0 + ".txt", string.Format(CultureInfo.InvariantCulture, "{0} {1} {2} {3} {4} {5} {6} {7}\n", n, sp, x0, y0, dz,
                    cu.BaseM, cu.TopM, f.Foot.LambdaMinM / cu.FootScale));
            }
            finally
            {
                restore();
            }
        }
    }
}
