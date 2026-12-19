using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GPF-1 EXPLORATION (not a gate): the player's fs8 clear-ball check on the CPU twin with the chain source: the product stub field, the
    // P17 two-base vertical map, points as the parity draws them; the clear distance of every point (vertical ray) and the ball check.
    [TestClass]
    public class GpfChainClearExplore
    {
        [TestMethod]
        [TestCategory("Explore")]
        public void ClearBallsOnTheChain()
        {
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, ScaleSheet.ProductVariant);
            double[] k =
            {
                240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
            };
            StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(k).ColumnAt(StubPlace.LatitudeDeg));
            DensityFieldSlice f = DensityFieldSlice.Build(stub);
            f.Vertical = ReDefinition.Atmospheres.DensityField.Terrain.FieldVerticalMap.TwoBase(f.Map, 0, 0f, 150f, -10000f, f.GroundM,
                ReDefinition.Atmospheres.DensityField.Terrain.FieldVerticalMap.StubBlendDepthM(f.Types, f.GroundM, sheet.Sv));
            f.Vertical.PrepareLift(f.Types);
            f.SetWeather(FieldChainRead.FromChart(f.Map, f.Vertical, S0MarchPoses.Place, L0Cube.N, f.Types[0].BaseM, f.Types[1].BaseM));
            f.SetFilterEmulation(8, true);
            var rng = new Random(4);
            int checkedBalls = 0, viol = 0, violEmpty = 0, emptyBalls = 0;
            var hi = new float[2];
            var lo = new float[2];
            var dLo = new float[2];
            var dHi = new float[2];
            for (int i = 0; i < 3000; i++)
            {
                float px = (float)((rng.NextDouble() - 0.3) * 80000.0), py = (float)((rng.NextDouble() - 0.5) * 40000.0);
                float pz = (float)(f.Types[1].BaseM - 200.0 + rng.NextDouble() * (f.Types[0].TopM - f.Types[1].BaseM + 400.0));
                float w = rng.NextDouble() < 0.5 ? 64f : 512f;
                float clear;
                f.Sample(px, py, pz, w, 0f, 0f, 0f, 1f, 0f, out clear);
                float edge;
                int l0, l1;
                f.Weather.Bound(px, py, w, w + 0.001f * 10000f, hi, lo, dLo, dHi, out edge, out l0, out l1);
                bool empty = !(hi[0] > 0f) && !(hi[1] > 0f);
                // the GPU in the parity: an empty cell's exit is the ball edge (no place radius bound there)
                if (empty) clear = Math.Min(edge, 10000f);
                if (!(clear > 0f)) continue;
                checkedBalls++;
                if (empty) emptyBalls++;
                for (int q = 0; q < 8; q++)
                {
                    double a = rng.NextDouble() * 2 * Math.PI, cz = 2 * rng.NextDouble() - 1, sz = Math.Sqrt(1 - cz * cz);
                    float d = (float)(rng.NextDouble() * clear * 0.999);
                    float dummy;
                    if (f.Sample(px + d * (float)(sz * Math.Cos(a)), py + d * (float)(sz * Math.Sin(a)), pz + d * (float)cz, w, 0f, 0f, 0f, 1f, 0f,
                            out dummy).CVol > 1e-3f)
                    {
                        viol++;
                        if (empty) violEmpty++;
                        if (viol <= 5)
                            Console.WriteLine("violation p (" + px + ", " + py + ", " + pz + ") w " + w + " clear " + clear + " edge " + edge + " empty " + empty
                                              + " d " + d + " levels " + l0 + ".." + l1);
                    }
                }
            }
            Console.WriteLine("balls " + checkedBalls + " (empty " + emptyBalls + "), violations " + viol + " (empty " + violEmpty + ")");
        }
    }
}
