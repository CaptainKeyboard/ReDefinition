using System;

namespace ReDefinition.Atmospheres.Sites
{
    // One cumulus site in the field's local frame (metres; z = body metres above sea level). P3-v4 2.4 "Kernel": an analytic ellipsoid with a
    // FLAT, SHARP BASE (a step at the condensation level whose width is the footprint, box-filtered analytically) and a rounded top; the
    // level set N_obj > t is the ellipsoid itself in S0 P03 (t = 0; the knee R with width w_e acts on N_obj + N_tex and comes with the
    // texture and knee tables of P04).
    internal struct CumulusSite
    {
        internal float X, Y;          // centre of the horizontal cross-section [m]
        internal float CosTheta, SinTheta; // major-axis direction in the east/north plane
        internal float SemiMajorM, SemiMinorM; // semi-axes of the widest cross-section [m]
        internal float BaseM, TopM;   // flat base (condensation level) and top
        internal float CentreM;       // height of the ellipsoid's centre (widest cross-section)
        internal float SemiVerticalM; // vertical semi-axis c (top = centre + c)
        internal float Kappa;         // in-cloud extinction [1/m] (body, cloud material x s_v)
        internal float Rank;          // activation rank u in [0, 1)
        internal bool Active;         // u < q_Cu(c_projected(x_s))
    }

    // Closed forms of one cumulus site (P3-v4 2.4 "Closed forms: footprint cover, column optical depth, perimeter"; 2.3 enumeration "the
    // closed form is the ellipse-box overlap of the site's level set"). Float arithmetic as the HLSL twin
    // unity/Assets/ReDefinitionAtmospheres/Shaders/CloudSites.cginc; the volume integral is evaluated in double.
    internal static class CumulusSiteKernel
    {
        internal const float TinyM = 1e-6f;

        // Where the widest cross-section sits between base and top, as a fraction of the site depth (Claude, look value; <= 0.5 keeps the
        // base plane inside the ellipsoid's lower half). 0.25: the base is 0.943 of the widest width, the top is rounded.
        internal const float CentreFraction = 0.25f;

        // Footprints up to this width take the exact overlap shortcuts first (D3-P04b (e); CLOUD_SITES_FAST_OVERLAP_MAX_WF). Set by the P04b
        // measurement: -4 ps near (w_f 0.01-1.5 m), -3 ps mid (2-8 m), +18 ps at orbit nadir (73 m).
        internal const float FastOverlapMaxWfM = 8f;

        internal static CumulusSite Make(float x, float y, float theta, float semiMajorM, float semiMinorM, float baseM, float topM,
            float kappa, float rank, bool active)
        {
            return MakeAxis(x, y, (float)Math.Cos(theta), (float)Math.Sin(theta), semiMajorM, semiMinorM, baseM, topM, kappa, rank, active);
        }

        // The same with the axis given as (cos, sin) (a list entry's site: CloudSitesFromEntry).
        internal static CumulusSite MakeAxis(float x, float y, float cosTheta, float sinTheta, float semiMajorM, float semiMinorM, float baseM,
            float topM, float kappa, float rank, bool active)
        {
            float h = Math.Max(topM - baseM, TinyM);
            return new CumulusSite
            {
                X = x, Y = y,
                CosTheta = cosTheta, SinTheta = sinTheta,
                SemiMajorM = semiMajorM, SemiMinorM = semiMinorM,
                BaseM = baseM, TopM = topM,
                CentreM = baseM + CentreFraction * h,
                SemiVerticalM = (1f - CentreFraction) * h,
                Kappa = kappa, Rank = rank, Active = active,
            };
        }

        // The box-filtered step at the base: the fraction of a vertical box of width wF centred at z that lies above the base.
        internal static float BaseStep(float z, float baseM, float wF)
        {
            if (wF <= TinyM)
                return z >= baseM ? 1f : 0f;
            float b = (z - baseM) / wF + 0.5f;
            return b < 0f ? 0f : (b > 1f ? 1f : b);
        }

        // Scale of the horizontal cross-section at height z relative to the widest one (0 outside the ellipsoid).
        internal static float CrossSectionScale(CumulusSite s, float z)
        {
            float t = (z - s.CentreM) / Math.Max(s.SemiVerticalM, TinyM);
            float q = 1f - t * t;
            return q > 0f ? (float)Math.Sqrt(q) : 0f;
        }

