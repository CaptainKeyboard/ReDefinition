using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.SkeletonTests
{
    // GEN-1 ITEM 1 (GENERATOR-DESIGN 5.1 REV 5, owner D-GF-64): the warm-conveyor masks, the conserving renormalisations, the balance with the
    // masked weight and the line trough on the band, on Kerbin's skeleton at three key UTs.
    [TestClass]
    public class Gen1FrontsTests
    {
        private static readonly double[] Days = { 0.0, 2.0, 5.0 };

        private static double KeyUt(Skeleton s, double day)
        {
            double k = s.Body.Lattice.KeyframeSeconds;
            return Math.Floor(1e7 / k) * k + Math.Round(day * 21600.0 / k) * k;
        }

        // the subtropical renormalisation keeps every meridional cell's weighted sub integral on Balance's own points (the Galerkin form)
        [TestMethod]
        public void TheSubtropicalRenormalisationConservesEachCell()
        {
            Skeleton s = P19RdfTests.Kerbin();
            int n = SkeletonLayout.BalancePoints, nc = SkeletonLayout.BalanceCells;
            double golden = Math.PI * (3.0 - Math.Sqrt(5.0));
            foreach (double day in Days)
            {
                SkeletonSnapshot snap = s.At(KeyUt(s, day));
                Assert.IsNotNull(snap.SubR);
                var before = new double[nc];
                var after = new double[nc];
                var removed = new double[nc];
                var phi = new double[nc];
                double msMax = 0.0;
                for (int i = 0; i < n; i++)
                {
                    double lat = Math.Asin(1.0 - (2.0 * i + 1.0) / n), lon = golden * i;
                    lon -= 2.0 * Math.PI * Math.Floor((lon + Math.PI) / (2.0 * Math.PI));
                    double belt, sub;
                    Belts.At(s.Body, lat, lon, snap.Ut, out belt, out sub);
                    double ms = s.ExtratropicalMask(snap, lat, lon);
                    s.CellWeights(lat, snap.DeclinationLag, out phi[0], out phi[1], out phi[2], out phi[3]);
                    // rev 7b: the mask acts only in the extratropical cells (x X = c0 + c3)
                    if (phi[0] + phi[3] == 0.0) Assert.AreEqual(0.0, ms, "no warm-conveyor mask inside a Hadley cell");
                    msMax = Math.Max(msMax, ms);
                    double r = 0.0;
                    for (int j = 0; j < nc; j++) r += phi[j] * snap.SubR[j];
                    for (int j = 0; j < nc; j++)
                    {
                        before[j] += phi[j] * sub;
                        after[j] += phi[j] * sub * (1.0 - ms) * (1.0 + r);
                        removed[j] += phi[j] * sub * ms;
                    }
                }
                Console.WriteLine("day " + day + ": R_j " + string.Join(" ", snap.SubR.Select(v => v.ToString("0.0000"))) + "; removed share per cell "
                                  + string.Join(" ", Enumerable.Range(0, nc).Select(j => (removed[j] / before[j]).ToString("0.000"))) + "; max M_s " + msMax.ToString("0.000"));
                Assert.IsTrue(msMax > 0.5, "the masks act somewhere");
                for (int j = 0; j < nc; j++) Assert.AreEqual(before[j], after[j], 1e-9 * before[j], "cell " + j + " sub integral");
                foreach (SkeletonSystem y in snap.Systems)
                {
                    Assert.IsTrue(y.RenormR >= 0.0 && !double.IsNaN(y.RenormR) && !double.IsInfinity(y.RenormR), "R_h finite");
                    if (y.Kind != SystemKind.MigratoryHigh) Assert.AreEqual(0.0, y.RenormR, "R_h only for migratory highs");
                }
            }
        }

        // the balance closes every cell at every level (rev 7: Sample subtracts C x weight(w_raw) at every level, the templates' own ascent
        // returned inside them, 5.1 (C)), and the fold guard does not act
        [TestMethod]
        public void TheMaskedBalanceClosesEveryCell()
        {
            Skeleton s = P19RdfTests.Kerbin();
            int n = SkeletonLayout.BalancePoints, nc = SkeletonLayout.BalanceCells;
            double golden = Math.PI * (3.0 - Math.Sqrt(5.0)), wf = s.Body.WFactor;
            var o = new SkeletonSample();
            var phi = new double[nc];
            foreach (double day in Days)
            {
                SkeletonSnapshot snap = s.At(KeyUt(s, day));
                Assert.AreEqual(0, snap.WCompClamped, "fold guard");
                var m = new double[3, nc];
                var mAbs = new double[3, nc];
                for (int i = 0; i < n; i++)
                {
                    double lat = Math.Asin(1.0 - (2.0 * i + 1.0) / n), lon = golden * i;
                    lon -= 2.0 * Math.PI * Math.Floor((lon + Math.PI) / (2.0 * Math.PI));
                    s.Sample(snap, lat, lon, o);
                    s.CellWeights(lat, snap.DeclinationLag, out phi[0], out phi[1], out phi[2], out phi[3]);
                    for (int k = 0; k < 3; k++)
                        for (int j = 0; j < nc; j++)
                        {
                            // rev 7b: the closure leaves the orographic pair out (Skeleton.Balance)
                            m[k, j] += phi[j] * (o.W[k] - Skeleton.OrographicShare(k) * o.WOrographic) / wf;
                            mAbs[k, j] += phi[j] * Math.Abs(o.W[k]) / wf;
                        }
                }
                for (int k = 0; k < 3; k++)
                    for (int j = 0; j < nc; j++)
                        Assert.AreEqual(0.0, m[k, j], 1e-9 * Math.Max(1.0, mAbs[k, j]), "day " + day + " level " + k + " cell " + j);
            }
        }

        // DIAGNOSTIC (Explore): where the fold guard acts over the 240-UT sweep - the unclamped cell coefficients per level and cell, the cell's
        // raw w integral M_j and its descent-weight diagonal D_jj
        [TestMethod, TestCategory("Explore")]
        public void WhereTheFoldGuardActs()
        {
            if (Environment.GetEnvironmentVariable("GEN1_DIAG") != "1") return;
            Skeleton s = P19RdfTests.Kerbin();
            double wf = s.Body.WFactor, bound = s.FoldBound;
            int n = SkeletonLayout.BalancePoints, nc = SkeletonLayout.BalanceCells;
            double golden = Math.PI * (3.0 - Math.Sqrt(5.0));
            var o = new SkeletonSample();
            var phi = new double[nc];
            string only = Environment.GetEnvironmentVariable("GEN1_DIAG_UT");
            foreach (double ut in P19RdfTests.KeyUts(240, 18))
            {
                if (!string.IsNullOrEmpty(only) && ut != double.Parse(only, System.Globalization.CultureInfo.InvariantCulture)) continue;
                SkeletonSnapshot snap = s.At(ut);
                if (snap.WCompClamped == 0 && string.IsNullOrEmpty(only)) continue;
                s.Balance(snap, 1e6);
                double[] c = snap.WComp;
                snap.WComp = null;
                var m = new double[3, nc];
                var d = new double[3, nc];
                var mbm = new double[nc];
                var ps = new double[nc];
                for (int i = 0; i < n; i++)
                {
                    double lat = Math.Asin(1.0 - (2.0 * i + 1.0) / n), lon = golden * i;
                    lon -= 2.0 * Math.PI * Math.Floor((lon + Math.PI) / (2.0 * Math.PI));
                    s.Sample(snap, lat, lon, o);
                    s.CellWeights(lat, snap.DeclinationLag, out phi[0], out phi[1], out phi[2], out phi[3]);
                    for (int j = 0; j < nc; j++)
                    {
                        mbm[j] += phi[j] * o.Ms;
                        ps[j] += phi[j];
                        for (int k = 0; k < 3; k++)
                        {
                            m[k, j] += phi[j] * (o.W[k] - Skeleton.OrographicShare(k) * o.WOrographic) / wf;
                            d[k, j] += phi[j] * phi[j] * s.BalanceWeight(o.W[k]);
                        }
                    }
                }
                // level 0 term split per cell (D-GF-70 (2)): M_j of each w part, and the line trough's own Ekman share
                var tm = new double[9, nc];
                DynamicsReferenceTable T = s.Body.Ref;
                for (int i = 0; i < n; i++)
                {
                    double lat = Math.Asin(1.0 - (2.0 * i + 1.0) / n), lon = golden * i;
                    lon -= 2.0 * Math.PI * Math.Floor((lon + Math.PI) / (2.0 * Math.PI));
                    s.Sample(snap, lat, lon, o);
                    s.CellWeights(lat, snap.DeclinationLag, out phi[0], out phi[1], out phi[2], out phi[3]);
                    double lapT = 0.0, gnT = 0.0, sinLat = Math.Sin(lat), cosLat = Math.Cos(lat);
                    foreach (CycloneTemplate t in snap.Templates)
                    {
                        double p, de, dn, lp;
                        if (!CycloneTemplates.Pressure(t, sinLat, cosLat, lon, 0.0, out p, out de, out dn, out lp, true)) continue;
                        lapT += lp;
                        gnT += dn;
                    }
                    double fE = TropicalCyclones.CoriolisE(T, lat);
                    double fCap = 2.0 * T.OmegaE * Math.Sin(T.CoriolisCapDeg * Math.PI / 180.0);
                    double af = Math.Max(Math.Abs(fE), fCap);
                    double ek = Math.Sqrt(T.EkmanViscosityE / (2.0 * af));
                    double dfdy = Math.Abs(fE) > fCap ? 2.0 * T.OmegaE * cosLat * (lat < 0.0 ? -1.0 : 1.0) / (s.Body.RadiusM * s.Body.Sh) : 0.0;
                    double wEkT = ek * ((lapT / (s.Body.Sh * s.Body.Sh) - 1.5 / af * dfdy * gnT / s.Body.Sh) / (T.AirDensityE * af));
                    // the orographic term with the level-1 wind WITHOUT the line trough's balanced part (Sample's formulas)
                    double geT = 0.0, gnT2 = 0.0;
                    foreach (CycloneTemplate t in snap.Templates)
                    {
                        double p, de, dn, lp;
                        if (!CycloneTemplates.Pressure(t, sinLat, cosLat, lon, 0.0, out p, out de, out dn, out lp, true)) continue;
                        geT += de;
                        gnT2 += dn;
                    }
                    double ue0, vn0, ue1, vn1;
                    Bal(s, lat, o.ScratchE[1], o.ScratchN[1], out ue0, out vn0);
                    Bal(s, lat, o.ScratchE[1] - T.CycloneLevelAmp(1) * geT, o.ScratchN[1] - T.CycloneLevelAmp(1) * gnT2, out ue1, out vn1);
                    double oroNoT = Oro(s, lat, lon, o.WindE[1] - ue0 + ue1, o.WindN[1] - vn0 + vn1);
                    double[] parts = { o.WFrontal[0] / wf, o.WBelts[0] / wf, o.WHighs[0] / wf, o.WTc[0] / wf, o.WMcs[0] / wf, o.WEkman / wf, wEkT, o.WOrographic / wf, oroNoT / wf };
                    for (int j = 0; j < nc; j++)
                        for (int q = 0; q < 9; q++) tm[q, j] += phi[j] * parts[q];
                }
                snap.WComp = c;
                var line = new System.Text.StringBuilder("ut " + ut + ":");
                line.Append(" level-0 M_j per cell (front / belts / highs / tc / mcs / ekman (of it trough) / oro / oro without the trough's wind): "
                            + string.Join(" | ", Enumerable.Range(0, nc).Select(j => string.Join(" ", Enumerable.Range(0, 9).Select(q => tm[q, j].ToString("0.000"))))));
                for (int k = 0; k < 3; k++)
                    for (int j = 0; j < nc; j++)
                        if (c[k * nc + j] < -0.99 * bound)
                            line.Append(" [level " + k + " cell " + j + ": c " + (c[k * nc + j] / wf).ToString("0.00000") + " m/s ref, M_j " + m[k, j].ToString("0.000")
                                        + ", D_jj " + d[k, j].ToString("0.0") + ", mean M_s " + (mbm[j] / ps[j]).ToString("0.000") + "]");
                Console.WriteLine(line);
            }
        }

        // the balanced wind (body m/s) of a level-1 body pressure gradient (Skeleton.Sample, k = 1)
        private static void Bal(Skeleton s, double lat, double ge, double gn, out double east, out double north)
        {
            DynamicsReferenceTable T = s.Body.Ref;
            double fCap = 2.0 * T.OmegaE * Math.Sin(T.CoriolisCapDeg * Math.PI / 180.0), f0 = 2.0 * T.OmegaE * Math.Sin(lat);
            double fe = f0 / (f0 * f0 + fCap * fCap), vsat = T.SaturationJetFactor * T.JetSpeedE;
            double gE = ge / s.Body.Sh, gN = gn / s.Body.Sh;
            double ug = -gN / T.AirDensityE * fe, vg = gE / T.AirDensityE * fe, vgm = Math.Sqrt(ug * ug + vg * vg);
            if (vgm > 1e-9)
            {
                double sc = vsat * Math.Tanh(vgm / vsat) / vgm;
                ug *= sc;
                vg *= sc;
            }
            east = s.Body.BodySpeed(ug);
            north = s.Body.BodySpeed(vg);
        }

        // the orographic lift (body m/s) at the BL top for a level-1 wind (Skeleton.Sample)
        private static double Oro(Skeleton s, double lat, double lon, double u, double v)
        {
            SkeletonBody b = s.Body;
            if (b.HEff == null) return 0.0;
            double h0 = b.HEffAt(lat, lon);
            if (!(h0 > 0.0)) return 0.0;
            double dM = b.SkeletonTexelM, a = b.RadiusM;
            double dLon = dM / (a * Math.Max(Math.Cos(lat), 1e-6)), dLat = dM / a;
            double dhdx = (b.HEffAt(lat, lon + dLon) - b.HEffAt(lat, lon - dLon)) / (2.0 * dM);
            double dhdy = (b.HEffAt(lat + dLat, lon) - b.HEffAt(lat - dLat, lon)) / (2.0 * dM);
            double uE = Math.Sqrt(u * u + v * v) * b.Sh / b.St;
            double fr = uE / (b.Ref.BruntE * h0 * b.Sv);
            double ramp = Math.Min(1.0, h0 / (Math.Sqrt(dhdx * dhdx + dhdy * dhdy) * dM));
            return ramp * Math.Min(1.0, fr) * (u * dhdx + v * dhdy);
        }

        // the line trough's gradient and Laplacian equal central differences of its pressure (frame, metres)
        [TestMethod]
        public void TheLineTroughDerivativesMatchFiniteDifferences()
        {
            Skeleton s = P19RdfTests.Kerbin();
            SkeletonSnapshot snap = s.At(KeyUt(s, 2.0));
            CycloneTemplate t = snap.Templates.Where(q => q.Valid && !q.HeadOnly && q.W > 0.5).OrderByDescending(q => q.Lc).First();
            const double amp = -100.0;
            int checkedPts = 0;
            double worstG = 0.0, worstL = 0.0;
            for (int ia = 0; ia <= 20; ia++)
                for (int jn = -10; jn <= 10; jn++)
                {
                    double along = -0.04 * t.Lc + 1.03 * t.Lc * ia / 20.0, nn = 0.2 * t.Wc * jn;
                    double nRaw = nn + t.Kappa * along * along;
                    double x = -along * t.SinTc + nRaw * t.CosTc, y = -along * t.CosTc - nRaw * t.SinTc;
                    double p = 0, gx = 0, gy = 0, lap = 0;
                    CycloneTemplates.LineTrough(t, x, y, amp, ref p, ref gx, ref gy, ref lap);
                    double h = 1e-3 * t.Wc;
                    Func<double, double, double> P = (xx, yy) =>
                    {
                        double pp = 0, a = 0, b = 0, c = 0;
                        CycloneTemplates.LineTrough(t, xx, yy, amp, ref pp, ref a, ref b, ref c);
                        return pp;
                    };
                    double fx = (P(x + h, y) - P(x - h, y)) / (2.0 * h), fy = (P(x, y + h) - P(x, y - h)) / (2.0 * h);
                    double fl = (P(x + h, y) + P(x - h, y) + P(x, y + h) + P(x, y - h) - 4.0 * P(x, y)) / (h * h);
                    double gs = Math.Abs(amp) / t.Wc, ls = Math.Abs(amp) / (t.Wc * t.Wc);
                    worstG = Math.Max(worstG, Math.Max(Math.Abs(fx - gx), Math.Abs(fy - gy)) / gs);
                    worstL = Math.Max(worstL, Math.Abs(fl - lap) / ls);
                    checkedPts++;
                }
            Console.WriteLine(checkedPts + " points: gradient error max " + worstG.ToString("0.0e+0") + " of A / Wc, Laplacian error max " + worstL.ToString("0.0e+0") + " of A / Wc^2");
            Assert.IsTrue(worstG < 1e-4, "gradient");
            Assert.IsTrue(worstL < 1e-2, "Laplacian");
        }

        // GENERATOR-DESIGN 5.1 (C), rev 7: each template's own mid / high ascent returns inside it. Independent sphere quadrature (160 radii x
        // 720 azimuths about T, area element R sin(rho / R)) of ONE template's evaluated w at the mid / high level (max-combined slabs at
        // WFrontE / WBandE + the envelope core) against its compensation CompMid / CompHigh x CompShape. The per-part integral counts
        // overlapping slabs twice, so the evaluated ascent is at most the returned descent; the difference goes to the cell-wide balance.
        // Measured 0.87-1.01 (3 keys); q < 1 because SetCompensation SUMS the parts while Sample MAX-combines overlapping slabs (up to 13 %
        // over-return per template, returned through the cell-wide balance). Bar [0.85, 1.02]: the measured floor less a margin.
        [TestMethod]
        public void TheTemplatesOwnAscentReturnsInsideIt()
        {
            Skeleton s = P19RdfTests.Kerbin();
            DynamicsReferenceTable T = s.Body.Ref;
            double zL = T.WHeightRefM(0) / T.TroposphereE, zM = T.WHeightRefM(1) / T.TroposphereE, zH = T.WHeightRefM(2) / T.TroposphereE;
            double R = s.Body.RadiusM;
            int checkedT = 0;
            foreach (double day in Days)
            {
                SkeletonSnapshot snap = s.At(KeyUt(s, day));
                foreach (CycloneTemplate t in snap.Templates)
                {
                    if (!t.Valid || !(t.CompMid > 0.0 || t.CompHigh > 0.0)) continue;
                    const int nr = 160, na = 720;
                    double top = Math.Min(4.0 * t.L, Math.PI * R), dr = top / nr, da = 2.0 * Math.PI / na;
                    var asc = new double[2];
                    var ret = new double[2];
                    for (int ir = 0; ir < nr; ir++)
                    {
                        double rho = (ir + 0.5) * dr, wA = dr * da * R * Math.Sin(rho / R);
                        for (int ia = 0; ia < na; ia++)
                        {
                            double th = (ia + 0.5) * da, x = rho * Math.Sin(th), y = rho * Math.Cos(th);
                            double lat, lon;
                            CycloneTemplates.FrameToLatLon(t, x, y, out lat, out lon);
                            var to = new TemplateOutput();
                            to.Clear(0.0);
                            CycloneTemplates.Evaluate(t, Math.Sin(lat), Math.Cos(lat), lat, lon, zL, zM, zH, false, ref to);
                            asc[0] += wA * (Math.Max(T.WFrontE * to.AscentMid, T.WBandE * to.BandMid) + T.WFrontE * to.EnvMid);
                            asc[1] += wA * (Math.Max(T.WFrontE * to.AscentHigh, T.WBandE * to.BandHigh) + T.WFrontE * to.EnvHigh);
                            ret[0] += wA * to.CompMid;
                            ret[1] += wA * to.CompHigh;
                        }
                    }
                    for (int k = 0; k < 2; k++)
                    {
                        if (!(ret[k] > 0.0)) continue;
                        double q = asc[k] / ret[k];
                        Console.WriteLine("day " + day + " template L " + (t.L / 1000.0).ToString("0") + " km, stage " + t.StageName + ", level " + (k + 1) + ": evaluated ascent / returned "
                                          + q.ToString("0.000"));
                        Assert.IsTrue(q >= 0.85 && q <= 1.02, "the template's own ascent and its return agree (level " + (k + 1) + ")");
                    }
                    checkedT++;
                }
            }
            Assert.IsTrue(checkedT > 0, "templates with a compensation");
        }

        // RECORD (generator audit 2026-12-21 #5, G4): since the 0.6 mask guard left (rev 7, GEN1-ITEM1-REV7 D3) the renormalisations
        // R_h = removed / kept over a migratory high's ellipse and R_j (the cell's Galerkin factor on the subtropical descent) have no bound.
        // A high mostly inside a mask plateau returns its whole descent on its few unmasked points, (1 + R_h) x WHighE. This row records,
        // over the fold guard's 240-UT sweep (P20WiringGuardTests), the per-UT max R_h, max |R_j| and the peak local mid-level descent
        // they allow (WHighE (1 + R_h), WSubE (1 + R_j), m/s ref; Window, weight and (1 - M_s) <= 1) against the D-GF-39 fold bound
        // BalanceAscentE / 1.5. No bar: GENERATOR-DESIGN 5.1 states none after the guard (D-GF-84: a bound is derived, not clamped).
        // Structural asserts only: R_h >= 0 (a ratio of two non-negative sums) and every value finite.
        [TestMethod]
        public void RecordTheRenormalisationFactorsOver240Uts()
        {
            Skeleton s = P19RdfTests.Kerbin();
            DynamicsReferenceTable T = s.Body.Ref;
            double fold = T.BalanceAscentE / 1.5;
            var maxRh = new List<double>();
            var maxRj = new List<double>();
            var worst = new List<Tuple<double, double, double, double>>();
            int highs = 0, highsAbove1 = 0, highsAbove3 = 0;
            foreach (double ut in P19RdfTests.KeyUts(240, 18))
            {
                SkeletonSnapshot snap = s.At(ut);
                double rh = 0.0;
                foreach (SkeletonSystem y in snap.Systems)
                {
                    if (y.Kind != SystemKind.MigratoryHigh) continue;
                    Assert.IsTrue(y.RenormR >= 0.0 && !double.IsInfinity(y.RenormR), "R_h finite and >= 0 at UT " + ut);
                    highs++;
                    if (y.RenormR > 1.0) highsAbove1++;
                    if (y.RenormR > 3.0) highsAbove3++;
                    if (y.RenormR > rh) rh = y.RenormR;
                    worst.Add(Tuple.Create(y.RenormR, ut, y.LatRad * 180.0 / Math.PI, y.Window));
                }
                double rj = 0.0;
                if (snap.SubR != null)
                    foreach (double r in snap.SubR)
                    {
                        Assert.IsFalse(double.IsNaN(r) || double.IsInfinity(r), "R_j finite at UT " + ut);
                        rj = Math.Max(rj, Math.Abs(r));
                    }
                maxRh.Add(rh);
                maxRj.Add(rj);
            }
            Func<List<double>, double, double> q = (l, p) =>
            {
                List<double> o = l.OrderBy(x => x).ToList();
                return o[Math.Min(o.Count - 1, (int)Math.Floor(p * o.Count))];
            };
            Func<double, string> f = x => x.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
            Func<double, string> fw = x => x.ToString("0.00000", System.Globalization.CultureInfo.InvariantCulture);
            Console.WriteLine("RECORD R_h per-UT max over 240 UTs: p50 " + f(q(maxRh, 0.5)) + ", p90 " + f(q(maxRh, 0.9)) + ", p99 " + f(q(maxRh, 0.99)) + ", max "
                              + f(maxRh.Max()) + "; highs " + highs + ", R_h > 1: " + highsAbove1 + ", R_h > 3: " + highsAbove3);
            Console.WriteLine("RECORD |R_j| per-UT max over 240 UTs: p50 " + f(q(maxRj, 0.5)) + ", p90 " + f(q(maxRj, 0.9)) + ", p99 " + f(q(maxRj, 0.99)) + ", max "
                              + f(maxRj.Max()));
            Console.WriteLine("RECORD peak local mid descent: highs WHighE (1 + R_h) = " + fw(T.WHighE * (1.0 + maxRh.Max())) + ", subtropics WSubE (1 + R_j) = "
                              + fw(T.WSubE * (1.0 + maxRj.Max())) + " m/s ref; fold bound " + fw(fold) + "; WHighE " + fw(T.WHighE) + ", WSubE " + fw(T.WSubE));
            foreach (var w in worst.OrderByDescending(x => x.Item1).Take(5))
                Console.WriteLine("RECORD top R_h " + f(w.Item1) + " (masked share " + f(w.Item1 / (1.0 + w.Item1)) + ") at UT " + w.Item2.ToString("0", System.Globalization.CultureInfo.InvariantCulture)
                                  + ", lat " + w.Item3.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " deg, window " + f(w.Item4));
            Assert.AreEqual(240, maxRh.Count);
        }
    }
}
