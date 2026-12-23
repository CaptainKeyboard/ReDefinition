using System;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // The air of a body as numbers a renderer can take: the extinction coefficients and scale heights of its two species, and what the colour of the sky needs
    // besides. From Scatterer's atmosphere node of the body (FromScatterer, read by ScattererAirReader), so that a cloud has the optical depth of the air Scatterer
    // draws, or from the body's own data (From) where there is none.
    //
    // From scales the sea-level values of Earth's air (Hillaire, EGSR 2020) by the density of the body's air against Earth's: Rayleigh and the aerosol share are
    // both proportional to the number density of the gas, so a thinner or a denser atmosphere scales them. The composition of the gas is not read (a body whose
    // air is not nitrogen and oxygen scatters differently): [VERIFY] against a body with another air before it is shipped for one.
    //
    // The old clouds read it until 2026-12-23; nothing draws with it now. It stands here for the air of the next clouds.
    internal static class BodyAir
    {
        // The density of Earth's air at sea level in kg/m3 (the reference of the scaling), and the gas constant in J/(mol K).
        internal const double EarthDensity = 1.225, GasConstant = 8.314462618;
        // Earth's extinction per m at sea level, and the scale height of the aerosol over the gas's.
        internal static readonly Vector3 EarthRayleighPerM = new Vector3(5.802e-6f, 13.558e-6f, 33.1e-6f);
        internal const float EarthMiePerM = 4.44e-6f, MieToRayleighHeight = 1200f / 8000f;
        // Scatterer's default and the stock configs' sky exposure (configPoints.skyExposure), used for an air that has none; the Mie phase function's default
        // asymmetry (Hillaire's 0.8) and the ground's albedo when the air gives none (averageGroundReflectance of the stock configs).
        internal const float DefaultSkyExposure = 0.2f, DefaultMieG = 0.8f, DefaultGroundAlbedo = 0.1f;

        internal struct Air
        {
            public Vector3 RayleighPerM;
            public float MiePerM, RayleighHeightM, MieHeightM;
            public bool Valid;
            // True where the numbers are Scatterer's own (its atmosphere node), false for the Earth-scaled air of the body's data. The sun colour that Scatterer filters can only be
            // divided by the air that made it.
            public bool FromScatterer;
            // The numbers of Scatterer's node that the sky's colour needs besides the coefficients: the Mie phase function's asymmetry (m_mieG), the ground's albedo
            // (averageGroundReflectance) and the exposure of the sky (the node's configPoints, skyExposure, taken at the camera's height: SkyExposureAt). HasSky is false where they were
            // not read (the body's own air: the defaults apply).
            public float MieG, GroundAlbedo;
            public bool HasSky;
            public float[] SkyExposureAltitudesM, SkyExposures;

            // The sky exposure at a height above the sea (linear between the config points, the first or last outside them); the default where the node gave none.
            public float SkyExposureAt(double heightM)
            {
                if (SkyExposures == null || SkyExposures.Length == 0) return DefaultSkyExposure;
                if (SkyExposures.Length == 1 || heightM <= SkyExposureAltitudesM[0]) return SkyExposures[0];
                for (int i = 1; i < SkyExposures.Length; i++)
                {
                    if (heightM > SkyExposureAltitudesM[i]) continue;
                    float t = (float)((heightM - SkyExposureAltitudesM[i - 1]) / Math.Max(1e-6, SkyExposureAltitudesM[i] - SkyExposureAltitudesM[i - 1]));
                    return SkyExposures[i - 1] + (SkyExposures[i] - SkyExposures[i - 1]) * t;
                }
                return SkyExposures[SkyExposures.Length - 1];
            }
        }

        // The air of a body: the sea-level pressure in Pa, temperature in K and molar mass in kg/mol, and the pressure at a second height
        // (pressureAtHeightPa at heightM above the sea level) from which the scale height follows. Invalid where the data cannot describe an air.
        internal static Air From(double seaPressurePa, double seaTemperatureK, double molarMassKgMol, double pressureAtHeightPa, double heightM)
        {
            var a = new Air();
            if (!(seaPressurePa > 0.0) || !(seaTemperatureK > 0.0) || !(molarMassKgMol > 0.0)) return a;
            double density = seaPressurePa * molarMassKgMol / (GasConstant * seaTemperatureK);
            double scale = density / EarthDensity;
            double height = 0.0;
            if (heightM > 0.0 && pressureAtHeightPa > 0.0 && pressureAtHeightPa < seaPressurePa)
                height = heightM / Math.Log(seaPressurePa / pressureAtHeightPa);
            if (!(height > 1.0)) height = GasConstant * seaTemperatureK / (molarMassKgMol * 9.81);
            a.RayleighPerM = EarthRayleighPerM * (float)scale;
            a.MiePerM = EarthMiePerM * (float)scale;
            a.RayleighHeightM = (float)height;
            a.MieHeightM = (float)(height * MieToRayleighHeight);
            a.Valid = true;
            return a;
        }

        // The air of a body from Scatterer's atmosphere node: m_betaR is Rayleigh scattering per km (Rayleigh extinction equals it), BETA_MSca the
        // Mie scattering per km and Scatterer divides it by 0.9 for the extinction (SkyNode: betaMEx = BETA_MSca / 0.9; Bruneton and Neyret's value), HR and HM the
        // scale heights in km. The aerosol is one grey species, so the Mie extinction is the mean of the three channels. Ozone absorption (a thin layer
        // at 20 km, a few percent of the optical depth of a slant path through the lower air) is not part of the model. Invalid for non-finite or non-positive values.
        internal const float ScattererMieExtinctionDivisor = 0.9f;

        internal static Air FromScatterer(Vector3 betaRPerKm, Vector3 betaMScaPerKm, float rayleighHeightKm, float mieHeightKm)
        {
            var a = new Air();
            float mie = (betaMScaPerKm.x + betaMScaPerKm.y + betaMScaPerKm.z) / 3f;
            if (!Positive(betaRPerKm.x) || !Positive(betaRPerKm.y) || !Positive(betaRPerKm.z) || !Positive(mie) || !Positive(rayleighHeightKm) || !Positive(mieHeightKm)) return a;
            a.RayleighPerM = betaRPerKm / 1000f;
            a.MiePerM = mie / ScattererMieExtinctionDivisor / 1000f;
            a.RayleighHeightM = rayleighHeightKm * 1000f;
            a.MieHeightM = mieHeightKm * 1000f;
            a.Valid = true;
            a.FromScatterer = true;
            return a;
        }

        private static bool Positive(float v)
        {
            return v > 0f && !float.IsInfinity(v);
        }
    }
}
