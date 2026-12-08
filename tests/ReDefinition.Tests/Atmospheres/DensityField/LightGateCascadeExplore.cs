using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // FS8 run 2026-12-06 21:53: the GPU light gate stopped at c5 with 0 of 2048 texel values tau > 0.1 (bar >= 100; c4 535, c3 1395).
    // Explore (no bar): the gate's own texel sampling (FieldScene.LightGate: 1024 texels over each window's inner half, CPU FillTau) on the
    // shared CPU field, plus the extinction c_vol k at the voxel footprint over the layer, per cascade.
    [TestClass]
    public class LightGateCascadeExplore
    {
        private static string F(double v)
        {
            return v.ToString("0.#####", CultureInfo.InvariantCulture);
        }

        [TestMethod, TestCategory("Explore")]
        public void ExploreTheGateTexelsPerCascade()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float sx, sy, sz;
            FieldSlicePoses.SunLocal(out sx, out sy, out sz);
            // the light's query after the fix (horizontal footprint, vertical ray); the table below also shows the query with the sun as the
            // ray (the state of the stopped run)
            FieldLight.Extinction ext = FieldLight.FieldExtinction(f);
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            var v = new FieldLightVolume(3000f, 6000f, zb, zt, sx, sy, sz);
            Console.WriteLine("shell z " + F(zb) + " .. " + F(zt) + " m, sun " + F(sx) + " " + F(sy) + " " + F(sz));
            const int n = FieldLightVolume.GridN, nz = FieldLightVolume.GridNz;
            var r = new Random(53);
            for (int c = 0; c < FieldLightVolume.Cascades; c++)
            {
                int shadowed = 0;
                double sumU = 0, sumD = 0, maxD = 0;
                for (int q = 0; q < 1024; q++)
                {
                    int i = n / 4 + r.Next(n / 2), j = n / 4 + r.Next(n / 2), k = r.Next(nz);
                    float up, down;
                    v.FillTau(c, i, j, k, ext, out up, out down);
                    if (up > 0.1f) shadowed++;
                    if (down > 0.1f) shadowed++;
                    sumU += up;
                    sumD += down;
                    maxD = Math.Max(maxD, Math.Max(up, down));
                }
                Console.WriteLine("c" + c + " voxel " + F(FieldLightVolume.VoxelOf(c)) + " m: values tau > 0.1 " + shadowed + " of 2048, mean up " +
                                  F(sumU / 1024) + ", mean down " + F(sumD / 1024) + ", max " + F(maxD));
            }
            // c_vol, k and c_vol k at fixed points over the layer, at footprints 20 m .. 20 km
            var pts = new[] { new[] { 3000f, 6000f }, new[] { -70000f, -70000f }, new[] { 200000f, 200000f }, new[] { 12000f, 6000f } };
            foreach (bool sunRay in new[] { true, false })
            foreach (float[] p in pts)
                foreach (float w in new[] { 19.53f, 312.5f, 1250f, 5000f, 20000f })
                {
                    float rx = sunRay ? sx : 0f, ry = sunRay ? sy : 0f, rz = sunRay ? sz : 1f;
                    double sumC = 0, sumK = 0, sumE = 0;
                    int m = 0;
                    for (float z = zb; z <= zt; z += 5f)
                    {
                        float clr;
                        double cv = 0, kk = 0;
                        for (int s = 0; s < 16; s++)
                        {
                            CoverageSample cs = f.Sample(p[0] + 37f * s, p[1] + 53f * s, z, w, 0f, rx, ry, rz, 0f, out clr);
                            cv += cs.CVol;
                            kk += cs.K;
                            sumE += cs.CVol * cs.K;
                        }
                        sumC += cv / 16;
                        sumK += kk / 16;
                        m++;
                    }
                    Console.WriteLine((sunRay ? "sun ray " : "vertical ray ") + "p (" + F(p[0]) + ", " + F(p[1]) + ") w " + F(w) + ": layer mean c_vol " + F(sumC / m) + ", k " + F(sumK / m) +
                                      ", c k " + F(sumE / (16 * m)) + ", vertical column tau " + F(sumE / 16 * 5f));
                }
        }
    }
}
