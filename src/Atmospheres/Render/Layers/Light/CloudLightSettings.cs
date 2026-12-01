using System;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // A moon or a planet's shine as a light of the cloud pass: the direction towards it and its colour times intensity in the units of the
    // sun colour. A light with a zero colour is skipped by the shader (the caller zeroes a light that is below the horizon).
    internal struct CloudLight
    {
        public Vector3 Towards;
        public Color Colour;
    }

    // A lightning bolt as a point light of the clouds (the hook of P37, used by the lightning package T07): position in the planet frame,
    // the range in m at which the light has fallen to half, colour times intensity.
    internal struct CloudBolt
    {
        public Vector3 Position;
        public float RangeM;
        public Color Colour;
    }

    // The numbers of the cloud light (package T03): the phase, the octaves of the multiple scattering, the powder, the ambient, the light
    // march, the extra lights and the light cache switch. Plain data the caller keeps and rewrites; Upload writes it into the layer pass's
    // material (called from LayerRenderer.Apply). Defaults are the fitted values of the parity run (tools/weather_metrics/light.py).
    internal sealed class CloudLightSettings
    {
        internal const int MaxLights = 2, MaxBolts = 4;

        // The single-scattering albedo. The phase function is the droplets' (CloudLightMath.Droplets, WOLKEN-KONZEPT F7a; until 2026-11-29 a dual-lobe HG here).
        internal const float DefaultAlbedo = 0.999f;
        public float Albedo = DefaultAlbedo;
        // THE LAW of the sun's, the sky's and the ground's light (master plan 47.1; CloudLightMath.Light, SkyShares) has no number here: its medium is the droplets'
        // (CloudLightMath.Droplets). Until 2026-11-28 the model was octaves, a diffusion term, a cell diffusion and a powder factor, fitted to a
        // reference that stopped at scattering order 128: a thin cloud came out 4 to 9 times too bright, a thick top too dark.
        // Its three settings rows (Cloud Scattering Octaves, Cloud Powder Effect, Cloud Diffusion Decay) went with it (owner 2026-11-28).
        // The sky's and the ground's light reach the cloud as they are: no floor, no desaturation of the sky's hue, no per-layer factor (WOLKEN-KONZEPT F7,
        // 2026-11-29: a cloud has no light of its own; until then a floor of 5 % of the sun's isotropic share, a tint of 0.7 and the cfg key lightAmbient).
        // (The Cheap kind's sky gain 0.25, its phase's isotropic share and plateau went in WOLKEN-KONZEPT F7c: its sheet takes the law and the layer's medium.)
        // Per layer (the shader's _LightM): w the width in m of the layer's clouds where a sample has no body of its own (cfg key lightCellWidth: the law's optical
        // half width; 0: endless, a deck). x, y, z unused.
        public readonly Vector4[] LayerM = new Vector4[CloudLayerDef.MaxLayers];
        // How the column above a sample is found: false (default) from the type's profile and the cloud's body, with no taps; true: UpSteps taps
        // straight up (kept as a switch for the cost table; 0.9 to 2.4 ms more at 1707 x 960).
        public bool AmbientOcclusionTaps;
        // The sun's colour through the air (FX-T03): extinction per channel along the zenith path at sea level (Rayleigh scattering of the red, green and
        // blue band plus a grey aerosol share) and the scale height in m; a zero height uses the frame's sun colour unchanged (the caller that already
        // supplies a reddened colour, e.g. from Scatterer, sets it to zero).
        public Vector3 SunAirTau = new Vector3(0.0764f, 0.138f, 0.295f);
        public float SunAirHeightM = 8000f;
        // The second component of the sun's air (E40): the grey aerosol's extinction along the zenith path at sea level and its scale height in m (_LightV.zw).
        // Zero: the air is the first component alone (the lumped SunAirTau of the no-Scatterer default).
        public float SunAirMieTau;
        public float SunAirMieHeightM = 1000f;

        // The two components from a body's air: tau = extinction per m times the scale height (the vertical optical depth above sea level).
        internal void UseAir(Vector3 rayleighPerM, float rayleighHeightM, float miePerM, float mieHeightM)
        {
            SunAirTau = rayleighPerM * rayleighHeightM;
            SunAirHeightM = rayleighHeightM;
            SunAirMieTau = miePerM * mieHeightM;
            SunAirMieHeightM = mieHeightM;
        }
        // The frame's sun colour is the sun's colour at the zenith above the point; only the air path beyond the zenith reddens it (see CloudLightMath.SunAir).
        // False: the cloud gets the sun through the whole air above it, which is what the game runs since E40 (the setting cloudSunWhiteBalance is off by default and
        // OwnCloudOptions.Apply writes it); this struct's own default stays true for the player's fixtures (the jobs of the harness are fitted with it).
        public bool SunAirWhiteBalance = true;
        // The light march: taps towards the sun (0: the frame's SunSteps), the growth of the step from tap to tap, taps for each extra light and for the ambient's tap straight up.
        public int SunStepsOverride;
        public float TapRatio = 2f;
        public int MoonSteps = 2, UpSteps = 2;
        // With AmbientOcclusionTaps (package T05): 0 the taps march at every lit sample, 1 the optical depth of the last march of the span is
        // reused with the sun march's reuse, 2 it is reused and moved by what the ray has crossed since (look against the per-sample taps: mean
        // tone-mapped difference at most 0.0091 with the step growth, 0.0071 alone, on the six views of the table).
        public int UpReuse;
        // Per layer: the layer is ice (cfg key ice; the shader's _LightL.x: its sheet takes CloudLightMath.Ice).
        public readonly bool[] LayerIce = new bool[CloudLayerDef.MaxLayers];
        // The extra lights and the lightning bolts.
        public readonly CloudLight[] Lights = new CloudLight[MaxLights];
        public readonly CloudBolt[] Bolts = new CloudBolt[MaxBolts];
        public int BoltCount;
        // The light cache (prototype B): the atlas to read and the steps its fill uses; null or Cache.Enabled false: per-sample marches.
        public LightCache Cache;
        public int CacheFillSteps = 24;
        // The test cell of the parity harness: centre in the planet frame, horizontal and vertical radius, extinction (radius 0: off).
        public Vector3 CellCentre;
        public float CellRadiusM, CellVerticalM, CellSigma, CellEdge = 0.35f;
        public bool CellFlatBase = true;

        // The shader property ids, read on the first upload (a static field here would need Unity's native code when the settings are only built).
        private static class Ids
        {
            internal static readonly int LightP = Shader.PropertyToID("_LightP"),
                LightR = Shader.PropertyToID("_LightR"), LightS = Shader.PropertyToID("_LightS"), LightT = Shader.PropertyToID("_LightT"),
                LightL = Shader.PropertyToID("_LightL"), MoonDir = Shader.PropertyToID("_MoonDir"), MoonCol = Shader.PropertyToID("_MoonCol"),
                BoltPos = Shader.PropertyToID("_BoltPos"), BoltCol = Shader.PropertyToID("_BoltCol"), CellA = Shader.PropertyToID("_CellA"),
                CellB = Shader.PropertyToID("_CellB"), LightU = Shader.PropertyToID("_LightU"), SunAir = Shader.PropertyToID("_SunAir"), LightV = Shader.PropertyToID("_LightV"), LightM = Shader.PropertyToID("_LightM"), PhaseP = Shader.PropertyToID("_PhaseP"), PhaseD = Shader.PropertyToID("_PhaseD"), PhaseI = Shader.PropertyToID("_PhaseI");
        }

        private readonly Vector4[] layerM = new Vector4[CloudLayerDef.MaxLayers];
        private readonly Vector4[] layerL = new Vector4[CloudLayerDef.MaxLayers], moonDir = new Vector4[MaxLights], moonCol = new Vector4[MaxLights],
            boltPos = new Vector4[MaxBolts], boltCol = new Vector4[MaxBolts];

        // The quality levels of the light march (0 low, 1 medium, 2 high): taps towards the sun and octaves. High's 8 taps are the owner's look of 2026-11-19 (e40puff
        // k4_stride, 8 taps over the 12 km march), the setting's default on every tier; Medium and Low take fewer of the same growing taps (2026-11-23: the setting acts again).
        internal const int SunTapsLow = 4, SunTapsMedium = 6, SunTapsHigh = 8;

        internal static CloudLightSettings ForQuality(int level)
        {
            var s = new CloudLightSettings();
            switch (level)
            {
                case 0: s.SunStepsOverride = SunTapsLow; s.MoonSteps = 1; s.UpSteps = 1; break;
                case 1: s.SunStepsOverride = SunTapsMedium; break;
                default: s.SunStepsOverride = SunTapsHigh; s.MoonSteps = 3; break;
            }
            return s;
        }

        // The droplets' phase (_PhaseP: the diffraction peak's g, the Draine lobe's g, the peak's weight 1 - w_D, the albedo; _PhaseD: the Draine lobe's alpha, its
        // normalisation, the diffuse depth scale K) and the law's medium (_LightP: Gs, gamma, the peak's share F and 1 / (1 - F)): CloudLightMath.Droplets, the one place.
        internal static void UploadMedium(Material m, float albedo)
        {
            CloudLightMath.LightMedium medium = CloudLightMath.Droplets;
            m.SetVector(Ids.PhaseP, new Vector4((float)medium.HgG, (float)medium.DraineG, (float)(1.0 - medium.DraineW), albedo));
            m.SetVector(Ids.PhaseD, new Vector4((float)medium.DraineAlpha, (float)(1.0 / (1.0 + medium.DraineAlpha * (1.0 + 2.0 * medium.DraineG * medium.DraineG) / 3.0)),
                                                (float)medium.K, 0f));
            m.SetVector(Ids.LightP, new Vector4((float)medium.Gs, (float)medium.Gamma, (float)medium.F, (float)(1.0 / (1.0 - medium.F))));
            // The ice (_PhaseI: g, Gs, gamma, K; CloudLightMath.Ice, WOLKEN-KONZEPT F7c) for the layers whose cfg key ice is set.
            CloudLightMath.LightMedium ice = CloudLightMath.Ice;
            m.SetVector(Ids.PhaseI, new Vector4((float)ice.HgG, (float)ice.Gs, (float)ice.Gamma, (float)ice.K));
        }

        // Writes the numbers into the material.
        internal void Upload(Material m)
        {
            UploadMedium(m, Albedo);
            m.SetVector(Ids.LightR, new Vector4(0f, Mathf.Max(TapRatio, 1f), 0f, 0f));
            bool cache = Cache != null && Cache.Enabled;
            m.SetVector(Ids.LightS, new Vector4(Mathf.Clamp(MoonSteps, 1, 8), Mathf.Clamp(UpSteps, 1, 8), 0f, cache ? 1f : 0f));
            // The up term's mode: 0 the local density (no taps), 1 taps at every lit sample, 2 taps reused with the sun march, 3 reused and moved by the ray's progress.
            float upMode = AmbientOcclusionTaps ? 1f + Mathf.Clamp(UpReuse, 0, 2) : 0f;
            m.SetVector(Ids.LightT, new Vector4(Mathf.Clamp(BoltCount, 0, MaxBolts), Mathf.Clamp(SunStepsOverride, 0, 64), Mathf.Clamp(CacheFillSteps, 1, 64), upMode));
            m.SetVector(Ids.SunAir, new Vector4(SunAirTau.x, SunAirTau.y, SunAirTau.z, Mathf.Max(SunAirHeightM, 0f)));
            // x (a test, PRUEFPROTOKOLL 460): 1 takes every sample as a single body (no deck from the map's share)
            // x was cloud.light.deckOff's test switch (the light's deck by the cover share), gone with the item 3.2 port (12-01): the light reads the local column
            m.SetVector(Ids.LightU, new Vector4(0f, 0f, 0f, SunAirWhiteBalance ? 1f : 0f));
            m.SetVector(Ids.LightV, new Vector4(0f, 0f, Mathf.Max(SunAirMieTau, 0f), Mathf.Max(SunAirMieHeightM, 1f)));
            for (int i = 0; i < layerM.Length; i++)
            {
                Vector4 k = i < LayerM.Length ? LayerM[i] : Vector4.zero;
                layerM[i] = new Vector4(Mathf.Max(k.x, 0f), Mathf.Max(k.y, 0f), Mathf.Max(k.z, 0f), Mathf.Max(k.w, 0f));
            }
            m.SetVectorArray(Ids.LightM, layerM);
            for (int i = 0; i < layerL.Length; i++)
            {
                layerL[i] = new Vector4(i < LayerIce.Length && LayerIce[i] ? 1f : 0f, 0f, 0f, 0f);
            }
            m.SetVectorArray(Ids.LightL, layerL);
            for (int i = 0; i < MaxLights; i++)
            {
                moonDir[i] = new Vector4(Lights[i].Towards.x, Lights[i].Towards.y, Lights[i].Towards.z, 0f);
                moonCol[i] = new Vector4(Lights[i].Colour.r, Lights[i].Colour.g, Lights[i].Colour.b, 0f);
            }
            m.SetVectorArray(Ids.MoonDir, moonDir);
            m.SetVectorArray(Ids.MoonCol, moonCol);
            for (int i = 0; i < MaxBolts; i++)
            {
                boltPos[i] = new Vector4(Bolts[i].Position.x, Bolts[i].Position.y, Bolts[i].Position.z, Bolts[i].RangeM);
                boltCol[i] = new Vector4(Bolts[i].Colour.r, Bolts[i].Colour.g, Bolts[i].Colour.b, 0f);
            }
            m.SetVectorArray(Ids.BoltPos, boltPos);
            m.SetVectorArray(Ids.BoltCol, boltCol);
            m.SetVector(Ids.CellA, new Vector4(CellCentre.x, CellCentre.y, CellCentre.z, CellRadiusM));
            m.SetVector(Ids.CellB, new Vector4(CellVerticalM, CellEdge, CellFlatBase ? 1f : 0f, CellSigma));
            if (Cache != null) Cache.Bind(m);
        }
    }
}
