using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GPF-1 item 4: the terrain chain and the lift max chain (FieldTerrainChain), on a synthetic weather and terrain: the box mips, the lift
    // bound (every read's material top at every level <= the level's block, also anywhere within the block's margin), the children max.
    [TestClass]
    public class FieldTerrainChainTests
    {
        private const int N = 64;
        private static readonly PlaceFrame Place = new PlaceFrame(10.0, 20.0, 600000.0);

        private static FieldTerrainChain.LiftParams P()
        {
            return new FieldTerrainChain.LiftParams { Top0 = 2000f, Top1 = 1500f, Hi0 = 2100f, Hi1 = 1600f, Base0 = 600f, Base1 = 800f, HbLo = 1500f, HbHi = 1500f };
        }

        private static FieldChainRead Weather()
        {
            FieldChainRead w = FieldChainRead.FromFunction(N, (x, y, z, c, h) =>
            {
                c[0] = x > 0.0 ? 0.5 : 0.0;
                h[0] = c[0] * (600.0 + 800.0 * Math.Max(0.0, Math.Sin(7.0 * x) + z));
                c[1] = 0.3 + 0.2 * Math.Sin(5.0 * y);
                h[1] = c[1] * (800.0 + 300.0 * Math.Cos(3.0 * z));
            });
            w.SetFrame(Place, 600f, 800f);
            return w;
        }

        private static FieldTerrainChain Ground()
        {
            return FieldTerrainChain.FromFunction(N, (x, y, z, o) =>
            {
                o[0] = (float)(1200.0 * Math.Max(0.0, Math.Sin(9.0 * x) * Math.Cos(4.0 * z)));
                o[1] = (float)(400.0 * Math.Sin(13.0 * y));
                return true;
            }, "synthetic");
        }

        [TestMethod]
        public void TheLiftBoundsEveryReadsMaterialTop()
        {
            FieldChainRead w = Weather();
            FieldTerrainChain g = Ground();
            FieldTerrainChain.LiftParams p = P();
            g.BakeLift(w, p);
            w.Ground = g;
            Assert.IsTrue(g.LiftMaxM > 0f, "something is lifted");
            var rng = new Random(3);
            var s = new float[4];
            int checks = 0;
            for (int i = 0; i < 20000; i++)
            {
                float x = (float)((rng.NextDouble() * 2.0 - 1.0) * 1.5e6), y = (float)((rng.NextDouble() * 2.0 - 1.0) * 1.5e6);
                float wF = (float)(Math.Pow(rng.NextDouble(), 3.0) * 4e5);
                int lv = (int)Math.Ceiling(w.Lambda(wF));
                // the block at a centre within the margin: every level from the read's ceil(lambda) up
                float mg;
                g.LiftBlock(w, x, y, lv, out mg);
                double ang = rng.NextDouble() * 2.0 * Math.PI;
                float cx = x - (float)(0.9 * mg * Math.Cos(ang)), cy = y - (float)(0.9 * mg * Math.Sin(ang));
                w.Sample(x, y, wF, s);
                float he, dl;
                g.Sample(w, x, y, wF, out he, out dl);
                for (int t = 0; t < 2; t++)
                {
                    if (!(s[t] > 0f)) continue;
                    float hi = t == 0 ? p.Hi0 : p.Hi1, top = t == 0 ? p.Top0 : p.Top1;
                    float zr = TerrainTransform.Forward(hi + s[2 + t], he, dl, p.HbLo);
                    if (zr < he + dl) continue;
                    for (int l = lv; l < g.Levels; l++)
                    {
                        float m2;
                        float lift = g.LiftBlock(w, cx, cy, l, out m2);
                        // an unshifted type stays inside its flat slab top hi (the flat shell's), a shifted one under TopM + lift
                        Assert.IsTrue(zr <= Math.Max(hi, top + lift) + 1e-3f, "point " + x + ", " + y + " wF " + wF + " type " + t + " level " + l + ": top " + (zr - top) + " > lift " + lift);
                        checks++;
                    }
                }
            }
            Console.WriteLine("checks " + checks + ", largest lift " + g.LiftMaxM + " m");
            Assert.IsTrue(checks > 10000);
        }

        [TestMethod]
        public void MipsAreBoxMeansAndLiftsTheChildrenMax()
        {
            FieldChainRead w = Weather();
            FieldTerrainChain g = Ground();
            g.BakeLift(w, P());
            for (int l = 1; l < g.Levels; l++)
            {
                int s = g.Side(l), sb = g.Side(l - 1);
                for (int f = 0; f < 6; f++)
                for (int j = 0; j < s; j += 3)
                for (int i = 0; i < s; i += 3)
                {
                    float sum = 0f, mx = 0f;
                    for (int dj = 0; dj < 2; dj++)
                    for (int di = 0; di < 2; di++)
                    {
                        sum += HalfPrecision.FromBits(g.Terrain[l - 1][((f * sb + 2 * j + dj) * sb + 2 * i + di) * 2]);
                        mx = Math.Max(mx, HalfPrecision.FromBits(g.Lift[l - 1][(f * sb + 2 * j + dj) * sb + 2 * i + di]));
                    }
                    Assert.AreEqual(HalfPrecision.ToBits(0.25f * sum), g.Terrain[l][((f * s + j) * s + i) * 2]);
                    Assert.IsTrue(HalfPrecision.FromBits(g.Lift[l][(f * s + j) * s + i]) >= mx);
                }
            }
        }
    }
}
