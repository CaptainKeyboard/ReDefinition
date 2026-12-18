using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using ReDefinition.Tests.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.Modularity
{
    // MOD (D-MOD-1) THE KERBIN BEFORE / AFTER SNAPSHOT OF THE GENERATOR CHAIN. Digests (FNV-1a 64 over the bit patterns) of every output
    // the chain gives on Kerbin with the home raster, s_v 3.5: the skeleton (Skeleton.Sample, all fields), the GPU packs (RdfPack.Body,
    // RdfPack.PackSnapshot), the float twin of the GPU skeleton (PackedSkeleton.Eval), the double and float RDF traces and the regime
    // diagnosis (I1 records unquantised). The golden file tests/data/mod/kerbin-generator-snapshot.txt was written on atmo/s0 0a48c83a
    // BEFORE G1 (MOD_SNAPSHOT_WRITE=1); G1 (tables as instances) and G4 (s_v per body) must leave every digest bit-identical. G2 (the body's
    // A3 column) changes the moisture and regime digests on purpose: their golden lines were rewritten in the G2 commit, the skeleton and
    // pack lines stay the pre-G1 ones.
    [TestClass]
    public class ModSnapshotTests
    {
        private const int Points = 240;

        private sealed class Digest
        {
            private ulong h = 14695981039346656037UL;
            internal int Count;

            internal void Add(double v) { Mix((ulong)BitConverter.DoubleToInt64Bits(v)); }

            internal void Add(float v) { Mix((uint)BitConverter.ToInt32(BitConverter.GetBytes(v), 0)); }

            internal void Add(int v) { Mix((uint)v); }

            private void Mix(ulong x)
            {
                for (int i = 0; i < 8; i++)
                {
                    h ^= (x >> (8 * i)) & 0xFF;
                    h *= 1099511628211UL;
                }
                Count++;
            }

            internal string Text { get { return h.ToString("X16", CultureInfo.InvariantCulture) + " " + Count.ToString(CultureInfo.InvariantCulture); } }
        }

        private static string GoldenPath()
        {
            return Path.Combine(P17I1LayoutTests.RepoRoot(), "tests", "data", "mod", "kerbin-generator-snapshot.txt");
        }

        private static List<double[]> PointsOf(SkeletonSnapshot snap, Random rng)
        {
            var pts = new List<double[]>();
            foreach (SkeletonSystem y in snap.Systems) pts.Add(new[] { y.LatRad + 0.002 * (rng.NextDouble() - 0.5), y.LonRad + 0.002 * (rng.NextDouble() - 0.5) });
            for (int i = 0; i < Points; i++) pts.Add(new[] { Math.Asin(2.0 * rng.NextDouble() - 1.0), Math.PI * (2.0 * rng.NextDouble() - 1.0) });
            return pts;
        }

        private static void AddSample(Digest d, SkeletonSample s)
        {
            foreach (double[] a in new[] { s.WindE, s.WindN, s.W, s.WFrontal, s.WBelts, s.WHighs, s.WTc, s.WMcs, s.WEnvelope })
                foreach (double v in a) d.Add(v);
            foreach (double v in new[] { s.WEkman, s.WOrographic, s.Belt, s.Sub, s.PressurePa, s.TAnomK, s.ColdFront, s.WarmFront, s.DryMid, s.DryHigh, s.Froude, s.ZetaGeoE, s.ZetaTcE })
                d.Add(v);
            d.Add(s.SystemsInReach);
        }

        private static void AddRecord(Digest d, I1Record r)
        {
            foreach (float[] a in new[] { r.Amount, r.BaseM, r.TopM, r.TauE, r.Halves, r.Bytes })
                foreach (float v in a) d.Add(v);
        }

        // name -> "digest count" of the current code
        internal static Dictionary<string, string> Compute()
        {
            Skeleton s = P19RdfTests.Kerbin();
            SkeletonBody b = s.Body;
            var skel = new Digest();
            var pack = new Digest();
            var twin = new Digest();
            float[] bc = RdfPack.Body(b);
            foreach (float v in bc) pack.Add(v);
            var rng = new Random(4711);
            var sample = new SkeletonSample();
            var slot = new float[RdfPackLayout.SlotFloats];
            foreach (double ut in P19RdfTests.KeyUts(4, 41))
            {
                SkeletonSnapshot snap = s.At(ut);
                Array.Clear(slot, 0, slot.Length);
                pack.Add(RdfPack.PackSnapshot(b, snap, slot, 0) ? 1 : 0);
                foreach (float v in slot) pack.Add(v);
                foreach (double[] p in PointsOf(snap, rng))
                {
                    s.Sample(snap, p[0], p[1], sample);
                    AddSample(skel, sample);
                    for (int m = 0; m < 3; m++)
                    {
                        float fe, fn, fw, fz;
                        PackedSkeleton.Eval(slot, 0, bc, b.Ref, (float)p[0], (float)p[1], m, 0f, (la, lo) => (float)b.WaterAt(la, lo),
                            (la, lo) => (float)b.HEffAt(la, lo), out fe, out fn, out fw, out fz);
                        twin.Add(fe);
                        twin.Add(fn);
                        twin.Add(fw);
                        twin.Add(fz);
                    }
                }
            }

            // the RDF and the regime at one key UT, 96 texels x 3 levels (P20's fixture path: SkeletonRdfField, RdfTraceFloat, RegimeTexel)
            var rdfD = new Digest();
            var rdfF = new Digest();
            var reg = new Digest();
            double keyUt = P19RdfTests.KeyUts(1, 2020)[0];
            RdfSchedule sch = RdfSchedule.GridL0(b.St);
            int mt, mh, mc, mm;
            bool of;
            float[] slots = P19RdfTests.PackKeyframe(s, sch, keyUt, out mt, out mh, out mc, out mm, out of);
            var dbl = new SkeletonRdfField(s, sch, keyUt, false);
            dbl.Prepare();
            var flt = new RdfTraceFloat(b, slots, bc, sch, RdfKeyframePlan.LatticeOf(keyUt));
            SkeletonSnapshot ks = s.At(keyUt);
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            var trng = new Random(97);
            const int texels = 96;
            var tex = new int[texels];
            for (int i = 0; i < texels; i++) tex[i] = trng.Next(L0Cube.Count);
            var rh = new double[texels * 3];
            var rhf = new float[texels * 3];
            Parallel.For(0, texels, i =>
            {
                double lat, lon;
                P19RdfTests.Arrival(tex[i], out lat, out lon);
                for (int m = 0; m < 3; m++)
                {
                    rh[i * 3 + m] = RdfTrace.Trace(dbl, sch, b.Sv, b.St, b.RadiusM, lat, lon, m).Rh;
                    float oLat, oLon;
                    int extra;
                    rhf[i * 3 + m] = flt.Trace((float)lat, (float)lon, m, out oLat, out oLon, out extra);
                }
            });
            var sc = new SkeletonSample();
            for (int i = 0; i < texels; i++)
            {
                double lat, lon;
                P19RdfTests.Arrival(tex[i], out lat, out lon);
                for (int m = 0; m < 3; m++)
                {
                    rdfD.Add(rh[i * 3 + m]);
                    rdfF.Add(rhf[i * 3 + m]);
                }
                var r = new I1Record();
                var rain = new RainParts();
                RegimeTexel.Diagnose(s, ks, lat, lon, rh[i * 3], rh[i * 3 + 1], rh[i * 3 + 2], sc, r, lv, rain);
                AddRecord(reg, r);
                foreach (double v in rain.InCloudRate) reg.Add(v);
            }
            return new Dictionary<string, string>
            {
                { "skeleton", skel.Text }, { "pack", pack.Text }, { "float_skeleton", twin.Text }, { "rdf_double", rdfD.Text },
                { "rdf_float", rdfF.Text }, { "regime", reg.Text },
            };
        }

        [TestMethod]
        public void TheKerbinGeneratorChainMatchesItsGoldenSnapshot()
        {
            Dictionary<string, string> now = Compute();
            string path = GoldenPath();
            if (Environment.GetEnvironmentVariable("MOD_SNAPSHOT_WRITE") == "1")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllLines(path, now.Select(kv => kv.Key + " " + kv.Value).ToArray());
                Console.WriteLine("written " + path);
            }
            Assert.IsTrue(File.Exists(path), "golden snapshot missing: " + path);
            var golden = new Dictionary<string, string>();
            foreach (string line in File.ReadAllLines(path))
            {
                if (line.Length == 0 || line[0] == '#') continue;
                int sp = line.IndexOf(' ');
                golden[line.Substring(0, sp)] = line.Substring(sp + 1);
            }
            var diff = new List<string>();
            foreach (var kv in now)
            {
                Console.WriteLine(kv.Key + " " + kv.Value + (golden.ContainsKey(kv.Key) && golden[kv.Key] == kv.Value ? "  (= golden)" : "  (golden " + (golden.ContainsKey(kv.Key) ? golden[kv.Key] : "none") + ")"));
                if (!golden.ContainsKey(kv.Key) || golden[kv.Key] != kv.Value) diff.Add(kv.Key);
            }
            Assert.AreEqual(0, diff.Count, "bit-different outputs: " + string.Join(", ", diff));
        }

        // D-MOD-2 fix 2 diagnosis: a packed snapshot is a pure function of its lattice UT, whatever the skeleton computed before (the p19
        // keyframe-vs-list check relies on it: its slots are rebuilt after other key UTs were traced)
        [TestMethod]
        public void APackedSnapshotDoesNotDependOnTheSkeletonsHistory()
        {
            SkeletonBody b = P19RdfTests.Kerbin().Body;
            double key = Math.Floor(12445600.0 / 150.0) * 150.0;
            var fresh = new Skeleton(b);
            var used = new Skeleton(b);
            foreach (double u in new[] { 10232200.0, 12362800.0, 10232200.0 - 66900.0, key + 600.0 }) used.At(Math.Floor(u / 150.0) * 150.0);
            int differ = 0;
            var s1 = new float[RdfPackLayout.SlotFloats];
            var s2 = new float[RdfPackLayout.SlotFloats];
            for (int k = 0; k <= 446; k += 3)
            {
                double ut = key - k * 150.0;
                RdfPack.PackSnapshot(b, fresh.At(ut), s1, 0);
                RdfPack.PackSnapshot(b, used.At(ut), s2, 0);
                for (int i = 0; i < s1.Length; i++)
                    if (BitConverter.ToInt32(BitConverter.GetBytes(s1[i]), 0) != BitConverter.ToInt32(BitConverter.GetBytes(s2[i]), 0)) { differ++; break; }
            }
            Console.WriteLine("snapshots differing with history: " + differ);
            Assert.AreEqual(0, differ);
        }

        // the p19 scene's history in full: a skeleton that packed the key UT's window, then traced the CPU twin at three key UTs (SkeletonRdfField,
        // shifted TC copies) and packed their windows, packs the key UT's window again: every lattice of it bit-identical to a fresh skeleton's
        [TestMethod]
        public void TheP19HistoryLeavesEveryPackOfTheWindowUnchanged()
        {
            SkeletonBody b = P19RdfTests.Kerbin().Body;
            RdfSchedule sch = RdfSchedule.GridL0(b.St);
            double[] uts = { 12445200.0, 10231800.0, 12362400.0 };
            var fresh = new Skeleton(b);
            var used = new Skeleton(b);
            int[] offs = sch.Offsets();
            var s1 = new float[RdfPackLayout.SlotFloats];
            var s2 = new float[RdfPackLayout.SlotFloats];
            foreach (double u in uts)
            {
                long key = RdfKeyframePlan.LatticeOf(u);
                foreach (int off in offs) RdfPack.PackSnapshot(b, used.At((key - off) * RdfReference.LatticeSeconds), s2, 0);
                var field = new SkeletonRdfField(used, sch, u, false);
                field.Prepare();
                var rng = new Random(19);
                var cells = new int[512];
                for (int i = 0; i < cells.Length; i++) cells[i] = rng.Next(L0Cube.Count);
                // in parallel, as the scene's CPU twin runs
                Parallel.For(0, cells.Length, i =>
                {
                    double lat, lon;
                    P19RdfTests.Arrival(cells[i], out lat, out lon);
                    for (int m = 0; m < 3; m++) RdfTrace.Trace(field, sch, b.Sv, b.St, b.RadiusM, lat, lon, m);
                });
            }
            long k0 = RdfKeyframePlan.LatticeOf(uts[0]);
            int differ = 0;
            foreach (int off in offs)
            {
                double ut = (k0 - off) * RdfReference.LatticeSeconds;
                RdfPack.PackSnapshot(b, fresh.At(ut), s1, 0);
                RdfPack.PackSnapshot(b, used.At(ut), s2, 0);
                for (int i = 0; i < s1.Length; i++)
                    if (BitConverter.ToInt32(BitConverter.GetBytes(s1[i]), 0) != BitConverter.ToInt32(BitConverter.GetBytes(s2[i]), 0))
                    {
                        if (differ < 5) Console.WriteLine("lattice offset " + off + ": float " + i + " fresh " + s1[i].ToString("R") + " used " + s2[i].ToString("R"));
                        differ++;
                        break;
                    }
            }
            Console.WriteLine("window lattices " + offs.Length + ", differing after the p19 history: " + differ);
            Assert.AreEqual(0, differ);
        }

        // ================================================================ the per-band table (G2 before / after)

        // |latitude| bands (deg)
        internal static readonly double[] BandEdges = { 0.0, 10.0, 20.0, 30.0, 45.0, 60.0, 90.0 };

        // The Kerbin per-band means over 2 key UTs x n random texels: total cover, the three GOCCP class covers, RH low / mid / high (double
        // RDF), precipitation (mm/h), T surface (deg C). Printed; asserted only finite. The numbers go to MOD-REPORT (G2).
        internal static string BandTable(Skeleton s, int perKey, out double[,] table)
        {
            SkeletonBody b = s.Body;
            RdfSchedule sch = RdfSchedule.GridL0(b.St);
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            int nb = BandEdges.Length - 1;
            const int cols = 9;
            table = new double[nb, cols + 1];
            var rng = new Random(2026);
            foreach (double keyUt in P19RdfTests.KeyUts(2, 1214))
            {
                var dbl = new SkeletonRdfField(s, sch, keyUt, false);
                dbl.Prepare();
                SkeletonSnapshot snap = s.At(keyUt);
                var tex = new int[perKey];
                for (int i = 0; i < perKey; i++) tex[i] = rng.Next(L0Cube.Count);
                var rows = new double[perKey][];
                Parallel.For(0, perKey, i =>
                {
                    double lat, lon;
                    P19RdfTests.Arrival(tex[i], out lat, out lon);
                    var rh = new double[3];
                    for (int m = 0; m < 3; m++) rh[m] = RdfTrace.Trace(dbl, sch, b.Sv, b.St, b.RadiusM, lat, lon, m).Rh;
                    var r = new I1Record();
                    RegimeTexel.Diagnose(s, snap, lat, lon, rh[0], rh[1], rh[2], new SkeletonSample(), r, lv);
                    rows[i] = new[]
                    {
                        Math.Abs(lat) * 180.0 / Math.PI, r["total_cover"], RegimeTests.P20RegimeTests.ClassCover(r, 0, b.Sv, lv),
                        RegimeTests.P20RegimeTests.ClassCover(r, 1, b.Sv, lv), RegimeTests.P20RegimeTests.ClassCover(r, 2, b.Sv, lv), rh[0], rh[1], rh[2],
                        r["precip_rate"], r["t_surface"],
                    };
                });
                foreach (double[] row in rows)
                {
                    int k = 0;
                    while (k < nb - 1 && row[0] >= BandEdges[k + 1]) k++;
                    for (int c = 0; c < cols; c++) table[k, c] += row[c + 1];
                    table[k, cols] += 1.0;
                }
            }
            var lines = new List<string> { "|lat| band | n | total cover | low | mid | high | RH low | RH mid | RH high | precip mm/h | T surface C |" };
            for (int k = 0; k < nb; k++)
            {
                double n = table[k, cols];
                var cells = new List<string> { BandEdges[k].ToString("0", CultureInfo.InvariantCulture) + "-" + BandEdges[k + 1].ToString("0", CultureInfo.InvariantCulture), n.ToString("0", CultureInfo.InvariantCulture) };
                for (int c = 0; c < cols; c++)
                {
                    table[k, c] /= Math.Max(1.0, n);
                    cells.Add(table[k, c].ToString(c == 8 ? "0.0" : "0.000", CultureInfo.InvariantCulture));
                }
                lines.Add("| " + string.Join(" | ", cells) + " |");
            }
            return string.Join(Environment.NewLine, lines);
        }

        [TestMethod]
        public void TheKerbinPerBandTableIsReported()
        {
            double[,] t;
            string text = BandTable(P19RdfTests.Kerbin(), 1500, out t);
            Console.WriteLine(text);
            foreach (double v in t) Assert.IsFalse(double.IsNaN(v) || double.IsInfinity(v));
        }
    }
}
