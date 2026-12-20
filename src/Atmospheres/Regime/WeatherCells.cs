using System;
using System.Collections.Generic;
using AtmoSim.Core;
using ReDefinition.Atmospheres.Advection;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Atmospheres.Regime
{
    internal enum WeatherCellKind
    {
        // a deep-convective weather cell above the deep-cell threshold (the clustered hash process)
        DeepCell = 0,
        // organised systems of the skeleton's catalogue
        Mcs = 1,
        SquallLine = 2,
        TropicalCyclone = 3,
        Cyclone = 4,
    }

    // ONE ENTRY of the cell and system list (P2-v4 6 I1 "CELL AND SYSTEM LIST ... Fields: id (counter-based hash), birth UT, life, stage
    // function from 0, birth anchor, position at UT, radius, top, updraft w, rain rate, anvil radius, parent id"). A WEATHER entity: it only
    // steers the weather state in its area (D-FIELD-1); nothing draws it. Body units (m, s, m/s); Top in body m above sea level.
    // Intensity and the anvil's extent follow the trajectory humidity after birth (P2-v4 4.0 point 4): the list holds the skeleton-level
    // drive; the regime pass scales it by the RDF humidity where it steers I1.
    internal struct WeatherCell
    {
        internal long Id, ParentId;
        internal WeatherCellKind Kind;
        internal double BirthUt, LifeS, Stage;
        internal double AnchorLatRad, AnchorLonRad, LatRad, LonRad;
        // a deep cell (P22 round 2): RadiusM the raining disc (convective core + stratiform ring), CoreRadiusM the convective core, RainMmH the
        // core's conditional rate (the anchor's surface); the ring rains at RegimeReference.StratRainMmH. Systems: RadiusM their extent.
        internal double RadiusM, CoreRadiusM, AnvilRadiusM, TopM, WUp, RainMmH, Drive;
    }

    // THE CELL AND SYSTEM LIST (S0-PLAN P20 Out "weather-cell list"; P2-v4 4.0 point 4; P10-v4 2.2 "the cell and system list is identical in
    // every class R0-R3 and W"). Engine-free and pure: the list at a UT is a function of (body, seed, UT) only.
    // DEEP CELLS: a clustered counter-based hash process (Neyman and Scott 1958, named in P2-v4; clustering of WEATHER cells only):
    //   - parents (cluster centres) are born in buckets of BucketS = the 600 s raster lattice (RdfGrid.RasterSpacing): per bucket a Poisson
    //     count (by hash) at the full-drive parent rate over the whole sphere, each at a uniform place (equal area) and birth time;
    //   - acceptance p = Q(lambda) / lambda_max with lambda / lambda_max = D, the SKELETON-LEVEL deep drive at the parent from the snapshot at
    //     the bucket's start (the snapshot the worker builds for that raster anyway), Q = quantisation to 1/1024 (P2-v4 4.0 point 4);
    //   - D = the regime diagnosis' own free-convection drive (probability of positive excess times the conditional climate rate)
    //     evaluated on skeleton-level inputs only: the reference column with the skeleton's thermal
    //     anomaly, warm-front nose and low-level humidity (RdfReference.ClimateRh with the skeleton's w). The upper humidity profile
    //     contributes to the climate rate at setup. The list never reads trajectory humidity, so it is the same in the full classes and the warp
    //     tier (R38) by construction: one law, the same inputs, no rate class anywhere in it;
    //   - an accepted parent has a Poisson number of offspring (mean MuOffspring) placed with a Gaussian offset of ClusterSigma about it and
    //     born uniformly over ClusterSpanS after it; each lives LifeMin..LifeMax (reference / s_tc), stage sin(pi age / life) (0 at birth: no
    //     pop) and moves from its birth anchor by Advect()'s object mode with the skeleton steering (AdvectTracks over the climatological
    //     steering, its own memo; P2-v4 6 "Cell and system motion").
    // ORGANISED SYSTEMS: every tracked MCS, squall line, TC and cyclone of the snapshot at the UT (their catalogue ids, anchors, windows).
    // Cost: one Skeleton.Sample per parent candidate (~340 per bucket at full drive on Kerbin), on the thread that owns the skeleton.
    internal sealed class WeatherCellList
    {
        // G6: the body's raster lattice (body s; Kerbin 600 s)
        internal readonly double BucketS;
        // THE SOURCED CELL COUNT (D-P21-2; D-P20-3 (2) "the cell count gets a sourced density"; P2-v4 6 "Cap from WP0's sourced count"):
        // [SRC] Mezuman, Price & Galanti 2014, Environ. Res. Lett. 9, 124023 (doi:10.1088/1748-9326/9/12/124023), Abstract and section 3:
        // the mean number of thunderstorm cells active on Earth at any time is "around 1050 per hour" (2012; WWLLN lightning clusters on
        // 0.15 deg x 1 h), "varying from around 840 at 03UTC to 1150 storms at 19UTC"; a LOWER BOUND (WWLLN detection efficiency ~11 %,
        // section 2: "will be significantly increased in the future"). The older estimate ~1 800 (Brooks 1925: 16 million storms a year
        // lasting about an hour; NOAA JetStream "as many as 2,000 thunderstorms") is the upper reference. Earth's surface 5.10e14 m^2 [SRC
        // textbook]. A body's count = the Earth count x its reference-equivalent area 4 pi (R s_h)^2 / Earth's (body-generic).
        // The cell process's density (ObjectsPerDomain at full drive) is NOT fitted to these counts; they bound its result (P21 test).
        internal const double GlobalCellsMinE = 840.0, GlobalCellsMeanE = 1050.0, GlobalCellsUpperE = 1800.0, EarthAreaE = 5.10e14;

        // the Earth count scaled to this body's reference-equivalent area
        internal double SourcedCount(double globalCellsE)
        {
            double r = body.RadiusM * body.Sh;
            return globalCellsE * 4.0 * Math.PI * r * r / EarthAreaE;
        }

        // THE BUFFER (P2-v4 6 "buffer 1 024 x 64 B", sized there from an unsourced "~200 cells and systems"; D-P21-2: sized from the source):
        // [CLAUDE] the next power of two above the upper sourced count (1 800 cells on an Earth-sized reference area) plus the catalogue's
        // organised systems (~60): 2 048 x 64 B = 128 KB (uploads stay KB-sized). The overflow row stays (Overflow; never a silent cut).
        internal const int Capacity = 2048;
        internal const double Quantum = 1024.0;
        // [P2-v4 line 85, "verify" in the plan] deep-convective weather cells live 30-60 min real time (reference; / s_tc)
        internal const double LifeMinE = 1800.0, LifeMaxE = 3600.0;
        // [SRC count, CLAUDE application] the full-drive density: the median 30 deep-convective objects per admitted 10 x 10 deg domain of
        // P14-TARGETS T1-7 (GridSat-B1, 240 K, MAM+SON 2017) taken as the count where D = 1; the domain's side 1 112 km reference / s_h
        internal const double ObjectsPerDomain = 30.0, DomainSideE = 1112000.0;
        // [CLAUDE] cluster: offspring per parent (mean), offset sigma (reference m), birth span (reference s); judged by T1-7's Iorg (P22)
        internal const double MuOffspring = 8.0, ClusterSigmaE = 100000.0, ClusterSpanE = 3600.0;
        // THE RAINING AREA OF ONE CELL BY CLOSURE (P22 round 2, D-P22-R2-1 F3; DESIGN.md rev 2 F3): the alive raining area of the SC class of
        // precipitation features (ETH > 4.5 km, FMD < 100 km: free, unorganised deep convection) [SRC: Nesbitt, Cifelli and Rutledge 2005,
        // 32nd Conf. Radar Meteor., preprint 5R.1, Table 3 (v6 TRMM PF database 1998-2000; SC ocean 3 101e3 features x 205 km2, land 1 600e3
        // x 170 km2); the final paper (Mon. Wea. Rev. 134, 2702-2721, 2006) table is UNCONFIRMED]: summed feature area / 478 domain snapshots
        // of 37S-37N (PR swath 215 km x 40 030 km x 15.57 orbits/day x 1 096 days / the domain's area; derived) = 1.90e6 km2, divided by the
        // model's mean alive cells in 37S-37N (1 216 of 1 272, measured, DESIGN.md rev 2 F1/F3) = 1 560 km2 Earth-eq per cell (radius
        // 22.3 km): the radius is the closure's result, not chosen. The cells carry the SC class only; MCS and LM area belong to the organised
        // path (skeleton MCS / squall / TC ascent -> organised Cb rain, and Ns), so only Kind == DeepCell steers. EARTH-INTERIM: Earth's
        // feature census and Earth's cell count; exit = the body's own deep raining area from its climate. Body area = the reference area /
        // s_h^2. The convective core is the non-stratiform share (1 - RegimeReference.StratAreaShare) of it.
        internal const double CellRainAreaE = 1.56e9;
        // the anvil's outflow law R = r sqrt(1 + w tau / d) taken over from the old generator (PRE-P18-OLD-WEATHER-CHECK "Anvil discs": the
        // formula kept, its depth d = 0.18 troposphere NOT sourced) with r = the cell's core and tau = the cell's life [CLAUDE]
        internal const double AnvilDepthShare = 0.18, CellUpdraftE = 5.0;
        private const ulong SaltParent = 0xCE11CE11UL, SaltChild = 0xC411D0A5UL;

        private readonly Skeleton.Skeleton sk;
        private readonly SkeletonBody body;
        private readonly AdvectTracks tracks;
        private readonly SkeletonSample scratch = new SkeletonSample();
        // the accepted cells per bucket (a pure function of the bucket: memoised, recomputing gives the same bits)
        private readonly Dictionary<long, WeatherCell[]> buckets = new Dictionary<long, WeatherCell[]>();
        private readonly List<WeatherCell> tmp = new List<WeatherCell>();
        internal readonly WeatherCell[] Cells = new WeatherCell[Capacity];
        internal int Count { get; private set; }
        // cells and systems beyond Capacity at the last At (never silently dropped from a verdict: a row)
        internal int Overflow { get; private set; }
        internal int BucketsBuilt { get; private set; }

        // the bucket's snapshot by lattice index (P21: the warp tier shares its balanced lattice snapshots; null: Skeleton.At, the same bits)
        private readonly Func<long, SkeletonSnapshot> bucketSnapshot;

        // skeleton: owned by the calling thread (Skeleton.At of the bucket snapshots; on the game path the snapshot worker's thread)
        internal WeatherCellList(Skeleton.Skeleton skeleton, Func<long, SkeletonSnapshot> bucketSnapshot = null)
        {
            sk = skeleton ?? throw new ArgumentNullException("skeleton");
            BucketS = sk.Body.Lattice.KeyframeSeconds;
            body = sk.Body;
            tracks = new AdvectTracks(sk.Catalogue.Steering, body.RadiusM);
            this.bucketSnapshot = bucketSnapshot;
        }

        // the slab heights as troposphere shares (Skeleton's own, from the body's dynamics reference table; Evaluate needs them, the anomaly
        // and front nearness do not depend on them)
        private double zL { get { return body.Ref.WHeightRefM(0) / body.Ref.TroposphereE; } }
        private double zM { get { return body.Ref.WHeightRefM(1) / body.Ref.TroposphereE; } }
        private double zH { get { return body.Ref.WHeightRefM(2) / body.Ref.TroposphereE; } }

        // drive evaluations skipped by the exact pre-rejection, and evaluated (P21 rows)
        internal long DrivesSkipped { get; private set; }
        internal long DrivesEvaluated { get; private set; }

        internal double ParentRatePerM2S
        {
            get
            {
                double side = body.BodyLength(DomainSideE);
                double alive = ObjectsPerDomain / (side * side);
                double life = 0.5 * (LifeMinE + LifeMaxE) / body.Sheet.Stc;
                return alive / life / MuOffspring;
            }
        }

        // a deep cell's raining disc and convective core radius (body m): CellRainAreaE and its non-stratiform share, by s_h
        internal double RainRadiusBodyM { get { return body.BodyLength(Math.Sqrt(CellRainAreaE / Math.PI)); } }
        internal double CoreRadiusBodyM { get { return body.BodyLength(Math.Sqrt(CellRainAreaE * (1.0 - RegimeReference.StratAreaShare) / Math.PI)); } }

        // THE SKELETON-LEVEL DEEP DRIVE D in [0, 1] at a place from a snapshot (see the header)
        internal double Drive(SkeletonSnapshot snap, double latRad, double lonRad)
        {
            double conditional;
            return Drive(snap, latRad, lonRad, out conditional);
        }

        // ... and the conditional drive (the drive given that the parcel is triggered: the cell's top, P21D fix F5)
        internal double Drive(SkeletonSnapshot snap, double latRad, double lonRad, out double conditional)
        {
            double r;
            RegimeDiagnosis.DeepInput di;
            TriggerInputs(snap, latRad, lonRad, out di, out r);
            return RegimeDiagnosis.DeepDrive(di, r, Climate.DeepSpread(latRad, WaterAt(latRad, lonRad)), out conditional);
        }

        private ClimateTable Climate { get { return body.Climate ?? ClimateTable.Reference; } }

        private double WaterAt(double latRad, double lonRad) { return Math.Max(0.0, Math.Min(1.0, body.WaterAt(latRad, lonRad))); }

        // THE TRIGGER'S SKELETON-LEVEL INPUTS at a place (the parcel's excess and the column RH; P21DSpreadExplore measures their spread)
        internal void TriggerInputs(SkeletonSnapshot snap, double latRad, double lonRad, out RegimeDiagnosis.DeepInput di, out double r)
        {
            sk.Sample(snap, latRad, lonRad, scratch);
            double water = WaterAt(latRad, lonRad);
            double hE = Math.Max(0.0, body.HEffAt(latRad, lonRad) * body.Sv);
            double wf = body.WFactor > 0.0 ? body.WFactor : 1.0;
            BodyWeather c = body.RequiredWeather;
            // the skeleton's moisture template (one law with the warp tier's RH, P21)
            double rhLow = SkeletonMoisture.Low(c, body.Climate, latRad, hE, water, scratch.W[0] / wf);
            double rhMid = SkeletonMoisture.Mid(c, body.Climate, latRad, hE, water, scratch.W[1] / wf, scratch.DryMid);
            double rhHigh = SkeletonMoisture.High(c, body.Climate, latRad, hE, water, scratch.W[2] / wf, scratch.DryHigh);
            double tAnom = scratch.TAnomK, warm = Math.Max(0.0, Math.Min(1.0, scratch.WarmFront));
            double t0 = RegimeDiagnosis.ColumnT(c, latRad, hE, tAnom, warm);
            double bIndex, cape;
            RegimeDiagnosis.Convective(c, latRad, hE, t0, rhLow, tAnom, warm, out bIndex, out cape, out di);
            // Column RH for the unbound reference and diagnostics. The body-specific rate uses its setup climate.
            r = RegimeDiagnosis.ColumnRh(c, latRad, tAnom, warm, hE, hE + RdfReference.LevelRefM(0),
                Math.Max(RdfReference.LevelRefM(1), hE + RdfReference.LevelGroundClearE), Math.Max(RdfReference.LevelRefM(2), hE + RdfReference.LevelGroundClearE),
                rhLow, rhMid, rhHigh);
        }

        // THE EXACT PRE-REJECTION (P21, D-P21-1 item 3; P2-v4 4.0 point 4 "hierarchical rejection: buckets whose regional lambda_max is 0
        // (subsidence, no instability) are skipped"). An UPPER BOUND of the parcel's moist-static-energy excess from the cyclone templates
        // alone (no full skeleton sample: no highs, TCs, MCS, balanced winds, Ekman, orography, mass balance): the thermal anomaly and the
        // warm-front nearness exactly as Drive takes them (CycloneTemplates.Evaluate, their only source), the low RH at its clamp RhClimMax
        // (Drive's rhLow is ClimateRh, clamped; the excess grows with RH). P21D: the drive is an expected value over the trigger's spread, so
        // the bound is RegimeDiagnosis.DeepDriveBound at that excess (ES <= P(trigger), M <= 1); a candidate whose bound lies below one
        // quantum can only get q = floor(D x Quantum) / Quantum = 0 and is rejected exactly as Drive would reject it (the list is unchanged bit
        // for bit). The bound is taken 1e-6 below the quantum: both sides carry the normal CDF of Hart 1968 algorithm 5666
        // (RegimeDiagnosis.NormTail, verified to 1e-12) and rounding (P21D-DESIGN-CHECK F7). Returns false: q is 0.
        internal const double BoundMargin = 1e-6;

        // P21D T5 only: every candidate evaluated (the list must equal the pre-rejected one bit for bit)
        internal bool EvaluateEveryCandidate;

        internal bool MayDrive(SkeletonSnapshot snap, double latRad, double lonRad)
        {
            // Skeleton.Sample's own sin / cos, so the in-reach test is the same bits
            double sinLat = DMath.Sin(latRad), cosLat = DMath.Cos(latRad);
            // the thermal anomaly and the warm-front nearness EXACTLY as Skeleton.Sample takes them (CycloneTemplates.Evaluate over the
            // snapshot's templates; both are independent of the slab heights and of the envelope cut), only the RH bounded
            var to = new TemplateOutput();
            to.Clear(0.0);
            CycloneTemplate[] t = snap.Templates;
            if (t != null)
                for (int i = 0; i < t.Length; i++)
                    if (CycloneTemplates.InReach(t[i], sinLat, cosLat, lonRad))
                        CycloneTemplates.Evaluate(t[i], sinLat, cosLat, latRad, lonRad, zL, zM, zH, false, ref to);
            double tAnom = to.TAnom, warm = Math.Max(0.0, Math.Min(1.0, to.WarmFront));
            double hE = Math.Max(0.0, body.HEffAt(latRad, lonRad) * body.Sv);
            BodyWeather c = body.RequiredWeather;
            double t0 = RegimeDiagnosis.ColumnT(c, latRad, hE, tAnom, warm);
            double index, cape;
            RegimeDiagnosis.DeepInput di;
            RegimeDiagnosis.Convective(c, latRad, hE, t0, RdfReference.RhClimMax, tAnom, warm, out index, out cape, out di);
            return RegimeDiagnosis.DeepDriveBound(di.ExcessJ, Climate.DeepSpread(latRad, WaterAt(latRad, lonRad))) >= 1.0 / Quantum - BoundMargin;
        }

        // a Poisson count of mean `mean`, counter-based and exact for any mean: the arrivals of a unit-rate process with exponential gaps
        // -ln(U_k) / mean (U_k = Hash.Draw(h, k)) counted until the unit interval is passed (no exp(-mean) underflow; O(mean) draws)
        internal static int Poisson(double mean, ulong h)
        {
            if (!(mean > 0.0)) return 0;
            double t = 0.0;
            int k = 0;
            while (k < 1000000)
            {
                t += -Math.Log(Math.Max(1e-300, Hash.Draw(h, k))) / mean;
                if (t > 1.0) break;
                k++;
            }
            return k;
        }

        // THE ACCEPTED CELLS OF ONE BUCKET (pure; the snapshot at the bucket's start from the owner's skeleton)
        internal WeatherCell[] Bucket(long b)
        {
            WeatherCell[] got;
            if (buckets.TryGetValue(b, out got)) return got;
            SkeletonSnapshot snap = bucketSnapshot != null ? bucketSnapshot(b) : sk.At(b * BucketS);
            tmp.Clear();
            double area = 4.0 * Math.PI * body.RadiusM * body.RadiusM;
            ulong hb = Hash.Of(body.Seed ^ SaltParent, b, 0, 1);
            int parents = Poisson(ParentRatePerM2S * area * BucketS, hb);
            double stc = body.Sheet.Stc;
            for (int j = 0; j < parents; j++)
            {
                ulong hp = Hash.Of(body.Seed ^ SaltParent, b, j, 2);
                double z = 2.0 * Hash.Draw(hp, 0) - 1.0, lon = Math.PI * (2.0 * Hash.Draw(hp, 1) - 1.0);
                double lat = Math.Asin(z);
                double tp = b * BucketS + BucketS * Hash.Draw(hp, 2);
                double d = 0.0, dTop = 0.0;
                if (EvaluateEveryCandidate || MayDrive(snap, lat, lon))
                {
                    d = Drive(snap, lat, lon, out dTop);
                    DrivesEvaluated++;
                }
                else DrivesSkipped++;
                double q = Math.Floor(d * Quantum) / Quantum;
                if (!(Hash.Draw(hp, 3) < q)) continue;
                long parentId = (long)(Hash.Mix(hp) >> 1);
                int kids = Poisson(MuOffspring, Hash.Of(body.Seed ^ SaltChild, b, j, 4));
                double sigma = body.BodyLength(ClusterSigmaE);
                for (int c = 0; c < kids; c++)
                {
                    ulong hc = Hash.Of(body.Seed ^ SaltChild, b, j * 4096 + c, 3);
                    // Gaussian offset (Box-Muller) in the local east / north plane
                    double r1 = Math.Max(1e-300, Hash.Draw(hc, 0)), a1 = 2.0 * Math.PI * Hash.Draw(hc, 1);
                    double rr = sigma * Math.Sqrt(-2.0 * Math.Log(r1));
                    Vec3d p0 = Sphere.FromLatLon(lat * 180.0 / Math.PI, lon * 180.0 / Math.PI);
                    Vec3d tang = Sphere.Tangent(p0, rr * Math.Cos(a1), rr * Math.Sin(a1));
                    Vec3d pc = Sphere.Move(p0, tang, 1.0, body.RadiusM);
                    double latC, lonC;
                    Sphere.ToLatLon(pc, out latC, out lonC);
                    double life = (LifeMinE + (LifeMaxE - LifeMinE) * Hash.Draw(hc, 2)) / stc;
                    double birth = tp + body.BodyTime(ClusterSpanE) * Hash.Draw(hc, 3);
                    double core = CoreRadiusBodyM, rain = RainRadiusBodyM;
                    // the top from the conditional drive (a triggered storm is a full storm; P21D fix F5)
                    double top = (RegimeReference.CbTopMinE + RegimeReference.CbTopSpanE * dTop) / body.Sv;
                    double w = CellUpdraftE * body.St / body.Sv;
                    double depth = AnvilDepthShare * RdfReference.TropopauseE / body.Sv;
                    double anchorLat = latC * Math.PI / 180.0, anchorLon = lonC * Math.PI / 180.0;
                    // the core's conditional rate by the anchor's surface (Schumacher and Houze 2003 Table 1; linear in the water share)
                    double water = WaterAt(anchorLat, anchorLon);
                    tmp.Add(new WeatherCell
                    {
                        Id = (long)(Hash.Mix(hc) >> 1), ParentId = parentId, Kind = WeatherCellKind.DeepCell, BirthUt = birth, LifeS = life,
                        AnchorLatRad = anchorLat, AnchorLonRad = anchorLon, RadiusM = rain, CoreRadiusM = core,
                        AnvilRadiusM = core * Math.Sqrt(1.0 + w * life / depth), TopM = top, WUp = w,
                        RainMmH = RegimeReference.ConvRainLandMmH + (RegimeReference.ConvRainOceanMmH - RegimeReference.ConvRainLandMmH) * water,
                        Drive = d,
                    });
                }
            }
            got = tmp.ToArray();
            buckets[b] = got;
            BucketsBuilt++;
            return got;
        }

        // THE LIST AT ut: the organised systems of the snapshot at ut (the catalogue's order) and the deep cells alive at ut with their
        // positions and stages (buckets ascending), in that fixed order: a full buffer cuts deep cells, never a system. snapAtUt: the
        // snapshot at ut from the owner's skeleton.
        internal void At(double ut, SkeletonSnapshot snapAtUt)
        {
            Count = 0;
            Overflow = 0;
            AddSystems(snapAtUt);
            double span = body.BodyTime(ClusterSpanE) + LifeMaxE / body.Sheet.Stc;
            long b0 = (long)Math.Floor((ut - span) / BucketS), b1 = (long)Math.Floor(ut / BucketS);
            for (long b = b0; b <= b1; b++)
            {
                foreach (WeatherCell c0 in Bucket(b))
                {
                    if (!(ut >= c0.BirthUt && ut < c0.BirthUt + c0.LifeS)) continue;
                    WeatherCell c = c0;
                    double age = ut - c.BirthUt;
                    c.Stage = Math.Sin(Math.PI * age / c.LifeS);
                    var e = new WeatherEntity
                    {
                        Id = c.Id, BirthUt = c.BirthUt, LifeSeconds = c.LifeS, RadiusM = 0.0, AngularRate = 0.0,
                        BirthAnchor = Sphere.FromLatLon(c.AnchorLatRad * 180.0 / Math.PI, c.AnchorLonRad * 180.0 / Math.PI),
                    };
                    TrackState st;
                    if (tracks.TryTrack(e, ut, out st))
                    {
                        double la, lo;
                        Sphere.ToLatLon(st.Position, out la, out lo);
                        c.LatRad = la * Math.PI / 180.0;
                        c.LonRad = lo * Math.PI / 180.0;
                    }
                    else
                    {
                        c.LatRad = c.AnchorLatRad;
                        c.LonRad = c.AnchorLonRad;
                    }
                    Add(c);
                }
            }
        }

        private void AddSystems(SkeletonSnapshot snapAtUt)
        {
            if (snapAtUt == null) return;
            foreach (SkeletonSystem s in snapAtUt.Systems)
            {
                WeatherCellKind kind;
                switch (s.Kind)
                {
                    case SystemKind.Mcs: kind = WeatherCellKind.Mcs; break;
                    case SystemKind.SquallLine: kind = WeatherCellKind.SquallLine; break;
                    case SystemKind.TropicalCyclone: kind = WeatherCellKind.TropicalCyclone; break;
                    case SystemKind.CycloneNorwegian:
                    case SystemKind.CycloneShapiroKeyser:
                    case SystemKind.SecondaryWave:
                    case SystemKind.PolarLow: kind = WeatherCellKind.Cyclone; break;
                    default: continue;
                }
                double la0, lo0;
                Sphere.ToLatLon(s.Entity.BirthAnchor, out la0, out lo0);
                Add(new WeatherCell
                {
                    Id = s.Id, ParentId = s.ParentId, Kind = kind, BirthUt = s.Entity.BirthUt, LifeS = s.Entity.LifeSeconds, Stage = s.Window,
                    AnchorLatRad = la0 * Math.PI / 180.0, AnchorLonRad = lo0 * Math.PI / 180.0, LatRad = s.LatRad, LonRad = s.LonRad,
                    RadiusM = kind == WeatherCellKind.Mcs || kind == WeatherCellKind.SquallLine ? s.McsRadiusM * Math.Max(1.0, s.Aspect) : s.RadiusM,
                    Drive = s.Window,
                });
            }
        }

        private void Add(WeatherCell c)
        {
            if (Count < Capacity) Cells[Count++] = c;
            else Overflow++;
        }

        // drops the memo of buckets that no list at or after ut can read again (bounded memory)
        internal void Forget(double ut)
        {
            double span = body.BodyTime(ClusterSpanE) + LifeMaxE / body.Sheet.Stc;
            long b0 = (long)Math.Floor((ut - span) / BucketS);
            var old = new List<long>();
            foreach (long b in buckets.Keys) if (b < b0) old.Add(b);
            foreach (long b in old) buckets.Remove(b);
        }
    }
}
