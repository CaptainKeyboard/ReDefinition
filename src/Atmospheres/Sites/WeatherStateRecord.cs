using System;

namespace ReDefinition.Atmospheres.Sites
{
    // The ten WMO genera in P2-v4 6 I1's order (Ci Cc Cs Ac As Ns Sc St Cu Cb).
    internal enum Genus
    {
        Ci = 0,
        Cc = 1,
        Cs = 2,
        Ac = 3,
        As = 4,
        Ns = 5,
        Sc = 6,
        St = 7,
        Cu = 8,
        Cb = 9,
    }

    // Where a weather-state record comes from. Only Generator records may feed an acceptance cell, a T1/T0 verdict or M2 (S0-PLAN section 3
    // PAINTED FIELD; P9 3.9 (b)). Fail-closed: the default value 0 is Unknown, which RequireGenerator rejects like a stub.
    internal enum WeatherStateSource
    {
        Unknown = 0,
        Generator = 1,
        PaintedStub = 2,
    }

    // One genus of an I1 texel (P2-v4 6 I1 "per genus: amount UNorm8, base Half, top Half, tau_E log UNorm8"), unquantised.
    internal struct GenusRecord
    {
        // Projected cover of the genus [0, 1].
        internal float Amount;
        // Base and top, body metres above sea level (the effective column; h_eff is the texel's own field).
        internal float BaseM;
        internal float TopM;
        // Vertical in-cloud optical depth at 550 nm over [base, top], reference-equivalent (cloud material; F1's rule E-a gives the body
        // extinction tau_E / depth_ref x s_v, D9-TEXT).
        internal float TauE;

        internal float DepthM { get { return TopM - BaseM; } }
    }

    // The I1 texel fields the S0 thin path reads (P2-v4 6 I1 grid-L0 record, the subset P03-P07 use): the ten genus records, total projected
    // cover by the shared overlap rule, h_eff, boundary-layer depth. Fields of the full record that nothing in the thin path reads (winds,
    // w, T, RH, precipitation, regime scalars) are not carried here; P17 owns the full layout.
    internal sealed class WeatherTexel
    {
        internal const int GenusCount = 10;

        internal readonly GenusRecord[] Genera = new GenusRecord[GenusCount];
        internal float TotalCover;
        internal float HEffM;
        internal float BoundaryLayerDepthM;
        internal readonly WeatherStateSource Source;

        internal WeatherTexel(WeatherStateSource source)
        {
            Source = source;
        }

        internal GenusRecord this[Genus g]
        {
            get { return Genera[(int)g]; }
            set { Genera[(int)g] = value; }
        }

        internal bool IsStub { get { return Source == WeatherStateSource.PaintedStub; } }

        // Throws unless the record is the generator's (a painted stub or an unlabelled record) when it is about to feed an acceptance cell, a
        // T1/T0 verdict or M2 (S0-PLAN section 3 PAINTED FIELD).
        internal void RequireGenerator(string use)
        {
            if (Source != WeatherStateSource.Generator)
                throw new InvalidOperationException("weather-state record of source " + Source + " (stub I1 = painted, P03 scaffolding) may not be " +
                                                    "used for " + use + "; acceptance, T1/T0 verdicts and M2 run on the generator's I1 " +
                                                    "(S0-PLAN section 3).");
        }
    }

    // A view of the weather state in a local east/north frame (metres): the stub painter now, the generator's I1 later (P17/P20).
    internal interface IWeatherStateView
    {
        WeatherTexel At(double xEastM, double yNorthM);
    }
}
