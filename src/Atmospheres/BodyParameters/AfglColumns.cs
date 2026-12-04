using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // One Earth reference column of the AFGL family: temperature and pressure on the table's heights (0-25 km every 1 km, then 27.5 and 30 km).
    internal sealed class AfglMember
    {
        internal readonly string Id;
        internal readonly string Label;
        private readonly double[] temperatureK;
        private readonly double[] pressureHpa;
        private double tropopauseM = double.NaN;

        internal AfglMember(string id, string label, double[] temperatureK, double[] pressureHpa)
        {
            if (temperatureK.Length != AfglColumns.HeightsM.Length || pressureHpa.Length != AfglColumns.HeightsM.Length)
                throw new ArgumentException("An AFGL member needs one value per table height.");
            Id = id;
            Label = label;
            this.temperatureK = temperatureK;
            this.pressureHpa = pressureHpa;
        }

        internal double SurfaceTemperatureK { get { return temperatureK[0]; } }

        internal double TemperatureAtNode(int i)
        {
            return temperatureK[i];
        }

        internal double LnPressureAtNode(int i)
        {
            return Math.Log(pressureHpa[i]);
        }

        // Piecewise linear between the table heights; below 0 m the first segment continues, above the top the column is isothermal.
        internal double TemperatureK(double zM)
        {
            return AfglColumns.Interpolate(temperatureK, zM, false);
        }

        // The WMO lapse-rate tropopause of the member alone (ColumnMath.Tropopause); the taper of the A3 rule ends here.
        internal double TropopauseM
        {
            get
            {
                if (double.IsNaN(tropopauseM))
                    tropopauseM = ColumnMath.Tropopause(TemperatureK);
                return tropopauseM;
            }
        }
    }

    // The AFGL atmospheric constituent profiles (Anderson, G. P., S. A. Clough, F. X. Kneizys, J. H. Chetwynd and E. P. Shettle, 1986:
    // AFGL atmospheric constituent profiles (0-120 km), AFGL-TR-86-0110), as the data files afglt.dat, afglms.dat, afglmw.dat, afglss.dat
    // and afglsw.dat shipped with libRadtran (data/atmmod; copy read from github.com/ashiklom/libradtran, the same copy as
    // .local/work/p1/WP2-REST.md section 0 and its checker). Values copied from columns z (km), p (mb = hPa), T (K) for 0-30 km; the
    // files' float32 artefacts (897.29999) written as the intended decimals (897.3). The report itself was not read [SECONDHAND copy of
    // the dataset]. US Standard 1976 (afglus.dat) is an annual mean, not a member of the A3 family, and is not carried.
    internal static class AfglColumns
    {
        // Enters the weather definition (WeatherDefinitionPart): a change of the table or its heights is a different definition.
        internal const string TableVersion = "AFGL-TR-86-0110 libRadtran atmmod; members t, ms, mw, ss, sw; 0-30 km; P01 rev 1";

        internal static readonly double[] HeightsM =
        {
            0, 1000, 2000, 3000, 4000, 5000, 6000, 7000, 8000, 9000, 10000, 11000, 12000, 13000, 14000, 15000, 16000, 17000, 18000, 19000,
            20000, 21000, 22000, 23000, 24000, 25000, 27500, 30000,
        };

        internal static readonly AfglMember Tropical = new AfglMember("afglt", "tropical (15 N annual)",
            new[]
            {
                299.7, 293.7, 287.7, 283.7, 277.0, 270.3, 263.6, 257.0, 250.3, 243.6, 237.0, 230.1, 223.6, 217.0, 210.3, 203.7, 197.0, 194.8,
                198.8, 202.7, 206.7, 210.7, 214.6, 217.0, 219.2, 221.4, 227.0, 232.3,
            },
            new[]
            {
                1013.0, 904.0, 805.0, 715.0, 633.0, 559.0, 492.0, 432.0, 378.0, 329.0, 286.0, 247.0, 213.0, 182.0, 156.0, 132.0, 111.0, 93.7,
                78.9, 66.6, 56.5, 48.0, 40.9, 35.0, 30.0, 25.7, 17.63, 12.2,
            });

        internal static readonly AfglMember MidLatitudeSummer = new AfglMember("afglms", "mid-latitude summer (45 N July)",
            new[]
            {
                294.2, 289.7, 285.2, 279.2, 273.2, 267.2, 261.2, 254.7, 248.2, 241.7, 235.3, 228.8, 222.3, 215.8, 215.7, 215.7, 215.7, 215.7,
                216.8, 217.9, 219.2, 220.4, 221.6, 222.8, 223.9, 225.1, 228.45, 233.7,
            },
            new[]
            {
                1013.0, 902.0, 802.0, 710.0, 628.0, 554.0, 487.0, 426.0, 372.0, 324.0, 281.0, 243.0, 209.0, 179.0, 153.0, 130.0, 111.0, 95.0,
                81.2, 69.5, 59.5, 51.0, 43.7, 37.6, 32.2, 27.7, 19.07, 13.2,
            });

        internal static readonly AfglMember MidLatitudeWinter = new AfglMember("afglmw", "mid-latitude winter (45 N January)",
            new[]
            {
                272.2, 268.7, 265.2, 261.7, 255.7, 249.7, 243.7, 237.7, 231.7, 225.7, 219.7, 219.2, 218.7, 218.2, 217.7, 217.2, 216.7, 216.2,
                215.7, 215.2, 215.2, 215.2, 215.2, 215.2, 215.2, 215.2, 215.5, 217.4,
            },
            new[]
            {
                1018.0, 897.3, 789.7, 693.8, 608.1, 531.3, 462.7, 401.6, 347.3, 299.3, 256.8, 219.9, 188.2, 161.1, 137.8, 117.8, 100.7, 86.1,
                73.6, 62.8, 53.7, 45.8, 39.1, 33.4, 28.6, 24.4, 16.46, 11.1,
            });

        internal static readonly AfglMember SubarcticSummer = new AfglMember("afglss", "subarctic summer (60 N July)",
            new[]
            {
                287.2, 281.7, 276.3, 270.9, 265.5, 260.1, 253.1, 246.1, 239.2, 232.2, 225.2, 225.2, 225.2, 225.2, 225.2, 225.2, 225.2, 225.2,
                225.2, 225.2, 225.2, 225.2, 225.2, 225.2, 226.6, 228.1, 231.0, 235.1,
            },
            new[]
            {
                1010.0, 896.0, 792.9, 700.0, 616.0, 541.0, 474.0, 413.0, 359.0, 310.8, 267.7, 230.0, 197.7, 170.0, 146.0, 126.0, 108.0, 92.8,
                79.8, 68.6, 59.0, 50.7, 43.6, 37.5, 32.28, 27.8, 19.23, 13.4,
            });

        internal static readonly AfglMember SubarcticWinter = new AfglMember("afglsw", "subarctic winter (60 N January)",
            new[]
            {
                257.2, 259.1, 255.9, 252.7, 247.7, 240.9, 234.1, 227.3, 220.6, 217.2, 217.2, 217.2, 217.2, 217.2, 217.2, 217.2, 216.6, 216.0,
                215.4, 214.8, 214.2, 213.6, 213.0, 212.4, 211.8, 211.2, 213.6, 216.0,
            },
            new[]
            {
                1013.0, 887.8, 777.5, 679.8, 593.2, 515.8, 446.7, 385.3, 330.8, 282.9, 241.8, 206.7, 176.6, 151.0, 129.1, 110.3, 94.31, 80.58,
                68.82, 58.75, 50.14, 42.77, 36.47, 31.09, 26.49, 22.56, 15.13, 10.2,
            });

        // The A3 family ordered by surface temperature (WP2-REST 1.1): SAW 257.2, MLW 272.2, SAS 287.2, MLS 294.2, TROP 299.7 K.
        internal static readonly IList<AfglMember> FamilyByWarmth = Array.AsReadOnly(new[]
        {
            SubarcticWinter, MidLatitudeWinter, SubarcticSummer, MidLatitudeSummer, Tropical,
        });

        internal static double TopM { get { return HeightsM[HeightsM.Length - 1]; } }

        // Linear interpolation on the table heights; below 0 m the first segment continues; above the top the last value holds
        // (temperature) or the last segment continues (extendTop, used for ln p).
        internal static double Interpolate(double[] values, double zM, bool extendTop)
        {
            double[] h = HeightsM;
            int last = h.Length - 1;
            if (zM >= h[last] && !extendTop)
                return values[last];
            int i = SegmentOf(zM);
            double t = (zM - h[i]) / (h[i + 1] - h[i]);
            return values[i] + t * (values[i + 1] - values[i]);
        }

        // The segment [i, i + 1] holding zM; clamped to the first and the last segment outside the table.
        internal static int SegmentOf(double zM)
        {
            double[] h = HeightsM;
            if (zM <= h[0])
                return 0;
            for (int i = 0; i < h.Length - 2; i++)
            {
                if (zM < h[i + 1])
                    return i;
            }
            return h.Length - 2;
        }
    }
}
