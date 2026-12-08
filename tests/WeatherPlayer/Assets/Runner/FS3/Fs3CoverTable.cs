using System;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.FieldQuery;

namespace ReDefinition.WeatherPlayer.Fs3
{
    // FROZEN FS3 COPY (player-only, for the reproducible scene fs3-field): src/Atmospheres/DensityField/CoverTable.cs as of the FS3 run
    // (run 2, player build 2026-12-05 19:28, run 19:31-19:48), recovered from the session's edit history; changed: the
    // namespace and the qualified Quantise call. FS4 gave tile A the far-look lod bias too; the product code is the src file.
    //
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
    // Layout (RGBAHalf Texture2DArray, x = N_box / sigma_box(lod) over the SLICE'S OWN range [NbLo k, NbHi k], y = t over [TMin, TMax], slice = type x
    // Slices + k; bilinear, clamped; values at texel centres): the GPU reads the two slices around the footprint with one bilinear fetch
    // each and mixes them linearly; the twin does the same.
    internal sealed class CoverTable
    {
        // Slice k <-> footprint w = texel_B 2^k: lod B = min(k, 7), lod A = max(0, k - 4) (texel ratio 16); k = 0 is the fully resolved
        // field, k = 11 the coarsest A level the stub's views reach (w ~1.5 km).
        internal const int NBox = 64, NT = 64, Slices = 12;

        internal static float SliceOf(float lodB)
        {
            return Math.Max(0f, Math.Min(Slices - 1, lodB));
        }

        internal static void LodsOf(int k, int levelsB, out float lodA, out float lodB)
        {
            lodB = Math.Min(k, levelsB - 1);
            lodA = Math.Max(0, k - 4);
        }
        internal const int SamplesPerSlice = 131072;
        // Margin added to the largest measured residual of the A part (the clear-distance bound; sampling cannot see the true maximum).
        internal const float ResidualMargin = 0.1f;

        // Per slice the N_box range of its bins; one t range for all.
        internal readonly float[] NbLo, NbHi;
        internal readonly float TMin, TMax;
        // [slice][(t * NBox + nb) * 3 + {c, ER, ER2}]
        internal readonly float[][] Values;
        // Largest N_A(lod 0) - N_A(lod k) per slice, plus ResidualMargin (clear-distance bound).
        internal readonly float[] ResidualMaxA;

        private CoverTable(float[] nbLo, float[] nbHi, float tMin, float tMax, float[][] values, float[] resMax)
        {
            NbLo = nbLo;
            NbHi = nbHi;
            TMin = tMin;
            TMax = tMax;
            Values = values;
            ResidualMaxA = resMax;
        }

