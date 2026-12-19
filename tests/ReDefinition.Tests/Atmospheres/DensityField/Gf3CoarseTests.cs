using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.I1Input;
using ReDefinition.Atmospheres.DensityField.Stub;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GF3 THE COARSE FAR LEVEL (global-feed DESIGN 2.4, D-GF-1 F9), engine-free: the cube's texel directions and its lookup (the shader's
    // twin) agree, the gutter evaluated at its own directions makes the bilinear read seamless across every face edge, and a chart and a
    // cube filled from the same field agree in the chart's rim.
    [TestClass]
    public class Gf3CoarseTests
    {
        // a smooth field on the sphere (0..1), varying over ~20 deg
        private static double Field(Double3 d)
        {
            return 0.5 + 0.25 * Math.Sin(3.0 * d.X + 1.0) * Math.Cos(2.0 * d.Y - 0.5) + 0.2 * d.Z * d.Z;
        }

        private static FieldCoarseCube Filled()
        {
            var c = new FieldCoarseCube();
            for (int f = 0; f < FieldCoarseCube.Faces; f++)
            for (int j = 0; j < FieldCoarseCube.G; j++)
            for (int i = 0; i < FieldCoarseCube.G; i++)
            {
                int k = ((f * FieldCoarseCube.G + j) * FieldCoarseCube.G + i) * 4;
                byte v = (byte)Math.Round(255.0 * Field(FieldCoarseCube.Direction(f, i, j)));
                c.Map[k] = v;
                c.Map[k + 1] = v;
            }
            return c;
        }

        [TestMethod]
        public void TheLookupFindsEveryInteriorTexelAtItsCentre()
        {
            for (int f = 0; f < FieldCoarseCube.Faces; f++)
            for (int j = 1; j <= FieldCoarseCube.N; j += 17)
            for (int i = 1; i <= FieldCoarseCube.N; i += 13)
            {
                int face;
                double s, t;
                FieldCoarseCube.Uv(FieldCoarseCube.Direction(f, i, j), out face, out s, out t);
                // a texel on a face's diagonal edge may belong to either face (|component| ties); the interior ones are unique
                if (face != f) continue;
                Assert.AreEqual((i + 0.5) / FieldCoarseCube.G, s, 1e-9, "s of " + f + "/" + i + "/" + j);
                Assert.AreEqual((j + 0.5) / FieldCoarseCube.G, t, 1e-9, "t of " + f + "/" + i + "/" + j);
            }
        }

        // F9: across every face edge the bilinear read stays within the field's own bilinear error (no seam): the read at directions on both
        // sides of each edge against the field
        [TestMethod]
        public void TheGutterMakesTheReadSeamlessAcrossFaceEdges()
        {
            FieldCoarseCube c = Filled();
            var rnd = new Random(3);
            double worstEdge = 0.0, worstInterior = 0.0;
            for (int n = 0; n < 20000; n++)
            {
                var d = new Double3(rnd.NextDouble() * 2 - 1, rnd.NextDouble() * 2 - 1, rnd.NextDouble() * 2 - 1).Normalized;
                double ax = Math.Abs(d.X), ay = Math.Abs(d.Y), az = Math.Abs(d.Z);
                double m = Math.Max(ax, Math.Max(ay, az)), second = ax + ay + az - m - Math.Min(ax, Math.Min(ay, az));
                bool nearEdge = second / m > 0.98;
                double cu, deck;
                c.SampleMap(d, out cu, out deck);
                double err = Math.Abs(cu - Field(d));
                if (nearEdge) worstEdge = Math.Max(worstEdge, err);
                else worstInterior = Math.Max(worstInterior, err);
            }
            Console.WriteLine("GF3 cube read vs field: interior " + worstInterior.ToString("0.0000") + ", within 1 deg of a face edge " + worstEdge.ToString("0.0000"));
            // 8-bit storage (0.002) + bilinear error of a ~20 deg field on 0.35 deg texels
            Assert.IsTrue(worstInterior < 0.004, "interior " + worstInterior);
            Assert.IsTrue(worstEdge < 0.004, "face edges " + worstEdge);
        }

        // GF-BUGS-1 item 3: the planet rows' area weight (FieldCoarseCube.SolidAngleWeight over every RowStride-th face texel) gives the
        // sphere's means: z^2 averages 1/3 and a polar cap above 60 deg latitude holds (1 - sin 60) / 2 of the sphere; unweighted texels
        // would over-count the faces' corners
        [TestMethod]
        public void ThePlanetRowsWeighTheCubeTexelsByTheirSolidAngle()
        {
            double w = 0.0, z2 = 0.0, cap = 0.0, capFlat = 0.0;
            int n = 0;
            for (int f = 0; f < FieldCoarseCube.Faces; f++)
            for (int j = 1 + FieldCoarseCube.RowStride / 2; j <= FieldCoarseCube.N; j += FieldCoarseCube.RowStride)
            for (int i = 1 + FieldCoarseCube.RowStride / 2; i <= FieldCoarseCube.N; i += FieldCoarseCube.RowStride)
            {
                Double3 d = FieldCoarseCube.Direction(f, i, j);
                double a = FieldCoarseCube.SolidAngleWeight(i, j);
                w += a;
                z2 += a * d.Z * d.Z;
                if (d.Z > Math.Sin(Math.PI / 3.0))
                {
                    cap += a;
                    capFlat += 1.0;
                }
                n++;
            }
            Console.WriteLine("planet rows: mean z^2 " + (z2 / w).ToString("0.00000") + ", cap share " + (cap / w).ToString("0.00000") + " (unweighted "
                              + (capFlat / n).ToString("0.00000") + ")");
            Assert.AreEqual(1.0 / 3.0, z2 / w, 1e-3);
            Assert.AreEqual((1.0 - Math.Sin(Math.PI / 3.0)) / 2.0, cap / w, 2e-3);
        }

        // GF-BUGS-1 item 1: the warp pass's smoothness row on the cubes (charts that never overlap under rails warp): the mean |cover change|
        // of the Cu and deck channels at the same texels, 0 for one cube against itself
        [TestMethod]
        public void TheCubeChangeIsTheMeanCoverStepAtTheSameDirections()
        {
            FieldCoarseCube a = Filled(), b = Filled();
            Assert.AreEqual(0.0, ReDefinition.Atmospheres.DensityField.Host.FieldI1Feed.MeanCubeChange(a, b, 8), 1e-12);
            for (int k = 0; k < b.Map.Length; k += 4)
            {
                b.Map[k] = (byte)Math.Min(255, b.Map[k] + 51);
                b.Map[k + 1] = (byte)Math.Max(0, b.Map[k + 1] - 51);
            }
            double expected = 0.0;
            int n = 0;
            for (int f = 0; f < FieldCoarseCube.Faces; f++)
            for (int j = 1; j <= FieldCoarseCube.N; j += 8)
            for (int i = 1; i <= FieldCoarseCube.N; i += 8)
            {
                int k = ((f * FieldCoarseCube.G + j) * FieldCoarseCube.G + i) * 4;
                expected += (Math.Abs(b.Map[k] - a.Map[k]) + Math.Abs(b.Map[k + 1] - a.Map[k + 1])) / 510.0;
                n++;
            }
            double got = ReDefinition.Atmospheres.DensityField.Host.FieldI1Feed.MeanCubeChange(a, b, 8);
            Assert.AreEqual(expected / n, got, 1e-12);
            Assert.IsTrue(got > 0.15 && got <= 0.2, "a 0.2 step where nothing clamps: " + got);
        }

        // GF-PKG-2 item 1: the far level's lift. No base offset and no terrain band: 0 (the far rays keep the flat shell). One texel's deck
        // raised by 700 m (no terrain): the deck's band half + 700 m (FieldVerticalMap.PrepareLift's material-top bound per texel). A texel
        // with a terrain band Delta 300 m under a layer whose slab top is within the blend depth adds Delta x b_top.
        [TestMethod]
        public void TheFarLevelsLiftBoundsTheRaisedMaterialTop()
        {
            var types = new[]
            {
                new FieldType { Name = "Cu", Index = 0, BaseM = 600f, TopM = 2000f, BandM = 20f },
                new FieldType { Name = "Sc", Index = 1, BaseM = 500f, TopM = 1500f, BandM = 10f },
            };
            var c = new FieldCoarseCube();
            c.PrepareLift(types, 1000f);
            Assert.AreEqual(0f, c.MaxLiftM, 0f, "nothing raised");
            int k = ((2 * FieldCoarseCube.G + 40) * FieldCoarseCube.G + 77) * 4;
            c.VertF[k + 1] = 700f;
            c.PrepareLift(types, 1000f);
            Assert.AreEqual(5f + 700f, c.MaxLiftM, 1e-3f, "the deck raised by 700 m");
            // h_eff 1 000 m, delta_1 700 m, Delta 300 m, H_b 1 000 m: b_top = 1 - (1505 + 700 - 1000) / 1000 < 0 -> 0: no band term
            c.VertF[k + 2] = 1000f;
            c.VertF[k + 3] = 300f;
            c.PrepareLift(types, 1000f);
            Assert.AreEqual(705f, c.MaxLiftM, 1e-3f, "slab top above the blend depth: no band term");
            // H_b 2 000 m: b_top = 1 - 1205 / 2000 = 0.3975 -> + 300 x 0.3975
            c.PrepareLift(types, 2000f);
            Assert.AreEqual(705f + 300f * (1f - 1205f / 2000f), c.MaxLiftM, 1e-2f, "the terrain band's part");
        }

        // GF-PKG-2 item 3: the W-state blend's weight ramps linearly from 0 to 1 over the blend; with k20b's 1 000x step (.19 of cover in one
        // apply, 20261219-022205) and a build job of ~2.3 s, the change per frame stays under the .02 bar even at 10 fps (0.1 s frames), and
        // the bar holds whenever the frame is shorter than .02 / step x the blend length.
        [TestMethod]
        public void TheWStateBlendSpreadsAStepOverItsFrames()
        {
            Assert.AreEqual(0f, ReDefinition.Atmospheres.DensityField.Host.FieldHostRenderer.BlendWeight(-0.1, 2.3), 0f);
            Assert.AreEqual(0.5f, ReDefinition.Atmospheres.DensityField.Host.FieldHostRenderer.BlendWeight(1.15, 2.3), 1e-6f);
            Assert.AreEqual(1f, ReDefinition.Atmospheres.DensityField.Host.FieldHostRenderer.BlendWeight(2.3, 2.3), 0f);
            Assert.AreEqual(1f, ReDefinition.Atmospheres.DensityField.Host.FieldHostRenderer.BlendWeight(0.0, 0.0), 0f, "no length: no blend");
            double step = 0.19, worst = 0.0, w = 0.0;
            for (double t = 0.0; t <= 2.4; t += 0.1)
            {
                double wn = ReDefinition.Atmospheres.DensityField.Host.FieldHostRenderer.BlendWeight(t, 2.3);
                worst = Math.Max(worst, step * (wn - w));
                w = wn;
            }
            Console.WriteLine("W-state blend: largest per-frame change at 10 fps " + worst.ToString("0.0000"));
            Assert.IsTrue(worst <= 0.02, "per frame " + worst);
            Assert.AreEqual(1.0, w, 1e-9, "the blend ends at the new state");
            // check F9: the blend's length is the job's, never under the feed's least build interval (2 s) nor D7's 0.5 s
            Assert.AreEqual(2.3, ReDefinition.Atmospheres.DensityField.Host.FieldHostRenderer.BlendLength(2.3), 1e-12);
            Assert.AreEqual(FieldI1FeedCore.MinRebuildRealS, ReDefinition.Atmospheres.DensityField.Host.FieldHostRenderer.BlendLength(0.4), 1e-12);
            Assert.AreEqual(FieldI1FeedCore.MinRebuildRealS, ReDefinition.Atmospheres.DensityField.Host.FieldHostRenderer.BlendLength(double.NaN), 1e-12);
        }

        // DESIGN 4 GF3 Done: mean |chart - cube| in the rim < 2/255 for a chart filled from the same field (an anchor chart off the faces'
        // axes, Kerbin)
        [TestMethod]
        public void TheChartAndTheCubeAgreeInTheRim()
        {
            FieldCoarseCube c = Filled();
            var place = new PlaceFrame(PlaceFrame.Direction(37.0, -52.0), new Double3(0.3, 0.2, 0.9), 600000.0);
            FieldWeatherMap map = FieldWeatherMap.Build(1024, 1000f);
            for (int j = 0; j < map.Ny; j++)
            for (int i = 0; i < map.Nx; i++)
            {
                double x = map.OriginXM + (i + 0.5) * map.TexelM, y = map.OriginYM + (j + 0.5) * map.TexelM;
                byte v = (byte)Math.Round(255.0 * Field(place.Inverse(x, y)));
                int k = (j * map.Nx + i) * 4;
                map.Rgba[k] = v;
                map.Rgba[k + 1] = v;
            }
            double diff = c.RimDifference(map, place, 32000.0);
            Console.WriteLine("GF3 rim mean |chart - cube| " + diff.ToString("0.00000") + " (bar " + (2.0 / 255.0).ToString("0.00000") + ")");
            Assert.IsTrue(diff < 2.0 / 255.0, "rim " + diff);
        }
    }
}
