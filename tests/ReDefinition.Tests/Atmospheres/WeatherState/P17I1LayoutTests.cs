using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.WeatherState
{
    // S0 P17 GRID AND I1 LAYOUT (S0-PLAN P17 "Out: cubed sphere L0 256^2/face; I1 grid-L0 record (P2 6)"; Done "area ratio 1.41"): the L0
    // cube's texel areas, the 118-byte record of P2-v4 6 with its formats, its GPU stride, and the HLSL layout's offsets against the CPU's.
    [TestClass]
    public class P17I1LayoutTests
    {
        internal static string RepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "ReDefinition.sln"))) dir = Path.GetDirectoryName(dir);
            Assert.IsNotNull(dir, "repository root");
            return dir;
        }

        // DONE CRITERION "area ratio 1.41" (P2-v4 6 I1 "area ratio max/min 1.41"): the largest over the smallest texel solid angle of the
        // 256^2 face (the same on all six faces), and the faces' sum 4 pi.
        [TestMethod]
        public void TheL0CubesAreaRatioIs141()
        {
            double[] w = L0Cube.FaceSolidAngles();
            double max = 0.0, min = double.MaxValue, sum = 0.0;
            foreach (double a in w)
            {
                max = Math.Max(max, a);
                min = Math.Min(min, a);
                sum += a;
            }
            double ratio = max / min;
            Console.WriteLine("L0 " + L0Cube.N + "^2 per face: texel solid angle max " + max.ToString("E6", CultureInfo.InvariantCulture) + " sr, min " +
                              min.ToString("E6", CultureInfo.InvariantCulture) + " sr, ratio " + ratio.ToString("0.0000", CultureInfo.InvariantCulture) +
                              "; 6 faces sum " + (6.0 * sum).ToString("R", CultureInfo.InvariantCulture) + " (4 pi " + (4.0 * Math.PI).ToString("R", CultureInfo.InvariantCulture) + ")");
            // GPF-1 item 1 (D-GF-11, D-GF-33): grid L0 512 per face (was 256)
            Assert.AreEqual(512, L0Cube.N);
            Assert.AreEqual(1.41, Math.Round(ratio, 2), "area ratio max / min");
            Assert.AreEqual(4.0 * Math.PI, 6.0 * sum, 1e-9, "the faces cover the sphere once");
            // texel size on the home body (R 600 km): the equal-angle step pi/2 / 512 at a face's centre line (D-GF-11's "1.84 km") and the
            // area mean sqrt(4 pi / count) R
            double stepKm = Math.PI / 2.0 / L0Cube.N * 600.0, meanKm = Math.Sqrt(4.0 * Math.PI / L0Cube.Count) * 600.0;
            Console.WriteLine("texel on Kerbin: equal-angle step " + stepKm.ToString("0.00", CultureInfo.InvariantCulture) + " km, area mean " +
                              meanKm.ToString("0.00", CultureInfo.InvariantCulture) + " km");
            Assert.AreEqual(1.8, Math.Round(stepKm, 1), "D-GF-11 grid L0 1.84 km on Kerbin");
        }

        // The record: 118 bytes (P2-v4 6 "118 B, recounted"), every byte owned by exactly one field, the GPU stride 120 (whole words), the
        // keyframe 1 572 864 x 120 B (4 x the plan's 46-48 MB at grid L0 256), and every Half on a 2-byte boundary.
        [TestMethod]
        public void TheRecordHas118BytesEachOwnedOnce()
        {
            var owner = new string[I1Layout.RecordBytes];
            foreach (KeyValuePair<string, I1Layout.Field> kv in I1Layout.Fields)
            {
                int size = kv.Value.Format == I1Layout.Format.Half ? 2 : 1;
                if (size == 2) Assert.AreEqual(0, kv.Value.Offset % 2, kv.Key + " on a 2-byte boundary");
                for (int b = 0; b < size; b++)
                {
                    int at = kv.Value.Offset + b;
                    Assert.IsTrue(at < I1Layout.RecordBytes, kv.Key + " inside the record");
                    Assert.IsNull(owner[at], "byte " + at + " of " + kv.Key + " already " + owner[at]);
                    owner[at] = kv.Key;
                }
            }
            for (int b = 0; b < owner.Length; b++) Assert.IsNotNull(owner[b], "byte " + b + " unused");
            Assert.AreEqual(118, I1Layout.RecordBytes);
            Assert.AreEqual(0, I1Layout.StrideBytes % 4);
            Assert.IsTrue(I1Layout.StrideBytes >= I1Layout.RecordBytes && I1Layout.StrideBytes - I1Layout.RecordBytes < 4);
            double mb = I1Layout.KeyframeBytes() / 1e6;
            Console.WriteLine("record " + I1Layout.RecordBytes + " B, stride " + I1Layout.StrideBytes + " B, keyframe " + mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB");
            // GPF-1 item 1: 1 572 864 texels x 120 B (the plan's 46-48 MB at 256, x4 at 512; the game keeps only the packed state, D-GF-33)
            Assert.IsTrue(mb >= 4 * 46.0 && mb <= 4 * 48.0, "keyframe " + mb + " MB");
            // P2-v4 6's field counts: 10 genera x (amount, base, top, tau); 8 wind halves; 3 w; 2 u_p; 4 thermodynamic; 3 RH; 3 fractions
            int genus = 0;
            foreach (string k in I1Layout.Fields.Keys)
                if (k.StartsWith("amount_") || k.StartsWith("base_") || k.StartsWith("top_") || k.StartsWith("tau_")) genus++;
            Assert.AreEqual(40, genus);
            Assert.AreEqual(43 * 2 + 32, I1Layout.RecordBytes);
        }

        // Pack -> unpack keeps every field within its format's step (Half: 2^-11 relative; UNorm8 / SNorm8: half a step; tau_E: half a log
        // step, 1.7 %).
        [TestMethod]
        public void PackUnpackKeepsEveryFieldWithinItsFormat()
        {
            var rnd = new Random(1701);
            var bytes = new byte[I1Layout.StrideBytes * 2];
            for (int n = 0; n < 500; n++)
            {
                var r = new I1Record();
                for (int g = 0; g < I1Layout.Genera; g++)
                {
                    r.Amount[g] = (float)rnd.NextDouble();
                    r.BaseM[g] = (float)(rnd.NextDouble() * 4000.0);
                    r.TopM[g] = r.BaseM[g] + (float)(rnd.NextDouble() * 2000.0);
                    r.TauE[g] = rnd.Next(5) == 0 ? 0f : (float)Math.Exp(Math.Log(0.1) + rnd.NextDouble() * Math.Log(4000.0));
                }
                for (int i = 0; i < r.Halves.Length; i++) r.Halves[i] = (float)((rnd.NextDouble() - 0.5) * 2000.0);
                for (int i = 0; i < r.Bytes.Length; i++) r.Bytes[i] = I1Layout.ByteScalars[i] == "cell_regime" ? (float)(rnd.NextDouble() * 2.0 - 1.0) : (float)rnd.NextDouble();
                int at = (n % 2) * I1Layout.StrideBytes;
                I1Layout.Pack(r, bytes, at);
                I1Record u = I1Layout.Unpack(bytes, at);
                for (int g = 0; g < I1Layout.Genera; g++)
                {
                    Assert.AreEqual(r.Amount[g], u.Amount[g], 0.5 / 255.0 + 1e-6);
                    Assert.AreEqual(r.BaseM[g], u.BaseM[g], Math.Abs(r.BaseM[g]) / 2048.0 + 1e-3);
                    Assert.AreEqual(r.TopM[g], u.TopM[g], Math.Abs(r.TopM[g]) / 2048.0 + 1e-3);
                    if (r.TauE[g] == 0f) Assert.AreEqual(0f, u.TauE[g]);
                    else
                    {
                        float t = Math.Max(I1Layout.TauMin, Math.Min(I1Layout.TauMax, r.TauE[g]));
                        Assert.AreEqual(1.0, u.TauE[g] / t, 0.0168, "tau " + r.TauE[g]);
                    }
                }
                for (int i = 0; i < r.Halves.Length; i++)
                    Assert.AreEqual(r.Halves[i], u.Halves[i], Math.Abs(r.Halves[i]) / 2048.0 + 1e-3, I1Layout.HalfScalars[i]);
                for (int i = 0; i < r.Bytes.Length; i++)
                {
                    double step = I1Layout.ByteScalars[i] == "cell_regime" ? 0.5 / 127.0 : 0.5 / 255.0;
                    Assert.AreEqual(r.Bytes[i], u.Bytes[i], step + 1e-6, I1Layout.ByteScalars[i]);
                }
            }
        }

        // The HLSL layout (I1Record.cginc) has the CPU's offsets, stride, record size, genus count and tau range (the GPU reader's twin).
        [TestMethod]
        public void TheHlslRecordLayoutEqualsTheCpuLayout()
        {
            string text = File.ReadAllText(Path.Combine(RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", "I1Record.cginc"));
            var defs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(text, @"^#define\s+(I1_\w+)\s+(\S+)\s*$", RegexOptions.Multiline))
                defs[m.Groups[1].Value] = m.Groups[2].Value;
            Func<string, int> I = k =>
            {
                Assert.IsTrue(defs.ContainsKey(k), k + " in I1Record.cginc");
                return int.Parse(defs[k], CultureInfo.InvariantCulture);
            };
            Assert.AreEqual(I1Layout.LayoutVersion, I("I1_LAYOUT_VERSION"));
            Assert.AreEqual(I1Layout.Genera, I("I1_GENERA"));
            Assert.AreEqual(I1Layout.RecordBytes, I("I1_RECORD_BYTES"));
            Assert.AreEqual(I1Layout.StrideBytes, I("I1_STRIDE"));
            // D-MOD-1 G3: the particle class in the first pad byte; the record and the stride unchanged
            Assert.AreEqual(I1Layout.ParticleClassOffset, I("I1_OFF_PARTICLE_CLASS"));
            Assert.IsTrue(I1Layout.ParticleClassOffset >= I1Layout.RecordBytes && I1Layout.ParticleClassOffset < I1Layout.StrideBytes);
            Assert.AreEqual(I1Layout.BaseOffset, I("I1_OFF_BASE"));
            Assert.AreEqual(I1Layout.TopOffset, I("I1_OFF_TOP"));
            Assert.AreEqual(I1Layout.AmountOffset, I("I1_OFF_AMOUNT"));
            Assert.AreEqual(I1Layout.TauOffset, I("I1_OFF_TAU"));
            Assert.AreEqual(I1Layout.Fields["wind_u0"].Offset, I("I1_OFF_WIND"));
            int checkedScalars = 0;
            foreach (string name in I1Layout.HalfScalars)
            {
                string key = "I1_OFF_" + name.ToUpperInvariant();
                if (!name.StartsWith("wind_"))
                {
                    Assert.AreEqual(I1Layout.Fields[name].Offset, I(key), name);
                    checkedScalars++;
                }
            }
            foreach (string name in I1Layout.ByteScalars)
            {
                Assert.AreEqual(I1Layout.Fields[name].Offset, I("I1_OFF_" + name.ToUpperInvariant()), name);
                checkedScalars++;
            }
            Assert.AreEqual(I1Layout.HalfScalars.Length - 8 + I1Layout.ByteScalars.Length, checkedScalars);
            Assert.AreEqual(I1Layout.TauMin, float.Parse(defs["I1_TAU_MIN"], CultureInfo.InvariantCulture));
            Assert.AreEqual(I1Layout.TauMax, float.Parse(defs["I1_TAU_MAX"], CultureInfo.InvariantCulture));
        }
    }
}
