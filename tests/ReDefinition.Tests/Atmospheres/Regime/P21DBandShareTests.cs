using System;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P21D T1 (D-P21D-1): THE DEEP CELLS' SHARE PER |LAT| BAND AGAINST THE WWLLN THUNDER-HOUR SHARES. P2-v4 section 9 (line 528) "each
    // occurs unforced in its sourced regions and frequencies (WP0 +-30 % relative)": |s_model / s_src - 1| <= 0.30 in every band 0-10 ..
    // 60-70 (the 60-70 band at its sourced share, no ceiling: D-P21D-1), on enough UTs 2 h apart for >= 100 effective cells (N / MuOffspring)
    // at the 60-70 band's SOURCED share.
    // TEST DATA ONLY (licence, D-P21D-1): the WWLLN Global Thunder Hour Climatology (K. Virts, UAH; wwlln.net/climate/th_clim, monthly files
    // 2023 + 2024, area-weighted |lat| band shares, hemispheres folded; P21D-DESIGN.md 1.3, reproduced independently in P21D-DESIGN-CHECK
    // section 2), "available for research (i.e., non-commercial) use". The authors wish to thank the World Wide Lightning Location Network
    // (http://wwlln.net), a collaboration among over 50 universities and institutions, for providing the lightning data used in this paper.
    // These numbers never enter shipped code or configuration.
    // NAMED BIASES of the identification "thunder-hour share = alive-storm share" (P21D-DESIGN 1.2, P21D-DESIGN-CHECK section 2):
    // (1) footprint x duration per storm assumed independent of latitude (large mid-latitude land MCS over-weight the extratropics);
    // (2) SATURATION: a thunder hour is any grid box within 15 km of a stroke in that hour, so several storms within 15 km in one hour
    // count once; this under-counts dense tropical clusters and biases the target's 0-10 share LOW (toward the extratropics); part of
    // a model/target ratio above 1 at 0-10 can be this under-count. Neither is corrected; the bar is not changed by them.
    // KNOWN-RED (owner D-P21D-6): the bar is missed by round 1 (cause: Kerbin's mean column, P21D-REPORT.md); follow-up package P21D-2.
    [TestClass]
    public class P21DBandShareTests
    {
        // MAM+SON (the equinox form for Kerbin, obliquity 0): the target; MAM and SON alone: the target's uncertainty (reported, never a bar)
        internal static readonly double[] WwllnMamSon = { 0.454, 0.231, 0.154, 0.115, 0.037, 0.0067, 0.0011, 0.0, 0.0 };
        internal static readonly double[] WwllnMam = { 0.4993, 0.1758, 0.1486, 0.1254, 0.0416, 0.0080, 0.0013, 0.0, 0.0 };
        internal static readonly double[] WwllnSon = { 0.4104, 0.2854, 0.1601, 0.1049, 0.0328, 0.0055, 0.0009, 0.0, 0.0 };
        internal const int BarBands = 7;
        internal const double BarRel = 0.30, MinEffective = 100.0, SpacingS = 7200.0;

        internal sealed class Result
        {
            internal int Uts;
            internal long[] Band = new long[9];
            internal long Total;
            internal int MinAlive = int.MaxValue, MaxAlive, Overflow;
            internal double[][] PerUt;
            // candidates per band with 0 < D < 1 / Quantum and with D > 0 (the quantum floor, P21D-DESIGN-CHECK F6)
            internal long[] Floor = new long[9], Positive = new long[9];
            // the sampled candidates' summed drive D and quantised drive q per band (equal-area samples: the band's share of the expected
            // cell count without and with the quantum floor)
            internal double[] SumD = new double[9], SumQ = new double[9];
            internal long Evaluated, Skipped;
        }

        // the UT count for >= MinEffective effective cells at the 60-70 band's sourced share, at the sourced mean count (1 050 Earth, scaled)
        internal static int UtsNeeded(WeatherCellList cl)
        {
            double perUt = cl.SourcedCount(WeatherCellList.GlobalCellsMeanE) * WwllnMamSon[6];
            return (int)Math.Ceiling(MinEffective * WeatherCellList.MuOffspring / perUt);
        }

        internal static Result Count(Skel s0, int n, bool floorRow)
        {
            var res = new Result { Uts = n, PerUt = new double[n][] };
            var sk = new Skel(s0.Body);
            var cl = new WeatherCellList(sk);
            double base0 = Math.Floor(1e7 / RateClasses.LatticeSeconds) * RateClasses.LatticeSeconds;
            var rng = new Random(4711);
            for (int u = 0; u < n; u++)
            {
                double ut = base0 + u * SpacingS;
                SkeletonSnapshot snap = sk.At(ut);
                cl.At(ut, snap);
                var per = new double[9];
                int alive = 0;
                for (int i = 0; i < cl.Count; i++)
                {
                    WeatherCell c = cl.Cells[i];
                    if (c.Kind != WeatherCellKind.DeepCell) continue;
                    int b = Math.Min(8, (int)Math.Floor(Math.Abs(c.LatRad) * 180.0 / Math.PI / 10.0));
                    res.Band[b]++;
                    per[b]++;
                    alive++;
                }
                res.PerUt[u] = per;
                res.Total += alive;
                res.MinAlive = Math.Min(res.MinAlive, alive);
                res.MaxAlive = Math.Max(res.MaxAlive, alive);
                res.Overflow += cl.Overflow;
                if (floorRow && u < 48)
                {
                    for (int k = 0; k < 400; k++)
                    {
                        double lat = Math.Asin(2.0 * rng.NextDouble() - 1.0), lon = Math.PI * (2.0 * rng.NextDouble() - 1.0);
                        double d = cl.Drive(snap, lat, lon);
                        int b = Math.Min(8, (int)Math.Floor(Math.Abs(lat) * 180.0 / Math.PI / 10.0));
                        if (d > 0.0) res.Positive[b]++;
                        if (d > 0.0 && d < 1.0 / WeatherCellList.Quantum) res.Floor[b]++;
                        res.SumD[b] += d;
                        res.SumQ[b] += Math.Floor(d * WeatherCellList.Quantum) / WeatherCellList.Quantum;
                    }
                }
                cl.Forget(ut + 1.0);
            }
            res.Evaluated = cl.DrivesEvaluated;
            res.Skipped = cl.DrivesSkipped;
            return res;
        }

        private static string F(double v, string f = "0.0000") { return v.ToString(f, CultureInfo.InvariantCulture); }

        // the 5-95 % interval of a band's share by a block bootstrap over UTs (blocks of 12 UTs = 24 h; skeleton regimes persist for days)
        internal static void Interval(Result r, int band, out double lo, out double hi)
        {
            const int block = 12, reps = 400;
            int nb = Math.Max(1, r.Uts / block);
            var rng = new Random(99);
            var s = new double[reps];
            for (int k = 0; k < reps; k++)
            {
                double num = 0.0, den = 0.0;
                for (int j = 0; j < nb; j++)
                {
                    int b0 = rng.Next(nb) * block;
                    for (int u = b0; u < Math.Min(r.Uts, b0 + block); u++)
                    {
                        num += r.PerUt[u][band];
                        den += r.PerUt[u].Sum();
                    }
                }
                s[k] = den > 0.0 ? num / den : 0.0;
            }
            Array.Sort(s);
            lo = s[(int)(0.05 * reps)];
            hi = s[(int)(0.95 * reps) - 1];
        }

        internal static string Report(Result r, double seconds)
        {
            var sb = new StringBuilder();
            sb.AppendLine("P21D band shares: " + r.Uts + " UTs " + F(SpacingS, "0") + " s apart, " + F(seconds, "0") + " s; alive deep cells min " + r.MinAlive + ", mean "
                          + F((double)r.Total / r.Uts, "0") + ", max " + r.MaxAlive + "; overflow " + r.Overflow + "; drives evaluated " + r.Evaluated + ", skipped " + r.Skipped);
            sb.AppendLine("band   | cells  | eff (N/8) | share   | 5-95 % (block bootstrap) | WWLLN MAM+SON | ratio  | MAM .. SON (target uncertainty) | floor 0<D<1/1024 of D>0");
            for (int b = 0; b < 9; b++)
            {
                double share = r.Total > 0 ? (double)r.Band[b] / r.Total : 0.0, lo, hi;
                Interval(r, b, out lo, out hi);
                double src = WwllnMamSon[b];
                sb.AppendLine((10 * b) + "-" + (10 * b + 10) + " | " + r.Band[b] + " | " + F(r.Band[b] / WeatherCellList.MuOffspring, "0.0") + " | " + F(share) + " | "
                              + F(lo) + " .. " + F(hi) + " | " + F(src) + " | " + (src > 0.0 ? F(share / src, "0.000") : "-") + " | " + F(WwllnMam[b]) + " .. "
                              + F(WwllnSon[b]) + " | " + r.Floor[b] + " / " + r.Positive[b]);
            }
            double sd = r.SumD.Sum(), sq = r.SumQ.Sum();
            if (sd > 0.0)
                sb.AppendLine("candidate drive share per band (48 UTs x 400 equal-area samples), sum D / sum q (quantum floor): "
                              + string.Join("; ", Enumerable.Range(0, 9).Select(b => (10 * b) + "-" + (10 * b + 10) + " " + F(r.SumD[b] / sd) + " / " + F(r.SumQ[b] / sq))));
            return sb.ToString();
        }

        // T1: the bar (D-P21D-1), on UtsNeeded UTs (>= 100 effective cells at the 60-70 band's sourced share)
        [TestMethod]
        public void TheDeepCellSharePerBandMatchesTheThunderHourShare()
        {
            Skel s0 = P19RdfTests.Kerbin();
            int n = UtsNeeded(new WeatherCellList(new Skel(s0.Body)));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Result r = Count(s0, n, false);
            Console.WriteLine(Report(r, sw.Elapsed.TotalSeconds));
            Assert.AreEqual(0, r.Overflow, "no overflow");
            for (int b = 0; b < BarBands; b++)
            {
                double share = (double)r.Band[b] / r.Total;
                Assert.IsTrue(Math.Abs(share / WwllnMamSon[b] - 1.0) <= BarRel, "band " + (10 * b) + "-" + (10 * b + 10) + ": share " + F(share) + " vs WWLLN " + F(WwllnMamSon[b]));
            }
        }
    }
}
