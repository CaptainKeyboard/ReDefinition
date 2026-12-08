using System;
using ReDefinition.Atmospheres.FieldQuery;

namespace ReDefinition.WeatherPlayer.Fs7
{
    // FROZEN FS7 COPY (player-only, for the reproducible scene fs7-field): src/Atmospheres/DensityField/CoverTable.cs as of 2026-12-06 (the FS7
    // product state at the FS7 freeze); changed: the namespace and the two WaveletNoiseTile.Quantise calls written with their full namespace
    // (the product's relative FieldQuery.WaveletNoiseTile does not resolve from this namespace). FS8 changes the product code; the product
    // file is the source.
    //
    // FS5 1c: the cover table's third key (DensityFieldSlice.CoverKeyMode).
    internal enum CoverKey
    {
        None = 0,       // the FS4 table: c(x, t) = P(N > t | x) (MEASUREMENT)
        Height = 1,     // the layer height z_rel
        Strength = 2,   // the span strength u at the footprint's read
    }

    // FS1's FOOTPRINT TABLE (L-a / L-c for the cellular field): per type and tile-A lod slice k (lod A = k, lod B = k + 4, the same
    // footprint), the CONDITIONAL expectation over the unresolved part given the box value:
    //   c(N_box, t)   = P(N > t | N_box)                 realised cover of the excursion set in the footprint,
    //   ER(N_box, t)  = E[saturate((N - t) / w_e) | N_box]  mean density (fraction of kappa),
    //   ER2(N_box, t) = E[saturate((N - t) / w_e)^2 | N_box]
    // measured on the type's own tiles (pairs N(lod 0), N(lod k) at hashed points; mid-height amplitudes). Why not P04's knee table: the
    // knee assumes the residual N - N_box independent of N_box; for cellular domes it is not (near a dome's peak the residual is positive),
    // and the independent form missed FEATURE-PLAN F3's 2 % cover bar by 9-12 % at lods 1-3 (FS1 phase 1, CoverIsEqualAcrossFootprintLevels,
    // with one knee and with a knee per lod). Expectation over positions of the conditional expectation = the fine field's cover (law of
    // total expectation), so the cover is equal at every level up to binning and sampling.
    // Layout (RGBAHalf Texture2DArray, x = N_box / sigma_box(lod) over the SLICE'S OWN range [NbLo k, NbHi k], y = t over [TMin, TMax], layer =
    // (type x Slices + k) x KeyBins + key bin (FS5 1c); bilinear, clamped; values at texel centres): the GPU reads the two slices around the
    // footprint and the two key bins around the key with one bilinear fetch each and mixes them linearly; the twin does the same.
    internal sealed class CoverTable
    {
        // Slice k <-> footprint w = texel_B 2^k: lod B = min(k, 7), lod A = max(0, k - 4) (texel ratio 16); k = 0 is the fully resolved
        // field, k = 11 the coarsest A level the stub's views reach (w ~1.5 km).
        // FS4 phase 1c (coordinator's decision): HALF-OCTAVE slices, slice k <-> w = texel_B 2^(k / 2), 24 slices (to the same 1.5 km). With
        // whole-octave slices a sample between two slices mixed their tables linearly across the far-bias kink (k 2 / cap 3: heap lod 5.7
        // at 96 m, the top lod 7 at 192 m) and the cover at 128 m came out +3 % (plain field) / +8.9 % (gate window).
        internal const int NBox = 64, NT = 64, Slices = 24;

        internal static float SliceOf(float lodB)
        {
            return Math.Max(0f, Math.Min(Slices - 1, 2f * lodB));
        }

        internal static void LodsOf(int k, int levelsB, out float lodA, out float lodB)
        {
            lodB = Math.Min(0.5f * k, levelsB - 1);
            lodA = Math.Max(0f, 0.5f * k - 4f);
        }

        // The footprint of slice k (m).
        internal static float SliceFootprintM(int k, float texelB)
        {
            return texelB * (float)Math.Pow(2.0, 0.5 * k);
        }
        internal const int SamplesPerSlice = 131072;
        // FS5 1c parity: the keyed (learned) table's samples (DensityFieldSlice.CoverTableSamples default). The keyed table's cells hold
        // fewer samples than the FS4 table's, and the noise steepened c in x: a 0.012 shift of x (the GPU's N-read difference, as in FS3)
        // moved the coarse parity c by 0.0020 mean at 8 key bins x 131k samples against 0.0008 for the FS4 table (GPU coarse mean |dc|
        // 0.00223 against the 2e-3 bar; FS3 0.00067); 4 key bins x 524k samples: 0.0012 (ExploreCoverTableNoiseAndParity).
        internal const int KeyedSamples = 4 * SamplesPerSlice;
        // Margin added to the largest measured residual of the A part (the clear-distance bound; sampling cannot see the true maximum).
        internal const float ResidualMargin = 0.1f;