        // Footprint cover of the site at (x, y, z): base step x the area fraction of the w_f x w_f box (east/north aligned, centred at x, y)
        // inside the cross-section ellipse at z. This is c_s of the site for the enumeration union.
        internal static float FootprintCover(CumulusSite s, float x, float y, float z, float wF)
        {
            float b = BaseStep(z, s.BaseM, wF);
            return b > 0f ? b * LateralCover(s, x, y, z, wF) : 0f;
        }

        // The lateral part of FootprintCover: the area fraction of the w_f box inside the cross-section ellipse at z (no base step).
        internal static float LateralCover(CumulusSite s, float x, float y, float z, float wF)
        {
            if (z >= s.TopM)
                return 0f;
            float k = CrossSectionScale(s, z);
            if (k <= 0f)
                return 0f;
            if (wF <= FastOverlapMaxWfM)
                return EllipseBoxCoverFast(x - s.X, y - s.Y, s.CosTheta, s.SinTheta, s.SemiMajorM * k, s.SemiMinorM * k, wF);
            return EllipseBoxCover(x - s.X, y - s.Y, s.CosTheta, s.SinTheta, s.SemiMajorM * k, s.SemiMinorM * k, wF);
        }

        // Projected footprint cover (the site seen from above: its widest cross-section) in a w_f box at (x, y).
        internal static float ProjectedFootprintCover(CumulusSite s, float x, float y, float wF)
        {
            return EllipseBoxCover(x - s.X, y - s.Y, s.CosTheta, s.SinTheta, s.SemiMajorM, s.SemiMinorM, wF);
        }

        // True when (x, y) lies inside the site's projection (widest cross-section).
        internal static bool ProjectionContains(CumulusSite s, float x, float y)
        {
            return EllipseRadius2(x - s.X, y - s.Y, s.CosTheta, s.SinTheta, s.SemiMajorM, s.SemiMinorM) < 1f;
        }

        internal static float EllipseRadius2(float dx, float dy, float c, float sn, float a, float b)
        {
            float u = (dx * c + dy * sn) / Math.Max(a, TinyM);
            float v = (-dx * sn + dy * c) / Math.Max(b, TinyM);
            return u * u + v * v;
        }

        // Area fraction of the axis-aligned box of side wF centred at (dx, dy) relative to the ellipse centre that lies inside the ellipse
        // (semi-axes a along (c, sn), b across). Exact: the map to the unit circle turns the box into a parallelogram; the area of a unit disc
        // and a convex polygon is the sum over its edges of the signed disc-triangle areas (sector outside the circle, triangle inside).
        // The exact overlap shortcuts of D3-P04b (e) in front of the closed form (CloudSitesEllipseBoxCoverFast): the map to the unit disc
        // stretches at most by 1 / min(a, b), so the mapped box lies within rho = sqrt(2) (wF / 2) / min(a, b) of the mapped centre m;
        // |m| >= 1 + rho -> 0, |m| + rho <= 1 -> 1; else EllipseBoxCover. LateralCover uses it for wF <= FastOverlapMaxWfM.
        internal static float EllipseBoxCoverFast(float dx, float dy, float c, float sn, float a, float b, float wF)
        {
            if (a <= TinyM || b <= TinyM)
                return 0f;
            if (wF <= TinyM)
                return EllipseRadius2(dx, dy, c, sn, a, b) < 1f ? 1f : 0f;
            float mu, mv;
            MapCorner(dx, dy, c, sn, a, b, out mu, out mv);
            float rho = 0.70710678f * wF / Math.Min(a, b);
            float len = (float)Math.Sqrt(mu * mu + mv * mv);
            if (len >= 1f + rho)
                return 0f;
            if (len + rho <= 1f)
                return 1f;
            return EllipseBoxCover(dx, dy, c, sn, a, b, wF);
        }

