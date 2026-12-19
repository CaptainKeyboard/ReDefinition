using System;
using ReDefinition.Atmospheres.Advection;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE GRIDDED SKELETON AS AN RDF FIELD (double; the CPU double reference of the gridded trace, D-RDF-1 / D-RDF-3). RdfTrace.Trace runs
    // UNCHANGED over it (P19 window, step law and controller, sources and sinks, last-saturation cap). A stage at age (body s since the
    // arrival, UT = key - age) reads the rasters k = floor(age / 600) and k + 1 (UT key - 600 k), each by manual bilinear at the point, and
    // blends them linearly in time; to each raster's read the ANALYTIC TC TERM of that raster's TCs is added, every centre moved by the
    // climatological steering over shift = stage UT - raster UT (TropicalCyclones.Evaluate, the production function; the mass-balance
    // closure's nonlinear weight is not re-applied to the TC part, GRID-RDF-REPORT 1). Rasters come from the caller (CPU built, or read
    // back from the GPU so the twins read exactly what the kernel read). Thread-safe (immutable rasters, per-trace scratch).
    internal sealed class RdfGridField : IRdfField
    {
        private readonly Skeleton.Skeleton sk;
        private readonly RdfGridRaster[] byK;
        internal readonly long KeyIndex;
        // G6: the body's raster lattice (body s)
        private readonly double spacing;

        // rasters(index) gives the raster at a raster index (UT / 600); every raster of the keyframe's window is asked for once, here
        internal RdfGridField(Skeleton.Skeleton skeleton, RdfSchedule schedule, double keyUt, Func<long, RdfGridRaster> rasters)
        {
            sk = skeleton;
            spacing = RdfGrid.RasterSpacing(schedule);
            KeyIndex = RdfGrid.KeyIndex(keyUt, schedule);
            byK = new RdfGridRaster[RdfGrid.RastersPerKeyframe(schedule)];
            for (int k = 0; k < byK.Length; k++)
            {
                byK[k] = rasters(KeyIndex - k);
                if (byK[k] == null || byK[k].Index != KeyIndex - k) throw new ArgumentException("raster " + (KeyIndex - k) + " missing", "rasters");
            }
        }

        internal RdfGridRaster Raster(int k) { return byK[k]; }

        private sealed class Scratch
        {
            internal readonly double[] WE = new double[3], We = new double[4], Wn = new double[4];
        }

        public object NewScratch() { return new Scratch(); }

        // THE TC TERM of one TC (centre already at the stage UT) at p, level m: the 3-D tangent wind, w (body m/s incl. the TC's Ekman share)
        // and the signed zeta_TC (reference 1/s)
        internal static void TcTerm(SkeletonBody b, TropicalCycloneState tc, Vec3d p, double lat, double lon, int m, double[] wE, double[] we, double[] wn,
            out Vec3d wind, out double w, out double zetaTc)
        {
            wind = new Vec3d(0, 0, 0);
            w = 0.0;
            zetaTc = 0.0;
            double sinLat = Math.Sin(lat), cosLat = Math.Cos(lat);
            double r, bearing, gamma;
            if (!TropicalCyclones.Polar(tc, b.RadiusM, sinLat, cosLat, lon, out r, out bearing, out gamma)) return;
            Array.Clear(wE, 0, 3);
            Array.Clear(we, 0, 4);
            Array.Clear(wn, 0, 4);
            TropicalCyclones.Evaluate(b, tc, sinLat, cosLat, lon, wE, we, wn);
            double e, n;
            if (m == 0)
            {
                e = we[1];
                n = wn[1];
            }
            else if (m == 1)
            {
                double t = RdfReference.MidWindShare;
                e = we[2] + (we[3] - we[2]) * t;
                n = wn[2] + (wn[3] - wn[2]) * t;
            }
            else
            {
                e = we[3];
                n = wn[3];
            }
            wind = Sphere.Tangent(p, e, n);
            zetaTc = TropicalCyclones.VorticityE(b, tc, r) * tc.W * TropicalCyclones.ReachTaper(tc, r);
            DynamicsReferenceTable T = b.Ref;
            double fE = TropicalCyclones.CoriolisE(T, lat);
            double fCap = 2.0 * T.OmegaE * Math.Sin(T.CoriolisCapDeg * SkeletonUnits.Deg);
            double af = Math.Max(Math.Abs(fE), fCap);
            double ek = Math.Sqrt(T.EkmanViscosityE / (2.0 * af));
            double hs = lat < 0.0 ? -1.0 : 1.0;
            double share = m == 0 ? 1.0 : (m == 1 ? 0.5 : 0.0);
            w = b.WFactor * (wE[m] + share * ek * zetaTc * hs);
        }

        public void Eval(object scratch, int step, double age, double latRad, double lonRad, int level, out double east, out double north, out double w,
            out double zetaAbs)
        {
            var s = (Scratch)scratch;
            Vec3d p = RdfTrace.FromLatLonRad(latRad, lonRad);
            double u = age / spacing;
            int kA = (int)Math.Floor(u);
            double t = u - kA;
            var v = new Vec3d(0, 0, 0);
            double ww = 0.0, z = 0.0, zTc = 0.0;
            int count = t > 0.0 ? 2 : 1;
            for (int q = 0; q < count; q++)
            {
                int k = kA + q;
                double wt = q == 0 ? (t > 0.0 ? 1.0 - t : 1.0) : t;
                RdfGridRaster r = byK[k];
                Vec3d wv;
                double rw, rz;
                r.Sample(p, level, out wv, out rw, out rz);
                v = v + wv * wt;
                ww += rw * wt;
                z += rz * wt;
                // stage UT - raster UT = (key - age) - (key - 600 k)
                double shift = spacing * k - age;
                foreach (TropicalCycloneState tc0 in r.Tcs)
                {
                    TropicalCycloneState tc = tc0;
                    if (shift != 0.0)
                    {
                        double la = tc.LatC, lo = tc.LonC;
                        SkeletonRdfField.Move(sk, ref la, ref lo, shift);
                        tc.LatC = la;
                        tc.LonC = lo;
                        tc.SinLatC = Math.Sin(la);
                        tc.CosLatC = Math.Cos(la);
                    }
                    Vec3d tw;
                    double tww, tz;
                    TcTerm(sk.Body, tc, p, latRad, lonRad, level, s.WE, s.We, s.Wn, out tw, out tww, out tz);
                    v = v + tw * wt;
                    ww += tww * wt;
                    zTc += tz * wt;
                }
            }
            Sphere.ToEastNorth(p, v, out east, out north);
            w = ww;
            zetaAbs = z + Math.Abs(zTc) * sk.Body.St;
        }

        public double WaterAt(double latRad, double lonRad) { return sk.Body.WaterAt(latRad, lonRad); }

        public double HEffAt(double latRad, double lonRad) { return sk.Body.HEffAt(latRad, lonRad); }

        public ClimateTable Climate { get { return sk.Body.Climate; } }

        public double SpeedFactor { get { return sk.Body.SpeedFactor; } }

        public BodyParameters.BodyWeather Weather { get { return sk.Body.RequiredWeather; } }

        public double SaturationQ(double latRad, double zE) { return RdfReference.SaturationQ(sk.Body.RequiredWeather, latRad, zE); }
    }
}
