using System;

namespace ReDefinition.Atmospheres
{
    // WHAT THE WEATHER HANDS DOWN PER PLACE AND KIND (AKTUELLER-PLAN G0 a, G1, G7, B2.3; rows 702, 707, 757): WHERE = the planet's pattern
    // soft-cut at the twelve-day mean of the calibrated cover; HOW = the kinds' shares of that place split the cloud among the five
    // kinds (one pattern for all kinds, 706 / 707). Per kind the cover (ISCCP-like: the share of satellite pixels of about 5 km that are
    // cloudy); for cumulus and deep convection also the AMOUNT (the mean optical depth the units are placed against, G7's tables); sheets,
    // layers and trails hand down their cover (G1), their thickness and water come from the kind (G4).
    internal sealed class CloudWeather
    {
        internal readonly int W, H;
        internal readonly float[] Total;                 // the soft-cut picture: the place's cover
        internal readonly float[][] Cover;               // per kind
        internal readonly float[] CumulusAmount, DeepAmount;

        internal CloudWeather(int w, int h)
        {
            W = w; H = h; Total = new float[w * h];
            Cover = new float[KindShares.Count][];
            for (int k = 0; k < KindShares.Count; k++) Cover[k] = new float[w * h];
            CumulusAmount = new float[w * h]; DeepAmount = new float[w * h];
        }

        // pattern: PlanetPattern.Picture; meanCover: CoverHistory.Mean; shares: KindShares.Compute of the same moment.
        internal void Update(double[] pattern, float[] meanCover, double[][] shares)
        {
            PlanetPattern.SoftCut(pattern, meanCover, Total);
            for (int i = 0; i < Total.Length; i++)
            {
                double s = 0; for (int k = 0; k < KindShares.Count; k++) s += shares[k][i];
                double f = s > 1e-9 ? Total[i] / s : 0.0;
                for (int k = 0; k < KindShares.Count; k++) Cover[k][i] = (float)(shares[k][i] * f);
                CumulusAmount[i] = (float)CoverAmount.Amount(Cover[(int)CloudKind.Cumulus][i], false);
                DeepAmount[i] = (float)CoverAmount.Amount(Cover[(int)CloudKind.Deep][i], true);
            }
        }
    }
}
