using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // FS19 (2) measurement only: the P3-v4 2.6 two-phase evolution blend (DensityFieldSlice.EvolveW, EvolveSize, EvolveBillows; set by
    // Fs14Explore.Apply from FS16_STATICS "EvolveW=w", FS19_SIZE, FS19_BILLOWS) against the stationary-cover bound (T5).
    // ExploreEvolutionCover: the PROJECTED cover of the Cu layer at a forced map cover FS19_COVER (0.3) on an n x n column grid (spacing m;
    // per column the first of nz heights through the layer incl. the base lump whose 1 m footprint share is >= 0.5), its mean and the spread of
    // its w x w window means (T5: window mean within 2 % abs of I1 at every phase position, std pulsing <= 2 %), the column map, and the
    // fetch counters per dome sample (footprint vertex reads, billow reads). Output <FS12_OUT>/<FS19_TAG>_evo.txt and _evo.cols.f32.
    // Environment: FS12_OUT, FS19_TAG, FS19_N (600), FS19_SPACING (40), FS19_X0 (-12000), FS19_Y0 (-12000), FS19_NZ (40), FS19_WIN (75),
    // FS19_COVER (0.3) and Apply's switches.
    [TestClass]
    public class Fs19Explore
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

        [TestMethod, TestCategory("Explore")]
        public void ExploreEvolutionCover()
        {
            string tag = Env("FS19_TAG", "e0");
            int n = int.Parse(Env("FS19_N", "600"), CultureInfo.InvariantCulture), nz = int.Parse(Env("FS19_NZ", "40"), CultureInfo.InvariantCulture);
            int win = int.Parse(Env("FS19_WIN", "75"), CultureInfo.InvariantCulture);
            float sp = F("FS19_SPACING", "40"), x0 = F("FS19_X0", "-12000"), y0 = F("FS19_Y0", "-12000"), cover = F("FS19_COVER", "0.3");
            Action restore = Fs14Explore.Apply("prod");
            try
            {
                DensityFieldSlice f = Fs14Explore.Build("prod");
                FieldType cu = f.Types[0];
                f.ForcedCover = new[] { cover, 0f };
                float zb = cu.BaseM - DensityFieldSlice.LumpClamp * cu.BaseLumpM, zt = cu.TopM + 2f, dz = (zt - zb) / nz;
                var cols = new float[n * n];
                long fetch0 = f.Foot.VertexFetches, bill0 = f.Billow.TiledReads, dome0 = f.DomeCalls;
                var sTop = new List<float>();
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        float x = x0 + i * sp, y = y0 + j * sp, clr;
                        float hit = 0f;
                        for (int k = 0; k < nz; k++)
                        {
                            float z = zb + (k + 0.5f) * dz;
                            CoverageSample s = f.Sample(x, y, z, 1f, 0f, 0f, 0f, 1f, 0f, out clr);
                            if (s.CVol >= 0.5f)
                            {
                                hit = 1f;
                                break;
                            }
                        }
                        cols[j * n + i] = hit;
                    }
                long fetch = f.Foot.VertexFetches - fetch0, bill = f.Billow.TiledReads - bill0, dome = f.DomeCalls - dome0;
                double mean = 0.0;
                foreach (float c in cols) mean += c;
                mean /= cols.Length;
                var wm = new List<double>();
                for (int wy = 0; wy + win <= n; wy += win)
                    for (int wx = 0; wx + win <= n; wx += win)
                    {
                        double s = 0.0;
                        for (int j = 0; j < win; j++)
                            for (int i = 0; i < win; i++)
                                s += cols[(wy + j) * n + wx + i];
                        wm.Add(s / (win * win));
                    }
                double wmean = 0.0, wvar = 0.0;
                foreach (double v in wm) wmean += v / wm.Count;
                foreach (double v in wm) wvar += (v - wmean) * (v - wmean) / Math.Max(wm.Count - 1, 1);
                string line = string.Format(CultureInfo.InvariantCulture,
                    "evo w {0:0.00} size {1} billows {2} cover_in {3:0.000} projected {4:0.0000} windows {5} of {6:0} m: mean {7:0.0000} std {8:0.0000} "
                    + "dome_calls {9} foot_fetch_per_dome {10:0.000} billow_reads_per_dome {11:0.000}",
                    DensityFieldSlice.EvolveW, DensityFieldSlice.EvolveSize, DensityFieldSlice.EvolveBillows ? 1 : 0, cover, mean, wm.Count, win * sp,
                    wmean, Math.Sqrt(wvar), dome, fetch / (double)Math.Max(dome, 1), bill / (double)Math.Max(dome, 1));
                File.WriteAllText(Path.Combine(Fs12Explore.Out, tag + "_evo.txt"), line + "\n" + string.Join(" ", wm.ConvertAll(v => v.ToString("0.0000", CultureInfo.InvariantCulture))) + "\n");
                Fs11Explore.Write(Path.Combine(Fs12Explore.Out, tag + "_evo.cols.f32"), cols);
                Console.WriteLine(line);
            }
            finally
            {
                restore();
            }
        }
    }
}
