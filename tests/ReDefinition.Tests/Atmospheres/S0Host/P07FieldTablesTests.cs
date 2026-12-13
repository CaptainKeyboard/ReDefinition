using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Tests.Atmospheres.DensityField;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // S0 P07 load budget (S0-REMAINING-MAP P07 risk (b)): the threshold tables' disk cache keyed by the weather definition hash
    // (FieldTables, a proposal for a DECISIONS line). The values do not change: a hit gives the calibration's float bits back; a miss runs
    // Build's own calibration once and writes it. The 255 s calibration itself is not run here: the product field of DensityFieldSliceTests
    // (Build with the calibration) is the reference, and the miss path counts its calls through FieldTables.Calibrate.
    [TestClass]
    public class P07FieldTablesTests
    {
        private const double HomeRadiusM = 600000.0;
        private const double HomeSiderealDayS = 21549.425183089825;
        private const double HomeSurfacePressureKpa = 101.324996948242;

        private static readonly double[] HomeSurfaceK =
        {
            240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
            305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
        };

        private static StubI1 stub;
        private static DensityFieldSlice uncalibrated;

        internal static ScaleSheet Sheet
        {
            get { return ScaleSheet.ForHomeBody(HomeRadiusM, HomeSiderealDayS, true, true, HomeSurfacePressureKpa, ScaleSheet.ProductVariant); }
        }

        internal static StubI1 Stub
        {
            get { return stub ?? (stub = StubI1.Paint(Sheet, new SurfaceTemperatureProfile(HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg))); }
        }

        // The product field as the host builds it before its tables: Build without the calibration (the bakes only).
        internal static DensityFieldSlice Uncalibrated
        {
            get { return uncalibrated ?? (uncalibrated = DensityFieldSlice.Build(Stub, calibrateCover: false)); }
        }

        private static ulong Definition
        {
            get { return WeatherDefinitionPart.Compute(Sheet, new SurfaceTemperatureProfile(HomeSurfaceK), 0UL); }
        }

        // a fixed, finite ceiling-sized pattern (the stand-in bake)
        private static float[] Pattern(int n)
        {
            var a = new float[n];
            for (int i = 0; i < n; i++) a[i] = (i % 977) * 0.125f - 3f;
            return a;
        }

        private static string TempDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "redefinition-p07-tables-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        [TestMethod]
        public void TheKeyIsStableAndSeesTheDefinitionAndTheFieldsInputs()
        {
            DensityFieldSlice f = Uncalibrated;
            ulong k1 = FieldTables.Key(f, Stub, Definition), k2 = FieldTables.Key(f, Stub, Definition);
            Assert.AreEqual(k1, k2, "the same field twice");
            Assert.AreNotEqual(k1, FieldTables.Key(f, Stub, Definition ^ 1UL), "another definition hash");
            // S0 P20 R3 (FIELD-I1-R3-REPORT 1): the key hashes the field's INPUTS, never what the runtime computes from them (the type
            // parameters, the baked mips): their float bits differ between the warm-up's .NET Framework and the game's Mono
            float before = f.Types[0].TopMid;
            try
            {
                f.Types[0].TopMid = before + 0.01f;
                Assert.AreEqual(k1, FieldTables.Key(f, Stub, Definition), "a computed type parameter is no input");
            }
            finally
            {
                f.Types[0].TopMid = before;
            }
            ushort bit = f.Foot.Mips[0][12345];
            try
            {
                f.Foot.Mips[0][12345] = (ushort)(bit ^ 1);
                Assert.AreEqual(k1, FieldTables.Key(f, Stub, Definition), "a bit of the baked footprint field is no input");
            }
            finally
            {
                f.Foot.Mips[0][12345] = bit;
            }
            // the stub's records are the field's weather input
            StubI1 other = StubI1.Paint(Sheet, new SurfaceTemperatureProfile(HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg), 0f, StubI1.CuAmount * 0.5f);
            Assert.AreNotEqual(k1, FieldTables.Key(f, other, Definition), "another stub record (the Cu amount)");
            float xi = FieldLight.TapXi;
            try
            {
                FieldLight.TapXi = 0.123f;
                Assert.AreEqual(k1, FieldTables.Key(f, Stub, Definition), "a per-query static is no input");
            }
            finally
            {
                FieldLight.TapXi = xi;
            }
            float gate = DensityFieldSlice.SmallGateScale;
            try
            {
                DensityFieldSlice.SmallGateScale = gate * 2f;
                Assert.AreNotEqual(k1, FieldTables.Key(f, Stub, Definition), "a static switch of the field");
            }
            finally
            {
                DensityFieldSlice.SmallGateScale = gate;
            }
            Assert.AreEqual(k1, FieldTables.Key(f, Stub, Definition), "everything back: the same key");
            // review S4: the march twin's step rule and the integrator are in the key (their constants)
            var trace = new System.Collections.Generic.List<string>();
            FieldTables.Key(f, Stub, Definition, trace.Add);
            Assert.IsTrue(trace.Exists(s => s.StartsWith("ReDefinition.Atmospheres.CloudRender.StepAllocator.Halvings ")), "StepAllocator's constants");
            Assert.IsTrue(trace.Exists(s => s.StartsWith("ReDefinition.Atmospheres.MarchLibrary.")), "MarchLibrary's constants");
        }

        [TestMethod]
        public void TheCalibratedProductFieldHasTheKeyOfItsUncalibratedTwin()
        {
            // the tables, the wall times and the per-sample scratch values are not in the key: Build with and without the calibration
            // (the same stub and sheet as DensityFieldSliceTests.Field) give one key, so the cache serves the product's own build
            var a = new System.Collections.Generic.List<string>();
            var b = new System.Collections.Generic.List<string>();
            ulong ka = FieldTables.Key(DensityFieldSliceTests.Field, Stub, Definition, a.Add), kb = FieldTables.Key(Uncalibrated, Stub, Definition, b.Add);
            var differ = new System.Collections.Generic.List<string>();
            for (int i = 0; i < Math.Min(a.Count, b.Count); i++)
                if (a[i] != b[i]) differ.Add(a[i] + " vs " + b[i]);
            Assert.AreEqual(a.Count, b.Count, "the same inputs");
            Assert.AreEqual(ka, kb, "differing inputs: " + string.Join("; ", differ));
        }

        [TestMethod]
        public void AHitGivesTheCalibrationsBitsBackAndAMissCalibratesOnceAndWrites()
        {
            DensityFieldSlice reference = DensityFieldSliceTests.Field;
            DensityFieldSlice f = Uncalibrated;
            string dir = TempDir();
            Action<DensityFieldSlice, StubI1> before = FieldTables.Calibrate;
            Func<DensityFieldSlice, float[]> bakeBefore = FieldTables.BakeCeiling;
            int calls = 0, bakes = 0;
            float[] baked = Pattern(FieldTables.CeilingLength(f));
            try
            {
                // a miss: the (stand-in) calibration copies the reference's tables, as Build's calibration would compute them; the
                // (stand-in) ceiling bake returns a fixed pattern (the real bake is DensityFieldSlice.CeilingTexels)
                FieldTables.Calibrate = (x, s) =>
                {
                    calls++;
                    for (int t = 0; t < x.Types.Length; t++) x.Types[t].ThresholdCover = (float[])reference.Types[t].ThresholdCover.Clone();
                };
                FieldTables.BakeCeiling = x =>
                {
                    bakes++;
                    return (float[])baked.Clone();
                };
                foreach (FieldType t in f.Types) t.ThresholdCover = null;
                string note;
                float[] ceiling;
                FieldTables.Fill(f, Stub, Definition, dir, out ceiling, out note);
                Assert.AreEqual(1, calls, "a miss calibrates once");
                Assert.AreEqual(1, bakes, "a miss bakes the ceiling once");
                StringAssert.StartsWith(note, "miss");
                StringAssert.Contains(note, "written");
                Assert.IsTrue(File.Exists(FieldTables.PathFor(dir, FieldTables.Key(f, Stub, Definition))));
                // a hit: no calibration, no bake, the float bits of the written tables and ceiling
                foreach (FieldType t in f.Types) t.ThresholdCover = null;
                FieldTables.Fill(f, Stub, Definition, dir, out ceiling, out note);
                Assert.AreEqual(1, calls, "a hit does not calibrate");
                Assert.AreEqual(1, bakes, "a hit does not bake the ceiling");
                Assert.AreEqual("hit", note);
                CollectionAssert.AreEqual(baked, ceiling, "the ceiling's values from the cache");
                for (int t = 0; t < f.Types.Length; t++)
                {
                    float[] a = reference.Types[t].ThresholdCover, b = f.Types[t].ThresholdCover;
                    Assert.AreEqual(a.Length, b.Length);
                    for (int i = 0; i < a.Length; i++)
                        Assert.AreEqual(BitConverter.ToInt32(BitConverter.GetBytes(a[i]), 0), BitConverter.ToInt32(BitConverter.GetBytes(b[i]), 0),
                            f.Types[t].Name + " node " + i + ": the cache changes no value");
                }
                // another definition: a miss again
                FieldTables.Fill(f, Stub, Definition ^ 2UL, dir, out ceiling, out note);
                Assert.AreEqual(2, calls, "another definition hash calibrates");
            }
            finally
            {
                FieldTables.Calibrate = before;
                FieldTables.BakeCeiling = bakeBefore;
                foreach (FieldType t in f.Types) t.ThresholdCover = null;
                Directory.Delete(dir, true);
            }
        }

        [TestMethod]
        public void ABrokenOrForeignFileIsNotRead()
        {
            DensityFieldSlice reference = DensityFieldSliceTests.Field;
            DensityFieldSlice f = Uncalibrated;
            string dir = TempDir();
            try
            {
                for (int t = 0; t < f.Types.Length; t++) f.Types[t].ThresholdCover = (float[])reference.Types[t].ThresholdCover.Clone();
                ulong key = FieldTables.Key(f, Stub, Definition);
                string path = FieldTables.PathFor(dir, key);
                FieldTables.Write(path, key, f, Pattern(FieldTables.CeilingLength(f)));
                foreach (FieldType t in f.Types) t.ThresholdCover = null;
                string why;
                float[] ceiling;
                Assert.IsFalse(FieldTables.TryRead(path, key ^ 4UL, f, out ceiling, out why), "another key in the file");
                Assert.AreEqual("another key", why);
                Assert.IsNull(ceiling);
                byte[] bytes = File.ReadAllBytes(path);
                var cut = new byte[bytes.Length - 3];
                Array.Copy(bytes, cut, cut.Length);
                File.WriteAllBytes(path, cut);
                Assert.IsFalse(FieldTables.TryRead(path, key, f, out ceiling, out why), "a cut file");
                // the last ceiling value made NaN (0x7FC00000 little-endian)
                bytes[bytes.Length - 4] = 0x00;
                bytes[bytes.Length - 3] = 0x00;
                bytes[bytes.Length - 2] = 0xC0;
                bytes[bytes.Length - 1] = 0x7F;
                File.WriteAllBytes(path, bytes);
                Assert.IsFalse(FieldTables.TryRead(path, key, f, out ceiling, out why), "a bad ceiling value: " + why);
                foreach (FieldType t in f.Types) Assert.IsNull(t.ThresholdCover, "a refused file leaves the field untouched");
            }
            finally
            {
                foreach (FieldType t in f.Types) t.ThresholdCover = null;
                Directory.Delete(dir, true);
            }
        }
    }
}