        internal static float EllipseBoxCover(float dx, float dy, float c, float sn, float a, float b, float wF)
        {
            if (a <= TinyM || b <= TinyM)
                return 0f;
            if (wF <= TinyM)
                return EllipseRadius2(dx, dy, c, sn, a, b) < 1f ? 1f : 0f;
            float h = 0.5f * wF;
            float r = Math.Max(a, b);
            if (Math.Abs(dx) - h >= r || Math.Abs(dy) - h >= r)
                return 0f;

            // The ellipse wholly inside the box (its axis-aligned bounding box inside): pi a b / w_f^2, exact.
            float ex = (float)Math.Sqrt(a * c * (a * c) + b * sn * (b * sn));
            float ey = (float)Math.Sqrt(a * sn * (a * sn) + b * c * (b * c));
            if (Math.Abs(dx) + ex <= h && Math.Abs(dy) + ey <= h)
            {
                float fe = (float)Math.PI * a * b / (wF * wF);
                return fe > 1f ? 1f : fe;
            }

            // Corners counter-clockwise, mapped to the unit-circle space (u along the major axis / a, v across / b).
            float u0, v0, u1, v1, u2, v2, u3, v3;
            MapCorner(dx - h, dy - h, c, sn, a, b, out u0, out v0);
            MapCorner(dx + h, dy - h, c, sn, a, b, out u1, out v1);
            MapCorner(dx + h, dy + h, c, sn, a, b, out u2, out v2);
            MapCorner(dx - h, dy + h, c, sn, a, b, out u3, out v3);
            if (u0 * u0 + v0 * v0 <= 1f && u1 * u1 + v1 * v1 <= 1f && u2 * u2 + v2 * v2 <= 1f && u3 * u3 + v3 * v3 <= 1f)
                return 1f;

            float area = DiscTriangle(u0, v0, u1, v1) + DiscTriangle(u1, v1, u2, v2) + DiscTriangle(u2, v2, u3, v3) + DiscTriangle(u3, v3, u0, v0);
            float f = area * a * b / (wF * wF);
            return f < 0f ? 0f : (f > 1f ? 1f : f);
        }

        private static void MapCorner(float x, float y, float c, float sn, float a, float b, out float u, out float v)
        {
            u = (x * c + y * sn) / a;
            v = (-x * sn + y * c) / b;
        }

        private static float Sector(float ux, float uy, float vx, float vy)
        {
            return 0.5f * Atan2(ux * vy - uy * vx, ux * vx + uy * vy);
        }

        // Accurate float atan / atan2 with the op sequence of CloudSitesAtan / CloudSitesAtan2 (P04c attempt 2): the range reduction of the
        // Cephes Math Library's atanf (S. L. Moshier) and our own cubic fit of atan(x) = x + x^3 P(x^2) on |x| <= tan(pi/8) (minimax of the
        // relative error; float32 atan2 max abs error 2.7e-7 rad, max relative 2.3e-7). Float arithmetic, no Math.Atan2.
        internal const float AtanC0 = -0.3333294987678528f, AtanC1 = 0.19977709650993347f, AtanC2 = -0.1387767344713211f,
            AtanC3 = 0.08053703606128693f;
        private const float HalfPi = 1.5707963267948966f, QuarterPi = 0.7853981633974483f, Pi = 3.14159265358979f;

        internal static float Atan(float t)
        {
            float a = Math.Abs(t);
            bool big = a > 2.414213562373095f, mid = a > 0.414213562373095f;
            float num = big ? -1f : (mid ? a - 1f : a);
            float den = big ? a : (mid ? a + 1f : 1f);
            float y = big ? HalfPi : (mid ? QuarterPi : 0f);
            float x = num / den;
            float z = x * x;
            float p = ((AtanC3 * z + AtanC2) * z + AtanC1) * z + AtanC0;
            float r = y + (p * z * x + x);
            return t < 0f ? -r : r;
        }

        internal static float Atan2(float y, float x)
        {
            float r = Atan(y / (x != 0f ? x : 1f));
            float shifted = y >= 0f ? r + Pi : r - Pi;
            float axis = y > 0f ? HalfPi : (y < 0f ? -HalfPi : 0f);
            return x < 0f ? shifted : (x == 0f ? axis : r);
        }

        // Signed area of (unit disc) intersected with the triangle (origin, P, Q).
        internal static float DiscTriangle(float px, float py, float qx, float qy)
        {
            float dx = qx - px, dy = qy - py;
            float a2 = dx * dx + dy * dy;
            if (a2 <= 1e-20f)
                return 0f;
            float b2 = px * dx + py * dy;
            float c2 = px * px + py * py - 1f;
            float disc = b2 * b2 - a2 * c2;
            if (disc <= 0f)
                return Sector(px, py, qx, qy);
            float sq = (float)Math.Sqrt(disc);
            float t1 = (-b2 - sq) / a2, t2 = (-b2 + sq) / a2;
            t1 = t1 < 0f ? 0f : (t1 > 1f ? 1f : t1);
            t2 = t2 < 0f ? 0f : (t2 > 1f ? 1f : t2);
            float r1x = px + t1 * dx, r1y = py + t1 * dy;
            float r2x = px + t2 * dx, r2y = py + t2 * dy;
            return Sector(px, py, r1x, r1y) + 0.5f * (r1x * r2y - r1y * r2x) + Sector(r2x, r2y, qx, qy);
        }