        // Per slice the N_box range of its bins; one t range for all.
        internal readonly float[] NbLo, NbHi;
        internal readonly float TMin, TMax;
        // [slice][((key * NT + t) * NBox + nb) * 3 + {c, ER, ER2}] (KeyBins 1: the FS4 layout)
        internal readonly float[][] Values;
        // Largest N_A(lod 0) - N_A(lod k) per slice, plus ResidualMargin (clear-distance bound).
        internal readonly float[] ResidualMaxA;
        // FS5 1c: the number of third-key bins (1 = no key, the FS4 table).
        internal readonly int KeyBins;
        // 4 (FS5 1c parity; 8 before): the same gate covers within the explore's noise, half the x-sensitivity of 8 bins (KeyedSamples)
        internal const int KeyBinsDefault = 4;

        private CoverTable(float[] nbLo, float[] nbHi, float tMin, float tMax, float[][] values, float[] resMax, int keyBins)
        {
            NbLo = nbLo;
            NbHi = nbHi;
            TMin = tMin;
            TMax = tMax;
            Values = values;
            ResidualMaxA = resMax;
            KeyBins = keyBins;
        }

        internal static CoverTable Build(DensityFieldSlice f, FieldType t, uint seed)
        {
            var amp = new float[FieldType.Channels];
            for (int o = 0; o < FieldType.Channels; o++)
                amp[o] = t.Amplitude(o, 0.5f);
            int n = f.CoverTableSamples;
            var full = new float[n];
            var fullA = new float[n];
            var u = new float[3 * n];
            bool learn = f.CoverKeyMode != CoverKey.None;
            int kb = learn ? Math.Max(1, f.CoverKeyBins) : 1;
            float[] zr = learn ? new float[n] : null, zpF = learn ? new float[n] : null, pB = learn ? new float[n] : null;
            for (int i = 0; i < n; i++)
            {
                // world positions over the heap texture's period (x, y) and tile A's period (z), metres
                u[3 * i] = CellularNoise.Hash(seed, i, 0, 0, 1u) * f.SampleDomainM;
                u[3 * i + 1] = CellularNoise.Hash(seed, i, 0, 0, 2u) * f.SampleDomainM;
                u[3 * i + 2] = CellularNoise.Hash(seed, i, 0, 0, 3u) * DensityFieldSlice.PeriodAM;
                if (!learn)
                {
                    full[i] = f.N(amp, u[3 * i], u[3 * i + 1], u[3 * i + 2], 0f, 0f, 0f, out fullA[i], form: t);
                    continue;
                }
                // FS5: the sample's layer height (N with that height's channel amplitudes, as Sample) and its FINE profile height (the
                // element span at SpanLod, the z jitter at the fine lod), as Sample computes them at the fine footprint
                zr[i] = CellularNoise.Hash(seed, i, 0, 0, 4u);
                full[i] = f.N(AmpAt(t, zr[i], amp), u[3 * i], u[3 * i + 1], u[3 * i + 2], 0f, 0f, 0f, out fullA[i], form: t);
                float zs = f.SpanZ(t, u[3 * i], u[3 * i + 1], zr[i], 0f);
                zpF[i] = zs < 0f || zs > 1f ? zs : FieldType.Clamp01(zs + t.ZJitter * f.LastPerlinA);
            }
            float tMin = t.Thresholds[2][FieldType.QuantileSteps], tMax = Math.Max(t.Thresholds[0][0], t.Thresholds[1][0]);
            var nbLo = new float[Slices];
            var nbHi = new float[Slices];
            var values = new float[Slices][];
            var resMax = new float[Slices];
            var box = new float[n];
            var bin = new int[n];
            for (int k = 0; k < Slices; k++)
            {
                float lodA, lodB;
                LodsOf(k, f.B.Levels, out lodA, out lodB);
                // FS3: the heap lod of the slice's footprint carries the far-look bias as in Sample; FS4 (1): tile A too, by the one rule
                float wk = SliceFootprintM(k, f.TexelBM);
                float lodH = Math.Min(DensityFieldSlice.HeapTopLod, lodA + f.FarLodBias(wk));
                lodA = f.LodA(wk);
                float rm = 0f;
                for (int i = 0; i < n; i++)
                {
                    float boxA;
                    float[] ai = learn ? AmpAt(t, zr[i], amp) : amp;
                    box[i] = f.N(ai, u[3 * i], u[3 * i + 1], u[3 * i + 2], lodH, lodA, lodB, out boxA, form: t);
                    rm = Math.Max(rm, fullA[i] - boxA);
                    if (!learn) continue;
                    pB[i] = f.LastPerlinA;   // the z jitter as Sample reads it at this footprint
                    box[i] /= f.BoxSigma(ai, lodH, lodA, lodB);
                }
                // STANDARDISED box value x = N_box / sigma_box(lod) (sigma_box from the tiles' sampled mip variances): slices at different
                // lods are then read at comparable x, so mixing two slices at a fractional lod stays consistent (with raw N_box, a lod-5.4
                // value read in the lod-6 slice fell outside its narrower spread: Cu 7-13 % low at w 64-512 m, FS1 phase 1)
                if (!learn)
                {
                    float sk = f.BoxSigma(amp, lodH, lodA, lodB);
                    for (int i = 0; i < n; i++)
                        box[i] /= sk;
                }
                // the slice's own N_box range (0.1 % and 99.9 % quantiles): the box values narrow with the footprint, and one range for all
                // slices put a coarse slice's whole spread into two bins (Cu table 9-10 % low at w 64-512 m, FS1 phase 1)
                var sorted = (float[])box.Clone();
                Array.Sort(sorted);
                float bLo = sorted[(int)(0.001 * (n - 1))], bHi = sorted[(int)(0.999 * (n - 1))];
                if (!(bHi > bLo + 1e-4f)) bHi = bLo + 1e-4f;
                nbLo[k] = bLo;
                nbHi[k] = bHi;
                for (int i = 0; i < n; i++)
                    bin[i] = Math.Max(0, Math.Min(NBox - 1, (int)Math.Floor((box[i] - bLo) / (bHi - bLo) * NBox)));
                resMax[k] = rm + ResidualMargin;
                var sum = new double[kb * NBox * NT * 3];
                var count = new int[kb * NBox * NT];
                if (learn)
                    AccumulateLearned(f, t, n, u, full, bin, zr, zpF, pB, lodH, tMin, tMax, kb, sum, count);
                else
                    for (int j = 0; j < NT; j++)
                    {
                        float tj = tMin + (j + 0.5f) / NT * (tMax - tMin);
                        for (int i = 0; i < n; i++)
                        {
                            count[j * NBox + bin[i]]++;
                            float y = (full[i] - tj) / t.KneeWidth;
                            if (!(y > 0f))
                                continue;
                            float r = y < 1f ? y : 1f;
                            int idx = (j * NBox + bin[i]) * 3;
                            sum[idx] += 1.0;
                            sum[idx + 1] += r;
                            sum[idx + 2] += r * r;
                        }
                    }
                values[k] = FillKeys(sum, count, kb);
            }
            return new CoverTable(nbLo, nbHi, tMin, tMax, values, resMax, kb);
        }

