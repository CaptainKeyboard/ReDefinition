using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.Modularity;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // THE WARP TIER'S EMULATOR CALIBRATION, THE DERIVATION SCRIPT (P2-v4 6 "EMULATOR CALIBRATION of the full gridded RDF"; category Explore):
    // the full classes' RH (the gridded RDF's double reference, RdfGridCpu.TexelDouble, clamped as the GPU's saturate) and the tier's template
    // RH (WarpTierTexel.Diagnose's rh_low / rh_mid / rh_high at the identity calibration) on the same grid-L0 texels and key UTs; per 10-degree
    // band, level and surface (ocean: water share >= 0.5, land below) the VARIANCE SCALING of the template onto the full method's
    // distribution: gain = sd_full / sd_tier, offset = mean_full - gain x mean_tier (Teutschbein and Seibert 2012, J. Hydrol. 456-457,
    // 12-29, section 2.3.3 "variance scaling": mean and variance of the corrected series equal the reference's). Fit sample: Kerbin, FitKeys
    // key UTs (seed FitSeed); validation: ValKeys other key UTs (seed ValSeed) and Laythe (D-MOD-1, its own key UTs). Printed per band, tier
    // vs full: mean RH per level, total cover, Cu / St / Sc / Ns (and the other genera's sum), before and after. The table is printed as C#
    // and HLSL lines for ClimateTable.TierRhOcean / TierRhLand and RdfTraceCommon.cginc RDF_TierOcean / RDF_TierLand.
    // TIER_CAL_CACHE (a directory): the full RH per texel is cached there (the trace is the run's cost); TIER_CAL_OUT: the output file.
    [TestClass]
    public class P21TierCalibrateExplore
    {
        internal const int PerBand = 30, Bands = 9, FitKeys = 8, FitSeed = 3131, ValKeys = 4, ValSeed = 3232, LaytheKeys = 3, LaytheSeed = 3333;
        // a surface class of a band with fewer texels than this takes the band's pooled fit [CLAUDE: a sample sd of ~20 values is within
        // ~16 % (1 / sqrt(2 (n - 1)))]
        internal const int MinSurface = 20;
        private const int Cu = 8, St = 7, Sc = 6, Ns = 5;

        internal sealed class Tx
        {
            internal int Band, Key;
            internal double La, Lo, Water;
            internal readonly double[] Full = new double[3], Tier = new double[3];
            internal I1Record FullRec, TierRec;
        }

        private static string F(double v, string fmt = "0.000") { return v.ToString(fmt, CultureInfo.InvariantCulture); }

        internal static double LatticeUt(double ut, SkeletonBody b) { return Math.Floor(ut / b.Lattice.KeyframeSeconds) * b.Lattice.KeyframeSeconds; }

        // the sample of one body: per key UT, per band and hemisphere perBand area-uniform points at their grid-L0 texel centres, with the full
        // RH (cached) and the full diagnosis
        internal static List<Tx> Sample(Skeleton s, double[] uts, int seed, string tag, Action<string> log, int perBand = PerBand)
        {
            SkeletonBody b = s.Body;
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            string dir = Environment.GetEnvironmentVariable("TIER_CAL_CACHE");
            var all = new List<Tx>();
            for (int k = 0; k < uts.Length; k++)
            {
                var rng = new Random(seed + k);
                var pts = new List<Tx>();
                for (int bnd = 0; bnd < Bands; bnd++)
                    for (int hemi = 0; hemi < 2; hemi++)
                        for (int i = 0; i < perBand; i++)
                        {
                            double s0 = Math.Sin(bnd * 10.0 * Math.PI / 180.0), s1 = Math.Sin((bnd + 1) * 10.0 * Math.PI / 180.0);
                            double latDeg = Math.Asin(s0 + rng.NextDouble() * (s1 - s0)) * 180.0 / Math.PI * (hemi == 0 ? 1.0 : -1.0);
                            double lonDeg = rng.NextDouble() * 360.0 - 180.0;
                            int texel = L0Cube.TexelAt(latDeg, lonDeg);
                            double la, lo;
                            P19RdfTests.Arrival(texel, out la, out lo);
                            pts.Add(new Tx { Band = bnd, Key = k, La = la, Lo = lo, Water = b.WaterAt(la, lo) });
                        }
                string file = string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, tag + "_" + seed + "_" + k + "_" + perBand + ".bin");
                if (file != null && File.Exists(file))
                {
                    using (var r = new BinaryReader(File.OpenRead(file)))
                        foreach (Tx t in pts)
                            for (int m = 0; m < 3; m++) t.Full[m] = r.ReadDouble();
                }
                else
                {
                    var cache = new RdfGridRasterCache(s);
                    var cpu = new RdfGridCpu(s, uts[k], cache.Get);
                    Parallel.For(0, pts.Count, i =>
                    {
                        Tx t = pts[i];
                        int texel = L0Cube.TexelAt(t.La * 180.0 / Math.PI, t.Lo * 180.0 / Math.PI);
                        for (int m = 0; m < 3; m++) t.Full[m] = Math.Max(0.0, Math.Min(1.0, cpu.TexelDouble(texel, m)));
                    });
                    cache.Clear();
                    if (file != null)
                        using (var w = new BinaryWriter(File.Create(file)))
                            foreach (Tx t in pts)
                                for (int m = 0; m < 3; m++) w.Write(t.Full[m]);
                }
                SkeletonSnapshot snap = s.At(uts[k]);
                Parallel.For(0, pts.Count, () => new SkeletonSample(), (i, ls, sc) =>
                {
                    Tx t = pts[i];
                    t.FullRec = new I1Record();
                    RegimeTexel.Diagnose(s, snap, t.La, t.Lo, t.Full[0], t.Full[1], t.Full[2], sc, t.FullRec, lv);
                    return sc;
                }, sc => { });
                all.AddRange(pts);
                log(tag + " key " + k + " UT " + F(uts[k], "0") + " sampled");
            }
            return all;
        }

        // the tier's diagnosis of every texel under a calibration (the template RH is the identity calibration's rh_*)
        internal static void Tier(Skeleton s, double[] uts, List<Tx> tx, double[] ocean, double[] land, bool template)
        {
            double lv = CoverUnion.DecorrelationLengthM(s.Body.Sheet);
            var snaps = uts.Select(u => s.At(u)).ToArray();
            Parallel.For(0, tx.Count, () => new SkeletonSample(), (i, ls, sc) =>
            {
                Tx t = tx[i];
                t.TierRec = new I1Record();
                WarpTierTexel.Diagnose(s, snaps[t.Key], t.La, t.Lo, sc, t.TierRec, lv, null, null, ocean, land);
                if (template)
                {
                    t.Tier[0] = t.TierRec["rh_low"];
                    t.Tier[1] = t.TierRec["rh_mid"];
                    t.Tier[2] = t.TierRec["rh_high"];
                }
                return sc;
            }, sc => { });
        }

        private static double Sd(IEnumerable<double> v)
        {
            double[] a = v.ToArray();
            if (a.Length < 2) return 0.0;
            double m = a.Average();
            return Math.Sqrt(a.Sum(x => (x - m) * (x - m)) / (a.Length - 1));
        }

        // THE FIT (variance scaling per band, level and surface; the pooled band where a surface class is thin)
        internal static void Fit(List<Tx> tx, out double[] ocean, out double[] land, Action<string> log)
        {
            ocean = new double[6 * Bands];
            land = new double[6 * Bands];
            log("FIT (variance scaling): band level | ocean n mean_t sd_t -> mean_f sd_f : gain offset | land n ... ");
            for (int bnd = 0; bnd < Bands; bnd++)
                for (int m = 0; m < 3; m++)
                {
                    int mm = m;
                    Tx[] pooled = tx.Where(t => t.Band == bnd).ToArray();
                    var line = new StringBuilder("  " + ((bnd * 10) + "-" + (bnd * 10 + 10)).PadRight(6) + " " + m);
                    for (int sfc = 0; sfc < 2; sfc++)
                    {
                        Tx[] set = pooled.Where(t => sfc == 0 ? t.Water >= 0.5 : t.Water < 0.5).ToArray();
                        bool thin = set.Length < MinSurface;
                        if (thin) set = pooled;
                        double mt = set.Average(t => t.Tier[mm]), st = Sd(set.Select(t => t.Tier[mm]));
                        double mf = set.Average(t => t.Full[mm]), sf = Sd(set.Select(t => t.Full[mm]));
                        double gain = st > 1e-6 ? sf / st : 1.0, off = mf - gain * mt;
                        double[] dst = sfc == 0 ? ocean : land;
                        dst[m * Bands + bnd] = gain;
                        dst[(3 + m) * Bands + bnd] = off;
                        line.Append(" | " + (sfc == 0 ? "ocean" : "land") + " n " + set.Length + (thin ? " (pooled)" : "") + " " + F(mt) + " " + F(st) + " -> " + F(mf) + " " + F(sf)
                                    + " : " + F(gain, "0.0000") + " " + F(off, "0.0000"));
                    }
                    log(line.ToString());
                }
        }

        // the per-band table, tier vs full: mean RH per level, total cover, Cu / St / Sc / Ns, the other genera's sum
        internal static double[] Report(string title, List<Tx> tx, bool tierRhFromRecord, Action<string> log)
        {
            log(title);
            log("  band   | n    water | RH low t/f    | RH mid t/f    | RH high t/f   | cover t/f     | Cu t/f        | St t/f        | Sc t/f        | Ns t/f        | other t/f");
            double gT = 0, gF = 0, ws = 0;
            var gap = new double[Bands];
            for (int bnd = 0; bnd < Bands; bnd++)
            {
                Tx[] br = tx.Where(t => t.Band == bnd).ToArray();
                Func<Func<Tx, double>, Func<Tx, double>, string> pair = (a, c) => F(br.Average(a)) + "/" + F(br.Average(c)) + "   ";
                Func<I1Record, double> other = r => Enumerable.Range(0, 10).Where(g => g != Cu && g != St && g != Sc && g != Ns).Sum(g => (double)r.Amount[g]);
                Func<Tx, int, double> trh = (t, m) => tierRhFromRecord ? (double)t.TierRec[m == 0 ? "rh_low" : (m == 1 ? "rh_mid" : "rh_high")] : t.Tier[m];
                double ct = br.Average(t => (double)t.TierRec["total_cover"]), cf = br.Average(t => (double)t.FullRec["total_cover"]);
                gap[bnd] = ct - cf;
                log("  " + ((bnd * 10) + "-" + (bnd * 10 + 10)).PadRight(6) + " | " + br.Length.ToString().PadRight(4) + " " + F(br.Average(t => t.Water), "0.00") + "  | "
                    + pair(t => trh(t, 0), t => t.Full[0]) + "| " + pair(t => trh(t, 1), t => t.Full[1]) + "| " + pair(t => trh(t, 2), t => t.Full[2]) + "| "
                    + pair(t => t.TierRec["total_cover"], t => t.FullRec["total_cover"]) + "| " + pair(t => t.TierRec.Amount[Cu], t => t.FullRec.Amount[Cu]) + "| "
                    + pair(t => t.TierRec.Amount[St], t => t.FullRec.Amount[St]) + "| " + pair(t => t.TierRec.Amount[Sc], t => t.FullRec.Amount[Sc]) + "| "
                    + pair(t => t.TierRec.Amount[Ns], t => t.FullRec.Amount[Ns]) + "| " + pair(t => other(t.TierRec), t => other(t.FullRec)));
                double wb = Math.Sin((bnd + 1) * 10.0 * Math.PI / 180.0) - Math.Sin(bnd * 10.0 * Math.PI / 180.0);
                gT += wb * ct;
                gF += wb * cf;
                ws += wb;
            }
            log("  global (area-weighted): cover tier " + F(gT / ws) + " full " + F(gF / ws) + "; largest band |gap| " + F(gap.Max(Math.Abs)));
            return gap;
        }

        private static string Row(double[] a, int r) { return string.Join(", ", Enumerable.Range(0, Bands).Select(k => F(a[r * Bands + k], "0.0000"))); }

        [TestMethod, TestCategory("Explore")]
        public void TheTierCalibrationFromTheFullRdf()
        {
            var o = new StringBuilder();
            Action<string> W = line =>
            {
                Console.WriteLine(line);
                o.AppendLine(line);
            };
            double[] idO = ClimateTable.TierRhOcean.Select((v, i) => i < 3 * Bands ? 1.0 : 0.0).ToArray(), idL = (double[])idO.Clone();
            Skeleton k = P19RdfTests.Kerbin();
            double[] fitUts = P19RdfTests.KeyUts(FitKeys, FitSeed), valUts = P19RdfTests.KeyUts(ValKeys, ValSeed);
            List<Tx> fit = Sample(k, fitUts, FitSeed, "kerbin", W);
            Tier(k, fitUts, fit, idO, idL, true);
            Report("BEFORE, Kerbin fit sample (" + FitKeys + " key UTs, seed " + FitSeed + "): tier (template) / full", fit, false, W);
            double[] co, cl;
            Fit(fit, out co, out cl, W);
            Tier(k, fitUts, fit, co, cl, false);
            Report("AFTER, Kerbin fit sample", fit, true, W);

            List<Tx> val = Sample(k, valUts, ValSeed, "kerbin", W);
            Tier(k, valUts, val, idO, idL, true);
            Report("BEFORE, Kerbin validation (" + ValKeys + " other key UTs, seed " + ValSeed + ")", val, false, W);
            Tier(k, valUts, val, co, cl, false);
            Report("AFTER, Kerbin validation", val, true, W);

            var laytheSk = new Skeleton(ModBodyTests.BodyOf("Laythe"));
            double[] lUts = P19RdfTests.KeyUts(LaytheKeys, LaytheSeed).Select(u => LatticeUt(u, laytheSk.Body)).ToArray();
            List<Tx> lay = Sample(laytheSk, lUts, LaytheSeed, "laythe", W);
            Tier(laytheSk, lUts, lay, idO, idL, true);
            Report("BEFORE, Laythe (" + LaytheKeys + " key UTs)", lay, false, W);
            Tier(laytheSk, lUts, lay, co, cl, false);
            Report("AFTER, Laythe", lay, true, W);

            W("");
            W("// C# ClimateTable.TierRhOcean");
            for (int r = 0; r < 6; r++) W("            " + Row(co, r) + ",");
            W("// C# ClimateTable.TierRhLand");
            for (int r = 0; r < 6; r++) W("            " + Row(cl, r) + ",");
            W("// HLSL RDF_TierOcean");
            for (int r = 0; r < 6; r++) W("    " + Row(co, r) + (r < 5 ? "," : " };"));
            W("// HLSL RDF_TierLand");
            for (int r = 0; r < 6; r++) W("    " + Row(cl, r) + (r < 5 ? "," : " };"));
            string path = Environment.GetEnvironmentVariable("TIER_CAL_OUT");
            if (!string.IsNullOrEmpty(path)) File.WriteAllText(path, o.ToString());
        }
    }
}