        internal static CoverTable Build(DensityFieldSlice f, FieldType t, uint seed)
        {
            var amp = new float[FieldType.Channels];
            for (int o = 0; o < FieldType.Channels; o++)
                amp[o] = t.Amplitude(o, 0.5f);
            int n = SamplesPerSlice;
            var full = new float[n];
            var fullA = new float[n];
            var u = new float[3 * n];
            for (int i = 0; i < n; i++)
            {
                // world positions over the heap texture's period (x, y) and tile A's period (z), metres
                u[3 * i] = CellularNoise.Hash(seed, i, 0, 0, 1u) * f.SampleDomainM;
                u[3 * i + 1] = CellularNoise.Hash(seed, i, 0, 0, 2u) * f.SampleDomainM;
                u[3 * i + 2] = CellularNoise.Hash(seed, i, 0, 0, 3u) * DensityFieldSlice.PeriodAM;
                full[i] = f.N(amp, u[3 * i], u[3 * i + 1], u[3 * i + 2], 0f, 0f, 0f, out fullA[i]);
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
                // FS3: the heap lod of the slice's footprint carries the far-look bias as in Sample
                float wk = f.TexelBM * (float)Math.Pow(2.0, k);
                float lodH = Math.Min(DensityFieldSlice.HeapTopLod, lodA + DensityFieldSlice.HeapLodBias(wk));
                float rm = 0f;
                for (int i = 0; i < n; i++)
                {
                    float boxA;
                    box[i] = f.N(amp, u[3 * i], u[3 * i + 1], u[3 * i + 2], lodH, lodA, lodB, out boxA);
                    rm = Math.Max(rm, fullA[i] - boxA);
                }
                // STANDARDISED box value x = N_box / sigma_box(lod) (sigma_box from the tiles' sampled mip variances): slices at different
                // lods are then read at comparable x, so mixing two slices at a fractional lod stays consistent (with raw N_box, a lod-5.4
                // value read in the lod-6 slice fell outside its narrower spread: Cu 7-13 % low at w 64-512 m, FS1 phase 1)
                float sk = f.BoxSigma(amp, lodH, lodA, lodB);
                for (int i = 0; i < n; i++)
                    box[i] /= sk;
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
                var sum = new double[NBox * NT * 3];
                var count = new int[NBox];
                for (int i = 0; i < n; i++)
                    count[bin[i]]++;
                for (int j = 0; j < NT; j++)
                {
                    float tj = tMin + (j + 0.5f) / NT * (tMax - tMin);
                    for (int i = 0; i < n; i++)
                    {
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
                var v = new float[NBox * NT * 3];
                for (int j = 0; j < NT; j++)
                {
                    for (int b = 0; b < NBox; b++)
                    {
                        // an empty bin takes the nearest filled bin's values
                        int src = b;
                        for (int d = 1; count[src] == 0 && d < NBox; d++)
                        {
                            if (b - d >= 0 && count[b - d] > 0) src = b - d;
                            else if (b + d < NBox && count[b + d] > 0) src = b + d;
                        }
                        int si = (j * NBox + src) * 3, di = (j * NBox + b) * 3;
                        double cn = Math.Max(count[src], 1);
                        for (int q = 0; q < 3; q++)
                            v[di + q] = HalfPrecision.Round((float)(sum[si + q] / cn));
                    }
                }
                values[k] = v;
            }
            return new CoverTable(nbLo, nbHi, tMin, tMax, values, resMax);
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
            w = WaveletNoiseTile.Quantise(g - i0, WeightBits, WeightRound);
        }

        // The read at (N_box, t, slice): per slice a bilinear read with the slice's own N_box range, the two slices around `slice` mixed
        // linearly (the GPU: two bilinear fetches of a Texture2DArray).
        internal void Lookup(float nBox, float th, float slice, out float c, out float er, out float er2)
        {
            float l = Math.Max(0f, Math.Min(Slices - 1, slice));
            int k0 = (int)Math.Floor(l), k1 = Math.Min(k0 + 1, Slices - 1);
            float wk = l - k0;
            var a = new float[3];
            var b = new float[3];
            Bilinear(k0, nBox, th, a);
            Bilinear(k1, nBox, th, b);
            c = a[0] + wk * (b[0] - a[0]);
            er = a[1] + wk * (b[1] - a[1]);
            er2 = a[2] + wk * (b[2] - a[2]);
        }

        internal void Bilinear(int k, float nBox, float th, float[] acc)
        {
            int x0, x1, y0, y1;
            float wx, wy;
            Axis(nBox, NbLo[k], NbHi[k], NBox, out x0, out x1, out wx);
            Axis(th, TMin, TMax, NT, out y0, out y1, out wy);
            acc[0] = acc[1] = acc[2] = 0f;
            float[] v = Values[k];
            for (int dy = 0; dy < 2; dy++)
            for (int dx = 0; dx < 2; dx++)
            {
                float w = (dy == 0 ? 1f - wy : wy) * (dx == 0 ? 1f - wx : wx);
                int idx = ((dy == 0 ? y0 : y1) * NBox + (dx == 0 ? x0 : x1)) * 3;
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
