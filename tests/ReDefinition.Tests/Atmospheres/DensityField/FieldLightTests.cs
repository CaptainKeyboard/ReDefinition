using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // The field light's CPU twin (FieldLight, FieldLightVolume). The density is the field's entry point DensityFieldSlice.Sample (a black
    // box: c_vol x k); the shared field DensityFieldSliceTests.Field is only read here.
    // BARS (written before the first run of each test, 2026-12-06):
    //   streams: the closed forms solve the two-stream equations (finite-difference residual <= 1e-3 of the source scale) and meet their
    //     boundary conditions (<= 1e-5);
    //   slab vs a photon walk with the model's own phase (HG g0): flux reflectance and diffuse transmittance within a factor 1.5 at optical
    //     depths 0.3 .. 30 and suns of 30 / 60 deg (sun) and under a uniform sky; the nadir radiance reported;
    //   a clear sample adds no light in the march step (any J), at least 90 % of the cloudy ones do;
    //   volume read vs the direct fill march at the read point (storage + trilinear error), both channels: mean |dT| <= 0.02 (FS7's bar,
    //     now in EVERY cascade);
    //   lit sample vs a fine reference march (1 m taps at the footprint max(1 m, w_F)): mean |dT| of tau_s <= 0.05 and of tau_c <= 0.05
    //     within 1.25 km of the camera (cascade 0's window; FS7's inside bars) and of tau_s <= 0.05 at 1.25 .. 5 km (FS7's outside bar),
    //     each over the near-rule samples (beta 0), the camera 2 m above the cascades' centre, w_F = 1.09 mrad x the distance (FS8 changes
    //     2026-12-06 after the first run: the reference footprint max(1 m, w_F) instead of 1 m, the bars on beta 0 instead of beta < 1:
    //     a sample with beta > 0 is a footprint's fractional far share, checked by the far brightness test);
    //   FS8 (added 2026-12-06, written before the first run): the cascades nest (each window inside the next one's core); the level and
    //     the read are continuous across every window edge (a step of 0.5 m changes lambda by at most 0.5 m / (FadeVoxels voxel) + 1e-4, and
    //     the read's optical depths by at most 0.02 over the 0.5 m step where a window's weight reaches 0); [the own-path test was removed
    //     with the own-path far part, decision (b)]; FAR BRIGHTNESS at orbit (109 m footprints, nadir): the estimator's covered radiance L / alpha (summed over
    //     the footprints) within 10 % of fine sub-rays (6 x 6 per footprint, 1 m footprint, 2 m steps, the same light model with fine
    //     optical depths: 2 m taps at 1 m footprint) over the Cu 0.70 region and over the Sc deck;
    //   the round-robin fills every slice exactly once in 8 frames;
    //   the volume's z range holds every cloudy sample of the field (lowered bases included);
    //   every fill tap's footprint is at least half its length (low sun included);
    //   the sun below the horizon gives no sun light and a vertical light direction; a low sun's path is not clamped by a mu0 floor above
    //     MinMu.
    [TestClass]
    public class FieldLightTests
    {
        private const double VolumeBar = 0.02, LitBar = 0.05, SlabFactor = 1.5;
        // the fine reference's tap length (m) at its 1 m footprint (10 m taps differed from 1 m ones by mean |dT| 0.022 on the current field,
        // ExploreLitPathErrorByPart)
        private const float RefStepM = 1f;

        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        private static float U(Random r, float lo, float hi)
        {
            return lo + (float)r.NextDouble() * (hi - lo);
        }

        private static void Sun(out float sx, out float sy, out float sz)
        {
            FieldSlicePoses.SunLocal(out sx, out sy, out sz);
        }

        // The light's query of the field (FieldLight.FieldExtinction: horizontal footprint, vertical direction; the sun no longer enters the
        // query, FS8 run 2026-12-06); the sun arguments stay for the call sites.
        private static FieldLight.Extinction Ext(DensityFieldSlice f, float sx, float sy, float sz)
        {
            return FieldLight.FieldExtinction(f);
        }

        // ------------------------------------------------------------------ the column mass across horizontal footprints

        // FS8 (coordinator 2026-12-06 after the stopped run; BAR written before measuring): the light's query keeps the column mass: the
        // region mean of the vertical column optical depth integral c_vol k dz over the light volume's shell, at horizontal footprints 19.5 m
        // .. 20 km (the cascades' voxels), within 5 % of the same mean at the 1 m footprint, over the Cu 0.70 region, the Sc deck and the
        // Cu background. Same column points at every footprint (4000 jittered-grid points, a jittered 4 m vertical grid per column).
        [TestMethod]
        public void TheColumnMassIsEqualAcrossHorizontalFootprints()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldLight.Extinction ext = FieldLight.FieldExtinction(f);
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            var regions = new[]
            {
                new { Name = "cu_high", X = FieldWeatherMap.HighX - 6000f, Y = FieldWeatherMap.HighY - 6000f, S = 12000f },
                new { Name = "sc_deck", X = FieldWeatherMap.DeckX - 12000f, Y = FieldWeatherMap.DeckY - 7000f, S = 14000f },
                new { Name = "cu_field", X = -70000f, Y = -70000f, S = 50000f },
            };
            float[] ws = { 1f, 19.53125f, 78.125f, 312.5f, 1250f, 5000f, 20000f };
            const int g = 64, dzN = 4;
            const float dz = dzN;
            var fails = new List<string>();
            foreach (var reg in regions)
            {
                var r = new Random(71);
                var px = new float[g * g];
                var py = new float[g * g];
                var pz = new float[g * g];
                for (int a = 0; a < g; a++)
                for (int b = 0; b < g; b++)
                {
                    px[a * g + b] = reg.X + (a + (float)r.NextDouble()) / g * reg.S;
                    py[a * g + b] = reg.Y + (b + (float)r.NextDouble()) / g * reg.S;
                    pz[a * g + b] = (float)r.NextDouble() * dz;
                }
                var mass = new double[ws.Length];
                for (int wi = 0; wi < ws.Length; wi++)
                {
                    double sum = 0;
                    for (int p = 0; p < g * g; p++)
                        for (float z = zb + pz[p]; z < zt; z += dz)
                            sum += ext(px[p], py[p], z, ws[wi]) * dz;
                    mass[wi] = sum / (g * g);
                }
                var line = new StringBuilder(reg.Name + ": column tau");
                for (int wi = 0; wi < ws.Length; wi++)
                {
                    double rel = mass[0] > 0 ? mass[wi] / mass[0] : double.NaN;
                    line.Append("  w " + ws[wi].ToString("0.#", CultureInfo.InvariantCulture) + " " + F(mass[wi]) + " (x" + F(rel) + ")");
                    if (wi > 0 && !(Math.Abs(rel - 1.0) <= 0.05)) fails.Add(reg.Name + " w " + ws[wi] + " x" + F(rel));
                }
                Console.WriteLine(line.ToString());
            }
            Assert.IsTrue(fails.Count == 0, "column mass off by more than 5 %: " + string.Join(", ", fails));
        }

        // The volume's texels on demand (the fill of the touched voxels only), memoised; encoded as the texture stores them.
        private static Func<int, int, int, int, float[]> Stored(FieldLightVolume v, FieldLight.Extinction ext, Dictionary<long, float[]> memo)
        {
            return (c, i, j, k) =>
            {
                long key = (((long)c * FieldLightVolume.GridN + i) * FieldLightVolume.GridN + j) * FieldLightVolume.GridNz + k;
                float[] val;
                if (!memo.TryGetValue(key, out val))
                {
                    // FS13 (b): the product's triple with the column's union cover (every caller's ext is FieldExtinction of the product field;
                    // the cover query gives the same tau, FieldLightVolume.MarchUnion)
                    val = v.FillStored(c, i, j, k, FieldLight.FieldCover(DensityFieldSliceTests.Field));
                    memo[key] = val;
                }
                return val;
            };
        }

        // The sample's in-cloud extinction (the field query the march makes before the light) at footprint w along the view v, and its far
        // weight beta (the dome's FarWeight at w on the Cu type's scale: the test's split into near-rule, blend and far samples).
        private static float SampleK(DensityFieldSlice f, float x, float y, float z, float w, float delta, float vx, float vy, float vz,
            out float cVol, out float beta)
        {
            float clear;
            CoverageSample s = f.Sample(x, y, z, w, delta, vx, vy, vz, 0f, out clear);
            cVol = s.CVol;
            beta = DensityFieldSlice.FarWeight(w, f.Foot.TexelM / f.Types[0].FootScale);
            return s.K;
        }

        private static FieldLightVolume Lay(DensityFieldSlice f, float sx, float sy, float sz, float cx = 3000f, float cy = 6000f)
        {
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            return new FieldLightVolume(cx, cy, zb, zt, sx, sy, sz);
        }

        // ------------------------------------------------------------------ the two-stream sources

        [TestMethod]
        public void TheStreamsSolveTheTwoStreamEquations()
        {
            // the conservative two-stream equations with the Eddington coefficients gamma1 = gamma2 = gamma = 3 (1 - g) / 4,
            // gamma3 = (2 - 3 g mu0) / 4 (beam of unit irradiance on a plane facing it):
            //   dF+/dt = gamma (F+ - F-) - gamma3 e^(-t / mu0),  dF-/dt = gamma (F+ - F-) + (1 - gamma3) e^(-t / mu0);
            //   F-(0) = 0, F+(T) = 0; sky: the same without the beam, F-(0) = 1.
            double worstOde = 0, worstBc = 0;
            const float g = FieldLight.G, h = 1e-3f;
            foreach (float T in new[] { 0.3f, 1f, 5f, 30f })
            foreach (float mu0 in new[] { 0.1f, 0.5f, 1f })
            {
                double gam = 0.75 * (1 - g), g3 = 0.25 * (2 - 3 * g * mu0);
                float fp, fm;
                FieldLight.StreamsSun(0f, T, mu0, g, out fp, out fm);
                worstBc = Math.Max(worstBc, Math.Abs(fm));
                FieldLight.StreamsSun(T, T, mu0, g, out fp, out fm);
                worstBc = Math.Max(worstBc, Math.Abs(fp));
                for (int i = 1; i < 10; i++)
                {
                    float t = T * i / 10f;
                    float p0, m0, p1, m1, pc, mc;
                    FieldLight.StreamsSun(t - h, T, mu0, g, out p0, out m0);
                    FieldLight.StreamsSun(t + h, T, mu0, g, out p1, out m1);
                    FieldLight.StreamsSun(t, T, mu0, g, out pc, out mc);
                    double e = Math.Exp(-t / mu0);
                    double r1 = (p1 - p0) / (2 * h) - (gam * (pc - mc) - g3 * e);
                    double r2 = (m1 - m0) / (2 * h) - (gam * (pc - mc) + (1 - g3) * e);
                    worstOde = Math.Max(worstOde, Math.Max(Math.Abs(r1), Math.Abs(r2)));
                }
            }
            foreach (float T in new[] { 0.3f, 1f, 5f, 30f })
            {
                double gam = 0.75 * (1 - g);
                float fp, fm;
                FieldLight.StreamsSky(0f, T, g, out fp, out fm);
                worstBc = Math.Max(worstBc, Math.Abs(fm - 1f));
                FieldLight.StreamsSky(T, T, g, out fp, out fm);
                worstBc = Math.Max(worstBc, Math.Abs(fp));
                for (int i = 1; i < 10; i++)
                {
                    float t = T * i / 10f, p0, m0, p1, m1, pc, mc;
                    FieldLight.StreamsSky(t - h, T, g, out p0, out m0);
                    FieldLight.StreamsSky(t + h, T, g, out p1, out m1);
                    FieldLight.StreamsSky(t, T, g, out pc, out mc);
                    worstOde = Math.Max(worstOde, Math.Abs((p1 - p0) / (2 * h) - gam * (pc - mc)));
                    worstOde = Math.Max(worstOde, Math.Abs((m1 - m0) / (2 * h) - gam * (pc - mc)));
                }
            }
            Console.WriteLine("two-stream closed forms: worst ODE residual " + worstOde.ToString("E2", CultureInfo.InvariantCulture) + ", worst boundary residual " +
                              worstBc.ToString("E2", CultureInfo.InvariantCulture));
            Assert.IsTrue(worstOde <= 1e-3, "ODE residual");
            Assert.IsTrue(worstBc <= 1e-5, "boundary residual");
        }

        // A plane slab photon walk with the model's phase HG(g0), conservative; sun: a beam at mu0; sky: cosine-weighted incidence.
        // Returns the share of the photons leaving by the top, by the base after at least one scattering, and the nadir radiance by next-event
        // estimation (per unit beam irradiance on a plane facing it; sky: per unit sky radiance).
        private static void Walk(double tau, double mu0, bool sky, int photons, int seed, out double top, out double bottom, out double nadir)
        {
            var r = new Random(seed);
            double g = FieldLight.G;
            int nTop = 0, nBottom = 0;
            double sumNadir = 0;
            for (int n = 0; n < photons; n++)
            {
                double dx, dy, dz;
                if (sky)
                {
                    double ct = Math.Sqrt(r.NextDouble()), ph = 2 * Math.PI * r.NextDouble(), st = Math.Sqrt(1 - ct * ct);
                    dx = st * Math.Cos(ph);
                    dy = st * Math.Sin(ph);
                    dz = -ct;
                }
                else
                {
                    dx = Math.Sqrt(1 - mu0 * mu0);
                    dy = 0;
                    dz = -mu0;
                }
                double t = 0;
                int order = 0;
                while (true)
                {
                    double s = -Math.Log(1 - r.NextDouble());
                    t += s * -dz;
                    if (t <= 0)
                    {
                        nTop++;
                        break;
                    }
                    if (t >= tau)
                    {
                        if (order > 0) nBottom++;
                        break;
                    }
                    order++;
                    // next event toward the nadir camera (straight up): phase from the travel direction to (0, 0, 1), transmittance t
                    sumNadir += StandInLight.HenyeyGreenstein((float)dz, (float)g) * Math.Exp(-t);
                    // scatter: HG sampling about the travel direction
                    double u = r.NextDouble();
                    double cosS = (1 + g * g - Math.Pow((1 - g * g) / (1 - g + 2 * g * u), 2)) / (2 * g);
                    double sinS = Math.Sqrt(Math.Max(0, 1 - cosS * cosS)), phi = 2 * Math.PI * r.NextDouble();
                    double ax, ay, az;
                    if (Math.Abs(dz) < 0.999)
                    {
                        ax = dy;
                        ay = -dx;
                        az = 0;
                    }
                    else
                    {
                        ax = 0;
                        ay = dz;
                        az = -dy;
                    }
                    double an = Math.Sqrt(ax * ax + ay * ay + az * az);
                    ax /= an;
                    ay /= an;
                    az /= an;
                    double bx = dy * az - dz * ay, by = dz * ax - dx * az, bz = dx * ay - dy * ax;
                    double nx = dx * cosS + (ax * Math.Cos(phi) + bx * Math.Sin(phi)) * sinS;
                    double ny = dy * cosS + (ay * Math.Cos(phi) + by * Math.Sin(phi)) * sinS;
                    double nz = dz * cosS + (az * Math.Cos(phi) + bz * Math.Sin(phi)) * sinS;
                    double nn = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                    dx = nx / nn;
                    dy = ny / nn;
                    dz = nz / nn;
                }
            }
            top = nTop / (double)photons;
            bottom = nBottom / (double)photons;
            // a photon carries mu0 / N of the beam's energy per unit area (sky: pi / N per unit sky radiance)
            nadir = sumNadir * (sky ? Math.PI : mu0) / photons;
        }

        // The model's radiance of the slab toward the camera direction (cx, cy, cz) (cz > 0 above the top), per unit E (sun) or sky radiance.
        private static double SlabRadiance(double tau, double mu0, bool sky, double cx, double cy, double cz, int n = 200)
        {
            double mv = Math.Abs(cz), sum = 0;
            // cos theta = dot(view ray, sun) = dot(-c, sun), sun = (-sqrt(1 - mu0^2), 0, mu0) toward the sun (the beam travels +x, down)
            double cosT = -(cx * -Math.Sqrt(1 - mu0 * mu0) + cz * mu0);
            for (int i = 0; i < n; i++)
            {
                double t = (i + 0.5) * tau / n;
                double path = (cz > 0 ? t : tau - t) / mv;
                float j = sky
                    ? FieldLight.SkySource((float)t, (float)tau, 1f, (float)cz)
                    : FieldLight.SunSource((float)cosT, (float)(t / mu0), (float)(tau / mu0), (float)mu0, (float)cz);
                sum += j * Math.Exp(-path);
            }
            return sum * tau / n / mv;
        }

        // The model's flux leaving the top (up) or the base (down) over the incident flux (sun mu0, sky pi).
        private static double SlabFlux(double tau, double mu0, bool sky, bool up)
        {
            const int nm = 32, nphi = 32;
            double sum = 0;
            for (int a = 0; a < nm; a++)
            {
                double mu = (a + 0.5) / nm;
                for (int b = 0; b < nphi; b++)
                {
                    double phi = 2 * Math.PI * (b + 0.5) / nphi, st = Math.Sqrt(1 - mu * mu);
                    sum += SlabRadiance(tau, mu0, sky, st * Math.Cos(phi), st * Math.Sin(phi), up ? mu : -mu, 120) * mu;
                }
            }
            double flux = sum * (1.0 / nm) * (2 * Math.PI / nphi);
            return flux / (sky ? Math.PI : mu0);
        }

        [TestMethod]
        public void TheSlabMeetsAPhotonWalkWithTheSamePhase()
        {
            double worst = 1;
            int seed = 1;
            foreach (bool sky in new[] { false, true })
            foreach (double tau in new[] { 0.3, 1.0, 3.0, 10.0, 30.0 })
            foreach (double sunDeg in sky ? new[] { 90.0 } : new[] { 30.0, 60.0 })
            {
                double mu0 = Math.Sin(sunDeg * Math.PI / 180);
                double top, bottom, nadir;
                Walk(tau, mu0, sky, 60000, seed++, out top, out bottom, out nadir);
                double rM = SlabFlux(tau, mu0, sky, true), tM = SlabFlux(tau, mu0, sky, false);
                double nM = SlabRadiance(tau, mu0, sky, 0, 0, 1);
                double fr = rM / top, ft = tM / bottom;
                Console.WriteLine((sky ? "sky" : "sun " + sunDeg) + " tau " + tau + ": reflectance walk " + F(top) + " model " + F(rM) + " (x" +
                                  fr.ToString("0.00", CultureInfo.InvariantCulture) + "); diffuse transmittance walk " + F(bottom) + " model " + F(tM) +
                                  " (x" + ft.ToString("0.00", CultureInfo.InvariantCulture) + "); nadir radiance walk " + F(nadir) + " model " + F(nM) +
                                  " (x" + (nM / Math.Max(nadir, 1e-9)).ToString("0.00", CultureInfo.InvariantCulture) + ")");
                worst = Math.Max(worst, Math.Max(Math.Max(fr, 1 / fr), Math.Max(ft, 1 / ft)));
            }
            Console.WriteLine("worst flux factor " + worst.ToString("0.00", CultureInfo.InvariantCulture));
            Assert.IsTrue(worst <= SlabFactor, "worst flux factor " + worst);
        }

        // ------------------------------------------------------------------ light only where density > 0

        [TestMethod]
        public void TheMarchStepAddsNoLightAtClearSamples()
        {
            // the integration step (CoverageMarch.Step, twin of the shader's): a clear sample adds no radiance whatever J is, so the march's
            // gate before MARCH_J (MarchApply: `if (!any) return;`) saves the light's cost but carries no light itself; a cloudy one adds
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float sx, sy, sz;
            Sun(out sx, out sy, out sz);
            var r = new Random(5);
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            int clear = 0, cloudy = 0, clearAdded = 0, cloudyAdded = 0;
            var huge = MarchRgb.Grey(1e6f);
            for (int ray = 0; ray < 60; ray++)
            {
                float x0 = U(r, -10000f, 45000f), y0 = U(r, -10000f, 10000f);
                double az = r.NextDouble() * 2 * Math.PI;
                float el = U(r, 0.15f, 0.6f);
                float dx = (float)(Math.Cos(az) * Math.Cos(el)), dy = (float)(Math.Sin(az) * Math.Cos(el)), dz = (float)Math.Sin(el);
                float len = (zt - zb + 40f) / dz;
                CoverageMarchState st = CoverageMarchState.Start();
                for (float t = 0f; t < len; t += 15f)
                {
                    float c;
                    CoverageSample s = f.Sample(x0 + dx * t, y0 + dy * t, zb - 20f + dz * t, 1f, 15f, dx, dy, dz, 0f, out c);
                    s.Omega0 = 1f;
                    if (!(s.LPar > 0f)) s.LPar = 100f;
                    MarchRgb before = st.L;
                    CoverageMarch.Step(ref st, s, 15f, 1f, huge, ContinuousMedia.None);
                    bool added = st.L.R != before.R;
                    if (s.CVol > 0f)
                    {
                        cloudy++;
                        if (added) cloudyAdded++;
                    }
                    else
                    {
                        clear++;
                        if (added) clearAdded++;
                    }
                    if (st.TFold * (1f - st.C + st.C * st.E) < 1e-4f) st = CoverageMarchState.Start();
                }
            }
            Console.WriteLine("ray samples: clear " + clear + " (light added " + clearAdded + "), cloudy " + cloudy + " (light added " + cloudyAdded + ")");
            Assert.IsTrue(clear > 100 && cloudy > 100, "both kinds sampled");
            Assert.AreEqual(0, clearAdded, "no light at clear samples");
            Assert.IsTrue(cloudyAdded >= 0.9 * cloudy, "cloudy samples add light");
        }

        // ------------------------------------------------------------------ the volume against the direct march

        [TestMethod]
        public void TheVolumeMatchesTheDirectMarch()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float sx, sy, sz;
            Sun(out sx, out sy, out sz);
            FieldLight.Extinction ext = Ext(f, sx, sy, sz);
            FieldLightVolume v = Lay(f, sx, sy, sz);
            var memo = new Dictionary<long, float[]>();
            Func<int, int, int, int, float[]> stored = Stored(v, ext, memo);
            var fails = new List<string>();
            for (int c = 0; c < FieldLightVolume.Cascades; c++)
            {
                var r = new Random(29 + c);
                double sumU = 0, sumD = 0, max = 0;
                int n = 0, shadowed = 0;
                // the window's core, within the field's cloudy region (the map's Cu / Sc patches)
                float vox = FieldLightVolume.VoxelOf(c), half = 0.45f * FieldLightVolume.GridN * vox;
                float x0 = Math.Max(3000f - half, -10000f), x1 = Math.Min(3000f + half, 45000f);
                float y0 = Math.Max(6000f - half, -12000f), y1 = Math.Min(6000f + half, 10000f);
                for (int i = 0; i < 400; i++)
                {
                    float x = U(r, x0, x1), y = U(r, y0, y1), z = U(r, v.ZBaseM, v.ZTopM);
                    float up, down, du, dd;
                    v.ReadStored(c, x, y, z, stored, out up, out down);
                    v.DirectTau(ext, x, y, z, vox, out du, out dd);
                    double eu = Math.Abs(Math.Exp(-up) - Math.Exp(-du)), ed = Math.Abs(Math.Exp(-down) - Math.Exp(-dd));
                    sumU += eu;
                    sumD += ed;
                    max = Math.Max(max, Math.Max(eu, ed));
                    if (du > 0.1f || dd > 0.1f) shadowed++;
                    n++;
                }
                double mu = sumU / n, md = sumD / n;
                Console.WriteLine("cascade " + c + " (voxel " + F(vox) + " m): read vs direct fill march (" + n + " points, " + shadowed + " with tau > 0.1): mean |dT| up " +
                                  F(mu) + ", down " + F(md) + ", max " + F(max));
                if (shadowed <= 50) fails.Add("cascade " + c + " shadowed " + shadowed);
                if (mu > VolumeBar) fails.Add("cascade " + c + " up " + F(mu));
                if (md > VolumeBar) fails.Add("cascade " + c + " down " + F(md));
            }
            Console.WriteLine("voxels filled " + memo.Count + "; shell " + F(v.ZBaseM) + " .. " + F(v.ZTopM) + " m, dz " + F(v.DzM) + " m");
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }

        // Explore (no bar; FS8 2026-12-06, the coarse cascades' read error after the light-query fix): the same comparison as
        // TheVolumeMatchesTheDirectMarch at c3..c5, once on the map and once with a uniform forced cover (Cu 0.3, Sc 0): if the error is
        // the map's sub-voxel variation (the map is read at the point, not over the footprint), it vanishes with the uniform cover.
        [TestMethod, TestCategory("Explore")]
        public void ExploreCoarseCascadeReadError()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float sx, sy, sz;
            Sun(out sx, out sy, out sz);
            FieldLight.Extinction ext = Ext(f, sx, sy, sz);
            float[] before = f.ForcedCover;
            try
            {
                foreach (bool uniform in new[] { false, true })
                {
                    f.ForcedCover = uniform ? new[] { 0.3f, 0f } : before;
                    FieldLightVolume v = Lay(f, sx, sy, sz);
                    var memo = new Dictionary<long, float[]>();
                    Func<int, int, int, int, float[]> stored = Stored(v, ext, memo);
                    for (int c = 3; c < FieldLightVolume.Cascades; c++)
                    {
                        var r = new Random(29 + c);
                        double sumU = 0, sumD = 0, sumH = 0;
                        float vox = FieldLightVolume.VoxelOf(c), half = 0.45f * FieldLightVolume.GridN * vox;
                        float x0 = Math.Max(3000f - half, -10000f), x1 = Math.Min(3000f + half, 45000f);
                        float y0 = Math.Max(6000f - half, -12000f), y1 = Math.Min(6000f + half, 10000f);
                        const int n = 200;
                        for (int i = 0; i < n; i++)
                        {
                            float x = U(r, x0, x1), y = U(r, y0, y1), z = U(r, v.ZBaseM, v.ZTopM);
                            float up, down, du, dd;
                            v.ReadStored(c, x, y, z, stored, out up, out down);
                            v.DirectTau(ext, x, y, z, vox, out du, out dd);
                            sumU += Math.Abs(Math.Exp(-up) - Math.Exp(-du));
                            sumD += Math.Abs(Math.Exp(-down) - Math.Exp(-dd));
                            // the direct march at the nearest texel's horizontal centre (only the vertical / trilinear part of the error)
                            float hx = ((float)Math.Floor((x - v.OriginX[c]) / vox) + 0.5f) * vox + v.OriginX[c];
                            float hy = ((float)Math.Floor((y - v.OriginY[c]) / vox) + 0.5f) * vox + v.OriginY[c];
                            float hu, hd;
                            v.DirectTau(ext, hx, hy, z, vox, out hu, out hd);
                            sumH += Math.Abs(Math.Exp(-du) - Math.Exp(-hu));
                        }
                        Console.WriteLine((uniform ? "uniform Cu 0.3" : "map") + " cascade " + c + ": read vs direct mean |dT| up " + F(sumU / n) + ", down " +
                                          F(sumD / n) + "; direct at the point vs at the nearest texel centre " + F(sumH / n));
                    }
                }
            }
            finally
            {
                f.ForcedCover = before;
            }
        }

        // gf-pkg-7 DIAGNOSIS (Explore, no bar): TheVolumeMatchesTheDirectMarch's error per cascade split into (a) the read against the direct
        // march at the fill's own footprint FillFootM(c) at the point (storage + trilinear), (b) the direct march at FillFootM(c) against the
        // direct march at the voxel (the handover's footprint against the test's reference footprint), (c) the cover query's march (the
        // stored triple's) against the extinction query's at the voxel; same points as the test.
        [TestMethod, TestCategory("Explore")]
        public void ExploreVolumeErrorSplit()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float sx, sy, sz;
            Sun(out sx, out sy, out sz);
            FieldLight.Extinction ext = Ext(f, sx, sy, sz);
            FieldLight.Cover cov = FieldLight.FieldCover(f);
            FieldLightVolume v = Lay(f, sx, sy, sz);
            var memo = new Dictionary<long, float[]>();
            Func<int, int, int, int, float[]> stored = Stored(v, ext, memo);
            for (int c = 0; c < FieldLightVolume.Cascades; c++)
            {
                var r = new Random(29 + c);
                double sa = 0, sb = 0, sc = 0, st = 0, footSum = 0;
                float vox = FieldLightVolume.VoxelOf(c), half = 0.45f * FieldLightVolume.GridN * vox;
                float x0 = Math.Max(3000f - half, -10000f), x1 = Math.Min(3000f + half, 45000f);
                float y0 = Math.Max(6000f - half, -12000f), y1 = Math.Min(6000f + half, 10000f);
                const int n = 400;
                for (int i = 0; i < n; i++)
                {
                    float x = U(r, x0, x1), y = U(r, y0, y1), z = U(r, v.ZBaseM, v.ZTopM);
                    float up, down, du, dd, fu, fd, cu, cd, un;
                    float foot = v.FillFootM(c, x, y);
                    footSum += foot;
                    v.ReadStored(c, x, y, z, stored, out up, out down);
                    v.DirectTau(ext, x, y, z, vox, out du, out dd);
                    v.DirectTau(ext, x, y, z, foot, out fu, out fd);
                    v.DirectTau(cov, x, y, z, vox, out cu, out cd, out un);
                    st += 0.5 * (Math.Abs(Math.Exp(-up) - Math.Exp(-du)) + Math.Abs(Math.Exp(-down) - Math.Exp(-dd)));
                    sa += 0.5 * (Math.Abs(Math.Exp(-up) - Math.Exp(-fu)) + Math.Abs(Math.Exp(-down) - Math.Exp(-fd)));
                    sb += 0.5 * (Math.Abs(Math.Exp(-fu) - Math.Exp(-du)) + Math.Abs(Math.Exp(-fd) - Math.Exp(-dd)));
                    sc += 0.5 * (Math.Abs(Math.Exp(-cu) - Math.Exp(-du)) + Math.Abs(Math.Exp(-cd) - Math.Exp(-dd)));
                }
                Console.WriteLine("cascade " + c + " (voxel " + F(vox) + " m, mean fill footprint " + F(footSum / n) + " m): test error " + F(st / n) + "; (a) read vs direct at the fill footprint "
                                  + F(sa / n) + "; (b) direct at the fill footprint vs at the voxel " + F(sb / n) + "; (c) cover query vs extinction query " + F(sc / n));
            }
        }

        // ------------------------------------------------------------------ the cascades: nesting, level, continuity

        [TestMethod]
        public void TheCascadesNest()
        {
            var r = new Random(3);
            for (int i = 0; i < 200; i++)
            {
                var v = new FieldLightVolume(U(r, -500000f, 500000f), U(r, -500000f, 500000f), 150f, 350f, 0.6f, -0.6f, 0.5f);
                for (int c = 0; c + 1 < FieldLightVolume.Cascades; c++)
                {
                    float vox = FieldLightVolume.VoxelOf(c), ext = FieldLightVolume.GridN * vox;
                    foreach (float fx in new[] { 0f, 1f })
                    foreach (float fy in new[] { 0f, 1f })
                    {
                        float x = v.OriginX[c] + fx * ext, y = v.OriginY[c] + fy * ext;
                        Assert.AreEqual(1f, v.WindowWeight(c + 1, x, y), 0f, "cascade " + c + "'s corner in cascade " + (c + 1) + "'s core");
                    }
                }
            }
        }

        [TestMethod]
        public void TheLevelAndTheReadAreContinuous()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float sx, sy, sz;
            Sun(out sx, out sy, out sz);
            FieldLight.Extinction ext = Ext(f, sx, sy, sz);
            const float cx = 3000f, cy = 6000f, step = 0.5f, z = 250f;
            FieldLightVolume v = Lay(f, sx, sy, sz, cx, cy);
            var memo = new Dictionary<long, float[]>();
            Func<int, int, int, int, float[]> stored = Stored(v, ext, memo);
            // a line from the centre toward the north-east (not along the grid), past cascade 4's window, at a near footprint
            double ang = 0.61;
            float dx = (float)Math.Cos(ang), dy = (float)Math.Sin(ang);
            float reach = 0.75f * FieldLightVolume.GridN * FieldLightVolume.VoxelOf(4);
            float prev = v.Level(cx, cy, 1f), worstLevel = 0f, worstJump = 0f;
            int crossings = 0;
            for (float s = step; s <= reach; s += step)
            {
                float x = cx + dx * s, y = cy + dy * s, l = v.Level(x, y, 1f);
                int cPrev = Math.Min((int)Math.Floor(prev), FieldLightVolume.Cascades - 1);
                float bound = step / (FieldLightVolume.FadeVoxels * FieldLightVolume.VoxelOf(cPrev)) + 1e-4f;
                worstLevel = Math.Max(worstLevel, Math.Abs(l - prev) / bound);
                if (Math.Floor(l) > Math.Floor(prev) && l == Math.Floor(l))
                {
                    // a window's weight reached 0 within this step: the read on both sides
                    crossings++;
                    float xp = x - dx * step, yp = y - dy * step, u0, d0, u1, d1;
                    int fe;
                    v.Read(xp, yp, z, prev, stored, out u0, out d0, out fe);
                    v.Read(x, y, z, l, stored, out u1, out d1, out fe);
                    worstJump = Math.Max(worstJump, Math.Max(Math.Abs(u1 - u0), Math.Abs(d1 - d0)));
                }
                prev = l;
            }
            Console.WriteLine("level along " + reach + " m: worst step / bound " + F(worstLevel) + "; window edges crossed " + crossings +
                              ", worst jump of the read there " + F(worstJump));
            Assert.IsTrue(worstLevel <= 1f, "level step over its bound: " + worstLevel);
            Assert.AreEqual(FieldLightVolume.Cascades - 1, crossings, "edges of cascades 0 .. 4 crossed");
            Assert.IsTrue(worstJump <= 0.02f, "read jump " + worstJump);
        }

        // ------------------------------------------------------------------ a lit sample's optical depths vs a fine march

        // The pixel footprint per metre of distance (S0MarchPoses: 60 deg over 960 rows).
        private const float PixelRad = 1.09e-3f;

        // A lit sample of ring `ring` (the points whose level by position has floor `ring`; the camera 2 m above the cascades' centre,
        // w_F = PixelRad x the distance, the view ray from the camera): its estimator and the fine reference.
        private struct LitPoint
        {
            internal float TauS, TauC, RefS, RefC, Beta, WF;
            internal int Taps, Fetches;
        }

        // ring 0: within 1.25 km of the centre (max norm), ring 1: 1.25 .. 5 km (the first two windows of a ratio-4 ladder)
        // original: the first version's selection and reference (the points whose level by position has floor `ring`, the reference at 1 m
        // footprint), kept as TheLitSampleOpticalDepthsMeetTheFineMarchOriginalBars.
        private static List<LitPoint> LitRing(int ring, int points, int seed, Func<float, float, float, float, LitPoint> estimate = null,
            bool original = false)
        {
            float r0 = ring == 0 ? 0f : 1250f, r1 = ring == 0 ? 1250f : 5000f;
            if (original)
            {
                r0 = 0f;
                r1 = 0.5f * FieldLightVolume.GridN * FieldLightVolume.VoxelOf(ring);
            }
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float sx, sy, sz;
            Sun(out sx, out sy, out sz);
            FieldLight.Extinction ext = Ext(f, sx, sy, sz);
            const float cx = 3000f, cy = 6000f;
            FieldLightVolume v = Lay(f, sx, sy, sz, cx, cy);
            var memo = new Dictionary<long, float[]>();
            Func<int, int, int, int, float[]> stored = Stored(v, ext, memo);
            var r = new Random(seed);
            var list = new List<LitPoint>();
            int tries = 0;
            while (list.Count < points && tries < 400000)
            {
                tries++;
                float x = cx + U(r, -r1, r1), y = cy + U(r, -r1, r1), m = Math.Max(Math.Abs(x - cx), Math.Abs(y - cy));
                if (m < r0 || m >= r1) continue;
                if (original && (int)Math.Floor(v.Level(x, y, 0f)) != ring) continue;
                FieldType t = f.Types[r.Next(2)];
                float z = U(r, t.BaseM - 20f, t.TopM);
                float ex = x - cx, ey = y - cy, ez = z - 2f, dist = (float)Math.Sqrt(ex * ex + ey * ey + ez * ez);
                float wF = PixelRad * dist;
                float cVol, beta;
                SampleK(f, x, y, z, wF, 0f, ex / dist, ey / dist, ez / dist, out cVol, out beta);
                if (!FieldLight.Lit(cVol)) continue;
                var p = new LitPoint();
                if (estimate != null)
                    p = estimate(x, y, z, wF);
                else
                {
                    float level;
                    p.TauS = FieldLight.SunTau(v, stored, FieldLight.FieldCover(f), x, y, z, wF, FieldLight.CoverScaleM(f), out p.TauC, out p.Taps, out p.Fetches, out level);
                }
                p.WF = wF;
                p.Beta = beta;
                float pathUp = FieldLight.PathUpM(v.ZTopM, z, v.LightZ), pathDown = FieldLight.PathDownM(v.ZBaseM, z, v.LightZ);
                // the reference at the sample's own footprint (at least 1 m): what the pixel can resolve (original: 1 m)
                float wRef = original ? 1f : Math.Max(1f, wF);
                p.RefS = FieldLight.TauReference(ext, x, y, z, v.LightX, v.LightY, v.LightZ, pathUp, RefStepM, wRef);
                p.RefC = p.RefS + FieldLight.TauReference(ext, x, y, z, -v.LightX, -v.LightY, -v.LightZ, pathDown, RefStepM, wRef);
                list.Add(p);
            }
            return list;
        }

        // kind 0: the near rule alone (beta 0), 1: the blend (0 < beta < 1), 2: the far part alone (beta 1)
        private static void Errors(List<LitPoint> pts, int kind, out double meanS, out double meanC, out int n, out double taps, out double fetches)
        {
            meanS = meanC = taps = fetches = 0;
            n = 0;
            foreach (LitPoint p in pts)
            {
                if ((p.Beta <= 0f ? 0 : (p.Beta < 1f ? 1 : 2)) != kind) continue;
                meanS += Math.Abs(Math.Exp(-p.TauS) - Math.Exp(-p.RefS));
                meanC += Math.Abs(Math.Exp(-p.TauC) - Math.Exp(-p.RefC));
                taps += p.Taps;
                fetches += p.Fetches;
                n++;
            }
            int d = Math.Max(n, 1);
            meanS /= d;
            meanC /= d;
            taps /= d;
            fetches /= d;
        }

        [TestMethod]
        public void TheLitSampleOpticalDepthsMeetTheFineMarch()
        {
            var fails = new List<string>();
            for (int ring = 0; ring < 2; ring++)
            {
                List<LitPoint> pts = LitRing(ring, 240, 41 + ring);
                double ms, mc, tp, fe, bs, bc, btp, bfe, fs, fc, ftp, ffe;
                int n, nb, nf;
                Errors(pts, 0, out ms, out mc, out n, out tp, out fe);
                Errors(pts, 1, out bs, out bc, out nb, out btp, out bfe);
                Errors(pts, 2, out fs, out fc, out nf, out ftp, out ffe);
                // the bars on the near rule alone: where beta > 0 the sample is a fractional far share (a footprint mean), whose own-cloud depth
                // is a representative cloud's, not the reference line's; the far part is checked by the far brightness test
                Console.WriteLine("ring " + ring + " near rule (beta 0), " + n + " points: tau_s mean |dT| " + F(ms) + ", tau_c " + F(mc) + "; taps per lit " +
                                  F(tp) + ", fetches " + F(fe) + " | blend (0 < beta < 1; info), " + nb + " points: tau_s " + F(bs) + ", tau_c " + F(bc) +
                                  " | far (beta 1; info), " + nf + " points: tau_s " + F(fs) + ", tau_c " + F(fc) + "; taps " + F(ftp) + ", fetches " + F(ffe));
                if (n < 100) fails.Add("ring " + ring + " near points " + n);
                if (ms > LitBar) fails.Add("ring " + ring + " tau_s " + F(ms));
                if (ring == 0 && mc > LitBar) fails.Add("ring 0 tau_c " + F(mc));
            }
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }

        // THE ORIGINAL BARS of the first version (2026-12-06, before its first run; kept beside the restated test on the coordinator's
        // decision, the independent check judges the restatement): rings by the cascade level at the position (floor 0: cascade 0's window,
        // floor 1: cascade 1's), the fine reference at 1 m footprint (1 m taps), the bars over the near footprints beta < 1 (blend included):
        // ring 0 tau_s and tau_c mean |dT| <= 0.05, ring 1 tau_s <= 0.05, at least 100 such points per ring.
        [TestMethod]
        public void TheLitSampleOpticalDepthsMeetTheFineMarchOriginalBars()
        {
            var fails = new List<string>();
            for (int ring = 0; ring < 2; ring++)
            {
                List<LitPoint> pts = LitRing(ring, 240, 41 + ring, null, true);
                double ms, mc, tp, fe, bs, bc, btp, bfe;
                int n, nb;
                Errors(pts, 0, out ms, out mc, out n, out tp, out fe);
                Errors(pts, 1, out bs, out bc, out nb, out btp, out bfe);
                int nn = n + nb;
                double s = nn > 0 ? (ms * n + bs * nb) / nn : 0, c = nn > 0 ? (mc * n + bc * nb) / nn : 0;
                Console.WriteLine("ORIGINAL BARS ring " + ring + " near footprints (beta < 1), " + nn + " points: tau_s mean |dT| " + F(s) + ", tau_c " + F(c));
                if (nn < 100) fails.Add("ring " + ring + " near points " + nn);
                if (s > LitBar) fails.Add("ring " + ring + " tau_s " + F(s));
                if (ring == 0 && c > LitBar) fails.Add("ring 0 tau_c " + F(c));
            }
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }

        // The inside-window error of tau_s split by its parts: the volume's read at q, the fill march at q at the voxel footprint (no storage,
        // no interpolation), the same march at the sample's 1 m footprint (the voxel's filtering removed), all after the same near tap.
        [TestMethod, TestCategory("Explore")]
        public void ExploreLitPathErrorByPart()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float sx, sy, sz;
            Sun(out sx, out sy, out sz);
            FieldLight.Extinction ext = Ext(f, sx, sy, sz);
            FieldLightVolume v = Lay(f, sx, sy, sz);
            var memo = new Dictionary<long, float[]>();
            Func<int, int, int, int, float[]> stored = Stored(v, ext, memo);
            var r = new Random(41);
            double sRead = 0, sVox = 0, sFine = 0, sNear = 0;
            int n = 0;
            while (n < 300)
            {
                float x = U(r, 2000f, 4000f), y = U(r, 5000f, 7000f), z = U(r, f.Types[0].BaseM, f.Types[0].TopM);
                if (!FieldLight.Lit(ext(x, y, z, 1f))) continue;
                float pathUp = FieldLight.PathUpM(v.ZTopM, z, v.LightZ);
                double refS = FieldLight.TauReference(ext, x, y, z, v.LightX, v.LightY, v.LightZ, pathUp, 10f, 1f);
                float ln = Math.Min(FieldLight.NearVoxels * FieldLightVolume.VoxelM0, pathUp);
                float qx = x + v.LightX * ln, qy = y + v.LightY * ln, qz = z + v.LightZ * ln;
                float tauN = ext(x + v.LightX * 0.5f * ln, y + v.LightY * 0.5f * ln, z + v.LightZ * 0.5f * ln, 1f) * ln;
                double nearRef = FieldLight.TauReference(ext, x, y, z, v.LightX, v.LightY, v.LightZ, ln, 1f, 1f);
                float up, down, du, dd;
                v.ReadStored(0, qx, qy, qz, stored, out up, out down);
                v.DirectTau(ext, qx, qy, qz, FieldLightVolume.VoxelM0, out du, out dd);
                float fine = FieldLight.TauReference(ext, qx, qy, qz, v.LightX, v.LightY, v.LightZ, FieldLight.PathUpM(v.ZTopM, qz, v.LightZ), 10f, 1f);
                sRead += Math.Abs(Math.Exp(-(tauN + up)) - Math.Exp(-refS));
                sVox += Math.Abs(Math.Exp(-(tauN + du)) - Math.Exp(-refS));
                sFine += Math.Abs(Math.Exp(-(tauN + fine)) - Math.Exp(-refS));
                sNear += Math.Abs(Math.Exp(-(nearRef + fine)) - Math.Exp(-refS));
                n++;
            }
            Console.WriteLine("tau_s mean |dT| inside the window, " + n + " points: near tap + read " + F(sRead / n) + "; near tap + fill march at q (voxel footprint) " +
                              F(sVox / n) + "; near tap + fine march at q " + F(sFine / n) + "; fine near part + fine march at q " + F(sNear / n));
            // the 10 m reference against a 1 m one
            double sRef = 0;
            var r2 = new Random(43);
            int m = 0;
            while (m < 100)
            {
                float x = U(r2, 2000f, 4000f), y = U(r2, 5000f, 7000f), z = U(r2, f.Types[0].BaseM, f.Types[0].TopM);
                if (!FieldLight.Lit(ext(x, y, z, 1f))) continue;
                float pathUp = FieldLight.PathUpM(v.ZTopM, z, v.LightZ);
                double t10 = FieldLight.TauReference(ext, x, y, z, v.LightX, v.LightY, v.LightZ, pathUp, 10f, 1f);
                double t1 = FieldLight.TauReference(ext, x, y, z, v.LightX, v.LightY, v.LightZ, pathUp, 1f, 1f);
                sRef += Math.Abs(Math.Exp(-t10) - Math.Exp(-t1));
                m++;
            }
            Console.WriteLine("the 10 m reference vs a 1 m one: mean |dT| " + F(sRef / m));
            // the down channel's read error by height in the volume (tenths of [z_base, z_top])
            var sum = new double[10];
            var cnt = new int[10];
            var r3 = new Random(29);
            float half = 0.45f * FieldLightVolume.GridN * FieldLightVolume.VoxelM0;
            for (int i = 0; i < 2000; i++)
            {
                float x = U(r3, 3000f - half, 3000f + half), y = U(r3, 6000f - half, 6000f + half), z = U(r3, v.ZBaseM, v.ZTopM);
                float up, down, du, dd;
                v.ReadStored(0, x, y, z, stored, out up, out down);
                v.DirectTau(ext, x, y, z, FieldLightVolume.VoxelM0, out du, out dd);
                int b = Math.Min(9, (int)(10 * (z - v.ZBaseM) / (v.ZTopM - v.ZBaseM)));
                sum[b] += Math.Abs(Math.Exp(-down) - Math.Exp(-dd));
                cnt[b]++;
            }
            var sb = new System.Text.StringBuilder();
            for (int b = 0; b < 10; b++) sb.Append(" " + F(sum[b] / Math.Max(cnt[b], 1)) + " (" + cnt[b] + ")");
            Console.WriteLine("down channel read vs direct by height tenth:" + sb);
        }

        // The near part at rings 0 and 1 (near footprints, beta < 1): k equal taps over NearVoxels' length times a factor, at the sample's
        // footprint or at max(w_F, len / (2 k)), then the cascade read at p + l Ln, against the 1 m reference.
        [TestMethod, TestCategory("Explore")]
        public void ExploreNearTaps()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float sx, sy, sz;
            Sun(out sx, out sy, out sz);
            FieldLight.Extinction ext = Ext(f, sx, sy, sz);
            FieldLightVolume v = Lay(f, sx, sy, sz);
            var memo = new Dictionary<long, float[]>();
            Func<int, int, int, int, float[]> stored = Stored(v, ext, memo);
            foreach (int ring in new[] { 0, 1 })
            foreach (int k in new[] { 1, 2 })
            foreach (float factor in new[] { 0.3f, 1f, 1.6f })
            foreach (bool box in new[] { false, true })
            {
                List<LitPoint> pts = LitRing(ring, 150, 41 + ring, (x, y, z, wF) =>
                {
                    float path = FieldLight.PathUpM(v.ZTopM, z, v.LightZ);
                    float vox = FieldLightVolume.VoxelAt(v.Level(x, y, wF));
                    float ln = Math.Min(factor * FieldLight.NearVoxels * vox * Math.Max(0f, Math.Min(1f, 2f - 2f * wF / vox)), path), tau = 0f;
                    for (int i = 0; i < k && ln > 0f; i++)
                    {
                        float m = (i + 0.5f) * ln / k;
                        tau += ext(x + v.LightX * m, y + v.LightY * m, z + v.LightZ * m, box ? Math.Max(wF, 0.5f * ln / k) : wF) * ln / k;
                    }
                    float qx = x + v.LightX * ln, qy = y + v.LightY * ln, qz = z + v.LightZ * ln, up, down;
                    int fe;
                    v.Read(qx, qy, qz, v.Level(qx, qy, wF), stored, out up, out down, out fe);
                    return new LitPoint { TauS = tau + up, TauC = up + down, Taps = k, Fetches = fe };
                });
                double ms, mc, tp, fe2;
                int n;
                Errors(pts, 0, out ms, out mc, out n, out tp, out fe2);
                Console.WriteLine("ring " + ring + ", " + k + " taps over " + factor + " x NearVoxels voxel, footprint " + (box ? "max(w_F, len / 2k)" : "w_F") + ": " + n +
                                  " near points, tau_s mean |dT| " + F(ms) + ", tau_c " + F(mc));
            }
        }

        // ------------------------------------------------------------------ the far part: far brightness
        // (TheOwnPathMeetsTheHalfEllipsoid removed with the own-path far part it checked, FS8 decision (b))

        // One fine sub-ray straight down (nadir) from z_top to z_base at the 1 m footprint and 2 m steps, the light with fine optical depths
        // (2 m taps at 1 m footprint up and down along l); L the radiance per unit E-weighted J, alpha = 1 - T.
        private static void FineRay(DensityFieldSlice f, FieldLight.Extinction ext, FieldLightVolume v, float x, float y, float cosT, float sunZ,
            out double L, out double alpha)
        {
            const float dz = 2f;
            double T = 1;
            L = 0;
            bool first = true;
            double column = 0;
            for (float z = v.ZTopM - 0.5f * dz; z > v.ZBaseM; z -= dz)
            {
                float clear;
                CoverageSample s = f.Sample(x, y, z, 1f, dz, 0f, 0f, -1f, 0f, out clear);
                float e = s.CVol * s.K;
                if (!(e > 0f)) continue;
                column += e * dz;
                if (first)
                {
                    // diagnostics: the column's top height
                    diagFineTop += z;
                    first = false;
                }
                // below T 1e-3 only the column's optical depth (diagnostics)
                if (T < 1e-3) continue;
                float tauS = FieldLight.TauReference(ext, x, y, z, v.LightX, v.LightY, v.LightZ, FieldLight.PathUpM(v.ZTopM, z, v.LightZ), 2f, 1f);
                float tauC = tauS + FieldLight.TauReference(ext, x, y, z, -v.LightX, -v.LightY, -v.LightZ, FieldLight.PathDownM(v.ZBaseM, z, v.LightZ), 2f, 1f);
                float sun, sky;
                FieldLight.Sources(cosT, tauS, tauC, v.LightZ, sunZ, 1f, out sun, out sky);
                double dT = Math.Exp(-e * dz);
                L += T * (SunE * sun + SkyA * sky) * (1 - dT);
                T *= dT;
            }
            alpha = 1 - T;
            if (!first)
            {
                // diagnostics: the cloudy column's optical depth
                diagFineTau += column;
                diagFineN++;
            }
        }

        // One ray at the footprint w straight down with the march's coverage step (CoverageMarch.Step, the dome's overlap length) and the
        // light estimator (SunTau).
        private static void FarRay(DensityFieldSlice f, FieldLight.Extinction ext, FieldLightVolume v, Func<int, int, int, int, float[]> stored, float x, float y,
            float w, float cosT, float sunZ, out double L, out double alpha)
        {
            const float de = 4f;
            CoverageMarchState st = CoverageMarchState.Start();
            bool before = false;
            float zLast = 0f;
            for (float z = v.ZTopM - 0.5f * de; z > v.ZBaseM; z -= de)
            {
                float clear;
                CoverageSample s = f.Sample(x, y, z, w, de, 0f, 0f, -1f, 0f, out clear);
                if (!(s.CVol > 0f)) continue;
                float alphaO = before ? CoverageMarch.OverlapAlpha(zLast - z, f.LastUnionLvM, 0f, s.LPar) : 1f;
                float tauC, level;
                int taps, fetches;
                float tauS = FieldLight.SunTau(v, stored, FieldLight.FieldCover(f), x, y, z, w, FieldLight.CoverScaleM(f), out tauC, out taps, out fetches, out level);
                if (!before)
                {
                    // diagnostics: the first cloudy sample's chord, vertical (x mu0)
                    diagBody += tauC * FieldLight.Mu0(v.LightZ);
                    diagBodyN++;
                }
                float sun, sky;
                FieldLight.Sources(cosT, tauS, tauC, v.LightZ, sunZ, 1f, out sun, out sky);
                s.Omega0 = 1f;
                if (!(s.LPar > 0f)) s.LPar = 100f;
                CoverageMarch.Step(ref st, s, de, alphaO, MarchRgb.Grey(SunE * sun + SkyA * sky), ContinuousMedia.None);
                before = true;
                zLast = z;
                if (CoverageMarch.ExpectedTransmittance(st) < 1e-3f) break;
            }
            L = st.L.R;
            alpha = 1 - CoverageMarch.ExpectedTransmittance(st);
        }

        [TestMethod, TestCategory("Explore")]
        public void ExploreFarCover()
        {
            // the field's column mass by footprint: the mean vertical optical depth over 6 x 6 fine columns (1 m, clear ones 0) against one
            // column at the footprint 109 m and 312 m (2 m steps; delta 0)
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            foreach (var reg in new[] { new[] { 12000f, 6000f, 5000f }, new[] { 40000f, -6000f, 9000f } })
            {
                var r = new Random(5);
                double fine = 0, w109 = 0, w312 = 0;
                for (int i = 0; i < 12; i++)
                {
                    float x0 = reg[0] + U(r, -reg[2], reg[2]), y0 = reg[1] + U(r, -reg[2], reg[2]);
                    for (float z = zb + 1f; z < zt; z += 2f)
                    {
                        float clr;
                        for (int a = 0; a < 6; a++)
                        for (int b = 0; b < 6; b++)
                        {
                            CoverageSample s = f.Sample(x0 + ((a + 0.5f) / 6f - 0.5f) * 109f, y0 + ((b + 0.5f) / 6f - 0.5f) * 109f, z, 1f, 0f, 0f, 0f, -1f, 0f, out clr);
                            fine += s.CVol * s.K * 2f / 36f;
                        }
                        CoverageSample s1 = f.Sample(x0, y0, z, 109f, 0f, 0f, 0f, -1f, 0f, out clr);
                        w109 += s1.CVol * s1.K * 2f;
                        CoverageSample s2 = f.Sample(x0, y0, z, 312.5f, 0f, 0f, 0f, -1f, 0f, out clr);
                        w312 += s2.CVol * s2.K * 2f;
                    }
                }
                Console.WriteLine("column mass at (" + reg[0] + ", " + reg[1] + "): fine (1 m, 36 columns per footprint) " + F(fine / 12) + ", footprint 109 m " + F(w109 / 12) +
                                  ", 312.5 m " + F(w312 / 12));
            }
        }

        // gf-pkg-7 DIAGNOSIS (Explore, no bar): TheFarBrightnessMeetsTheFineReferenceAtOrbit over 128 footprints instead of 16, the far ray
        // once with the product's light estimator (SunTau, the volume) and once with the fine reference's light (TauReference at the far
        // sample): ratio ~1 with the fine light = the estimator is the cause; unchanged = the far ray's coverage.
        [TestMethod, TestCategory("Explore")]
        public void ExploreFarBrightnessSplit()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float sx, sy, sz;
            Sun(out sx, out sy, out sz);
            FieldLight.Extinction ext = Ext(f, sx, sy, sz);
            const float W = 109f;
            float cosT = -sz;
            foreach (var reg in new[] { new[] { 12000f, 6000f, 5000f }, new[] { 40000f, -6000f, 9000f } })
            {
                FieldLightVolume v = Lay(f, sx, sy, sz, reg[0], reg[1]);
                var memo = new Dictionary<long, float[]>();
                Func<int, int, int, int, float[]> stored = Stored(v, ext, memo);
                var r = new Random(99);
                double lRef = 0, aRef = 0, lEst = 0, aEst = 0, lFl = 0, aFl = 0;
                const int fps = 128;
                for (int i = 0; i < fps; i++)
                {
                    float x0 = reg[0] + U(r, -reg[2], reg[2]), y0 = reg[1] + U(r, -reg[2], reg[2]);
                    double l, a;
                    for (int a1 = 0; a1 < 6; a1++)
                    for (int b1 = 0; b1 < 6; b1++)
                    {
                        FineRay(f, ext, v, x0 + ((a1 + U(r, 0f, 1f)) / 6f - 0.5f) * W, y0 + ((b1 + U(r, 0f, 1f)) / 6f - 0.5f) * W, cosT, sz, out l, out a);
                        lRef += l / 36;
                        aRef += a / 36;
                    }
                    FarRay(f, ext, v, stored, x0, y0, W, cosT, sz, out l, out a);
                    lEst += l;
                    aEst += a;
                    FarRayFineLight(f, ext, v, x0, y0, W, cosT, sz, out l, out a);
                    lFl += l;
                    aFl += a;
                }
                double bRef = lRef / aRef;
                Console.WriteLine((reg[0] < 20000f ? "cu_high" : "sc_deck") + ", " + fps + " footprints: alpha fine " + F(aRef / fps) + ", far " + F(aEst / fps) + "; L / alpha fine " + F(bRef)
                                  + ", far (SunTau) " + F(lEst / aEst) + " (x" + F(lEst / aEst / bRef) + "), far with the fine light " + F(lFl / aFl) + " (x" + F(lFl / aFl / bRef) + ")");
            }
        }

        // FarRay with the fine reference's light at each far sample (TauReference, 2 m taps at the 1 m footprint, as FineRay).
        private static void FarRayFineLight(DensityFieldSlice f, FieldLight.Extinction ext, FieldLightVolume v, float x, float y, float w, float cosT, float sunZ,
            out double L, out double alpha)
        {
            const float de = 4f;
            CoverageMarchState st = CoverageMarchState.Start();
            bool before = false;
            float zLast = 0f;
            for (float z = v.ZTopM - 0.5f * de; z > v.ZBaseM; z -= de)
            {
                float clear;
                CoverageSample s = f.Sample(x, y, z, w, de, 0f, 0f, -1f, 0f, out clear);
                if (!(s.CVol > 0f)) continue;
                float alphaO = before ? CoverageMarch.OverlapAlpha(zLast - z, f.LastUnionLvM, 0f, s.LPar) : 1f;
                float tauS = FieldLight.TauReference(ext, x, y, z, v.LightX, v.LightY, v.LightZ, FieldLight.PathUpM(v.ZTopM, z, v.LightZ), 2f, 1f);
                float tauC = tauS + FieldLight.TauReference(ext, x, y, z, -v.LightX, -v.LightY, -v.LightZ, FieldLight.PathDownM(v.ZBaseM, z, v.LightZ), 2f, 1f);
                float sun, sky;
                FieldLight.Sources(cosT, tauS, tauC, v.LightZ, sunZ, 1f, out sun, out sky);
                s.Omega0 = 1f;
                if (!(s.LPar > 0f)) s.LPar = 100f;
                CoverageMarch.Step(ref st, s, de, alphaO, MarchRgb.Grey(SunE * sun + SkyA * sky), ContinuousMedia.None);
                before = true;
                zLast = z;
                if (CoverageMarch.ExpectedTransmittance(st) < 1e-3f) break;
            }
            L = st.L.R;
            alpha = 1 - CoverageMarch.ExpectedTransmittance(st);
        }

        // diagnostics of the far brightness test (reported, no bar)
        private static double diagBody, diagFineTau, diagFineTop;
        private static int diagBodyN, diagFineN;

        // The scene's sun irradiance and sky radiance (FieldScene SunColour / Ambient, green channel: pi x 0.97, 0.30).
        private const float SunE = (float)Math.PI * 0.97f, SkyA = 0.30f;

        [TestMethod]
        public void TheFarBrightnessMeetsTheFineReferenceAtOrbit()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float sx, sy, sz;
            Sun(out sx, out sy, out sz);
            FieldLight.Extinction ext = Ext(f, sx, sy, sz);
            // 1.09 mrad x 100 km; nadir view (0, 0, -1): cos theta = -sun.z
            const float W = 109f;
            float cosT = -sz;
            var fails = new List<string>();
            foreach (var reg in new[] { new[] { 12000f, 6000f, 5000f }, new[] { 40000f, -6000f, 9000f } })
            {
                string name = reg[0] < 20000f ? "cu_high" : "sc_deck";
                // the camera's sub-point = the region's centre (orbit_nadir / deck_nadir)
                FieldLightVolume v = Lay(f, sx, sy, sz, reg[0], reg[1]);
                var memo = new Dictionary<long, float[]>();
                Func<int, int, int, int, float[]> stored = Stored(v, ext, memo);
                var r = new Random(name.Length * 7 + 1);
                double lRef = 0, aRef = 0, lEst = 0, aEst = 0;
                int fps = 0;
                diagBody = diagFineTau = diagFineTop = 0;
                diagBodyN = diagFineN = 0;
                for (int i = 0; i < 16; i++)
                {
                    float x0 = reg[0] + U(r, -reg[2], reg[2]), y0 = reg[1] + U(r, -reg[2], reg[2]);
                    double l, a;
                    for (int a1 = 0; a1 < 6; a1++)
                    for (int b1 = 0; b1 < 6; b1++)
                    {
                        float x = x0 + ((a1 + U(r, 0f, 1f)) / 6f - 0.5f) * W, y = y0 + ((b1 + U(r, 0f, 1f)) / 6f - 0.5f) * W;
                        FineRay(f, ext, v, x, y, cosT, sz, out l, out a);
                        lRef += l / 36;
                        aRef += a / 36;
                    }
                    FarRay(f, ext, v, stored, x0, y0, W, cosT, sz, out l, out a);
                    lEst += l;
                    aEst += a;
                    fps++;
                }
                double bRef = lRef / Math.Max(aRef, 1e-9), bEst = lEst / Math.Max(aEst, 1e-9);
                double ratio = bEst / bRef;
                Console.WriteLine(name + ", " + fps + " footprints of " + W + " m: alpha fine " + F(aRef / fps) + ", far " + F(aEst / fps) + "; covered radiance L / alpha fine " +
                                  F(bRef) + ", far estimator " + F(bEst) + " (x" + ratio.ToString("0.000", CultureInfo.InvariantCulture) + ")");
                Console.WriteLine(name + " diagnostics: fine cloudy columns " + diagFineN + ", their mean optical depth " + F(diagFineTau / Math.Max(diagFineN, 1)) +
                                  ", mean top " + F(diagFineTop / Math.Max(diagFineN, 1)) + " m; far samples " + diagBodyN + ", mean vertical chord tau_c mu0 at the first cloudy sample " +
                                  F(diagBody / Math.Max(diagBodyN, 1)));
                if (aRef / fps < 0.2) fails.Add(name + " too little cloud " + F(aRef / fps));
                if (Math.Abs(ratio - 1) > 0.10) fails.Add(name + " far brightness x" + ratio.ToString("0.000", CultureInfo.InvariantCulture));
            }
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }

        [TestMethod]
        public void EverySliceIsFilledOnceInEightFrames()
        {
            int frames = FieldLightVolume.GridNz / FieldLightVolume.SlicesPerFrame;
            Assert.AreEqual(8, frames);
            for (int start = 0; start < 3; start++)
            {
                var count = new int[FieldLightVolume.GridNz];
                for (int fr = start; fr < start + frames; fr++)
                {
                    int first = FieldLightVolume.FirstSlice(fr);
                    for (int s = 0; s < FieldLightVolume.SlicesPerFrame; s++) count[(first + s) % FieldLightVolume.GridNz]++;
                }
                foreach (int c in count) Assert.AreEqual(1, c);
            }
        }

        // FS9 (5a) (bars written before the first run, 2026-12-07): the schedule by cascade fills every slice of cascade c exactly once in
        // 8 FillPeriod(c) frames (c0 - c2: 8, c3: 16, c4: 32, c5: 64) from any start frame; c0 - c2 fill in every frame; no two coarse
        // cascades (c >= 3) fill in one frame; FullRefreshFrames covers every cascade's cycle; FirstSlice(c, frame) of a full-rate cascade
        // equals FirstSlice(frame).
        [TestMethod]
        public void TheCoarseCascadesFillLessOftenAndStaggered()
        {
            const int nc = FieldLightVolume.Cascades, nz = FieldLightVolume.GridNz, spf = FieldLightVolume.SlicesPerFrame;
            Assert.AreEqual(64, FieldLightVolume.FullRefreshFrames);
            for (int c = 0; c < nc; c++)
            {
                int cycle = nz / spf * FieldLightVolume.FillPeriod(c);
                Assert.AreEqual(c < 3 ? 8 : 8 << (c - 2), cycle, "cascade " + c + " cycle");
                Assert.IsTrue(cycle <= FieldLightVolume.FullRefreshFrames);
                foreach (int start in new[] { 0, 1, 2, 3, 5, 77 })
                {
                    var count = new int[nz];
                    for (int fr = start; fr < start + cycle; fr++)
                    {
                        int first = FieldLightVolume.FirstSlice(c, fr);
                        if (c < FieldLightVolume.FullRateCascades)
                        {
                            Assert.AreEqual(FieldLightVolume.FirstSlice(fr), first, "full rate cascade " + c + " frame " + fr);
                        }
                        if (first < 0) continue;
                        for (int s = 0; s < spf; s++) count[(first + s) % nz]++;
                    }
                    foreach (int k in count) Assert.AreEqual(1, k, "cascade " + c + " from frame " + start);
                }
            }
            for (int fr = 0; fr < 4 * FieldLightVolume.FullRefreshFrames; fr++)
            {
                int coarse = 0;
                for (int c = FieldLightVolume.FullRateCascades; c < nc; c++)
                    if (FieldLightVolume.FirstSlice(c, fr) >= 0) coarse++;
                Assert.IsTrue(coarse <= 1, "frame " + fr + ": " + coarse + " coarse cascades");
            }
        }

        // FS9 (3) (bars written before the first run, 2026-12-07; phase A the coverage law alone, phase B the beta-weighted law): c = 1 gives
        // k ln (relative 1e-5), c = 0 gives 0, beta 0 gives c k ln, the law (1 - beta) c k ln - ln((1 - beta c) + beta c exp(-k ln)), never
        // above c k ln; the SunTau near part with a solid medium (c = 1) equals the FS8 tap k ln.
        [TestMethod]
        public void TheNearTapIsCoverAware()
        {
            // phase B (2026-12-07, bars before the run): beta-weighted: beta 0 -> c k ln (FS8), beta 1 -> the coverage law, between the
            // product of both transmittances; never above c k ln
            foreach (float k in new[] { 0.01f, 0.1f, 0.5f })
            foreach (float ln in new[] { 2f, 12f, 48f })
            foreach (float beta in new[] { 0f, 0.3f, 1f })
            {
                // c = 1 is k ln only at beta 0 and 1 (between, the decided law mixes a density part and an area part; bar corrected after
                // the first phase-B run, FS9-REPORT 7)
                if (beta == 0f || beta == 1f) Assert.AreEqual(k * ln, FieldLight.NearTau(1f, k, ln, beta), 1e-5 * k * ln + 1e-6, "c = 1");
                Assert.AreEqual(0f, FieldLight.NearTau(0f, k, ln, beta), 1e-7, "c = 0");
                foreach (float c in new[] { 0.1f, 0.5f, 0.9f })
                {
                    double ca = beta * c;
                    double want = (1 - beta) * c * (double)k * ln - Math.Log((1 - ca) + ca * Math.Exp(-(double)k * ln));
                    float got = FieldLight.NearTau(c, k, ln, beta);
                    Assert.AreEqual(want, got, 1e-5 * want + 1e-6, "law at c " + c + ", beta " + beta);
                    Assert.IsTrue(got <= c * k * ln * (1 + 1e-5) + 1e-6, "below c k ln at c " + c);
                    if (beta == 0f) Assert.AreEqual(c * k * ln, got, 1e-5 * c * k * ln + 1e-6, "beta 0 = FS8");
                }
            }
            // the solid adapter in SunTau: the near part equals k ln
            float sx, sy, sz;
            Sun(out sx, out sy, out sz);
            FieldLightVolume v = Lay(DensityFieldSliceTests.Field, sx, sy, sz);
            const float e = 0.05f;
            FieldLight.Extinction uniform = (x, y, z, w) => e;
            Func<int, int, int, int, float[]> zero = (c, i, j, kk) => new[] { 1f, 1f };
            float tauC, level;
            int taps, fetches;
            float z0 = v.ZBaseM + 10f;
            float tauS = FieldLight.SunTau(v, zero, FieldLight.Solid(uniform), 3000f, 6000f, z0, 1f, 0f, out tauC, out taps, out fetches, out level);
            float ln0 = FieldLight.NearLength(v, 3000f, 6000f, z0, 1f);
            Assert.AreEqual(1, taps);
            Assert.AreEqual(e * ln0, tauS, 1e-4f, "solid tap");
        }

        [TestMethod]
        public void TheVolumeZRangeHoldsEveryCloudySample()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            float lowestBase = Math.Min(f.Types[0].BaseM, f.Types[1].BaseM), highestTop = Math.Max(f.Types[0].TopM, f.Types[1].TopM);
            var r = new Random(77);
            int cloudy = 0, outside = 0, belowTypeBase = 0;
            for (int i = 0; i < 40000; i++)
            {
                float x = U(r, -10000f, 45000f), y = U(r, -12000f, 10000f), z = U(r, zb - 60f, zt + 60f);
                float clear;
                CoverageSample s = f.Sample(x, y, z, 1f, 0f, 0f, 0f, 1f, 0f, out clear);
                if (!(s.CVol > 0f)) continue;
                cloudy++;
                if (z < zb || z > zt) outside++;
                if (z < lowestBase) belowTypeBase++;
            }
            Console.WriteLine("volume z range " + F(zb) + " .. " + F(zt) + " m (type bases / tops " + F(lowestBase) + " / " + F(highestTop) + "): cloudy samples " + cloudy +
                              ", below the lowest type base " + belowTypeBase + ", outside the range " + outside);
            Assert.IsTrue(cloudy > 1000);
            Assert.AreEqual(0, outside);
        }

        [TestMethod]
        public void EveryFillTapIsFilteredOverHalfItsLength()
        {
            float zb = 150f, zt = 350f;
            foreach (double elevDeg in new[] { 60.0, 30.0, 10.0, 3.0, 0.5 })
            {
                float sz = (float)Math.Sin(elevDeg * Math.PI / 180), sx = (float)Math.Cos(elevDeg * Math.PI / 180);
                for (int c = 0; c < FieldLightVolume.Cascades; c++)
                foreach (float z in new[] { 155f, 250f, 345f })
                foreach (float path in new[] { FieldLight.PathUpM(zt, z, sz), FieldLight.PathDownM(zb, z, sz) })
                {
                    if (!(path > 0f)) continue;
                    float vox = FieldLightVolume.VoxelOf(c);
                    int n = Math.Min(FieldLightVolume.FillTapsMax, Math.Max(1, (int)Math.Ceiling(path / vox)));
                    float len = path / n, minW = float.MaxValue, reach = 0f;
                    int taps = 0;
                    FieldLight.Extinction rec = (x, y, zz, w) =>
                    {
                        taps++;
                        minW = Math.Min(minW, w);
                        reach = Math.Max(reach, (float)Math.Sqrt(x * x + y * y + (zz - z) * (zz - z)));
                        return 0f;
                    };
                    FieldLightVolume.March(rec, 0f, 0f, z, sx, 0f, sz, path, vox);
                    string at = "cascade " + c + ", " + elevDeg + " deg, z " + z + ", path " + path;
                    Assert.AreEqual(n, taps, "taps at " + at);
                    Assert.IsTrue(minW >= 0.5f * len - 1e-3f && minW >= vox - 1e-3f, "footprint " + minW + " vs len " + len + " at " + at);
                    Assert.AreEqual(path - 0.5f * len, reach, 1e-2f * path, "the last tap's centre at " + at);
                }
            }
        }

        [TestMethod]
        public void TheSunBelowTheHorizonGivesNoSunLightAndALowSunIsNotClamped()
        {
            float lx, ly, lz, sun, sky;
            FieldLight.Direction(0.9f, 0f, -0.1f, out lx, out ly, out lz);
            Assert.AreEqual(1f, lz, "the light direction below the horizon is vertical");
            FieldLight.Sources(0.5f, 1f, 5f, lz, -0.1f, 1f, out sun, out sky);
            Assert.AreEqual(0f, sun, "no sun light below the horizon");
            Assert.IsTrue(sky > 0f, "the sky still lights the cloud");
            FieldLight.Sources(0.5f, 1f, 5f, 0.5f, 0.5f, 1f, out sun, out sky);
            Assert.IsTrue(sun > 0f);
            // a low sun's path: (z_top - z) / sin(elevation) down to MinMu, then MaxPathM
            float h = 200f;
            float p2 = FieldLight.PathUpM(h, 0f, (float)Math.Sin(2 * Math.PI / 180));
            Assert.AreEqual(h / Math.Sin(2 * Math.PI / 180), p2, 1.0, "2 deg: no clamp above MinMu");
            float p03 = FieldLight.PathUpM(h, 0f, (float)Math.Sin(0.3 * Math.PI / 180));
            Assert.AreEqual(FieldLight.MaxPathM, p03, 1e-3, "0.3 deg: MaxPathM reached");
            Assert.AreEqual(FieldLight.MinMu, FieldLight.Mu0(0.001f), 1e-9f, "one mu0 floor");
        }
    }
}
