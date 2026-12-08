using System;

namespace ReDefinition.Atmospheres.FieldQuery
{
    // The texture N_tex of variant (i) (P3-v4 2.1 A3/A4, 3 "texture (2 tiles x 2 phases = 4)"): two wavelet tiles of four octaves each, the
    // coarse tile with period CoarsePeriodM, the fine tile with period CoarsePeriodM / FineRatio, so the eight octave bands are contiguous
    // (wavelength about 2^(c+2) cells: fine 4 .. 32 cells of CoarsePeriodM / (FineRatio Size), coarse 4 .. 32 cells of CoarsePeriodM / Size).
    // A genus weighs the eight channels with its own amplitudes (GenusTexture); the tiles and their fetches are shared by the genera of a
    // sample (own choice: one texture frame per sample; P3-v4 2.4 "N_tex in the site's local frame for single clouds" is not done in S0 - a
    // per-site frame would cost one fetch per site).
    internal sealed class TextureOctaves
    {
        internal const int FineRatio = 16;
        internal const int Octaves = 2 * WaveletNoiseTile.Channels;

        internal readonly WaveletNoiseTile Coarse;
        internal readonly WaveletNoiseTile Fine;
        internal readonly float CoarsePeriodM;
        // Amplitudes of the reference spectrum (the residual distribution of the knee table is taken on it): [0..3] coarse, [4..7] fine.
        internal readonly float[] ReferenceAmplitudes;

        internal TextureOctaves(WaveletNoiseTile coarse, WaveletNoiseTile fine, float coarsePeriodM, float[] referenceAmplitudes)
        {
            Coarse = coarse;
            Fine = fine;
            CoarsePeriodM = coarsePeriodM;
            ReferenceAmplitudes = referenceAmplitudes;
        }

        internal float FinePeriodM { get { return CoarsePeriodM / FineRatio; } }

        internal float CoarseCellM { get { return CoarsePeriodM / Coarse.Size; } }

        internal float FineCellM { get { return FinePeriodM / Fine.Size; } }

        // Octave wavelength [m] of channel index o (0..3 coarse, 4..7 fine): 2^(c+2) cells.
        internal float WavelengthM(int o)
        {
            return o < WaveletNoiseTile.Channels ? CoarseCellM * (4 << o) : FineCellM * (4 << (o - WaveletNoiseTile.Channels));
        }

        // Amplitudes a_o proportional to wavelength^(1/3) (power per octave ~ k^(-2/3), the -5/3 spectrum of Cahalan and Snider 1989 that
        // P3-v4 T4 tests), normalised to unit total variance (own choice).
        internal static float[] SpectrumAmplitudes(TextureOctaves t)
        {
            var a = new float[Octaves];
            double sum = 0.0;
            for (int o = 0; o < Octaves; o++)
            {
                a[o] = (float)Math.Pow(t.WavelengthM(o), 1.0 / 3.0);
                sum += a[o] * a[o];
            }
            for (int o = 0; o < Octaves; o++)
                a[o] = (float)(a[o] / Math.Sqrt(sum));
            return a;
        }

        internal static TextureOctaves Build(int tileSize, float coarsePeriodM, uint seed)
        {
            var coarse = WaveletNoiseTile.Build(tileSize, seed * 2u + 1u);
            var fine = WaveletNoiseTile.Build(tileSize, seed * 2u + 2u);
            var t = new TextureOctaves(coarse, fine, coarsePeriodM, null);
            return new TextureOctaves(coarse, fine, coarsePeriodM, SpectrumAmplitudes(t));
        }

        // Footprint lods of the two tiles: log2(w / cell), clamped to the chains (n_k < 1/4 octaves stay evaluated at lod 0; A4).
        internal void Lods(float w, out float lodCoarse, out float lodFine)
        {
            lodCoarse = Clamp((float)(Math.Log(Math.Max(w, 1e-6f) / CoarseCellM) / Math.Log(2.0)), Coarse.Levels - 1);
            lodFine = Clamp((float)(Math.Log(Math.Max(w, 1e-6f) / FineCellM) / Math.Log(2.0)), Fine.Levels - 1);
        }

        private static float Clamp(float x, float hi)
        {
            return x < 0f ? 0f : (x > hi ? hi : x);
        }

        // Residual variance of a texture with amplitudes a after the box at the given lods: sum a_o^2 (V_o(0) - V_o(lod)).
        internal float ResidualVariance(float[] a, float lodCoarse, float lodFine)
        {
            float v = 0f;
            for (int c = 0; c < WaveletNoiseTile.Channels; c++)
            {
                v += a[c] * a[c] * (Coarse.MipVariance[c][0] - Coarse.VarianceAt(c, lodCoarse));
                v += a[c + 4] * a[c + 4] * (Fine.MipVariance[c][0] - Fine.VarianceAt(c, lodFine));
            }
            return Math.Max(v, 0f);
        }

        // The reference texture at tile coordinates (u, v, w) of the coarse tile (fine coordinates x FineRatio), one phase, at the lods.
        internal double Value(float u, float v, float w, float lodCoarse, float lodFine)
        {
            var s = new float[WaveletNoiseTile.Channels];
            double sum = 0.0;
            Coarse.Sample(u, v, w, lodCoarse, s);
            for (int c = 0; c < WaveletNoiseTile.Channels; c++)
                sum += ReferenceAmplitudes[c] * (s[c] * Coarse.Scale[c] + Coarse.Bias[c] - Coarse.MeanOffsetAt(c, lodCoarse));
            Fine.Sample(u * FineRatio, v * FineRatio, w * FineRatio, lodFine, s);
            for (int c = 0; c < WaveletNoiseTile.Channels; c++)
                sum += ReferenceAmplitudes[c + 4] * (s[c] * Fine.Scale[c] + Fine.Bias[c] - Fine.MeanOffsetAt(c, lodFine));
            return sum;
        }
    }
}
