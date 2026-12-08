using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // FS9 (5b) the baked dome ceiling (bars written before the first run, 2026-12-07): the ceiling from the baked per-cell part
    // (CeilingCellBaked + CeilingFrom, what the CPU clear distance and the GPU's _FsCeil read) equals the direct CeilingM BIT FOR BIT at
    // every tested pair of the map's 8-bit covers, footprint, step extent and ray; the texel layout of CeilingTexels holds the cell's five
    // values at the documented places; a changed type parameter refills the table (no stale bound).
    [TestClass]
    public class Fs9CostLeverTests
    {
        [TestMethod]
        public void TheBakedCeilingEqualsTheDirectOne()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            var r = new Random(91);
            int checkedN = 0, bounded = 0;
            for (int ti = 0; ti < f.Types.Length; ti++)
            {
                FieldType t = f.Types[ti];
                for (int i = 0; i < 3000; i++)
                {
                    int a = r.Next(256), b = r.Next(256);
                    int lo = Math.Min(a, b), hi = Math.Max(a, b);
                    float w = (float)Math.Exp(r.NextDouble() * Math.Log(4000.0)) * 0.5f;
                    float stepV = (float)r.NextDouble() * 60f, hz = (float)r.NextDouble();
                    float direct = f.CeilingM(t, lo / 255f, hi / 255f, w, stepV, hz);
                    float baked = f.CeilingFrom(t, f.CeilingCellBaked(ti, lo, hi), w, stepV, hz);
                    Assert.AreEqual(BitConverter.DoubleToInt64Bits(direct), BitConverter.DoubleToInt64Bits(baked), "type " + ti + " covers " + lo + ".." + hi + " w " + w);
                    checkedN++;
                    if (!float.IsInfinity(direct)) bounded++;
                }
            }
            Console.WriteLine("baked vs direct ceiling: " + checkedN + " checks, " + bounded + " with a finite bound, all bit-identical");
            Assert.IsTrue(bounded > 1000, "finite bounds checked");
        }

        [TestMethod]
        public void TheCeilingTexelsHoldTheCells()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float[] tex = f.CeilingTexels();
            int n = DensityFieldSlice.CeilingCoverSteps, w = 2 * n;
            Assert.AreEqual(4 * w * n * f.Types.Length, tex.Length);
            var r = new Random(5);
            for (int q = 0; q < 500; q++)
            {
                int ti = r.Next(f.Types.Length), a = r.Next(n), b = r.Next(n);
                DensityFieldSlice.CeilingCell c = f.CeilingCellBaked(ti, a, b);
                int o = 4 * ((ti * n + a) * w + 2 * b);
                Assert.AreEqual(c.Rho, tex[o]);
                Assert.AreEqual(c.BetaC, tex[o + 1]);
                Assert.AreEqual(c.ULo, tex[o + 2]);
                Assert.AreEqual(c.ZBase, tex[o + 3]);
                Assert.AreEqual(c.UHi, tex[o + 4]);
            }
        }

        [TestMethod]
        public void AChangedTypeParameterRefillsTheCeilingTable()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldType t = f.Types[0];
            float before = t.BillowAmp;
            try
            {
                float z0 = f.CeilingFrom(t, f.CeilingCellBaked(0, 60, 90), 4f, 0f, 0f);
                t.BillowAmp = before * 1.5f;
                float z1 = f.CeilingFrom(t, f.CeilingCellBaked(0, 60, 90), 4f, 0f, 0f);
                Assert.AreEqual(f.CeilingM(t, 60 / 255f, 90 / 255f, 4f, 0f, 0f), z1, 0f, "the refilled cell");
                Assert.AreNotEqual(z0, z1, "the amplitude moves the ceiling");
            }
            finally
            {
                t.BillowAmp = before;
            }
        }
    }
}