        // FS5 THE TABLE LEARNS THE HEIGHT REMAP (cover regression of FS5 (8a), ExploreCoverRegressionByFs5Change: the element span alone
        // moved the plain windows from +0.9 to -5.3 % at 128 m and -7.4 % at 512 m). Sample asks the table at t_box = t(zp_box, cg P(zp_box)),
        // zp_box from the span strength and the z jitter read at the footprint; the fine field compares N with t_fine = t(zp_fine,
        // cg P(zp_fine)) from the fine reads. Both come from the heap that also places the cloud, so where the span strength varies inside
        // the footprint the cloudy sub-footprint parts carry the strong spans, and a table of P(N > t | N_box) at t = t_box under-covers.
        // FS5 1c: the (x, t) key alone mixes heights and covers in one bin and left -5 % at 128 m; the table carries a THIRD KEY (z_rel or
        // the span strength, CoverKey), so it holds c(x, t, key) = E[1(N > t_fine) | x, t_box = t, key].
        // So the table holds c(x, t) = E[1(N > t_fine) | x, t_box = t] (ER, ER2 likewise): per sample a layer height z_rel (hashed); per
        // t-bin t_j as t_box, the map cover cg that gives it at zp_box (the threshold rows inverted in f, f_box / P(zp_box)); samples where
        // the box profile is 0 or cg would exceed 1 are not lookups Sample makes and are skipped; the indicator at the fine t of the same
        // cg. Without span and with equal jitter reads t_fine = t_box and this is the plain table. The GPU reads the same table.
        // The type's channel amplitudes at layer height z_rel into buf (Sample's amp(z_rel)).
        private static float[] AmpAt(FieldType t, float zRel, float[] buf)
        {
            for (int o = 0; o < FieldType.Channels; o++)
                buf[o] = t.Amplitude(o, zRel);
            return buf;
        }