        // Integral of the box-filtered base step from -infinity to z.
        internal static float BaseStepIntegral(float z, float baseM, float wF)
        {
            if (wF <= TinyM)
                return Math.Max(0f, z - baseM);
            float t = z - baseM + 0.5f * wF;
            if (t <= 0f)
                return 0f;
            if (t >= wF)
                return z - baseM;
            return t * t / (2f * wF);
        }

        // Column optical depth of the site along the vertical through the point (x, y): kappa x integral of the base step over the
        // ellipsoid's chord (point column; the base step width wF as in FootprintCover).
        internal static float ColumnDepth(CumulusSite s, float x, float y, float wF)
        {
            float r2 = EllipseRadius2(x - s.X, y - s.Y, s.CosTheta, s.SinTheta, s.SemiMajorM, s.SemiMinorM);
            if (r2 >= 1f)
                return 0f;
            float half = s.SemiVerticalM * (float)Math.Sqrt(1f - r2);
            float lo = s.CentreM - half, hi = Math.Min(s.CentreM + half, s.TopM);
            if (hi <= lo)
                return 0f;
            return s.Kappa * (BaseStepIntegral(hi, s.BaseM, wF) - BaseStepIntegral(lo, s.BaseM, wF));
        }

        // Area of the projection (widest cross-section).
        internal static double ProjectedArea(CumulusSite s)
        {
            return Math.PI * s.SemiMajorM * s.SemiMinorM;
        }

        // Perimeter of the projection (Ramanujan's second approximation; relative error < 1e-10 at the aspect ratios used here, h <= 0.012).
        internal static double Perimeter(CumulusSite s)
        {
            double a = s.SemiMajorM, b = s.SemiMinorM;
            double h = (a - b) * (a - b) / ((a + b) * (a + b));
            return Math.PI * (a + b) * (1.0 + 3.0 * h / (10.0 + Math.Sqrt(4.0 - 3.0 * h)));
        }

        // Volume integral of extinction (integral of kappa over the site, m^2) with the base step of width wF: pi a b kappa x integral over
        // the ellipsoid's height of B(z) (1 - ((z - z_c)/c)^2); piecewise polynomial, exact. Divided by a footprint area it is the
        // footprint-mean column optical depth of a site lying wholly inside the footprint.
        internal static double ExtinctionVolume(CumulusSite s, float wF)
        {
            double c = Math.Max(s.SemiVerticalM, TinyM);
            double zc = s.CentreM;
            double lo = zc - c, hi = Math.Min(zc + c, s.TopM);
            double w = wF;
            double sum;
            if (w <= TinyM)
            {
                sum = SlabPart(Math.Max(s.BaseM, lo) - zc, hi - zc, c);
            }
            else
            {
                double z0 = s.BaseM - 0.5 * w, z1 = s.BaseM + 0.5 * w;
                double k = zc - z0;
                double rampLo = Math.Max(z0, lo), rampHi = Math.Min(z1, hi);
                sum = 0.0;
                if (rampHi > rampLo)
                    sum += (RampAnti(rampHi - zc, k, c) - RampAnti(rampLo - zc, k, c)) / w;
                double fullLo = Math.Max(z1, lo);
                if (hi > fullLo)
                    sum += SlabPart(fullLo - zc, hi - zc, c);
            }
            return Math.PI * s.SemiMajorM * s.SemiMinorM * s.Kappa * sum;
        }

        // integral of (1 - x^2/c^2) dx from x0 to x1.
        private static double SlabPart(double x0, double x1, double c)
        {
            if (x1 <= x0)
                return 0.0;
            return (x1 - x0) - (x1 * x1 * x1 - x0 * x0 * x0) / (3.0 * c * c);
        }

        // Antiderivative of (x + k)(1 - x^2/c^2).
        private static double RampAnti(double x, double k, double c)
        {
            double c2 = c * c;
            return x * x / 2.0 + k * x - x * x * x * x / (4.0 * c2) - k * x * x * x / (3.0 * c2);
        }

        // Chord of the site's ellipsoid through its centre along the unit direction (dx, dy, dz): L_par for Step() (P3-v4 2.2, the cloud size
        // along the ray).
        internal static float Chord(CumulusSite s, float dx, float dy, float dz)
        {
            float u = (dx * s.CosTheta + dy * s.SinTheta) / Math.Max(s.SemiMajorM, TinyM);
            float v = (-dx * s.SinTheta + dy * s.CosTheta) / Math.Max(s.SemiMinorM, TinyM);
            float w = dz / Math.Max(s.SemiVerticalM, TinyM);
            float q = u * u + v * v + w * w;
            return q > 0f ? 2f / (float)Math.Sqrt(q) : 0f;
        }
    }
}
