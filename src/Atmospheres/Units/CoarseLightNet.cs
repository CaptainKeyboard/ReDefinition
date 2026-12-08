using System;
using System.IO;

namespace ReDefinition.Atmospheres
{
    // ONE OF THE TWO COARSE LIGHT NETWORKS (AKTUELLER-PLAN B4.4; PRUEFPROTOKOLL 784): 25 coarse inputs (CoarseLight.Features) -> H -> H -> 1
    // (ReLU, ReLU, linear); the output is the log of the factor on the coarse twin's own source. "Mid" serves cells of 160 and 640 m, "Far"
    // cells of 2560 m. Read from coarse_mid.bin / coarse_far.bin (coarse_export.py: int32 inputs, hidden; float32 W0 (inputs x hidden,
    // row-major), B0, W1, B1, W2, B2, Mx, Sx).
    internal sealed class CoarseLightNet
    {
        internal int Inputs, Hidden;
        internal float[] W0, B0, W1, B1, W2, B2, Mx, Sx;

        internal static CoarseLightNet Load(string path)
        {
            using (var r = new BinaryReader(File.OpenRead(path)))
            {
                var n = new CoarseLightNet { Inputs = r.ReadInt32(), Hidden = r.ReadInt32() };
                Func<int, float[]> read = c => { var a = new float[c]; for (int i = 0; i < c; i++) a[i] = r.ReadSingle(); return a; };
                n.W0 = read(n.Inputs * n.Hidden); n.B0 = read(n.Hidden); n.W1 = read(n.Hidden * n.Hidden); n.B1 = read(n.Hidden);
                n.W2 = read(n.Hidden); n.B2 = read(1); n.Mx = read(n.Inputs); n.Sx = read(n.Inputs);
                return n;
            }
        }

        // The log factor for the inputs of one cell (x[offset .. offset + Inputs)).
        internal double LogFactor(float[] x, int offset, double[] h1, double[] h2)
        {
            for (int j = 0; j < Hidden; j++) h1[j] = B0[j];
            for (int i = 0; i < Inputs; i++)
            {
                double v = (x[offset + i] - (double)Mx[i]) / Sx[i];
                for (int j = 0; j < Hidden; j++) h1[j] += v * W0[i * Hidden + j];
            }
            for (int j = 0; j < Hidden; j++) { h1[j] = Math.Max(h1[j], 0.0); h2[j] = B1[j]; }
            for (int i = 0; i < Hidden; i++) for (int j = 0; j < Hidden; j++) h2[j] += h1[i] * W1[i * Hidden + j];
            double y = B2[0];
            for (int i = 0; i < Hidden; i++) y += Math.Max(h2[i], 0.0) * W2[i];
            return y;
        }
    }
}
