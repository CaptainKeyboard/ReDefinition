using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // P21C merge check item 3: at the p20b texels off by more than 0.01 (key UT 12445800), the skeleton's mid-level w of the double
    // reference against the float twin of the GPU skeleton (PackedSkeleton.Eval), the input of the As / Ns ramps (WSheetE 0.02, WNsE 0.03).
    [TestClass]
    public class P21CParityTexelExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void TheMidWAtTheOffTexels()
        {
            Skel s = P19RdfTests.Kerbin();
            SkeletonBody b = s.Body;
            double ut = 12445800.0;
            SkeletonSnapshot snap = s.At(ut);
            float[] bc = RdfPack.Body(b);
            var slot = new float[RdfPackLayout.SlotFloats];
            Console.WriteLine("packed: " + RdfPack.PackSnapshot(b, snap, slot, 0));
            var sample = new SkeletonSample();
            double[,] pts = { { -50.466, 107.906 }, { 56.549, -115.717 }, { -23.079, 14.238 }, { -13.809, 143.262 }, { -58.357, 30.572 }, { -39.571, -41.092 },
                { 34.123, -173.848 } };
            for (int i = 0; i < pts.GetLength(0); i++)
            {
                double la = pts[i, 0] * Math.PI / 180.0, lo = pts[i, 1] * Math.PI / 180.0, dM = b.GridL0TexelM, a = b.RadiusM;
                double dLon = dM / (a * Math.Cos(la)), dLat = dM / a;
                s.Sample(snap, la, lo, sample);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0,8:0.000} {1,9:0.000} h_eff {2:R} (float {3:R}) | E {4:0.000} W {5:0.000} N {6:0.000} S {7:0.000} | oro {8:0.00000} froude {9:0.000}",
                    pts[i, 0], pts[i, 1], b.HEffAt(la, lo), (float)b.HEffAt((float)la, (float)lo), b.HEffAt(la, lo + dLon), b.HEffAt(la, lo - dLon), b.HEffAt(la + dLat, lo),
                    b.HEffAt(la - dLat, lo), sample.WOrographic, sample.Froude));
            }
            for (int i = 0; i < pts.GetLength(0); i++)
            {
                double la = pts[i, 0] * Math.PI / 180.0, lo = pts[i, 1] * Math.PI / 180.0;
                s.Sample(snap, la, lo, sample);
                var line = string.Format(CultureInfo.InvariantCulture, "{0,8:0.000} {1,9:0.000} | double W {2:0.00000} {3:0.00000} {4:0.00000} | frontal {5:0.0000} belts {6:0.0000} highs {7:0.0000} tc {8:0.0000} mcs {9:0.0000} env {10:0.0000} | float",
                    pts[i, 0], pts[i, 1], sample.W[0], sample.W[1], sample.W[2], sample.WFrontal[1], sample.WBelts[1], sample.WHighs[1], sample.WTc[1], sample.WMcs[1], sample.WEnvelope[1]);
                for (int m = 0; m < 3; m++)
                {
                    float fe, fn, fw, fz;
                    PackedSkeleton.Eval(slot, 0, bc, b.Ref, b.Wind.GpuPack(), (float)la, (float)lo, m, 0f, (a, c) => (float)b.WaterAt(a, c), (a, c) => (float)b.HEffAt(a, c),
                        out fe, out fn, out fw, out fz);
                    line += " " + fw.ToString("0.00000", CultureInfo.InvariantCulture);
                }
                line += " | wFactor " + b.WFactor.ToString("0.000", CultureInfo.InvariantCulture);
                Console.WriteLine(line);
            }
        }
    }
}
