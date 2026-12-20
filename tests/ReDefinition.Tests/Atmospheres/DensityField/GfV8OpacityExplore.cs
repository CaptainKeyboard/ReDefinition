using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;
using VerticalMap = ReDefinition.Atmospheres.DensityField.Terrain.FieldVerticalMap;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GF-V8 CAUSE EXPLORE (no bar; numbers for the cause): k20b 20261220-115728 V8 inner ring realised .56 at drawable .43 (Cu .415,
    // deck .014). Per uniform forced cover: the near image (fine march at ThresholdLevelW0, the calibration's target), the nadir column's
    // far alpha at footprints across and beyond the threshold table's last level (2 048 m) to V8's, and the V8 pixels of the inner ring
    // (FieldHostFrame.DiscInnerShare) on the CPU twin of the product loop.
    // Result (2026-12-20, before the fix): the calibration holds (Cu .415: near image .419, nadir column .410 at every footprint 256 m ..
    // 10 km; nadir pixel .437), but the inner ring's pixels realise .548 against the fine march's .439 along the same rays, the excess
    // growing with the ring's radius (zenith up to ~20 deg): the slant far steps decorrelated over the far slab's chord (cause; fix
    // FieldRayMarch.HorizontalOverlapM). The twin's .551 (Cu + deck) matches the game's .562.
    // GF-V8b (2026-12-20, k20b 20261220-162246 V8 inner realised .377 at drawable .428): (b) with max(L_par, w) the ring's slant steps
    // stayed fully correlated while each footprint disc held a thin part of the layer (ring thirds .425 / .403 / .394, largest c_vol .32 /
    // .29 / .22, nadir pixel .426 / .32): the ring under the column. Fix: max(L_par, min(w, W)), W the body width (thirds .428 / .414 /
    // .420). (a) the twin through the weather chain (uniform .405, patchy .409 at drawable .423 before; .422 / .426 after) reproduces
    // the forced-cover twin, so neither the chain read nor the cover's patchiness gives the game's .377; the remaining inputs the twin does
    // not have are the generator's per-texel bases and the terrain chain (game lift up to 6.9 km).
    [TestClass]
    public class GfV8OpacityExplore
    {
        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        // The near and middle views under the GF-V8 overlap change: the mean pixel alpha with the horizontal overlap over L_par alone (before)
        // and over max(L_par, w) (after), and the fine reference along the same rays (~1 m footprint, N_max 4096), per pose (altitude, pitch
        // below the horizon; V8: the inner ring), uniform Cu .415, the same pixels and xi.
        // Result (2026-12-20, Cu .415): before / after / fine 1.5 km .382 / .382 / .390; 3 km .510 / .510 / .513; 20 km pitch 45 .569 / .559 /
        // .570; 100 km pitch 60 .561 / .484 / .467; 300 km nadir .592 / .420 / .425; V8 inner ring .547 / .401 / .428. (L_par + w instead of
        // the max: 20 km .549, 100 km .461, 300 km .411; the slab chord over the slab's ray length instead of the step's: 20 km .544, 100 km
        // .494, 300 km .450, V8 .418 - both rejected.)
        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreTheOverlapChangeAtNearPoses()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            PlaceFrame place = FieldHostFrame.PlaceOn(StubPlace.HomeRadiusM);
            OccupiedRegion region = FieldHostFrame.RegionOf(f, place, f.GroundM);
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium);
            float[] before = f.ForcedCover;
            bool mapBefore = f.UseCoverMap;
            try
            {
                f.UseCoverMap = false;
                f.ForcedCover = new[] { 0.415f, 0f };
                foreach (double[] pose in new[] { new[] { 1500.0, 10.0 }, new[] { 3000.0, 25.0 }, new[] { 20000.0, 45.0 }, new[] { 100000.0, 60.0 }, new[] { 300000.0, 90.0 }, new[] { 5.0e6, 90.0 } })
                {
                    double alt = pose[0], p = pose[1] * Math.PI / 180.0;
                    Double3 fwd = place.North * Math.Cos(p) - place.Up * Math.Sin(p), up = place.North * Math.Sin(p) + place.Up * Math.Cos(p);
                    var cam = new MarchCamera(place.Up * (place.RadiusM + alt), fwd, up, 60.0, 1920, 1080);
                    MarchConstants k = MarchConstants.Build(cam, 1080, place, region, s, f.OverlapLengthM, 0);
                    k.WidenToShell(cam.Position);
                    f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                    var oldRule = new FieldRayMarch.Rule { FootprintOverlap = false };
                    var newRule = new FieldRayMarch.Rule();
                    var c0 = new FieldRayMarch.Counts();
                    var c1 = new FieldRayMarch.Counts();
                    var rng = new Random(5);
                    // the fine reference along the same rays: footprint ~1 m at the pose's distance, N_max 4096
                    double scale = Math.Max(10.0, alt / 1000.0);
                    MarchConstants kf = MarchConstants.Build(cam, 1080 * scale, place, region, s, f.OverlapLengthM, 0);
                    kf.WidenToShell(cam.Position);
                    kf.Limits[0] = 4096f;
                    var cf = new FieldRayMarch.Counts();
                    double aF = 0.0;
                    double a0 = 0.0, a1 = 0.0, maxD = 0.0;
                    int hits = 0, n = 0, over01 = 0;
                    for (int i = 0; i < 1500; i++)
                    {
                        float px = (float)(rng.NextDouble() * cam.Width), py = (float)(rng.NextDouble() * cam.Height), xi = (float)rng.NextDouble();
                        if (alt > 1e6)
                        {
                            // V8: the inner ring (35 px of the disc's ~101 px radius)
                            double rho = 35.0 * Math.Sqrt(rng.NextDouble()), phi = 2.0 * Math.PI * rng.NextDouble();
                            px = (float)(0.5 * cam.Width + rho * Math.Cos(phi));
                            py = (float)(0.5 * cam.Height + rho * Math.Sin(phi));
                        }
                        float x0 = FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, oldRule, c0);
                        float x1 = FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, newRule, c1);
                        f.ClearFootSlope = FieldRayMarch.Footprint(kf, 1f);
                        aF += FieldRayMarch.Pixel(f, cam, place, kf, px, py, xi, newRule, cf);
                        f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                        n++;
                        if (Math.Max(x0, x1) > 0.001f) hits++;
                        a0 += x0;
                        a1 += x1;
                        maxD = Math.Max(maxD, Math.Abs(x1 - x0));
                        if (Math.Abs(x1 - x0) > 0.01) over01++;
                    }
                    Console.WriteLine("pose alt " + F(alt) + " m pitch " + F(pose[1]) + ": mean alpha before " + F(a0 / n) + " after " + F(a1 / n) + " fine reference " + F(aF / n)
                                      + " (fine cap hits " + cf.CapHits + ") (cloudy pixels " + hits + " of " + n + "), max |d| " + F(maxD) + ", pixels |d| > .01: " + over01 + "; footprint at 10 km " + F(FieldRayMarch.Footprint(k, 10000f)) + " m");
                }
            }
            finally
            {
                f.ForcedCover = before;
                f.UseCoverMap = mapBefore;
                f.ClearFootSlope = 0f;
            }
        }

        // GF-V8b: the horizontal overlap length candidates against the fine march along the same rays, per pose, uniform Cu .415 (and V8 with
        // the game's deck .014): L_par alone, max(L_par, w) (product), no horizontal decorrelation (infinite), the body width W = 2 r_C of
        // the sample's dome (max(L_par, W)) and the box capped at the body width (max(L_par, min(w, W))); the mean w, L_par and W over the
        // cloudy samples of the product march.
        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreTheHorizontalLengthCandidates()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            PlaceFrame place = FieldHostFrame.PlaceOn(StubPlace.HomeRadiusM);
            OccupiedRegion region = FieldHostFrame.RegionOf(f, place, f.GroundM);
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium);
            float[] before = f.ForcedCover;
            bool mapBefore = f.UseCoverMap;
            double sw = 0.0, sl = 0.0, sb = 0.0, sn = 0.0;
            var names = new[] { "Lpar", "max(Lpar,w)", "inf", "max(Lpar,W)", "product max(Lpar,min(w,W))" };
            var rules = new FieldRayMarch.Rule[names.Length];
            rules[0] = new FieldRayMarch.Rule { FootprintOverlap = false };
            rules[1] = new FieldRayMarch.Rule
            {
                Horizontal = (x, w, bw) =>
                {
                    sw += w;
                    sl += x.LPar;
                    sb += bw;
                    sn++;
                    return Math.Max(x.LPar, w);
                },
            };
            rules[2] = new FieldRayMarch.Rule { Horizontal = (x, w, bw) => 1e30f };
            rules[3] = new FieldRayMarch.Rule { Horizontal = (x, w, bw) => Math.Max(x.LPar, bw) };
            rules[4] = new FieldRayMarch.Rule();
            var fineRule = new FieldRayMarch.Rule();
            try
            {
                f.UseCoverMap = false;
                var poses = new[]
                {
                    new[] { 1500.0, 10.0, 0.415, 0.0 }, new[] { 3000.0, 25.0, 0.415, 0.0 }, new[] { 20000.0, 45.0, 0.415, 0.0 }, new[] { 100000.0, 60.0, 0.415, 0.0 },
                    new[] { 300000.0, 90.0, 0.415, 0.0 }, new[] { 5.0e6, 90.0, 0.415, 0.0 }, new[] { 5.0e6, 90.0, 0.415, 0.014 },
                };
                foreach (double[] pose in poses)
                {
                    f.ForcedCover = new[] { (float)pose[2], (float)pose[3] };
                    double alt = pose[0], p = pose[1] * Math.PI / 180.0;
                    Double3 fwd = place.North * Math.Cos(p) - place.Up * Math.Sin(p), up = place.North * Math.Sin(p) + place.Up * Math.Cos(p);
                    var cam = new MarchCamera(place.Up * (place.RadiusM + alt), fwd, up, 60.0, 1920, 1080);
                    MarchConstants k = MarchConstants.Build(cam, 1080, place, region, s, f.OverlapLengthM, 0);
                    k.WidenToShell(cam.Position);
                    double scale = Math.Max(10.0, alt / 1000.0);
                    MarchConstants kf = MarchConstants.Build(cam, 1080 * scale, place, region, s, f.OverlapLengthM, 0);
                    kf.WidenToShell(cam.Position);
                    kf.Limits[0] = 4096f;
                    var rng = new Random(5);
                    var sum = new double[names.Length];
                    double fine = 0.0;
                    sw = sl = sb = sn = 0.0;
                    int n = alt > 1e6 ? 600 : 1000;
                    var cf = new FieldRayMarch.Counts();
                    for (int i = 0; i < n; i++)
                    {
                        float px = (float)(rng.NextDouble() * cam.Width), py = (float)(rng.NextDouble() * cam.Height), xi = (float)rng.NextDouble();
                        if (alt > 1e6)
                        {
                            double rho = 35.0 * Math.Sqrt(rng.NextDouble()), phi = 2.0 * Math.PI * rng.NextDouble();
                            px = (float)(0.5 * cam.Width + rho * Math.Cos(phi));
                            py = (float)(0.5 * cam.Height + rho * Math.Sin(phi));
                        }
                        f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                        for (int r = 0; r < names.Length; r++) sum[r] += FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, rules[r], new FieldRayMarch.Counts());
                        f.ClearFootSlope = FieldRayMarch.Footprint(kf, 1f);
                        fine += FieldRayMarch.Pixel(f, cam, place, kf, px, py, xi, fineRule, cf);
                    }
                    var line = new System.Text.StringBuilder("pose alt " + F(alt) + " pitch " + F(pose[1]) + " Cu " + F(pose[2]) + " Sc " + F(pose[3]) + ": fine " + F(fine / n));
                    for (int r = 0; r < names.Length; r++) line.Append("; " + names[r] + " " + F(sum[r] / n));
                    line.Append("; product cloudy samples: mean w " + F(sw / Math.Max(sn, 1)) + " L_par " + F(sl / Math.Max(sn, 1)) + " W " + F(sb / Math.Max(sn, 1)) + " (n " + sn + ")");
                    Console.WriteLine(line.ToString());
                }
            }
            finally
            {
                f.ForcedCover = before;
                f.UseCoverMap = mapBefore;
                f.ClearFootSlope = 0f;
            }
        }

        // GF-V8b (a): the V8 inner ring through the WEATHER CHAIN (the game's cover source; ForcedCover off): a uniform chain (Cu .415, deck
        // .014) and a patchy one (Cu .415 +- .35 x a product of sines, ~95 km half-period; deck .014), each ray's drawable union at its
        // layer-middle hit point beside its realised alpha (the game's planet.inner rows); plus, per ring third and for the nadir pixel of
        // parallel cameras, the product march's samples per ray, cloudy samples per ray and the largest c_vol along the ray (forced Cu .415).
        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreV8RingThroughTheChain()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            PlaceFrame place = FieldHostFrame.PlaceOn(StubPlace.HomeRadiusM);
            double r = place.RadiusM, alt = 5.0e6;
            var cam = new MarchCamera(place.Up * (r + alt), place.Up * -1.0, place.North, 60.0, 1920, 1080);
            OccupiedRegion region = FieldHostFrame.RegionOf(f, place, f.GroundM);
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium);
            MarchConstants k = MarchConstants.Build(cam, 1080, place, region, s, f.OverlapLengthM, 0);
            k.WidenToShell(cam.Position);
            double ang = Math.Asin(r / (r + alt));
            double rInner = FieldHostFrame.DiscInnerShare * Math.Tan(ang) / cam.TanY * 0.5 * cam.Height;
            float b0 = f.Types[0].BaseM, b1 = f.Types[1].BaseM;
            double mid = 0.5 * (k.ShellR[0] + k.ShellR[1]);
            Func<double, double, double, double> patch = (x, y, z) => 0.415 + 0.35 * Math.Sin(40.0 * x + 0.3) * Math.Sin(40.0 * z + 1.1) * Math.Sin(40.0 * y + 0.7);
            float[] before = f.ForcedCover;
            bool mapBefore = f.UseCoverMap;
            try
            {
                f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                foreach (bool patchy in new[] { false, true })
                {
                    f.ForcedCover = null;
                    f.UseCoverMap = mapBefore;
                    // the L0 frame: x lat 0 / lon 0, y the north pole, z lat 0 / lon 90 E = body (X, Z, Y)
                    Func<double, double, double, double> cu = (x, y, z) => patchy ? Math.Max(0.0, Math.Min(1.0, patch(x, y, z))) : 0.415;
                    FieldChainRead w = FieldChainRead.FromFunction(L0Cube.N, (x, y, z, c, h) =>
                    {
                        c[0] = cu(x, y, z);
                        c[1] = 0.014;
                        h[0] = c[0] * b0;
                        h[1] = c[1] * b1;
                    });
                    w.SetFrame(place, b0, b1);
                    f.SetWeather(w);
                    var rng = new Random(23);
                    var pr = new FieldRayMarch.Rule();
                    var old = new FieldRayMarch.Rule { Horizontal = (x, ww, bw) => Math.Max(x.LPar, ww) };
                    var counts = new FieldRayMarch.Counts();
                    double re = 0.0, dr = 0.0, reOld = 0.0;
                    const int m = 600;
                    for (int i = 0; i < m; i++)
                    {
                        double rho = rInner * Math.Sqrt(rng.NextDouble()), phi = 2.0 * Math.PI * rng.NextDouble();
                        float px = (float)(0.5 * cam.Width + rho * Math.Cos(phi) - 0.5), py = (float)(0.5 * cam.Height + rho * Math.Sin(phi) - 0.5);
                        float xi = (float)rng.NextDouble();
                        re += FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, pr, counts);
                        reOld += FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, old, new FieldRayMarch.Counts());
                        Double3 o = cam.Position, d = cam.Ray(px + 0.5, py + 0.5);
                        double bq = Double3.Dot(o, d), cq = Double3.Dot(o, o) - mid * mid, disc = bq * bq - cq;
                        Double3 hit = o + d * (-bq - Math.Sqrt(Math.Max(disc, 0.0)));
                        Double3 u = hit.Normalized;
                        double cuH = cu(u.X, u.Z, u.Y);
                        dr += 1.0 - (1.0 - cuH) * (1.0 - 0.014);
                    }
                    Console.WriteLine((patchy ? "patchy" : "uniform") + " chain Cu .415 deck .014: inner ring realised " + F(re / m) + " (max(L_par, w): " + F(reOld / m) + ") drawable "
                                      + F(dr / m) + " (realised - drawable " + F((re - dr) / m) + "), queries/ray " + F(counts.Samples / (double)m));
                }
                f.SetWeather(null);
                f.UseCoverMap = false;
                f.ForcedCover = new[] { 0.415f, 0f };
                var rng2 = new Random(29);
                var steps = new double[4];
                var cloudy = new double[4];
                var maxC = new double[4];
                var alpha = new double[4];
                var nb = new int[4];
                for (int i = 0; i < 1200; i++)
                {
                    var log = new System.Collections.Generic.List<float[]>();
                    var rule = new FieldRayMarch.Rule { Log = log };
                    float a;
                    int b;
                    if (i < 900)
                    {
                        double rho = rInner * Math.Sqrt(rng2.NextDouble()), phi = 2.0 * Math.PI * rng2.NextDouble();
                        b = Math.Min(2, (int)(3.0 * rho / rInner));
                        float px = (float)(0.5 * cam.Width + rho * Math.Cos(phi) - 0.5), py = (float)(0.5 * cam.Height + rho * Math.Sin(phi) - 0.5);
                        a = FieldRayMarch.Pixel(f, cam, place, k, px, py, (float)rng2.NextDouble(), rule, new FieldRayMarch.Counts());
                    }
                    else
                    {
                        b = 3;
                        double dx = (rng2.NextDouble() - 0.5) * 40000.0, dy = (rng2.NextDouble() - 0.5) * 40000.0;
                        var cam2 = new MarchCamera(place.Up * (r + alt) + place.East * dx + place.North * dy, place.Up * -1.0, place.North, 60.0, 1920, 1080);
                        MarchConstants k2 = MarchConstants.Build(cam2, 1080, place, region, s, f.OverlapLengthM, 0);
                        k2.WidenToShell(cam2.Position);
                        a = FieldRayMarch.Pixel(f, cam2, place, k2, 0.5f * cam2.Width - 0.5f, 0.5f * cam2.Height - 0.5f, (float)rng2.NextDouble(), rule, new FieldRayMarch.Counts());
                    }
                    double mc = 0.0;
                    int nc = 0;
                    foreach (float[] e in log)
                    {
                        if (e[2] > 0f) nc++;
                        mc = Math.Max(mc, e[2]);
                    }
                    steps[b] += log.Count;
                    cloudy[b] += nc;
                    maxC[b] += mc;
                    alpha[b] += a;
                    nb[b]++;
                }
                for (int b = 0; b < 4; b++)
                    Console.WriteLine((b < 3 ? "ring third " + b : "nadir pixel") + ": alpha " + F(alpha[b] / nb[b]) + ", kept samples/ray " + F(steps[b] / nb[b]) + ", cloudy/ray " + F(cloudy[b] / nb[b])
                                      + ", max c_vol " + F(maxC[b] / nb[b]) + " (n " + nb[b] + ")");
            }
            finally
            {
                f.SetWeather(null);
                f.ForcedCover = before;
                f.UseCoverMap = mapBefore;
                f.ClearFootSlope = 0f;
            }
        }

        // GF-V8c: the V8 inner ring through the chain WITH the inputs the earlier twin lacked: the per-texel type base offsets (the
        // generator's bases, delta_t = base_texel - BaseM) and the terrain chain (h_eff, the lift max chain), each case's realised against
        // the drawable union; uniform Cu .415, deck .014. The march's shell is the flat layer's (MarchConstants.Build: bottom = the lowest
        // type base - half a vertical cell); a lift raises the top (the lift walk), nothing lowers the bottom.
        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreV8BaseOffsetsAndTerrain()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            PlaceFrame place = FieldHostFrame.PlaceOn(StubPlace.HomeRadiusM);
            double r = place.RadiusM, alt = 5.0e6;
            var cam = new MarchCamera(place.Up * (r + alt), place.Up * -1.0, place.North, 60.0, 1920, 1080);
            OccupiedRegion region = FieldHostFrame.RegionOf(f, place, f.GroundM);
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium);
            MarchConstants k = MarchConstants.Build(cam, 1080, place, region, s, f.OverlapLengthM, 0);
            double ang = Math.Asin(r / (r + alt));
            double rInner = FieldHostFrame.DiscInnerShare * Math.Tan(ang) / cam.TanY * 0.5 * cam.Height;
            float b0 = f.Types[0].BaseM, b1 = f.Types[1].BaseM;
            Console.WriteLine("types: Cu base " + F(b0) + " top " + F(f.Types[0].TopM) + " lump " + F(f.Types[0].BaseLumpM) + " band " + F(f.Types[0].BandM) + "; deck base " + F(b1)
                              + " top " + F(f.Types[1].TopM) + "; ground " + F(f.GroundM) + "; shell " + F(k.ShellR[1] - k.ShellR[2]) + " .. " + F(k.ShellR[0] - k.ShellR[2]) + " m");
            float hb = VerticalMap.StubBlendDepthM(f.Types, f.GroundM, 3.5);
            float[] before = f.ForcedCover;
            bool mapBefore = f.UseCoverMap;
            VerticalMap vBefore = f.Vertical;
            // cases: name, Cu offset (x, y, z, texel hash) -> m, h_eff (x, y, z) -> m
            Func<double, double, double, double> noise = (x, y, z) =>
            {
                // a per-texel-scale hash in [-1, 1) (~1.8 km cells at Kerbin's radius)
                double q = Math.Sin(Math.Floor(x * 2000.0) * 12.9898 + Math.Floor(y * 2000.0) * 78.233 + Math.Floor(z * 2000.0) * 37.719) * 43758.5453;
                return 2.0 * (q - Math.Floor(q)) - 1.0;
            };
            // the generator's bases (RegimeDiagnosis step 4: Cu 600 m ocean / 1100 m land, Sc 600 / 1000 m Earth-eq, / s_v, over h_eff)
            double sv = 3.5, cuOcean = 600.0 / sv - b0, deckOcean = 600.0 / sv - b1, cuLand = 1100.0 / sv - b0, deckLand = 1000.0 / sv - b1;
            Func<double, double, double, double> hLand = (x, y, z) => 500.0 + 500.0 * noise(x, y, z);
            // name, Cu offset, h_eff (null: no terrain chain), deck offset, relief Delta
            var cases = new Tuple<string, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>>[]
            {
                Tuple.Create<string, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>>(
                    "flat, no offset", (x, y, z) => 0.0, null, (x, y, z) => 0.0, (x, y, z) => 0.0),
                Tuple.Create<string, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>>(
                    "flat ground chain, no offset", (x, y, z) => 0.0, (x, y, z) => 0.0, (x, y, z) => 0.0, (x, y, z) => 0.0),
                Tuple.Create<string, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>>(
                    "Cu offset +800 m", (x, y, z) => 800.0, (x, y, z) => 0.0, (x, y, z) => 0.0, (x, y, z) => 0.0),
                Tuple.Create<string, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>>(
                    "ocean bases (Cu " + F(cuOcean) + ", deck " + F(deckOcean) + ")", (x, y, z) => cuOcean, (x, y, z) => 0.0, (x, y, z) => deckOcean, (x, y, z) => 0.0),
                Tuple.Create<string, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>>(
                    "land: h_eff 0..1000 per texel, bases over it", (x, y, z) => hLand(x, y, z) + cuLand, hLand, (x, y, z) => hLand(x, y, z) + deckLand, (x, y, z) => 0.0),
                Tuple.Create<string, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>, Func<double, double, double, double>>(
                    "land + relief +-300 m", (x, y, z) => hLand(x, y, z) + cuLand, hLand, (x, y, z) => hLand(x, y, z) + deckLand, (x, y, z) => 300.0 * noise(y, z, x)),
            };
            try
            {
                f.ForcedCover = null;
                f.UseCoverMap = mapBefore;
                foreach (var cs in cases)
                {
                    FieldChainRead w = FieldChainRead.FromFunction(L0Cube.N, (x, y, z, c, h) =>
                    {
                        c[0] = 0.415;
                        c[1] = 0.014;
                        h[0] = c[0] * (b0 + cs.Item2(x, y, z));
                        h[1] = c[1] * (b1 + cs.Item4(x, y, z));
                    });
                    w.SetFrame(place, b0, b1);
                    float liftMax = 0f;
                    if (cs.Item3 != null)
                    {
                        f.Vertical = VerticalMap.Identity(f.Map, f.GroundM, hb);
                        FieldTerrainChain g = FieldTerrainChain.FromFunction(w.N, (x, y, z, o) =>
                        {
                            o[0] = (float)cs.Item3(x, y, z);
                            o[1] = (float)cs.Item5(x, y, z);
                            return true;
                        }, cs.Item1);
                        g.BakeLift(w, FieldTerrainChain.Params(f.Types, hb, hb));
                        w.Ground = g;
                        liftMax = g.LiftMaxM;
                    }
                    else f.Vertical = null;
                    f.SetWeather(w);
                    MarchConstants kc = MarchConstants.Build(cam, 1080, place, region, s, f.OverlapLengthM, 0);
                    kc.WidenToShell(cam.Position, liftMax + 100.0);
                    f.ClearFootSlope = FieldRayMarch.Footprint(kc, 1f);
                    var rng = new Random(23);
                    var counts = new FieldRayMarch.Counts();
                    double re = 0.0;
                    const int m = 400;
                    for (int i = 0; i < m; i++)
                    {
                        double rho = rInner * Math.Sqrt(rng.NextDouble()), phi = 2.0 * Math.PI * rng.NextDouble();
                        float px = (float)(0.5 * cam.Width + rho * Math.Cos(phi) - 0.5), py = (float)(0.5 * cam.Height + rho * Math.Sin(phi) - 0.5);
                        re += FieldRayMarch.Pixel(f, cam, place, kc, px, py, (float)rng.NextDouble(), new FieldRayMarch.Rule(), counts);
                    }
                    Console.WriteLine(cs.Item1 + ": inner ring realised " + F(re / m) + " (drawable " + F(1.0 - (1.0 - 0.415) * (1.0 - 0.014)) + "), lift max " + F(liftMax)
                                      + " m, queries/ray " + F(counts.Samples / (double)m) + ", cap hits " + counts.CapHits);
                }
            }
            finally
            {
                f.SetWeather(null);
                f.Vertical = vBefore;
                f.ForcedCover = before;
                f.UseCoverMap = mapBefore;
                f.ClearFootSlope = 0f;
            }
        }

        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreV8InnerRingAgainstTheNearImage()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float shell = Math.Max(f.Types[0].TopM, f.Types[1].TopM) - Math.Min(f.Types[0].BaseM, f.Types[1].BaseM);
            // the calibration's rule (DensityFieldSlice.MarchRule over the product sheet of DensityFieldSliceTests.Field)
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, ScaleSheet.ProductVariant);
            var rule = new FieldColumnUnion.Rule
            {
                GlobalLvM = (float)CoverUnion.DecorrelationLengthM(sheet),
                HCellM = shell / 4f,
            };
            var fine = new FieldColumnUnion.Rule { GlobalLvM = rule.GlobalLvM, HCellM = rule.HCellM, NMax = DensityFieldSlice.ThresholdCalFineNMax };
            PlaceFrame place = FieldHostFrame.PlaceOn(StubPlace.HomeRadiusM);
            double r = place.RadiusM, alt = 5.0e6;
            var cam = new MarchCamera(place.Up * (r + alt), place.Up * -1.0, place.North, 60.0, 1920, 1080);
            OccupiedRegion region = FieldHostFrame.RegionOf(f, place, f.GroundM);
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium);
            MarchConstants k = MarchConstants.Build(cam, 1080, place, region, s, f.OverlapLengthM, 0);
            k.WidenToShell(cam.Position);
            float wV8 = FieldRayMarch.Footprint(k, (float)alt);
            Console.WriteLine("footprint at 5 000 km " + F(wV8) + " m; GlobalLv " + F(rule.GlobalLvM) + " h_cell " + F(rule.HCellM) + "; Cu threshold table rows 0/6/12: "
                              + F(f.Types[0].ThresholdCoverOf(0.4f, 0.5f)) + " " + F(f.Types[0].ThresholdCoverOf(0.4f, 32f)) + " " + F(f.Types[0].ThresholdCoverOf(0.4f, 2048f)));
            double ang = Math.Asin(r / (r + alt));
            double rPx = Math.Tan(ang) / cam.TanY * 0.5 * cam.Height;
            double rInner = FieldHostFrame.DiscInnerShare * rPx;
            float[] before = f.ForcedCover;
            bool mapBefore = f.UseCoverMap;
            try
            {
                f.UseCoverMap = false;
                float[][] cases = { new[] { 0.415f, 0.014f }, new[] { 0.2f, 0f }, new[] { 0f, 0.43f } };
                float[] ws = { 256f, 1024f, 2048f, 4096f, wV8, 10000f };
                foreach (float[] cov in cases)
                {
                    f.ForcedCover = (float[])cov.Clone();
                    var rng = new Random(23);
                    const int n = 1500;
                    double near = 0.0, colProd = 0.0;
                    var prodRule = new FieldColumnUnion.Rule
                    {
                        GlobalLvM = f.OverlapLengthM, HCellM = k.Step[2], AlphaMax = k.Step[0], CStep = k.Step[1], MinStepM = k.Step[3], NMax = k.Limits[0],
                        TMin = k.Limits[1], Requeries = (int)k.Limits[2], ClearFloorM = k.Floor2[0],
                    };
                    var far = new double[ws.Length];
                    for (int i = 0; i < n; i++)
                    {
                        float x = (float)(rng.NextDouble() * f.SampleDomainM), y = (float)(rng.NextDouble() * f.SampleDomainM);
                        int used;
                        near += FieldColumnUnion.MarchAlpha(f, x, y, FieldType.ThresholdLevelW0, fine, out used);
                        for (int j = 0; j < ws.Length; j++) far[j] += FieldColumnUnion.MarchAlpha(f, x, y, ws[j], rule, out used);
                        colProd += FieldColumnUnion.MarchAlpha(f, x, y, wV8, prodRule, out used);
                    }
                    Console.WriteLine("  column at V8 w with the product's L_v / h_cell / settings " + F(colProd / n));
                    var pr = new FieldRayMarch.Rule();
                    var counts = new FieldRayMarch.Counts();
                    f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                    double inner = 0.0;
                    const int m = 600;
                    for (int i = 0; i < m; i++)
                    {
                        double rho = rInner * Math.Sqrt(rng.NextDouble()), phi = 2.0 * Math.PI * rng.NextDouble();
                        float px = (float)(0.5 * cam.Width + rho * Math.Cos(phi) - 0.5), py = (float)(0.5 * cam.Height + rho * Math.Sin(phi) - 0.5);
                        inner += FieldRayMarch.Pixel(f, cam, place, k, px, py, (float)rng.NextDouble(), pr, counts);
                    }
                    // the nadir pixel of parallel cameras moved by up to +-20 km (the column under the camera; zenith <= 2.7 deg)
                    double nadir = 0.0;
                    var cn = new FieldRayMarch.Counts();
                    for (int i = 0; i < m; i++)
                    {
                        double dx = (rng.NextDouble() - 0.5) * 40000.0, dy = (rng.NextDouble() - 0.5) * 40000.0;
                        var cam2 = new MarchCamera(place.Up * (r + alt) + place.East * dx + place.North * dy, place.Up * -1.0, place.North, 60.0, 1920, 1080);
                        MarchConstants k2 = MarchConstants.Build(cam2, 1080, place, region, s, f.OverlapLengthM, 0);
                        k2.WidenToShell(cam2.Position);
                        nadir += FieldRayMarch.Pixel(f, cam2, place, k2, 0.5f * cam2.Width - 0.5f, 0.5f * cam2.Height - 0.5f, (float)rng.NextDouble(), pr, cn);
                    }
                    // THE FINE REFERENCE ALONG THE SAME RAYS: the inner ring's rays with a ~1.2 m footprint (display rows x 4000), N_max 4096 -
                    // the near field's own slant projected opacity (its sides included), by zenith-angle bin of the ring (screen radius thirds)
                    MarchConstants kf = MarchConstants.Build(cam, 1080 * 4000.0, place, region, s, f.OverlapLengthM, 0);
                    kf.WidenToShell(cam.Position);
                    kf.Limits[0] = 4096f;
                    f.ClearFootSlope = FieldRayMarch.Footprint(kf, 1f);
                    var fineBin = new double[3];
                    var prodBin = new double[3];
                    var nb = new int[3];
                    var cf = new FieldRayMarch.Counts();
                    for (int i = 0; i < m; i++)
                    {
                        double rho = rInner * Math.Sqrt(rng.NextDouble()), phi = 2.0 * Math.PI * rng.NextDouble();
                        float px = (float)(0.5 * cam.Width + rho * Math.Cos(phi) - 0.5), py = (float)(0.5 * cam.Height + rho * Math.Sin(phi) - 0.5);
                        float xi = (float)rng.NextDouble();
                        int b = Math.Min(2, (int)(3.0 * rho / rInner));
                        f.ClearFootSlope = FieldRayMarch.Footprint(kf, 1f);
                        fineBin[b] += FieldRayMarch.Pixel(f, cam, place, kf, px, py, xi, pr, cf);
                        f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                        prodBin[b] += FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, pr, counts);
                        nb[b]++;
                    }
                    var fl = new System.Text.StringBuilder("  inner ring by radius third (fine ~1 m / product): ");
                    double fa = 0.0, pa = 0.0;
                    for (int b = 0; b < 3; b++)
                    {
                        fl.Append(" " + F(fineBin[b] / Math.Max(1, nb[b])) + " / " + F(prodBin[b] / Math.Max(1, nb[b])));
                        fa += fineBin[b];
                        pa += prodBin[b];
                    }
                    fl.Append("; all " + F(fa / m) + " / " + F(pa / m) + "; fine cap hits " + cf.CapHits + ", queries/ray " + F(cf.Samples / (double)m)
                              + ", fine footprint at 5 000 km " + F(FieldRayMarch.Footprint(kf, (float)alt)));
                    Console.WriteLine(fl.ToString());
                    f.ClearFootSlope = 0f;
                    Console.WriteLine("  nadir pixel " + F(nadir / m) + " (queries/ray " + F(cn.Samples / (double)m) + "); OverlapLengthM " + F(f.OverlapLengthM)
                                      + "; product step alpha_max " + F(k.Step[0]) + " c_step " + F(k.Step[1]) + " h_cell " + F(k.Step[2]) + " min " + F(k.Step[3])
                                      + " N_max " + F(k.Limits[0]) + " T_min " + F(k.Limits[1]) + " requeries " + F(k.Limits[2]) + " clear floor " + F(k.Floor2[0])
                                      + "; shell r " + F(k.ShellR[0] - k.ShellR[2]) + " .. " + F(k.ShellR[1] - k.ShellR[2]));
                    double union = 1.0 - (1.0 - cov[0]) * (1.0 - cov[1]);
                    var line = new System.Text.StringBuilder("Cu " + F(cov[0]) + " Sc " + F(cov[1]) + " (union " + F(union) + "): near image " + F(near / n) + "; nadir column far alpha:");
                    for (int j = 0; j < ws.Length; j++) line.Append(" w " + F(ws[j]) + " " + F(far[j] / n));
                    line.Append("; V8 inner ring pixels " + F(inner / m) + " (queries/ray " + F(counts.Samples / (double)m) + ")");
                    Console.WriteLine(line.ToString());
                }
            }
            finally
            {
                f.ForcedCover = before;
                f.UseCoverMap = mapBefore;
                f.ClearFootSlope = 0f;
            }
        }
    }
}
