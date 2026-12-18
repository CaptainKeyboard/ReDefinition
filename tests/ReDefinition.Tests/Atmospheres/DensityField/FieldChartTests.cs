using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.DensityField.I1Input;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.DensityField.Terrain;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GF1 FOLLOW (DECISIONS D-GF-1; global-feed DESIGN.md 2.2 as amended by DESIGN-CHECK F1-F5): the chart's frame math and the follow rule,
    // engine-free:
    //   1. the anchor chart's inverse round-trips (Kerbin and a 6 000 km body), the geographic chart's too;
    //   2. a turn about the pole is an EXACT along-track shift of every body point (x' = x - R theta, y' = y);
    //   3. R1: the cross-track re-anchor's residual (the only inexact move), recorded for Kerbin and a 6 000 km body;
    //   4. the shader's float chart of a rotated frame matches the double chart (MarchConstants.StubChart, the march's twin);
    //   5. the follow rule: shift / scroll / re-anchor / reset by the nadir, and the noise offset keeps the noise on the body;
    //   6. the warp roll (F3): MoveOrigin keeps the warp at every chart point;
    //   7. the wind's turn into the chart's axes;
    //   8. the reader in a rotated frame puts I1's disc edges at their chart distance (F5's edge check, on the CPU).
    [TestClass]
    public class FieldChartTests
    {
        private const double Kerbin = 600000.0, Big = 6000000.0;

        private static string F(double v, string f = "0.000")
        {
            return v.ToString(f, CultureInfo.InvariantCulture);
        }

        private static Double3 Dir(double latDeg, double lonDeg)
        {
            return PlaceFrame.Direction(latDeg, lonDeg);
        }

        private static PlaceFrame Rotated(double latDeg, double lonDeg, double headingDeg, double r)
        {
            // an anchor frame whose track leaves the anchor at headingDeg from north: P = up x v
            var g = new PlaceFrame(latDeg, lonDeg, r);
            double h = headingDeg * Math.PI / 180.0;
            Double3 v = g.North * Math.Cos(h) + g.East * Math.Sin(h);
            return new PlaceFrame(g.Up, Double3.Cross(g.Up, v), r);
        }

        [TestMethod]
        public void TheAnchorChartInverseRoundTrips()
        {
            foreach (double r in new[] { Kerbin, Big })
            {
                double worst = 0.0;
                // the chart's own range (|y| < pi R / 2, |x| < pi R): the map's rect reaches 512 km + the 150 km re-anchor limit (1.1 rad on Kerbin)
                double lim = Math.Min(1000000.0, 1.25 * r), step = lim / 8.0;
                foreach (PlaceFrame p in new[] { Rotated(-0.1, -69.8, 90.0, r), Rotated(70.0, -74.6, 60.0, r), Rotated(89.5, -74.6, 0.0, r), Rotated(-35.0, 120.0, 211.0, r) })
                    for (double x = -lim; x <= lim; x += step)
                    for (double y = -lim; y <= lim; y += step)
                    {
                        double bx, by;
                        p.ChartOf(p.Inverse(x, y), out bx, out by);
                        worst = Math.Max(worst, Math.Max(Math.Abs(bx - x), Math.Abs(by - y)));
                    }
                Console.WriteLine("R " + F(r / 1000.0, "0") + " km: anchor chart round trip max " + worst.ToString("E2", CultureInfo.InvariantCulture) + " m");
                Assert.IsTrue(worst < 1e-5, "round trip " + worst + " m");
            }
            // the geographic chart: LatLon / Inverse against Chart (the reader's formula against the march's)
            var s = new PlaceFrame(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, Kerbin);
            double gw = 0.0;
            for (double x = -500000.0; x <= 500000.0; x += 50000.0)
            for (double y = -500000.0; y <= 500000.0; y += 50000.0)
            {
                double bx, by;
                s.ChartOf(s.Inverse(x, y), out bx, out by);
                gw = Math.Max(gw, Math.Max(Math.Abs(bx - x), Math.Abs(by - y)));
            }
            Assert.IsTrue(gw < 1e-5, "geographic round trip " + gw + " m");
            // the anchor frame is orthonormal and right-handed as the place frame (East x North = Up)
            PlaceFrame q = Rotated(70.0, -74.6, 60.0, Kerbin);
            Assert.AreEqual(1.0, Double3.Dot(Double3.Cross(q.East, q.North), q.Up), 1e-12);
            Assert.AreEqual(0.0, q.LatitudeRad);
        }

        [TestMethod]
        public void ATurnAboutThePoleIsAnExactAlongTrackShift()
        {
            foreach (double r in new[] { Kerbin, Big })
            {
                PlaceFrame p = Rotated(70.0, -74.6, 60.0, r);
                double theta = 137000.0 / r;
                PlaceFrame q = p.TurnedAboutPole(theta);
                double worst = 0.0;
                for (double x = -600000.0; x <= 600000.0; x += 50000.0)
                for (double y = -600000.0; y <= 600000.0; y += 50000.0)
                {
                    Double3 d = p.Inverse(x, y);
                    double qx, qy;
                    q.ChartOf(d, out qx, out qy);
                    worst = Math.Max(worst, Math.Max(Math.Abs(qx - (x - r * theta)), Math.Abs(qy - y)));
                }
                Console.WriteLine("R " + F(r / 1000.0, "0") + " km: shift 137 km along the track, |x' - (x - R theta)|, |y' - y| max " + worst.ToString("E2", CultureInfo.InvariantCulture) + " m");
                Assert.IsTrue(worst < 1e-5, "exact shift " + worst + " m");
            }
        }

        // R1 (D-GF-1 F1): the cross-track re-anchor by beta = 0.25 (its trigger) moves the noise of a point at chart distance d from the new
        // anchor by the residual. Two terms: along the chart's x the old chart's x scale at the new anchor, d (1 / cos(beta) - 1) ~ d beta^2 / 2
        // (DESIGN 2.2 (b)'s estimate, LINEAR in d: 3.2 % of d at beta 0.25), along y DESIGN-CHECK F1's R beta (1 - cos(d / R)) (quadratic,
        // smaller). Recorded for Kerbin and a 6 000 km body (the x term does not depend on R).
        [TestMethod]
        public void TheCrossTrackReanchorResidualIsRecorded()
        {
            foreach (double r in new[] { Kerbin, Big })
            {
                // the angle the follow rule realises: the nadir's |y| just past ReanchorShare x R, rounded to whole texels (+1 km)
                double beta = (FieldChart.ReanchorShare * r + 1000.0) / r;
                string line = "R " + F(r / 1000.0, "0") + " km, re-anchor beta " + F(beta, "0.0000") + " (" + F(r * beta / 1000.0, "0") + " km):";
                foreach (double d in new[] { 1000.0, 10000.0, 50000.0, 100000.0, 200000.0 })
                {
                    double res = FieldChart.ReanchorResidualM(r, beta, d);
                    double estX = d * (1.0 / Math.Cos(beta) - 1.0), estY = r * beta * (1.0 - Math.Cos(d / r));
                    line += " d " + F(d / 1000.0, "0") + " km -> " + F(res, "0.0") + " m (x term " + F(estX, "0.0") + ", y term " + F(estY, "0.0") + ");";
                    Assert.IsTrue(res >= 0.8 * estX && res <= 1.3 * (estX + estY) + 1e-3, "residual " + res + " m at " + d + " m");
                }
                Console.WriteLine(line);
            }
            // the along-track shift has none
            Assert.AreEqual(0.0, FieldChart.ReanchorResidualM(Kerbin, 0.0, 200000.0), 1e-6);
        }

        // the shader's float chart (MarchConstants.StubChart, the twin of CloudMarch.cginc MarchStubChart) of a rotated anchor frame against the
        // double chart, from a 20 km and a 100 km camera: below a tenth of the footprint (the precision line of MarchTests)
        [TestMethod]
        public void TheFloatChartOfARotatedFrameMatchesTheDoubleChart()
        {
            PlaceFrame p = Rotated(70.0, -74.6, 60.0, Kerbin);
            foreach (double alt in new[] { 20000.0, 100000.0 })
            {
                Double3 camPos = p.Inverse(40000.0, -30000.0) * (Kerbin + alt);
                var cam = new MarchCamera(camPos, camPos * -1.0 + p.East * 50000.0, p.North, 60.0, 1920, 1080);
                var region = new OccupiedRegion(133.0, 383.0, p.Up * (Kerbin + 250.0), 724000.0, 0.0);
                MarchConstants k = MarchConstants.Build(cam, 1080.0, p, region, new MarchSettings(), 667f, 0);
                Assert.AreEqual(0f, k.PlaceLat[0], "lat0 = 0 in an anchor frame");
                double worstRel = 0.0, worst = 0.0;
                for (double x = 0.0; x <= 80000.0; x += 5000.0)
                for (double y = -70000.0; y <= 10000.0; y += 5000.0)
                {
                    Double3 target = p.Inverse(x, y) * (Kerbin + 250.0);
                    Double3 rel = target - cam.Position;
                    double t = rel.Length;
                    Double3 d = rel * (1.0 / t);
                    double rx, ry, rz;
                    p.Chart(cam.Position + d * t, out rx, out ry, out rz);
                    float fx, fy;
                    k.StubChart((float)t, (float)d.X, (float)d.Y, (float)d.Z, out fx, out fy);
                    double err = Math.Max(Math.Abs(fx - rx), Math.Abs(fy - ry));
                    worst = Math.Max(worst, err);
                    worstRel = Math.Max(worstRel, err / (k.Footprint[0] * t));
                }
                Console.WriteLine("anchor 70 N, camera " + F(alt / 1000.0, "0") + " km: float chart vs double max " + F(worst, "0.0000") + " m = "
                                  + worstRel.ToString("E2", CultureInfo.InvariantCulture) + " of the footprint");
                Assert.IsTrue(worstRel < 0.1, "chart error " + worst + " m");
            }
        }

        // the noise coordinate of a body point (chart + Noise: the field reads noise at chart - D, D' = D - Shift) before and after a move
        private static void NoiseOf(FieldChart c, Double3 point, out double nx, out double ny)
        {
            double x, y;
            c.Place.ChartOf(point, out x, out y);
            nx = x + c.NoiseX;
            ny = y + c.NoiseY;
        }

        [TestMethod]
        public void TheChartFollowsTheNadirWithShiftScrollReanchorAndReset()
        {
            FieldWeatherMap grid = FieldWeatherMap.Build(1024, 1000f);
            Double3 a = Dir(70.0, -74.6);
            var g = new PlaceFrame(70.0, -74.6, Kerbin);
            double h = 60.0 * Math.PI / 180.0;
            Double3 v = (g.North * Math.Cos(h) + g.East * Math.Sin(h)) * 2200.0;
            FieldChart c0 = FieldChart.Anchor(a, v, Kerbin, grid, null);
            Assert.AreEqual(FieldChartMove.Reset, c0.Move);
            Assert.AreEqual(-512000.0, c0.RectX0);
            Assert.AreEqual(-512000.0, c0.RectY0);
            // the track runs along x: the velocity's direction is the chart's east
            Assert.AreEqual(1.0, Double3.Dot(c0.Place.East, (v - c0.Place.Up * Double3.Dot(v, c0.Place.Up)).Normalized), 1e-12);
            // inside the window: no move (the same chart)
            Assert.AreSame(c0, c0.Next(c0.Place.Inverse(100000.0, -90000.0), v, grid));
            // along the track beyond the window: an exact shift by the nadir's whole texels, the rect's x centred
            Double3 n1 = c0.Place.Inverse(130400.0, 20000.0);
            FieldChart c1 = c0.Next(n1, v, grid);
            Assert.AreEqual(FieldChartMove.Shift, c1.Move);
            Assert.AreEqual(130000.0, c1.ShiftX, 1e-9);
            Assert.AreEqual(-512000.0, c1.RectX0);
            Assert.AreEqual(c0.RectY0, c1.RectY0);
            double nx0, ny0, nx1, ny1, worst = 0.0;
            for (double x = -400000.0; x <= 400000.0; x += 100000.0)
            for (double y = -400000.0; y <= 400000.0; y += 100000.0)
            {
                Double3 q = c0.Place.Inverse(x, y);
                NoiseOf(c0, q, out nx0, out ny0);
                NoiseOf(c1, q, out nx1, out ny1);
                worst = Math.Max(worst, Math.Max(Math.Abs(nx1 - nx0), Math.Abs(ny1 - ny0)));
            }
            Console.WriteLine("shift: the noise coordinate of body points moves by " + worst.ToString("E2", CultureInfo.InvariantCulture) + " m");
            Assert.IsTrue(worst < 1e-5, "the noise stays on the body at a shift");
            // across the track beyond the window: the rect scrolls to the 64-texel lattice, the frame stays
            FieldChart c2 = c1.Next(c1.Place.Inverse(0.0, 140000.0), v, grid);
            Assert.AreEqual(FieldChartMove.Scroll, c2.Move);
            Assert.AreEqual(128000.0 - 512000.0, c2.RectY0, 1e-9);
            Assert.AreEqual(0.0, c2.ShiftX);
            Assert.AreEqual(0.0, c2.ShiftY);
            // farther across than ReanchorShare x R from the anchor: a re-anchor about the east axis, the rect centred again
            Assert.AreSame(c2, c2.Next(c2.Place.Inverse(0.0, 140000.0), v, grid), "within the scrolled window and ReanchorShare x R");
            // the nadir past ReanchorShare x R (150 km): a re-anchor by the nadir's own y (whole texels) even inside the window, so beta
            // stays at the share (CODE-CHECK fix 1: not a 256 km lattice point, beta 0.43)
            FieldChart c3 = c2.Next(c2.Place.Inverse(0.0, 150600.0), v, grid);
            Assert.AreEqual(FieldChartMove.Reanchor, c3.Move);
            Assert.AreEqual(151000.0, c3.ShiftY, 1e-9);
            Assert.AreEqual(-512000.0, c3.RectY0);
            Assert.IsTrue(c3.ShiftY / Kerbin < FieldChart.ReanchorShare + 0.002, "beta " + c3.ShiftY / Kerbin);
            double rx, ry;
            c3.Place.ChartOf(c2.Place.Inverse(0.0, 150600.0), out rx, out ry);
            Assert.AreEqual(150600.0 - 151000.0, ry, 1e-3, "the nadir in the re-anchored chart (exact on the chart's meridian)");
            Assert.AreEqual(0.0, rx, 1e-3);
            // from a centred rect too (the window's edge 128 km lies below the share)
            Assert.AreEqual(FieldChartMove.Scroll, c0.Next(c0.Place.Inverse(0.0, 140000.0), v, grid).Move);
            Assert.AreEqual(FieldChartMove.Reanchor, c0.Next(c0.Place.Inverse(0.0, -150700.0), v, grid).Move);
            // a jump beyond half the map: a new anchor at the nadir
            FieldChart c4 = c3.Next(Dir(0.0, 15.4), v, grid);
            Assert.AreEqual(FieldChartMove.Reset, c4.Move);
            double lat, lon;
            c4.AnchorLatLon(out lat, out lon);
            Assert.AreEqual(0.0, lat, 1e-9);
            Assert.AreEqual(15.4, lon, 1e-9);
            // from the stub's chart: always a new anchor
            FieldChart stub = FieldChart.OfStub(new PlaceFrame(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, Kerbin), grid);
            Assert.IsTrue(stub.Stub);
            Assert.AreEqual(FieldChartMove.Reset, stub.Next(Dir(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg), v, grid).Move);
            // after a jump: a track across the chart needs a new anchor (k20 22:19: an at-rest chart, P north, and a 30 deg orbit's track
            // heading 60 deg at the node: 0.5 along the pole); the chart's own track and a slow vessel do not
            FieldChart atRest = FieldChart.Anchor(a, new Double3(0, 0, 0), Kerbin, grid, null);
            double h2 = 60.0 * Math.PI / 180.0;
            Double3 orbitV = (g.North * Math.Cos(h2) + g.East * Math.Sin(h2)) * 2100.0;
            Assert.IsTrue(atRest.TrackMisaligned(a, orbitV), "a 60 deg heading across a north-pole chart");
            Assert.IsFalse(c0.TrackMisaligned(a, v), "the chart's own track");
            Assert.IsFalse(atRest.TrackMisaligned(a, orbitV * (50.0 / 2100.0)), "below AlignSpeedMs");
            Assert.IsFalse(atRest.TrackMisaligned(a, g.East * 2100.0), "due east on a north-pole chart");
            // at rest the pole is the local north; at the exact pole the body's x axis
            Assert.AreEqual(1.0, Double3.Dot(FieldChart.TrackPole(a, new Double3(0, 0, 0)), g.North), 1e-12);
            Double3 np = FieldChart.TrackPole(new Double3(0, 0, 1), new Double3(0, 0, 0));
            Assert.AreEqual(1.0, np.X, 1e-12);
        }

        [TestMethod]
        public void TheWarpRollKeepsTheWarpAtEveryChartPoint()
        {
            FieldWeatherMap m = FieldWeatherMap.Build(64, 16000f);
            FieldWeatherMap moved = m.Copy();
            moved.MoveOrigin(m.OriginXM + 5 * m.TexelM, m.OriginYM - 3 * m.TexelM);
            var s0 = new float[4];
            var s1 = new float[4];
            int differ = 0, n = 0;
            for (int j = -40; j < 120; j += 7)
            for (int i = -40; i < 120; i += 5)
            {
                // texel centres of both grids (the move is whole texels) and points between them
                foreach (float f in new[] { 0.5f, 0.25f })
                {
                    float x = m.OriginXM + (i + f) * m.TexelM, y = m.OriginYM + (j + f) * m.TexelM;
                    m.SampleWrap(x, y, s0);
                    moved.SampleWrap(x, y, s1);
                    n++;
                    if (Math.Abs(s0[2] - s1[2]) > 1e-6f || Math.Abs(s0[3] - s1[3]) > 1e-6f) differ++;
                }
            }
            Console.WriteLine("warp roll: " + differ + " of " + n + " chart points read another warp");
            Assert.AreEqual(0, differ);
            // R, G are the reader's (untouched by the roll)
            for (int k = 0; k < m.Nx * m.Ny; k++)
            {
                Assert.AreEqual(m.Rgba[4 * k], moved.Rgba[4 * k]);
                Assert.AreEqual(m.Rgba[4 * k + 1], moved.Rgba[4 * k + 1]);
            }
            Assert.AreEqual(1024000.0, m.WarpPeriodM, 1e-6, "the warp is periodic with the map's size");
        }

        [TestMethod]
        public void TheWindTurnsIntoTheChartsAxes()
        {
            double c, s;
            Assert.IsTrue(FieldChart.WindBasis(new PlaceFrame(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, Kerbin), out c, out s));
            Assert.AreEqual(1.0, c);
            Assert.AreEqual(0.0, s);
            // a track due north: the chart's x is north, its y west
            Assert.IsTrue(FieldChart.WindBasis(Rotated(20.0, 10.0, 0.0, Kerbin), out c, out s));
            Assert.AreEqual(0.0, c, 1e-12);
            Assert.AreEqual(1.0, s, 1e-12);
            FieldWeatherMap grid = FieldWeatherMap.Build(64, 16000f);
            FieldChart ch = FieldChart.Anchor(Dir(20.0, 10.0), PlaceFrame.Direction(20.0, 10.0) * 0.0 + new PlaceFrame(20.0, 10.0, Kerbin).North * 100.0, Kerbin, grid, null);
            double x, y;
            ch.WindToChart(3.0, 4.0, out x, out y);
            Assert.AreEqual(4.0, x, 1e-9, "the north wind along the chart's x");
            Assert.AreEqual(-3.0, y, 1e-9, "the east wind against the chart's y (west)");
            // at the exact pole no local east: the basis is refused (the host keeps the previous one)
            Assert.IsFalse(FieldChart.WindBasis(new PlaceFrame(new Double3(0, 0, 1), new Double3(1, 0, 0), Kerbin), out c, out s));
        }

        // F5's edge check on the CPU: I1 holds Cu 1 inside two discs (radius 150 km about the anchor at 70 N, and one 300 km north of it), 0
        // outside; the reader's map in the rotated anchor chart puts the edges at the discs' chart distances within one L0 texel plus one map
        // texel, the north disc along the chart's axis the track's heading gives.
        [TestMethod]
        public void TheReaderInARotatedFramePutsI1sEdgesAtTheirChartDistance()
        {
            const double rc = 150000.0, l0 = 3700.0;
            double lat0 = 70.0, lon0 = -74.6;
            Double3 c1 = Dir(lat0, lon0);
            double lat2 = lat0 + 300000.0 / Kerbin * 180.0 / Math.PI;
            Double3 c2 = Dir(lat2, lon0);
            Func<double, double, I1Record> at = (la, lo) =>
            {
                Double3 d = Dir(la, lo);
                bool inside = Math.Acos(Math.Min(1.0, Double3.Dot(d, c1))) * Kerbin < rc || Math.Acos(Math.Min(1.0, Double3.Dot(d, c2))) * Kerbin < rc;
                var r = new I1Record();
                r.Amount[OverlapRule.GCu] = inside ? 1f : 0f;
                r.BaseM[OverlapRule.GCu] = 133f;
                r.TopM[OverlapRule.GCu] = 433f;
                r.BaseM[OverlapRule.GSc] = 197f;
                r.TopM[OverlapRule.GSc] = 286f;
                return r;
            };
            var raw = new byte[I1Layout.KeyframeBytes()];
            for (int i = 0; i < L0Cube.Count; i++)
            {
                double la, lo;
                L0Cube.LatLon(i, out la, out lo);
                I1Layout.Pack(at(la, lo), raw, i * I1Layout.StrideBytes);
            }
            FieldI1Keyframe a = FieldI1Keyframe.FromBytes(raw, 600.0), b = FieldI1Keyframe.FromBytes(raw, 1200.0);
            var types = new[]
            {
                new FieldType { Name = "Cu", Index = 0, BaseM = 133f, TopM = 383f, BandM = 2f },
                new FieldType { Name = "Sc", Index = 1, BaseM = 197f, TopM = 286f, BandM = 2f },
            };
            FieldWeatherMap map = FieldWeatherMap.Build(256, 4000f);
            // the track heads 60 deg east of north: the north disc lies at chart angle 60 deg from +x towards +y... (P = up x v)
            PlaceFrame place = Rotated(lat0, lon0, 60.0, Kerbin);
            FieldI1Reader.Result res = FieldI1Reader.Build(map, null, null, types, 0f, place, a, b, 900.0, 191f);
            Assert.IsNotNull(res.Vertical);
            // the anchor disc's edge along +x, -x, +y, -y from the map's centre
            double tol = l0 + map.TexelM;
            foreach (int[] dir in new[] { new[] { 1, 0 }, new[] { -1, 0 }, new[] { 0, 1 }, new[] { 0, -1 } })
            {
                double edge = EdgeAlong(map, 0.0, 0.0, dir[0], dir[1]);
                Console.WriteLine("anchor disc edge along (" + dir[0] + ", " + dir[1] + "): " + F(edge / 1000.0, "0.0") + " km (I1 radius " + F(rc / 1000.0, "0") + " km)");
                Assert.AreEqual(rc, edge, tol, "anchor disc edge");
            }
            // the north disc's centre in the chart: north is at -60 deg from the track (x) towards y = P side... read it from the map
            double nx, ny;
            place.ChartOf(c2, out nx, out ny);
            double heading = Math.Atan2(ny, nx) * 180.0 / Math.PI;
            Console.WriteLine("north disc centre in the chart: (" + F(nx / 1000.0, "0.0") + ", " + F(ny / 1000.0, "0.0") + ") km, angle " + F(heading, "0.0") + " deg from the track");
            // off the chart's axes the equirectangular chart stretches x by 1 / cos(y / R) (0.91 at 257 km): 302.6 km at 58.1 deg
            Assert.AreEqual(300000.0, Math.Sqrt(nx * nx + ny * ny), 5000.0, "300 km away");
            Assert.AreEqual(60.0, heading, 3.0, "north lies 60 deg to the left of a track heading 60 deg east of north");
            int i0 = (int)Math.Floor((nx - map.OriginXM) / map.TexelM), j0 = (int)Math.Floor((ny - map.OriginYM) / map.TexelM);
            Assert.AreEqual(255, map.Rgba[(j0 * map.Nx + i0) * 4], "the map holds the north disc at its chart point");
            Assert.IsTrue(double.IsNaN(res.HEffMinM), "no rasters, no h_eff rows");
            // CODE-CHECK fix 5: on P11's rasters the build takes h_eff, Delta, its blend depth (at the rect's centre) and the region's ground
            // (the lowest h_eff) from the rasters, not from the stub
            var heights = new float[L0Cube.Count];
            var hEff = new float[L0Cube.Count];
            for (int i = 0; i < L0Cube.Count; i++)
            {
                heights[i] = 900f;
                hEff[i] = 700f;
            }
            var ground = new FieldI1Reader.Ground(heights, hEff, true, 3.5);
            FieldWeatherMap map2 = FieldWeatherMap.Build(64, 16000f);
            FieldI1Reader.Result g = FieldI1Reader.Build(map2, null, ground, types, 0f, place, a, b, 900.0, 191f);
            Assert.AreEqual(700.0, g.HEffMinM, 0.01);
            Assert.AreEqual(700.0, g.HEffCentreM, 0.01);
            Assert.AreEqual(FieldVerticalMap.StubBlendDepthM(types, 700f, 3.5), g.Vertical.BlendDepthM, 1e-3f);
            var s4 = new float[4];
            g.Vertical.Sample(1000f, -2000f, s4);
            Assert.AreEqual(700f, s4[FieldVerticalMap.ChH], 0.5f);
            Assert.AreEqual(200f, s4[FieldVerticalMap.ChD], 0.5f);
        }

        // the distance from (x0, y0) along (dx, dy) where the map's Cu falls below half
        private static double EdgeAlong(FieldWeatherMap map, double x0, double y0, int dx, int dy)
        {
            var s = new float[4];
            for (double d = 0.0; d < 0.5 * map.Nx * map.TexelM; d += 250.0)
            {
                map.Sample((float)(x0 + dx * d), (float)(y0 + dy * d), s);
                if (s[0] < 0.5f) return d;
            }
            return double.NaN;
        }
    }
}
