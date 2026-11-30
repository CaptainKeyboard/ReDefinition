using System;

namespace AtmoSim.Core
{
    // N1 (WOLKEN-KONZEPT, the flow field in the maps): the wind of a height band on an equirectangular grid and the kinematic fields made from it on the sphere. Every phenomenon of
    // the clouds' form reads them: the vorticity turns a pattern round a low, the divergence marks rising and sinking air, the deformation stretches a pattern along its axis
    // (frontal bands, streets, cirrus streaks), the vertical shear tilts towers and draws anvils and cirrus downwind.
    //   relative vorticity   zeta  = (1 / (a cos phi)) dv/dlambda - (1 / a) du/dphi + u tan(phi) / a
    //   divergence           delta = (1 / (a cos phi)) du/dlambda + (1 / a) dv/dphi - v tan(phi) / a
    //   stretching           D1    = (1 / (a cos phi)) du/dlambda - (1 / a) dv/dphi - v tan(phi) / a
    //   shearing             D2    = (1 / (a cos phi)) dv/dlambda + (1 / a) du/dphi + u tan(phi) / a
    //   total deformation    |D|   = sqrt(D1^2 + D2^2); its dilatation axis (the direction a pattern is stretched along) at 0.5 atan2(D2, D1) from east toward north.
    // (The spherical forms of the textbook definitions, e.g. Holton, An Introduction to Dynamic Meteorology, ch. 2 and 4; own code.) Centred differences in the grid, one-sided
    // at the first and last row; the longitude wraps. Units: 1/s.
    public static class FlowField
    {
        // The heights of the three bands above the ground (m): the top of the friction layer, the middle troposphere, the jet level.
        public static void BandHeights(BodyParams b, out double lowM, out double midM, out double highM)
        {
            double htrop = b.TropopauseM;
            lowM = b.BoundaryLayerFraction * htrop;
            midM = 0.5 * htrop;
            highM = b.JetHeightFactor * htrop;
        }

        // The latitude (radians) of row j of a grid of `height` rows (row 0 at the north).
        public static double RowLatRad(int j, int height)
        {
            return (90.0 - (j + 0.5) * 180.0 / height) * (DMath.Pi / 180.0);
        }

        // The kinematic fields of a wind (east, north in m/s, row-major, row 0 at the north) on a sphere of radius radiusM. Any output array may be null (not wanted).
        // axis: the dilatation axis in radians from east toward north, -pi/2 to pi/2 (0 where the deformation is zero).
        public static void Derive(float[] east, float[] north, int width, int height, double radiusM, float[] vorticity, float[] divergence, float[] deformation, float[] axis)
        {
            if (east == null || north == null) throw new ArgumentNullException(east == null ? "east" : "north");
            if (east.Length != width * height || north.Length != width * height) throw new ArgumentException("the wind arrays do not match the grid");
            double dLam = 2.0 * DMath.Pi / width, dPhi = DMath.Pi / height;
            for (int j = 0; j < height; j++)
            {
                double phi = RowLatRad(j, height);
                double cosPhi = DMath.Cos(phi), tanPhi = DMath.Sin(phi) / cosPhi;
                // north is the smaller row: d/dphi from the row above (j - 1) to the row below (j + 1)
                int jn = j > 0 ? j - 1 : j, js = j < height - 1 ? j + 1 : j;
                double phiStep = (jn == j || js == j ? 1.0 : 2.0) * dPhi;
                double kx = 1.0 / (radiusM * cosPhi * 2.0 * dLam), ky = 1.0 / (radiusM * phiStep), kt = tanPhi / radiusM;
                for (int i = 0; i < width; i++)
                {
                    int ie = i + 1 < width ? i + 1 : 0, iw = i > 0 ? i - 1 : width - 1;
                    int k = j * width + i;
                    double u = east[k], v = north[k];
                    double duDx = (east[j * width + ie] - east[j * width + iw]) * kx;
                    double dvDx = (north[j * width + ie] - north[j * width + iw]) * kx;
                    double duDy = (east[jn * width + i] - east[js * width + i]) * ky;
                    double dvDy = (north[jn * width + i] - north[js * width + i]) * ky;
                    double zeta = dvDx - duDy + u * kt;
                    double delta = duDx + dvDy - v * kt;
                    double d1 = duDx - dvDy - v * kt;
                    double d2 = dvDx + duDy + u * kt;
                    if (vorticity != null) vorticity[k] = (float)zeta;
                    if (divergence != null) divergence[k] = (float)delta;
                    double dm = DMath.Sqrt(d1 * d1 + d2 * d2);
                    if (deformation != null) deformation[k] = (float)dm;
                    if (axis != null) axis[k] = dm > 0.0 ? (float)(0.5 * DMath.Atan2(d2, d1)) : 0f;
                }
            }
        }
    }
}