        private static void AccumulateLearned(DensityFieldSlice f, FieldType t, int n, float[] u, float[] full, int[] bin, float[] zr,
            float[] zpF, float[] pB, float lodH, float tMin, float tMax, int keyBins, double[] sum, int[] count)
        {
            float[] q0 = t.Thresholds[0], q1 = t.Thresholds[1];
            int m = FieldType.QuantileSteps;
            var row = new float[m + 1];
            for (int i = 0; i < n; i++)
            {
                float zs = f.SpanZ(t, u[3 * i], u[3 * i + 1], zr[i], lodH);
                // FS5 1c: the third key as Sample computes it at this footprint (z_rel, or the span strength of this SpanZ read)
                int kOff = Math.Max(0, Math.Min(keyBins - 1, (int)Math.Floor(f.CoverKeyOf(zr[i]) * keyBins))) * NT * NBox;
                float zpB = zs < 0f || zs > 1f ? zs : FieldType.Clamp01(zs + t.ZJitter * pB[i]);
                float profB = t.Profile(zpB);
                if (!(profB > 0f)) continue;
                float profF = t.Profile(zpF[i]);
                float zq = ReDefinition.Atmospheres.FieldQuery.WaveletNoiseTile.Quantise(FieldType.Clamp01(zpB), t.WeightBits, t.WeightRound);
                for (int r = 0; r <= m; r++)
                    row[r] = q0[r] + zq * (q1[r] - q0[r]);
                for (int j = 0; j < NT; j++)
                {
                    float tj = tMin + (j + 0.5f) / NT * (tMax - tMin);
                    // row is non-increasing in f: the f with row(f) = tj
                    if (tj > row[0] || tj < row[m]) continue;
                    int lo = 0, hi = m;
                    while (hi - lo > 1)
                    {
                        int mid = (lo + hi) >> 1;
                        if (row[mid] >= tj) lo = mid;
                        else hi = mid;
                    }
                    float d = row[lo] - row[hi];
                    float fB = (lo + (d > 0f ? (row[lo] - tj) / d : 0f)) / m;
                    if (!(fB > 0f)) continue;
                    float cg = fB / profB;
                    if (cg > 1f) continue;
                    int cell = kOff + j * NBox + bin[i];
                    count[cell]++;
                    float fF = cg * profF;
                    if (!(fF > 0f)) continue;
                    float y = (full[i] - t.Threshold(zpF[i], fF)) / t.KneeWidth;
                    if (!(y > 0f)) continue;
                    float rr = y < 1f ? y : 1f;
                    sum[cell * 3] += 1.0;
                    sum[cell * 3 + 1] += rr;
                    sum[cell * 3 + 2] += rr * rr;
                }
            }
        }

        // The table values from the bin sums, per key block: an empty bin takes the nearest filled bin of its t row; an empty row the
        // nearest filled row of its block; an empty block the nearest filled block.
        private static float[] FillKeys(double[] sum, int[] count, int keyBins)
        {
            int block = NT * NBox;
            var v = new float[keyBins * block * 3];
            var blockFilled = new bool[keyBins];
            for (int kb = 0; kb < keyBins; kb++)
            {
                int o = kb * block;
                var rowFilled = new bool[NT];
                for (int j = 0; j < NT; j++)
                {
                    for (int b = 0; b < NBox; b++)
                    {
                        int src = b;
                        for (int d = 1; count[o + j * NBox + src] == 0 && d < NBox; d++)
                        {
                            if (b - d >= 0 && count[o + j * NBox + b - d] > 0) src = b - d;
                            else if (b + d < NBox && count[o + j * NBox + b + d] > 0) src = b + d;
                        }
                        int c = count[o + j * NBox + src];
                        if (c > 0) rowFilled[j] = true;
                        int si = (o + j * NBox + src) * 3, di = (o + j * NBox + b) * 3;
                        for (int q = 0; q < 3; q++)
                            v[di + q] = HalfPrecision.Round((float)(sum[si + q] / Math.Max(c, 1)));
                    }
                }
                for (int j = 0; j < NT; j++)
                {
                    if (rowFilled[j]) continue;
                    int src = -1;
                    for (int d = 1; src < 0 && d < NT; d++)
                    {
                        if (j - d >= 0 && rowFilled[j - d]) src = j - d;
                        else if (j + d < NT && rowFilled[j + d]) src = j + d;
                    }
                    if (src < 0) continue;
                    Array.Copy(v, (o + src * NBox) * 3, v, (o + j * NBox) * 3, NBox * 3);
                }
                blockFilled[kb] = Array.Exists(rowFilled, x => x);
            }
            for (int kb = 0; kb < keyBins; kb++)
            {
                if (blockFilled[kb]) continue;
                int src = -1;
                for (int d = 1; src < 0 && d < keyBins; d++)
                {
                    if (kb - d >= 0 && blockFilled[kb - d]) src = kb - d;
                    else if (kb + d < keyBins && blockFilled[kb + d]) src = kb + d;
                }
                if (src >= 0) Array.Copy(v, src * block * 3, v, kb * block * 3, block * 3);
            }
            return v;
        }

