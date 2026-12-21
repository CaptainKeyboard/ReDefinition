using System;
using System.Collections.Generic;
using ReDefinition.Atmospheres.Advection;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Atmospheres.Moisture
{
    // WHAT A BACK TRAJECTORY READS OF THE SKELETON at one RK2 stage: the moisture level's wind (body m/s east / north), its w (body m/s) and
    // |zeta| (body 1/s, the vortex rule), plus the surface below (water share 0..1, h_eff body m). step / age: the stage's step index and age
    // (body s since the arrival) in the schedule, so a lattice field can name the snapshot. scratch: the caller's per-trace object from
    // NewScratch (no shared or thread-static state).
    internal interface IRdfField
    {
        object NewScratch();
        void Eval(object scratch, int step, double age, double latRad, double lonRad, int level, out double east, out double north, out double w,
            out double zetaAbs);
        double WaterAt(double latRad, double lonRad);
        double HEffAt(double latRad, double lonRad);
        // the body's climatological humidity tables (SkeletonBody.Climate; P21C)
        ClimateTable Climate { get; }
        // the body's speed factor (U = U_E SpeedFactor; SkeletonBody.SpeedFactor): the BL budget's surface flux needs the reference wind
        double SpeedFactor { get; }
        // the body's I6 weather record (column, condensable; SkeletonBody.RequiredWeather): the BL budget reads its column (P21C)
        BodyWeather Weather { get; }
        // the environment's saturation mixing ratio (kg/kg) at reference height zE in the body's column (D-MOD-1 G2: RdfReference.SaturationQ
        // over the body's GeneratorColumn)
        double SaturationQ(double latRad, double zE);
    }

    // ONE ARRIVAL'S RESULT
    internal struct RdfResult
    {
        // arrival relative humidity (0..1), arrival q and q_s (kg/kg)
        internal double Rh, Q, QsArrival;
        // the origin at UT - W (P16 frame unit vector) and the parcel's height there (reference m)
        internal Vec3d Origin;
        internal double OriginZE;
        // RK2 stages evaluated (cost row) and substeps added by the vortex rule
        internal int Evaluations, ExtraSubsteps, Doubled;
    }

    // THE RDF BACK TRAJECTORY WITH LAST-SATURATION MOISTURE (S0-PLAN P19; P2-v4 4.0 point 2, 4.1). Double reference of the analytic
    // trajectory (the gridded production RDF is measured against it; its own GPU kernel was removed, D-GF-38).
    // HORIZONTAL: RK2 midpoint on the sphere with parallel transport (P16's Trajectory.Step form), integrated BACKWARD from the arrival (age
    // 0) to the origin (age W) over the schedule; a step splits into n equal substeps, n the larger of the vortex rule ceil(dt |zeta| /
    // (0.1 x 4 pi)) (|zeta| the larger of the step's start and its full-step midpoint stage) and the step controller (ErrorSubsteps: step
    // doubling where the Euler-vs-midpoint distance exceeds the gate), inputs quantised, at most MaxSubsteps; the full-step midpoint is
    // the step's k2 when n = 1.
    // VERTICAL [CLAUDE, P19 choice C3]: the parcel's height z_E (reference m above sea level) is carried backward with the level's skeleton
    // w at the midpoint stage, z(t - h) = z(t) - w s_v h, kept between h_eff and the tropopause; the arrival height is the level's.
    // MOISTURE (P2 4.0 point 2): start value q_clim at the origin (RdfReference.ClimateRh, P21C); forward in time each interval relaxes q
    // toward the surface air's q, RH_sfc q_s(surface), inside the boundary layer (source; the well-mixed layer, P21C) and caps q at the environment's q_s at the newer node (condensation sink: lift beyond the saturation deficit,
    // orographic lift through w and the h_eff floor); arrival humidity = the last-saturation value. The forward recursion q_n = min(qs_n,
    // a q_o + b) is composed BACKWARD in one pass as G(q) = min(C, A q + B) (G o min(c, .) gives C' = min(C, A c + B); G o (a q + b) gives
    // A' = A a, B' = A b + B), so the kernel needs no per-node storage.
    internal static class RdfTrace
    {
        // QUANTISED SUBSTEP INPUTS (P19 round 2; P2 R38 "quantised inputs"): every quantity a substep count is decided on is rounded to
        // 1/256 before ceil(), the same in double here and in float on the GPU, so the twins take the same count except where the raw value
        // straddles a quantisation boundary.
        internal static double Quantise(double x) { return Math.Floor(x * RdfReference.StepQuantum + 0.5) / RdfReference.StepQuantum; }

        internal static int Count(double x)
        {
            double n = Math.Ceiling(Quantise(x));
            if (!(n >= 1.0)) n = 1.0;
            return n > RdfReference.MaxSubsteps ? RdfReference.MaxSubsteps : (int)n;
        }

        // the vortex rule (P2-v4 4.1): dt <= 0.1 x 4 pi / |zeta|
        internal static int Substeps(double dt, double zetaAbsBody)
        {
            return Count(dt * zetaAbsBody / (RdfReference.VortexStepShare * 4.0 * Math.PI));
        }

        // THE STEP CONTROLLER (P2-v4 4.1 "if it fails, dt0 is halved locally (fronts) by the same rule as the vortex substeps"; P19 round 2
        // choice C4'): the error budget is half the bar spread over the window in proportion to the step, tol = StepTolTexel x texel x dt /
        // W. A step whose Euler-vs-midpoint distance |k2 - k1| dt exceeds StepGate x tol is estimated by step doubling, e = |one RK2 step -
        // two half steps| (3 extra stages); RK2's error of the full step is 4/3 e, and with n equal substeps the step's error falls as 1/n^2
        // (n substeps x (dt/n)^3), so n = ceil(sqrt(4 e / (3 tol))).
        internal static int ErrorSubsteps(double e, double tol)
        {
            return Count(Math.Sqrt(4.0 * e / (3.0 * tol)));
        }

        private static void LatLon(Vec3d p, out double lat, out double lon)
        {
            lat = Math.Atan2(p.Z, Math.Sqrt(p.X * p.X + p.Y * p.Y));
            lon = Math.Atan2(p.Y, p.X);
        }

        internal static Vec3d FromLatLonRad(double lat, double lon)
        {
            double c = Math.Cos(lat);
            return new Vec3d(c * Math.Cos(lon), c * Math.Sin(lon), Math.Sin(lat));
        }

        // sv, st: the body's scale factors; radiusM: the body radius; level m 0..2
        internal static RdfResult Trace(IRdfField f, RdfSchedule sch, double sv, double st, double radiusM, double latArr, double lonArr, int m,
            List<Vec3d> path = null, double tolTexel = RdfReference.StepTolTexel, double gate = RdfReference.StepGate, List<double[]> log = null)
        {
            double texelM = 0.5 * Math.PI * radiusM / ReDefinition.Atmospheres.BodyParameters.L0Cube.N;
            var r = new RdfResult();
            object sc = f.NewScratch();
            Vec3d p = FromLatLonRad(latArr, lonArr);
            double lat = latArr, lon = lonArr;
            double z = RdfReference.ArrivalHeightE(m, f.HEffAt(lat, lon) * sv, f.Climate.ZiE(lat, f.WaterAt(lat, lon)));
            double qsArr = f.SaturationQ(lat, z);
            double cC = 1.0, cA = 1.0, cB = 0.0;
            double e1, n1, w1, zeta, e2, n2, w2, zz;
            for (int j = 0; j < sch.Steps; j++)
            {
                double dt = sch.Dt[j], age0 = sch.Age[j];
                f.Eval(sc, j, age0, lat, lon, m, out e1, out n1, out w1, out zeta);
                r.Evaluations++;
                // the full step's midpoint stage; its |zeta| joins the vortex rule (a core entered within the step is caught), and without
                // substeps it is the step's k2
                Vec3d pmFull = Sphere.Move(p, Sphere.Tangent(p, e1, n1), -0.5 * dt, radiusM);
                double latMF, lonMF, e2F, n2F, w2F, zetaM;
                LatLon(pmFull, out latMF, out lonMF);
                f.Eval(sc, j, age0 + 0.5 * dt, latMF, lonMF, m, out e2F, out n2F, out w2F, out zetaM);
                r.Evaluations++;
                Vec3d k1v = Sphere.Tangent(p, e1, n1), k2v = Sphere.Carry(pmFull, p, Sphere.Tangent(pmFull, e2F, n2F));
                double dk = (k2v - k1v).Length;
                double tol = tolTexel * texelM * dt / sch.Window;
                // P20a R2 (P20A-CHECK C4): the parcel HEIGHT is controlled too. The step-accuracy outliers on the amounts were trajectories
                // whose origins agreed within 0.05 texel but whose heights differed by 0.1-1.8 km (the w integration), so the arrival RH
                // (last saturation by height) flipped. Vertical budget tolZ = StepTolZE x dt / W; Euler-vs-midpoint height distance
                // |w_mid - w_start| s_v dt against the same gate; step doubling gives e_z = |w_mid - (w_q1 + w_q3) / 2| s_v dt.
                double tolZ = RdfReference.StepTolZE * dt / sch.Window;
                double dzGate = Math.Abs(w2F - w1) * sv * dt;
                int ns = Substeps(dt, Math.Max(zeta, zetaM));
                if (Quantise(dk * dt / (gate * tol)) > 1.0 || Quantise(dzGate / (gate * tolZ)) > 1.0)
                {
                    // step doubling: the full step against two half steps (stages at dt/4, dt/2, 3 dt/4)
                    Vec3d pFull = Sphere.Move(p, k2v, -dt, radiusM);
                    Vec3d pq = Sphere.Move(p, k1v, -0.25 * dt, radiusM);
                    double la, lo, ea, na, wa, za;
                    LatLon(pq, out la, out lo);
                    f.Eval(sc, j, age0 + 0.25 * dt, la, lo, m, out ea, out na, out wa, out za);
                    double wq1 = wa;
                    Vec3d p1 =Sphere.Move(p, Sphere.Carry(pq, p, Sphere.Tangent(pq, ea, na)), -0.5 * dt, radiusM);
                    LatLon(p1, out la, out lo);
                    f.Eval(sc, j, age0 + 0.5 * dt, la, lo, m, out ea, out na, out wa, out za);
                    Vec3d k1b = Sphere.Tangent(p1, ea, na);
                    Vec3d pq2 = Sphere.Move(p1, k1b, -0.25 * dt, radiusM);
                    LatLon(pq2, out la, out lo);
                    f.Eval(sc, j, age0 + 0.75 * dt, la, lo, m, out ea, out na, out wa, out za);
                    Vec3d p2 = Sphere.Move(p1, Sphere.Carry(pq2, p1, Sphere.Tangent(pq2, ea, na)), -0.5 * dt, radiusM);
                    r.Evaluations += 3;
                    r.Doubled++;
                    ns = Math.Max(ns, ErrorSubsteps(Sphere.Distance(pFull, p2, radiusM), tol));
                    double ez = Math.Abs(w2F - 0.5 * (wq1 + wa)) * sv * dt;
                    ns = Math.Max(ns, ErrorSubsteps(ez, tolZ));
                }
                r.ExtraSubsteps += ns - 1;
                double h = dt / ns;
                for (int i = 0; i < ns; i++)
                {
                    double a0 = age0 + i * h;
                    if (i > 0)
                    {
                        f.Eval(sc, j, a0, lat, lon, m, out e1, out n1, out w1, out zz);
                        r.Evaluations++;
                    }
                    // the cap at the newer node (this substep's start)
                    double qsN = f.SaturationQ(lat, z);
                    cC = Math.Min(cC, cA * qsN + cB);
                    // RK2 backward
                    Vec3d pm;
                    double latM, lonM;
                    if (ns == 1)
                    {
                        pm = pmFull;
                        latM = latMF;
                        lonM = lonMF;
                        e2 = e2F;
                        n2 = n2F;
                        w2 = w2F;
                    }
                    else
                    {
                        Vec3d k1 = Sphere.Tangent(p, e1, n1);
                        pm = Sphere.Move(p, k1, -0.5 * h, radiusM);
                        LatLon(pm, out latM, out lonM);
                        f.Eval(sc, j, a0 + 0.5 * h, latM, lonM, m, out e2, out n2, out w2, out zz);
                        r.Evaluations++;
                    }
                    Vec3d k2 = Sphere.Carry(pm, p, Sphere.Tangent(pm, e2, n2));
                    Vec3d pn = Sphere.Move(p, k2, -h, radiusM);
                    double latN, lonN;
                    LatLon(pn, out latN, out lonN);
                    double hN = f.HEffAt(latN, lonN) * sv;
                    double zN;
                    if (m == 0)
                    {
                        // P21C-A2 step 2: THE LEVEL-0 PARCEL STAYS IN THE BOUNDARY LAYER (it is the BL air mass): no vertical advection by
                        // the level's w; terrain-following at its arrival share of z_i. BL air is replaced by FT air only through entrainment
                        // (the budget's E term), not at the subsidence rate (Nuijens et al. 2015 eq. 1, p. 1755: dh/dt = E - M + w_h)
                        zN = RdfReference.ArrivalHeightE(0, hN, f.Climate.ZiE(latN, f.WaterAt(latN, lonN)));
                    }
                    else
                    {
                        zN = z - w2 * sv * h;
                        zN = Math.Max(zN, Math.Max(hN, 0.0));
                        if (zN > RdfReference.TropopauseE) zN = RdfReference.TropopauseE;
                    }
                    // the source over the interval (the bulk mixed-layer budget, RdfReference.BlSource), at the midpoint's surface and the
                    // mean height; the parcel's wind there in reference m/s; rates in body time (x s_t)
                    double zMid = 0.5 * (z + zN);
                    double hM = f.HEffAt(latM, lonM) * sv;
                    double waterM = f.WaterAt(latM, lonM);
                    double ziM = f.Climate.ZiE(latM, waterM);
                    double beta = RdfReference.BoundaryLayerWeight(zMid, hM, ziM);
                    double kBl, qStar;
                    RdfReference.BlSource(f.Weather, f.Climate, latM, hM, waterM, ziM, Math.Sqrt(e2 * e2 + n2 * n2) / f.SpeedFactor, out kBl, out qStar);
                    double a = Math.Exp(-beta * kBl * st * h);
                    double b = (1.0 - a) * qStar;
                    cB = cA * b + cB;
                    cA = cA * a;
                    // diagnosis (P19 R3): per substep the step, its start age, the new node, the height before / after, the w used, q_s at
                    // the newer node and the composed C, A, B
                    if (log != null) log.Add(new[] { j, a0, latN, lonN, z, zN, w2, qsN, cC, cA, cB, ns });
                    p = pn;
                    lat = latN;
                    lon = lonN;
                    z = zN;
                }
                if (path != null) path.Add(p);
            }
            // the start value at the origin
            double eo, no, wo, zo;
            f.Eval(sc, sch.Steps - 1, sch.Window, lat, lon, m, out eo, out no, out wo, out zo);
            r.Evaluations++;
            double q0 = RdfReference.ClimateRh(f.Weather, f.Climate, lat, z, f.WaterAt(lat, lon), wo * sv / st) * f.SaturationQ(lat, z);
            double q = Math.Min(cC, cA * q0 + cB);
            r.Q = q;
            r.QsArrival = qsArr;
            r.Rh = q / qsArr;
            r.Origin = p;
            r.OriginZE = z;
            return r;
        }
    }

    // THE SKELETON AS AN RDF FIELD (double; the CPU twin's field). LATTICE mode (production): a stage reads the catalogue at its step's
    // lattice stages (start, midpoint, end; Slots below, P19 choice C2; the GPU does the same). EXACT mode (the step-doubling reference): the
    // catalogue at the stage's own UT. Thread-safe: snapshots are built under a lock and immutable after.
    internal sealed class SkeletonRdfField : IRdfField
    {
        private readonly Skeleton.Skeleton sk;
        private readonly RdfSchedule sch;
        private readonly double keyUt;
        private readonly bool exact;
        private readonly object gate = new object();
        private readonly Dictionary<double, SkeletonSnapshot> byUt = new Dictionary<double, SkeletonSnapshot>();
        // TC-shifted copies (vortex substeps), keyed by (lattice snapshot UT, shift)
        private readonly Dictionary<KeyValuePair<double, double>, SkeletonSnapshot> shifted = new Dictionary<KeyValuePair<double, double>, SkeletonSnapshot>();

        // LATTICE MODE REQUIRES A LATTICE KEY UT (P19 round 3): the GPU and its float twin read the slots of the lattice index
        // RdfKeyframePlan.LatticeOf(keyUt); this field reads the catalogue at keyUt - age. Off the lattice the two twins integrate fields that
        // are up to half a lattice spacing apart in time (the round-2 parity "miss" was exactly that), so an off-lattice key UT is refused.
        internal SkeletonRdfField(Skeleton.Skeleton skeleton, RdfSchedule schedule, double keyframeUt, bool exactTimes)
        {
            if (!exactTimes && keyframeUt != Math.Round(keyframeUt / schedule.Lattice) * schedule.Lattice)
                throw new ArgumentException("lattice mode needs a key UT on the " + schedule.Lattice + " s lattice: " + keyframeUt, "keyframeUt");
            sk = skeleton;
            sch = schedule;
            keyUt = keyframeUt;
            exact = exactTimes;
        }

        internal int SnapshotsBuilt { get { lock (gate) return byUt.Count; } }

        // the catalogue at a UT (built once)
        internal SkeletonSnapshot SnapshotAt(double ut)
        {
            lock (gate)
            {
                SkeletonSnapshot s;
                if (!byUt.TryGetValue(ut, out s))
                {
                    s = sk.At(ut);
                    byUt.Add(ut, s);
                }
                return s;
            }
        }

        // Builds every lattice snapshot of the schedule ahead (so parallel traces only read).
        internal void Prepare()
        {
            if (exact)
            {
                for (int j = 0; j < sch.Steps; j++)
                {
                    SnapshotAt(keyUt - sch.Age[j]);
                    SnapshotAt(keyUt - (sch.Age[j] + 0.5 * sch.Dt[j]));
                }
                SnapshotAt(keyUt - sch.Window);
                return;
            }
            foreach (int o in sch.Offsets()) SnapshotAt(keyUt - o * sch.Lattice);
        }

        // THE LATTICE STAGES a stage of step j at age reads (P19 choice C2): its step's three lattice stages are the start (0), the midpoint
        // (1) and the end (2). A stage on one of them reads it (a = b, t = 0). A vortex / flow substep's stage between two reads both and
        // interpolates linearly by t, each with EVERY TRACKED SYSTEM moved to the stage's UT by the climatological steering at its centre
        // (cyclone templates' T, migratory highs, TCs, MCS / squall lines: their tracks integrate exactly this steering, PRE-P18 2a; 4 m from
        // the catalogue's own centres over 450 s): positions come from the move, the life-cycle amplitudes (about 2 % per 450 s) from the
        // interpolation. Measured (P19-REPORT): neither alone keeps the step criterion.
        internal static void Slots(RdfSchedule sch, int step, double age, out int slotA, out int slotB, out double t)
        {
            double u = (age - sch.Age[step]) / sch.Dt[step] * 2.0;
            if (u <= 0.0) { slotA = slotB = 0; t = 0.0; return; }
            if (u >= 2.0) { slotA = slotB = 2; t = 0.0; return; }
            slotA = u < 1.0 ? 0 : 1;
            t = u - slotA;
            slotB = t > 0.0 ? slotA + 1 : slotA;
        }

        internal static double SlotAge(RdfSchedule sch, int step, int slot) { return sch.Age[step] + 0.5 * slot * sch.Dt[step]; }

        public object NewScratch() { return new SkeletonSample(); }

        private void SampleAt(SkeletonSample o, double slotAge, double age, double latRad, double lonRad, int level, out double east, out double north,
            out double w, out double zeta)
        {
            SkeletonSnapshot snap = SnapshotAt(keyUt - slotAge);
            // the UT difference of the stage from its slot (UT = keyUt - age)
            double shift = slotAge - age;
            if (shift != 0.0) snap = Shifted(snap, shift);
            sk.Sample(snap, latRad, lonRad, o);
            LevelValues(o, level, out east, out north, out w);
            zeta = (Math.Abs(o.ZetaGeoE) + Math.Abs(o.ZetaTcE)) * sk.Body.St;
        }

        public void Eval(object scratch, int step, double age, double latRad, double lonRad, int level, out double east, out double north,
            out double w, out double zetaAbs)
        {
            var o = (SkeletonSample)scratch;
            if (exact)
            {
                sk.Sample(SnapshotAt(keyUt - age), latRad, lonRad, o);
                LevelValues(o, level, out east, out north, out w);
                zetaAbs = (Math.Abs(o.ZetaGeoE) + Math.Abs(o.ZetaTcE)) * sk.Body.St;
                return;
            }
            int a, b;
            double t;
            Slots(sch, step, age, out a, out b, out t);
            SampleAt(o, SlotAge(sch, step, a), age, latRad, lonRad, level, out east, out north, out w, out zetaAbs);
            if (b == a) return;
            double e2, n2, w2, z2;
            SampleAt(o, SlotAge(sch, step, b), age, latRad, lonRad, level, out e2, out n2, out w2, out z2);
            east += (e2 - east) * t;
            north += (n2 - north) * t;
            w += (w2 - w) * t;
            zetaAbs += (z2 - zetaAbs) * t;
        }

        // the moisture level's wind and w from a full sample (level 0: wind level 1, w 0; level 1: W(z) at 5 000 m between wind levels 2
        // and 3, w 1; level 2: wind level 3, w 2)
        internal static void LevelValues(SkeletonSample o, int level, out double east, out double north, out double w)
        {
            if (level == 0)
            {
                east = o.WindE[1];
                north = o.WindN[1];
            }
            else if (level == 1)
            {
                double t = RdfReference.MidWindShare;
                east = o.WindE[2] + (o.WindE[3] - o.WindE[2]) * t;
                north = o.WindN[2] + (o.WindN[3] - o.WindN[2]) * t;
            }
            else
            {
                east = o.WindE[3];
                north = o.WindN[3];
            }
            w = o.W[level];
        }

        private SkeletonSnapshot Shifted(SkeletonSnapshot s, double dtUt)
        {
            var key = new KeyValuePair<double, double>(s.Ut, dtUt);
            lock (gate)
            {
                SkeletonSnapshot c;
                if (!shifted.TryGetValue(key, out c))
                {
                    c = ShiftTracked(s, dtUt);
                    shifted.Add(key, c);
                }
                return c;
            }
        }

        // a copy of the snapshot whose tracked systems moved by the steering over dtUt (s of UT): the cyclone templates' triple points, the
        // migratory highs, the TCs, the MCS and squall lines (the subtropical highs are fixed); everything else is shared (immutable)
        internal SkeletonSnapshot ShiftTracked(SkeletonSnapshot s, double dtUt)
        {
            var t = (CycloneTemplate[])s.Templates.Clone();
            for (int i = 0; i < t.Length; i++)
            {
                double la = t[i].LatT, lo = t[i].LonT;
                Move(sk, ref la, ref lo, dtUt);
                t[i].LatT = la;
                t[i].LonT = lo;
                t[i].SinLatT = Math.Sin(la);
                t[i].CosLatT = Math.Cos(la);
            }
            var c = new SkeletonSnapshot { Ut = s.Ut, DeclinationLag = s.DeclinationLag, Templates = t, WComp = s.WComp, SubR = s.SubR, MaskK = s.MaskK };
            foreach (SkeletonSystem y in s.Systems)
            {
                bool moves = y.Kind == SystemKind.MigratoryHigh || y.Kind == SystemKind.TropicalCyclone || y.Kind == SystemKind.Mcs
                             || y.Kind == SystemKind.SquallLine;
                if (!moves)
                {
                    c.Systems.Add(y);
                    continue;
                }
                double la = y.LatRad, lo = y.LonRad;
                Move(sk, ref la, ref lo, dtUt);
                TropicalCycloneState tc = y.Tc;
                if (y.Kind == SystemKind.TropicalCyclone)
                {
                    tc.LatC = la;
                    tc.LonC = lo;
                    tc.SinLatC = Math.Sin(la);
                    tc.CosLatC = Math.Cos(la);
                }
                c.Systems.Add(new SkeletonSystem
                {
                    Kind = y.Kind, Id = y.Id, ParentId = y.ParentId, Hs = y.Hs, Entity = y.Entity, Tracked = y.Tracked, Position = y.Position,
                    LatRad = la, LonRad = lo, Age = y.Age, Window = y.Window, Stage = y.Stage, RadiusM = y.RadiusM, Template = y.Template, Tc = tc,
                    AxisRad = y.AxisRad, Aspect = y.Aspect, Strength = y.Strength, McsRadiusM = y.McsRadiusM, MotionEast = y.MotionEast,
                    PressurePa = y.PressurePa, AxisEastM = y.AxisEastM, AxisNorthM = y.AxisNorthM, RenormR = y.RenormR,
                });
            }
            return c;
        }

        // a centre (rad) moved on the sphere by the climatological steering at its latitude over dtUt (s)
        internal static void Move(Skeleton.Skeleton sk, ref double lat, ref double lon, double dtUt)
        {
            double e, n;
            sk.Catalogue.Steering.AtLatitude(lat, out e, out n);
            Vec3d c0 = RdfTrace.FromLatLonRad(lat, lon);
            Vec3d c1 = Sphere.Move(c0, Sphere.Tangent(c0, e, n), dtUt, sk.Body.RadiusM);
            lat = Math.Atan2(c1.Z, Math.Sqrt(c1.X * c1.X + c1.Y * c1.Y));
            lon = Math.Atan2(c1.Y, c1.X);
        }

        public double WaterAt(double latRad, double lonRad) { return sk.Body.WaterAt(latRad, lonRad); }

        public double HEffAt(double latRad, double lonRad) { return sk.Body.HEffAt(latRad, lonRad); }

        public ClimateTable Climate { get { return sk.Body.Climate; } }

        public double SpeedFactor { get { return sk.Body.SpeedFactor; } }

        public BodyWeather Weather { get { return sk.Body.RequiredWeather; } }

        public double SaturationQ(double latRad, double zE) { return RdfReference.SaturationQ(sk.Body.RequiredWeather, latRad, zE); }
    }
}
