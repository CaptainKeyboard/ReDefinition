using System;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Atmospheres.FieldQuery
{
    // How a genus' object part is made (one code path for all genera, the kind and the numbers differ; "no code for one cloud kind only"):
    // Sheet = the layer's vertical box fraction between base and top, horizontal cover from the texture's excursion set at the I1 amount;
    // Sites = P03's site kernels (cover by activation only, P3-v4 2.4 ONE COVER MECHANISM), the texture fills the sites at Fill.
    internal enum GenusKind
    {
        None = 0,
        Sheet = 1,
        Sites = 2,
    }

    // The per-genus texture parameters of variant (i) (the "type parameters" of P3-v4 5 I6) and the genus' threshold law: the knee width
    // w_e (in units of the genus texture's spread, which is 1 by its amplitudes), the eight octave amplitudes, the fill (sites only) and a cap
    // on the sheet's L_par. Values are own values for S0 (P3-v4 2.9: re-run when F1 freezes the scales).
    internal sealed class GenusTexture
    {
        internal const int QuantileSteps = 64;

        internal readonly Genus Genus;
        internal readonly GenusKind Kind;
        internal readonly float KneeWidth;
        internal readonly float[] Amplitudes;
        internal readonly float Fill;
        internal readonly float LParCapM;
        // Q[i] = the (i / QuantileSteps)-quantile of the full-resolution genus texture (lod 0): t(f) = Q(1 - f).
        internal readonly float[] Quantiles;

        private GenusTexture(Genus genus, GenusKind kind, float kneeWidth, float[] amplitudes, float fill, float lParCapM, float[] quantiles)
        {
            Genus = genus;
            Kind = kind;
            KneeWidth = kneeWidth;
            Amplitudes = amplitudes;
            Fill = fill;
            LParCapM = lParCapM;
            Quantiles = quantiles;
        }

        // The S0 genera (own values): Sc layer as a sheet with knee width 1 (texture spread), L_par cap 200 m; Cu as sites filled to 1 (the texture
        // varies the in-cloud density; the edge shift of P3-v4 2.3 N1 needs the site kernel's edge input, WP4), knee width 1. Both on the
        // reference spectrum.
        internal static GenusTexture Make(Genus genus, GenusKind kind, TextureOctaves octaves, float kneeWidth, float fill, float lParCapM,
            int quantileSamples, uint seed)
        {
            float[] a = (float[])octaves.ReferenceAmplitudes.Clone();
            var v = new float[quantileSamples];
            var s = new float[WaveletNoiseTile.Channels];
            for (int n = 0; n < quantileSamples; n++)
            {
                float x = Uniform(seed, (uint)(3 * n)), y = Uniform(seed, (uint)(3 * n + 1)), z = Uniform(seed, (uint)(3 * n + 2));
                double sum = 0.0;
                octaves.Coarse.Sample(x, y, z, 0f, s);
                for (int c = 0; c < WaveletNoiseTile.Channels; c++)
                    sum += a[c] * (s[c] * octaves.Coarse.Scale[c] + octaves.Coarse.Bias[c]);
                octaves.Fine.Sample(x * TextureOctaves.FineRatio, y * TextureOctaves.FineRatio, z * TextureOctaves.FineRatio, 0f, s);
                for (int c = 0; c < WaveletNoiseTile.Channels; c++)
                    sum += a[c + 4] * (s[c] * octaves.Fine.Scale[c] + octaves.Fine.Bias[c]);
                v[n] = (float)sum;
            }
            Array.Sort(v);
            var q = new float[QuantileSteps + 1];
            for (int i = 0; i <= QuantileSteps; i++)
            {
                int k = (int)Math.Round((double)i / QuantileSteps * (quantileSamples - 1));
                q[i] = v[k];
            }
            return new GenusTexture(genus, kind, kneeWidth, a, fill, lParCapM, q);
        }

        // Threshold for a texture cover f (linear between the quantile nodes): the excursion set {N > t} covers f of the area at lod 0.
        internal float Threshold(float f)
        {
            float p = 1f - (f < 0f ? 0f : (f > 1f ? 1f : f));
            float x = p * QuantileSteps;
            int i = Math.Min((int)x, QuantileSteps - 1);
            float w = x - i;
            return Quantiles[i] + w * (Quantiles[i + 1] - Quantiles[i]);
        }

        // The texture cover a texel asks for: the amount for a sheet, the fill for sites (their cover is the activation's).
        internal float TextureCover(float amount)
        {
            return Kind == GenusKind.Sites ? Fill : amount;
        }

        private static float Uniform(uint seed, uint i)
        {
            uint x = seed * 0x9e3779b9u ^ (i * 0x85ebca6bu + 0x165667b1u);
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return (x >> 8) / 16777216f;
        }
    }
}
