using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // What the stage reads besides the layer's own two maps: the field's other maps as bytes (null: the stage uses the neutral value), the time, and the pattern's drift.
    internal sealed class CloudMesoInputs
    {
        internal int Width, Height;
        // The field's precipitation level (the type map of the field), 0 to 255.
        internal byte[] Precip;
        // The near-surface relative humidity and the surface map (WeatherMapKind.Surface) as bytes; null: 0.5.
        internal byte[] Humidity, Surface;
        // The layer maps at the mid-level sheet's height and at the fair-weather type's height (CloudLookTuning.ApplyAlto); null: no sheet.
        internal byte[] AltoMid, AltoLow;
        internal double Ut;
        // The rate (rad/s, eastward) the patterns turn at (GeneratorField.CloudDriftRadS) and the body's seed.
        internal double DriftRadS;
        internal ulong Seed;
        // The body's scales (GeneratorField.CloudScalesOf): the radius, the depth of the troposphere (the unit of the patterns' sizes) and the latitudes (rad) of the edges of the first two
        // circulation cells (the unit of the climate's latitude bands; NaN: plain latitude). A caller sets them from its body; without a radius and a depth (0) the stage changes nothing.
        internal double RadiusKm, DepthKm;
        // The shortest wavelength (km) of the body's weather systems (GeneratorField.SystemWavelengthMinKm): the unit of a frontal low stratiform layer's pattern (CloudMesoSpec.ScaleSystems); 0: not known.
        internal double SystemKm;        internal double Edge1Rad = double.NaN, Edge2Rad = double.NaN;
        // The tropopause's share of the atmosphere's depth where a body does not state its tropopause (GeneratorRules.TropopauseDepthShare's default).
        internal const double DefaultTropopauseShare = 0.15;
    }

    // E40 L3: the stage between the generator's maps and the layer pass that gives a layer's cover and type the mesoscale sizes of the body: patterns of a few to ten depths of its troposphere,
    // its climate bands following its circulation cells (see CloudMesoRules.cs; P1: no size or latitude is Kerbin's).
    //
    // The global maps are 512 x 256 (7.4 km a texel on Kerbin), made of frontal systems and ITCZ clusters of the body's system size; the layer pass multiplies them with noise of a few km. This
    // stage fills the band between, with two patterns of noise on the sphere that turn with the layer's wind:
    //  - cover: the map m of a texel is replaced by (1 - a) m + a x B, B the pattern of cloud and gap whose share is m (the noise rank against 1 - m, with a soft edge), so a region keeps
    //    its mean cover and gets fields and clear gaps of the pattern's size; where the field rains the cover stays (RainKeep);
    //  - type: the types of a layer with CLIMATE nodes are chosen by their weights at the texel (latitude, surface, humidity, precipitation) against a patch noise: a region where two
    //    types are likely shows both, in patches of TypePatchKm, and the type axis is walked in order, so a transition between two types passes no third type (a zero-weight type is
    //    jumped over inside the narrow transition). The mid-level sheet is chosen by the existing rule (CloudLookTuning.AltoShare) as a share that is cut hard, not blended.
    // Everything is a pure function of (maps, layer data, seed, UT, drift). The noise is computed once per (seed, scale, octaves, stretch) on a grid twice as fine along the longitude
    // and read at the texel's longitude minus the drift, so a step costs a few lookups per texel.
    internal static class CloudMesoStage
    {
        private const int Oversample = 2;
        private const int Quantiles = 2048;
        private static readonly Dictionary<string, float[]> cache = new Dictionary<string, float[]>();

        // Fills coverOut and typeOut (allocated or reused by the caller; the same arrays as the inputs are returned where the stage changes nothing).
        // coverOnly: the types stay as they come in (the sky from the weather map chooses them from the field's depth and levels, MapSkyRegions; the stage then
        // only breaks the map's share into fields and gaps of the mesoscale size).
        internal static void Apply(CloudLayerDef layer, CloudMesoInputs inp, byte[] coverIn, byte[] typeIn, ref byte[] coverOut, ref byte[] typeOut, bool coverOnly = false)
        {
            CloudMesoSpec meso = layer.Meso;
            if (!(inp.RadiusKm > 0.0) || !(inp.DepthKm > 0.0))
            {
                coverOut = coverIn;
                typeOut = typeIn;
                return;
            }
            if (meso != null && meso.On) ApplyCover(layer, meso, inp, coverIn, ref coverOut);
            else coverOut = coverIn;
            if (!coverOnly && layer.HasClimate && layer.LowStratiform == null) ApplyType(layer, inp, typeIn, ref typeOut);
            else typeOut = typeIn;
        }

        // ---- cover ----

        private static void ApplyCover(CloudLayerDef layer, CloudMesoSpec meso, CloudMesoInputs inp, byte[] cover, ref byte[] output)
        {
            int w = inp.Width, h = inp.Height;
            if (output == null || output.Length != cover.Length || ReferenceEquals(output, cover)) output = new byte[cover.Length];
            float[] u = Pattern(inp.Seed, 11, PatternKm(meso, inp), meso.Octaves, meso.Stretch, w, h, inp.RadiusKm);
            float amount = meso.Amount, keep = meso.RainKeep;
            double shift = ColumnShift(inp, w);
            float keepFrom = meso.RainKeepFrom, keepFull = meso.RainKeepFullAt;
            float rainMin = meso.RainMin, minFrom = meso.RainMinFrom, minFull = meso.RainMinFullAt;
            // WOLKEN-KONZEPT N4a (2026-11-30): the pattern MODULATES the share smoothly, in Gaussian space as the cloud field itself: the share m of a texel becomes
            // Phi(sqrt(1 + s^2) Phi^-1(m) + s Phi^-1(n)), n the pattern's uniform rank. Over n its mean is m exactly (E[Phi(z + s g)] = Phi(z / sqrt(1 + s^2)) for a unit
            // Gaussian g), it varies smoothly over the pattern (fields where n is high, gaps where it is low) and reaches 0 or 1 only in the limits, so the cloud field
            // draws the outline of a field below the texel ({u < share}). s from the spec's Edge (0.5 / Edge: 2 at the default 0.25; a narrow edge, a strong contrast).
            // Until then the pattern decided cloud or gap per 7.4 km texel (a ramp of width Edge over n, and a per-texel cell step, Scatter): the cover maps were near
            // binary and their one-texel steps the straight edges of the patches from space (PRUEFPROTOKOLL 456). The small cells of a field's edge are the field's.
            double s = 0.5 / Math.Max(meso.Edge, 0.02f), widen = Math.Sqrt(1.0 + s * s);
            // the pattern as unit Gaussians (made once per pattern) and the probit of every byte value: the stage runs in every map round (a round a second), and 16
            // probits and phis a texel took the round from 0.24 to 0.65 s on the worker and the frame rate down by 3 to 10 fps (PRUEFPROTOKOLL 457, run 1)
            float[][] mv = GaussianMeanVar(u, w, h);
            // VERTICAL COHERENCE (ORDER 11-30 item 1, S1; PRUEFPROTOKOLL 462): the layers of one column share most of their pattern (a common pattern of the weather
            // systems' size, the same for every layer, mixed with the layer's own: G = rho Gc + sqrt(1 - rho^2) Go, still a unit Gaussian), so their gaps and fields
            // lie over each other as a real system's decks do; with independent patterns the union from above exceeded the column's cover (three sheets of 0.5: 0.875).
            float[][] mvc = null;
            double rho = CommonShare;
            if (rho > 0.0)
            {
                float commonKm = inp.SystemKm > 0.0 ? SizeKm((float)(CommonScaleSystems * inp.SystemKm), 0f, inp) : SizeKm(0f, CommonScaleDepths, inp);
                mvc = GaussianMeanVar(Pattern(inp.Seed, 13, commonKm, 4, 1f, w, h, inp.RadiusKm), w, h);
            }
            double rhoOwn = Math.Sqrt(Math.Max(0.0, 1.0 - rho * rho));
            double[] zOf = ProbitBytes();
            for (int j = 0; j < h; j++)
            {
                for (int i = 0; i < w; i++)
                {
                    int k = j * w + i;
                    float m = cover[k] / 255f;
                    // A texel's share is the AREA FRACTION of its 7.4 km: the mean of Phi(z + s G) over the texel, G the pattern's Gaussian there with the mean mu and the
                    // variance v of the pattern's points around the texel: for G normal inside the texel the mean is exactly Phi((z + s mu) / sqrt(1 + s^2 v)) (one
                    // lookup of each and one Phi a texel; four point reads a texel cost the map round 0.08 s, PRUEFPROTOKOLL 457). No cell lanes here (the spec's
                    // cells): a lane between cells is a few km wide, below the texel, and on the map it stayed a step of 0.7 to 0.9 between neighbouring texels even as
                    // an area mean. Cells and their lanes are the field's, below the texel (N5).
                    float bin = m;
                    if (cover[k] > 0 && cover[k] < 255)
                    {
                        double mu = Lookup(mv[0], w, h, i, j, shift), varG = Math.Max(0.0, Lookup(mv[1], w, h, i, j, shift));
                        if (mvc != null)
                        {
                            mu = rho * Lookup(mvc[0], w, h, i, j, shift) + rhoOwn * mu;
                            varG = rho * rho * Math.Max(0.0, Lookup(mvc[1], w, h, i, j, shift)) + rhoOwn * rhoOwn * varG;
                        }
                        bin = (float)PhiFast((widen * zOf[cover[k]] + s * mu) / Math.Sqrt(1.0 + s * s * varG));
                    }
                    float v = m + amount * (bin - m);
                    if (keep > 0f && inp.Precip != null) v = Math.Max(v, m * keep * Smooth(keepFrom, keepFull, inp.Precip[k] / 255f));
                    if (rainMin > 0f && inp.Precip != null) v = Math.Max(v, rainMin * Smooth(minFrom, minFull, inp.Precip[k] / 255f));
                    output[k] = ToByte(v);
                }
            }
        }

        // ---- type ----

        private static void ApplyType(CloudLayerDef layer, CloudMesoInputs inp, byte[] type, ref byte[] output)
        {
            int w = inp.Width, h = inp.Height;
            int n = layer.Types.Count;
            if (output == null || output.Length != type.Length || ReferenceEquals(output, type)) output = new byte[type.Length];
            int alto = layer.AltoType >= 0f && n > 1 ? (int)Math.Round(Math.Min(1f, layer.AltoType) * (n - 1)) : -1;
            var slots = new List<int>();
            for (int t = 0; t < n; t++) if (t != alto) slots.Add(t);
            int m = slots.Count;
            // The weights of each type as tables over the row's latitude and the byte of each map.
            var lat = new float[m][];
            var hum = new float[m][];
            var prec = new float[m][];
            var surf = new float[m][];
            var baseWeight = new float[m];
            for (int s = 0; s < m; s++)
            {
                CloudClimateSpec c = layer.Types[slots[s]].Climate;
                baseWeight[s] = c == null ? 1f : c.Weight;
                lat[s] = new float[h];
                for (int j = 0; j < h; j++) lat[s][j] = CloudClimateSpec.Eval(c == null ? null : c.Latitude, LatitudeCoordinate(inp, j, h));
                hum[s] = Table(c == null ? null : c.Humidity);
                prec[s] = Table(c == null ? null : c.Precipitation);
                surf[s] = Table(c == null ? null : c.Surface);
            }
            float[] altoHum = null, altoPrec = null, altoSurf = null, altoLat = null;
            float altoBase = 1f;
            if (alto >= 0)
            {
                CloudClimateSpec c = layer.Types[alto].Climate;
                altoBase = c == null ? 1f : c.Weight;
                altoLat = new float[h];
                for (int j = 0; j < h; j++) altoLat[j] = CloudClimateSpec.Eval(c == null ? null : c.Latitude, LatitudeCoordinate(inp, j, h));
                altoHum = Table(c == null ? null : c.Humidity);
                altoPrec = Table(c == null ? null : c.Precipitation);
                altoSurf = Table(c == null ? null : c.Surface);
            }
            float[] u = Pattern(inp.Seed, 29, SizeKm(layer.TypePatchKm, layer.TypePatchDepths, inp), 2, 1f, w, h, inp.RadiusKm);
            double shift = ColumnShift(inp, w);
            float blend = layer.TypePatchBlend;
            float fair = layer.FairType >= 0f ? layer.FairType : 0f;
            var weights = new float[m];
            float altoValue = alto >= 0 ? alto / (float)(n - 1) : 0f;
            bool haveAlto = alto >= 0 && inp.AltoMid != null && inp.AltoLow != null;
            for (int j = 0; j < h; j++)
            {
                for (int i = 0; i < w; i++)
                {
                    int k = j * w + i;
                    int hb = inp.Humidity == null ? 128 : inp.Humidity[k];
                    int pb = inp.Precip == null ? 0 : inp.Precip[k];
                    int sb = inp.Surface == null ? 128 : inp.Surface[k];
                    float total = 0f;
                    for (int s = 0; s < m; s++)
                    {
                        float wt = baseWeight[s] * lat[s][j] * hum[s][hb] * prec[s][pb] * surf[s][sb];
                        weights[s] = wt;
                        total += wt;
                    }
                    float value;
                    if (total <= 1e-6f) value = fair;
                    else
                    {
                        float un = Lookup(u, w, h, i, j, shift);
                        float x = 0f, cum = 0f;
                        for (int s = 0; s < m - 1; s++)
                        {
                            cum += weights[s] / total;
                            // a boundary at either end of the rank range is a type with no share: passed completely or not at all
                            x += cum <= 1e-4f ? 1f : cum >= 1f - 1e-4f ? 0f : Smooth(cum - blend, cum + blend, un);
                        }
                        int f = (int)x;
                        if (f >= m - 1) f = m - 2 < 0 ? 0 : m - 2;
                        float frac = m > 1 ? x - f : 0f;
                        float a = slots[f] / (float)(n - 1);
                        float b = slots[Math.Min(f + 1, m - 1)] / (float)(n - 1);
                        value = a + (b - a) * frac;
                    }
                    if (haveAlto)
                    {
                        float rain = pb / 255f / 0.4f;
                        rain = rain >= 1f ? 1f : rain;
                        float share = CloudLookTuning.AltoShare(inp.AltoMid[k] / 255f, inp.AltoLow[k] / 255f, layer.AltoFrom, layer.AltoFull) * (1f - rain * rain * (3f - 2f * rain));
                        share *= Math.Min(1f, altoBase * altoLat[j] * altoHum[hb] * altoPrec[pb] * altoSurf[sb]);
                        value += (altoValue - value) * Smooth(0.35f, 0.65f, share);
                    }
                    output[k] = ToByte(value);
                }
            }
        }

        // The latitude coordinate (0 at the equator, 1 at the pole) the climate's LATITUDE curves are written in: a third of the way is the edge of the first circulation cell (the tropics), two thirds
        // the edge of the second (the mid-latitudes), so a band of the curve follows the body's own circulation. A body with three cells per hemisphere at 30 and 60 degrees has the plain
        // latitude / 90 degrees; two cells (the second edge at the pole) put the middle of the range at the first edge; one cell (the edge at the pole) has the plain latitude. NaN edges: plain.
        internal static float LatitudeCoordinate(CloudMesoInputs inp, int row, int rows)
        {
            double lat = Math.Abs(90.0 - (row + 0.5) * 180.0 / rows) * (Math.PI / 180.0);
            double e1 = inp.Edge1Rad, e2 = inp.Edge2Rad, pole = 0.5 * Math.PI;
            double x = lat / pole;
            if (double.IsNaN(e1) || e1 < 0.05 || e1 >= pole - 1e-3) return (float)x;
            if (double.IsNaN(e2) || e2 >= pole - 1e-3 || e2 <= e1 + 0.05)
                return (float)(lat <= e1 ? lat / e1 / 3.0 : 1.0 / 3.0 + (lat - e1) / (pole - e1) * (2.0 / 3.0));
            if (lat <= e1) return (float)(lat / e1 / 3.0);
            if (lat <= e2) return (float)(1.0 / 3.0 + (lat - e1) / (e2 - e1) / 3.0);
            return (float)(2.0 / 3.0 + (lat - e2) / (pole - e2) / 3.0);
        }

        // The size of a pattern in km: the explicit km of the cfg where it has one, else the cfg's multiple of the body's troposphere depth; kept between two texels and a sixth of the circumference.
        internal static float SizeKm(float explicitKm, float depths, CloudMesoInputs inp)
        {
            double km = explicitKm > 0f ? explicitKm : depths * inp.DepthKm;
            double circumference = 2.0 * Math.PI * inp.RadiusKm;
            double texel = circumference / inp.Width;
            return (float)Math.Max(2.0 * texel, Math.Min(circumference / 6.0, km));
        }

        // The coarsest cell of a layer's cover pattern in km: an explicit km first, then the multiple of the body's shortest weather-system wavelength (a frontal low stratiform layer follows its systems; ScaleSystems),
        // else the multiple of the troposphere's depth; kept between two texels and a sixth of the circumference (SizeKm).
        internal static float PatternKm(CloudMesoSpec meso, CloudMesoInputs inp)
        {
            if (!(meso.ScaleKm > 0f) && meso.ScaleSystems > 0f && inp.SystemKm > 0.0) return SizeKm((float)(meso.ScaleSystems * inp.SystemKm), 0f, inp);
            return SizeKm(meso.ScaleKm, meso.ScaleDepths, inp);
        }

        // The weight curve of a map as a table over the byte (null curve: 1).
        private static float[] Table(Curve c)
        {
            var t = new float[256];
            for (int i = 0; i < 256; i++) t[i] = CloudClimateSpec.Eval(c, i / 255f);
            return t;
        }

        // ---- the noise ----

        // How many columns of the fine pattern the longitude drift of the stage's time moves the lookup by.
        private static double ColumnShift(CloudMesoInputs inp, int w)
        {
            double turns = inp.DriftRadS * inp.Ut / (2.0 * Math.PI);
            turns -= Math.Floor(turns);
            return turns * w * Oversample;
        }

        // The pattern's value (uniform 0 to 1) at the centre of texel (i, j), the pattern turned east by `shift` columns of the fine grid.
        // A pattern's ranks as unit Gaussians (the probit of each), then per grid point the mean and the variance of the Gaussians over a texel's area around
        // it (the point and its neighbours: two grid columns either side, a row up and down, the grid holding Oversample columns a texel): made once per pattern
        // array and kept with it; [0] the means, [1] the variances, on the pattern's grid (read by Lookup as the ranks are).
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<float[], float[][]> meanVars = new System.Runtime.CompilerServices.ConditionalWeakTable<float[], float[][]>();

        private static float[][] GaussianMeanVar(float[] ranks, int w, int h)
        {
            return meanVars.GetValue(ranks, r =>
            {
                int wf = w * Oversample;
                var g = new float[r.Length];
                for (int k = 0; k < r.Length; k++) g[k] = (float)CloudShapeModel.Probit(r[k]);
                var mean = new float[r.Length];
                var vari = new float[r.Length];
                for (int j = 0; j < h; j++)
                    for (int i = 0; i < wf; i++)
                    {
                        double s1 = 0.0, s2 = 0.0;
                        for (int dj = -1; dj <= 1; dj++)
                        {
                            int jj = Math.Min(h - 1, Math.Max(0, j + dj));
                            // half weight on the outer row and column: the texel's area is one row and Oversample columns wide
                            double wj = dj == 0 ? 1.0 : 0.5;
                            for (int di = -Oversample; di <= Oversample; di++)
                            {
                                double wi = Math.Abs(di) == Oversample ? 0.5 : 1.0;
                                float x = g[jj * wf + ((i + di) % wf + wf) % wf];
                                double wgt = wj * wi;
                                s1 += wgt * x;
                                s2 += wgt * x * x;
                            }
                        }
                        double wsum = (1.0 + 2 * 0.5) * (2.0 * Oversample - 1.0 + 2 * 0.5);
                        double mu = s1 / wsum;
                        mean[j * wf + i] = (float)mu;
                        vari[j * wf + i] = (float)Math.Max(0.0, s2 / wsum - mu * mu);
                    }
                return new[] { mean, vari };
            });
        }

        // The vertical coherence of the layers' patterns: the common pattern's share rho (0: independent layers, until 2026-11-30) and its size (a share of the
        // weather systems' wavelength, else depths of the troposphere). TUNING toward the measure from space (PRUEFPROTOKOLL 463); no source.
        internal static double CommonShare = 0.8;
        internal const float CommonScaleSystems = 0.6f, CommonScaleDepths = 5.5f;

        // The normal distribution from a table (CloudField.Phi at 1/256 steps over -8 to 8, linear between: under 1e-5 off): four of it a texel in every map round,
        // where the polynomial and its exponential took most of the stage's time.
        private const int PhiSteps = 4096;
        private const double PhiRange = 8.0;
        private static readonly double[] phiTable = MakePhiTable();

        private static double[] MakePhiTable()
        {
            var t = new double[PhiSteps + 1];
            for (int k = 0; k <= PhiSteps; k++) t[k] = CloudField.Phi(-PhiRange + 2.0 * PhiRange * k / PhiSteps);
            return t;
        }

        internal static double PhiFast(double x)
        {
            double p = (x + PhiRange) * (PhiSteps / (2.0 * PhiRange));
            if (p <= 0.0) return 0.0;
            if (p >= PhiSteps) return 1.0;
            int k = (int)p;
            double f = p - k;
            return phiTable[k] + (phiTable[k + 1] - phiTable[k]) * f;
        }

        // The probit of every byte value's share (b / 255), made once.
        private static double[] probitBytes;

        private static double[] ProbitBytes()
        {
            double[] t = probitBytes;
            if (t != null) return t;
            t = new double[256];
            for (int b = 0; b < 256; b++) t[b] = CloudShapeModel.Probit(b / 255.0);
            probitBytes = t;
            return t;
        }

        private static float Lookup(float[] u, int w, int h, int i, int j, double shift)
        {
            int wf = w * Oversample;
            double c = (i + 0.5) * Oversample - 0.5 - shift;
            double fl = Math.Floor(c);
            float t = (float)(c - fl);
            int c0 = (int)(((long)fl % wf + wf) % wf);
            int c1 = c0 + 1 == wf ? 0 : c0 + 1;
            int row = j * wf;
            return u[row + c0] + (u[row + c1] - u[row + c0]) * t;
        }

        // The noise on the sphere as ranks 0 to 1 (uniform), on a grid of (Oversample w) x h, made once per key. Octave o has cells of scaleKm / 2^o on the surface; the features are
        // `stretch` times longer along a parallel than across it.
        internal static float[] Pattern(ulong seed, int salt, float scaleKm, int octaves, float stretch, int w, int h, double radiusKm)
        {
            string key = seed + "|" + salt + "|" + scaleKm.ToString("R") + "|" + octaves + "|" + stretch.ToString("R") + "|" + w + "x" + h + "|" + radiusKm.ToString("R");
            lock (cache)
            {
                float[] hit;
                if (cache.TryGetValue(key, out hit)) return hit;
                float[] made = Make(seed, salt, scaleKm, octaves, stretch, w, h, radiusKm);
                if (cache.Count > 64) cache.Clear();
                cache[key] = made;
                return made;
            }
        }

        private static float[] Make(ulong seed, int salt, float scaleKm, int octaves, float stretch, int w, int h, double radiusKm)
        {
            int wf = w * Oversample;
            var v = new float[wf * h];
            uint s0 = (uint)(seed ^ (seed >> 32)) * 0x9E3779B1u + (uint)salt * 0x85EBCA6Bu;
            double baseFreq = radiusKm / Math.Max(1.0, scaleKm);
            for (int j = 0; j < h; j++)
            {
                double lat = (90.0 - (j + 0.5) * 180.0 / h) * (Math.PI / 180.0);
                double cl = Math.Cos(lat), sl = Math.Sin(lat);
                for (int i = 0; i < wf; i++)
                {
                    double lon = (-180.0 + (i + 0.5) * 360.0 / wf) * (Math.PI / 180.0);
                    double px = cl * Math.Cos(lon) / stretch, py = cl * Math.Sin(lon) / stretch, pz = sl;
                    double sum = 0.0, amp = 1.0;
                    double f = baseFreq;
                    for (int o = 0; o < octaves; o++)
                    {
                        sum += amp * Value(px * f, py * f, pz * f, s0 + (uint)o * 0x27D4EB2Fu);
                        amp *= 0.55;
                        f *= 2.0;
                    }
                    v[j * wf + i] = (float)sum;
                }
            }
            // ranks: the quantile table of the values, then each value's place in it
            var sorted = (float[])v.Clone();
            Array.Sort(sorted);
            var q = new float[Quantiles + 1];
            for (int k = 0; k <= Quantiles; k++) q[k] = sorted[Math.Min(sorted.Length - 1, (int)((long)k * (sorted.Length - 1) / Quantiles))];
            for (int k = 0; k < v.Length; k++)
            {
                int lo = 0, hi = Quantiles;
                while (hi - lo > 1)
                {
                    int mid = (lo + hi) >> 1;
                    if (q[mid] <= v[k]) lo = mid; else hi = mid;
                }
                float span = q[hi] - q[lo];
                float t = span > 1e-9f ? (v[k] - q[lo]) / span : 0.5f;
                v[k] = Math.Min(1f, Math.Max(0f, (lo + Math.Min(1f, Math.Max(0f, t))) / Quantiles));
            }
            return v;
        }

        // Smooth value noise of the integer lattice, about -1 to 1.
        private static float Value(double x, double y, double z, uint seed)
        {
            double fx = Math.Floor(x), fy = Math.Floor(y), fz = Math.Floor(z);
            int ix = (int)fx, iy = (int)fy, iz = (int)fz;
            float tx = Fade((float)(x - fx)), ty = Fade((float)(y - fy)), tz = Fade((float)(z - fz));
            float acc = 0f;
            for (int c = 0; c < 8; c++)
            {
                int dx = c & 1, dy = (c >> 1) & 1, dz = (c >> 2) & 1;
                float wgt = (dx == 1 ? tx : 1f - tx) * (dy == 1 ? ty : 1f - ty) * (dz == 1 ? tz : 1f - tz);
                acc += wgt * (Hash(ix + dx, iy + dy, iz + dz, seed) * 2f - 1f);
            }
            return acc;
        }

        private static float Fade(float t)
        {
            return t * t * t * (t * (t * 6f - 15f) + 10f);
        }

        private static float Hash(int x, int y, int z, uint seed)
        {
            uint hsh = seed ^ ((uint)x * 0x85EBCA6Bu) ^ ((uint)y * 0xC2B2AE35u) ^ ((uint)z * 0x27D4EB2Fu);
            hsh ^= hsh >> 16; hsh *= 0x7FEB352Du; hsh ^= hsh >> 15; hsh *= 0x846CA68Bu; hsh ^= hsh >> 16;
            return (hsh >> 8) * (1f / 16777216f);
        }

        // ---- small helpers ----

        private static float Saturate(float x)
        {
            return x <= 0f ? 0f : x >= 1f ? 1f : x;
        }

        private static float Smooth(float a, float b, float x)
        {
            float t = Saturate((x - a) / Math.Max(b - a, 1e-6f));
            return t * t * (3f - 2f * t);
        }

        private static byte ToByte(float v)
        {
            return (byte)Math.Min(255.0, Math.Max(0.0, Math.Round(v * 255.0, MidpointRounding.ToEven)));
        }
    }
}