        // GPU filter emulation (WaveletNoiseTile.Quantise; 0 = exact, the default).
        internal int WeightBits;
        internal bool WeightRound = true;

        // Texel-centre coordinate g in [0, n) units (clamped) of a value in [lo, hi].
        private void Axis(float x, float lo, float hi, int n, out int i0, out int i1, out float w)
        {
            float g = (x - lo) / (hi - lo) * n - 0.5f;
            g = Math.Max(0f, Math.Min(n - 1, g));
            i0 = (int)Math.Floor(g);
            i1 = Math.Min(i0 + 1, n - 1);
            w = ReDefinition.Atmospheres.FieldQuery.WaveletNoiseTile.Quantise(g - i0, WeightBits, WeightRound);
        }

        // The read at (N_box, t, slice): per slice a bilinear read with the slice's own N_box range, the two slices around `slice` mixed
        // linearly (the GPU: two bilinear fetches of a Texture2DArray).
        // FS5 1c: key in [0, 1] (CoverKeyOf), read linearly between the two key bins around it (bin centres (b + 0.5) / KeyBins; the GPU:
        // two more bilinear fetches); ignored when KeyBins is 1.
        internal void Lookup(float nBox, float th, float slice, out float c, out float er, out float er2, float key = 0.5f)
        {
            float l = Math.Max(0f, Math.Min(Slices - 1, slice));
            int k0 = (int)Math.Floor(l), k1 = Math.Min(k0 + 1, Slices - 1);
            float wk = l - k0;
            float g = Math.Max(0f, Math.Min(KeyBins - 1, key * KeyBins - 0.5f));
            int b0 = (int)Math.Floor(g), b1 = Math.Min(b0 + 1, KeyBins - 1);
            float wb = g - b0;   // shader arithmetic (two array slices), not the filter
            var a = new float[3];
            var b = new float[3];
            var a1 = new float[3];
            var bb1 = new float[3];
            Bilinear(k0, nBox, th, a, b0);
            Bilinear(k1, nBox, th, b, b0);
            if (b1 != b0 && wb > 0f)
            {
                Bilinear(k0, nBox, th, a1, b1);
                Bilinear(k1, nBox, th, bb1, b1);
                for (int q = 0; q < 3; q++)
                {
                    a[q] += wb * (a1[q] - a[q]);
                    b[q] += wb * (bb1[q] - b[q]);
                }
            }
            c = a[0] + wk * (b[0] - a[0]);
            er = a[1] + wk * (b[1] - a[1]);
            er2 = a[2] + wk * (b[2] - a[2]);
        }

        internal void Bilinear(int k, float nBox, float th, float[] acc, int keyBin = 0)
        {
            int x0, x1, y0, y1;
            float wx, wy;
            Axis(nBox, NbLo[k], NbHi[k], NBox, out x0, out x1, out wx);
            Axis(th, TMin, TMax, NT, out y0, out y1, out wy);
            acc[0] = acc[1] = acc[2] = 0f;
            float[] v = Values[k];
            int o = keyBin * NT * NBox;
            for (int dy = 0; dy < 2; dy++)
            for (int dx = 0; dx < 2; dx++)
            {
                float w = (dy == 0 ? 1f - wy : wy) * (dx == 0 ? 1f - wx : wx);
                int idx = (o + (dy == 0 ? y0 : y1) * NBox + (dx == 0 ? x0 : x1)) * 3;
                acc[0] += w * v[idx];
                acc[1] += w * v[idx + 1];
                acc[2] += w * v[idx + 2];
            }
        }

        // The largest A-part residual at a lod (linear between slices, as the GPU reads its constant array).
        internal float ResidualAt(float slice)
        {
            float l = Math.Max(0f, Math.Min(Slices - 1, slice));
            int k0 = (int)Math.Floor(l), k1 = Math.Min(k0 + 1, Slices - 1);
            return Math.Max(ResidualMaxA[k0], ResidualMaxA[k1]);
        }
    }
}
