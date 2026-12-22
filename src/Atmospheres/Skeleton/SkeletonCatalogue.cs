using System;
using System.Collections.Generic;
using AtmoSim.Core;
using ReDefinition.Atmospheres.Advection;

namespace ReDefinition.Atmospheres.Skeleton
{
    // ONE LISTED SYSTEM AT A UT (P2-v4 I1 "CELL AND SYSTEM LIST": id, birth UT, life, stage function from 0, birth anchor, position at UT,
    // radius, parent id). A WEATHER entity: it steers the weather state in its area and is never drawn (D-FIELD-1).
    internal sealed class SkeletonSystem
    {
        internal SystemKind Kind;
        internal long Id, ParentId;
        internal int Hs;
        // the Advect() entity (birth anchor, birth UT, life, rigid-frame radius; AngularRate 0: the templates have a fixed rotation, PRE-P18 2a)
        internal WeatherEntity Entity;
        // false for the quasi-stationary subtropical highs (placed by the belts, no track)
        internal bool Tracked;
        internal Vec3d Position;
        internal double LatRad, LonRad;
        // the life fraction 0..1 and the stage window (amplitude 0..1, 0 at birth: no pop)
        internal double Age, Window;
        internal string Stage;
        internal double RadiusM;
        // cyclones: index into SkeletonSnapshot.Templates
        internal int Template = -1;
        // frontal parents: the generation's draw hash and the cut-off flag (SkeletonCatalogue.ParentTemplateAt rebuilds the template at any UT)
        internal ulong DrawHash;
        internal bool HeadOnly;
        internal TropicalCycloneState Tc;
        // MCS / squall line: ellipse axis (rad from east), aspect, strength, radius (m), the steering's east sign (motion)
        internal double AxisRad, Aspect, Strength, McsRadiusM, MotionEast;
        // anticyclones: pressure (Pa, reference), semi-axes (body m)
        internal double PressurePa, AxisEastM, AxisNorthM;
        // migratory highs: the share of the high's own subsidence the warm-conveyor mask removed, returned inside its ellipse (R_h,
        // Skeleton.Renormalise, GEN-1 item 1); 0 for every other system
        internal double RenormR;
    }

    // THE CATALOGUE AT ONE UT (immutable once built).
    internal sealed class SkeletonSnapshot
    {
        internal double Ut;
        internal double DeclinationLag;
        internal readonly List<SkeletonSystem> Systems = new List<SkeletonSystem>();
        internal CycloneTemplate[] Templates;
        // the global mass balance per w level (body m/s; Skeleton.Balance); null = raw w (while the balance itself is measured)
        internal double[] WComp;
        // the cell coefficients the fold guard raised to its bound in this snapshot (Skeleton.Balance; 0 in every measured snapshot, P20)
        internal int WCompClamped;
        // the subtropical subsidence's renormalisation per meridional cell (R_j, Skeleton.Renormalise, GEN-1 item 1): the mid / high levels'
        // sub x (1 - M_s) x (1 + sum_j phi_j R_j) keeps each cell's sub integral; null = no renormalisation
        internal double[] SubR;

        // cyclones (LC1/LC2 parents, secondary waves, polar lows) of a hemisphere whose window exceeds minWindow (P2 T6 count)
        internal int Cyclones(int hs, double minWindow)
        {
            int n = 0;
            foreach (SkeletonSystem s in Systems)
                if (s.Hs == hs && IsCyclone(s.Kind) && s.Window > minWindow) n++;
            return n;
        }

        internal int Count(SystemKind kind)
        {
            int n = 0;
            foreach (SkeletonSystem s in Systems)
                if (s.Kind == kind) n++;
            return n;
        }

        internal static bool IsCyclone(SystemKind k)
        {
            return k == SystemKind.CycloneNorwegian || k == SystemKind.CycloneShapiroKeyser || k == SystemKind.SecondaryWave || k == SystemKind.PolarLow;
        }
    }

    // THE CATALOGUE (PRE-P18 step 3 and 4; S0-PLAN P18 Out "catalogue by counter-based hashes: LC1/LC2 with stages, anticyclones, TC
    // (Holland + bands), MCS/squall; tracks"). Every draw is a counter-based hash of (seed, system type, space bucket, time bucket) (P2 4.0
    // point 1); every position comes from Advect()'s object (track) mode over the climatological steering wind (P16; I1 motion contract P2
    // 310-315): a system is a point with one birth anchor, children included (own anchor, parent id; PRE-P18 C4).
    // PORTED: TemplateTrack / TemplateYields / BuildTemplates / SetupHemisphere [OLD Generator.cs:293-555] with life / s_t, the comb placement
    // as birth anchors, the polar comma as a POLAR LOW type and the secondary wave as an entry with a parent id, the Slot wave train and the
    // dead MatureTerm / FrontTerm dropped; BuildRowBirths [OLD Generator.cs:2154-2216] for the MCS with life / s_t, fixed body-frame sites
    // and Advect tracks (the co-moving SystemRow index, Generator.cs:1797-1928, is dropped: the snapshot is the binned list); the subtropical
    // highs [OLD Generator.cs:629-687]. NEW: the Shapiro-Keyser sequence, migratory highs, TC, the squall-line mode. ("LC1/LC2" of the
    // plan's text = the Norwegian / Shapiro-Keyser kinds here; see the SystemKind header.)
    // STATE: the only state is Advect's track memo (a memo of pure functions; P16's harness checks it) and its hygiene (P18 fix C2): after
    // each snapshot every track that is not alive at that UT is forgotten (AdvectTracks.Forget), and the memo is cleared whole if it ever
    // holds more than P10-v4's 1 024 entities. Neither changes a value. No static state, no ThreadStatic; a snapshot is built per call.
    internal sealed class SkeletonCatalogue
    {
        // salts of the system types (the "system type" coordinate of the hash)
        private const ulong SaltCyclone = 0x1C1C10E5UL, SaltHigh = 0x41A7C0DEUL, SaltTc = 0x7C7C7C7CUL, SaltMcs = 0x5157E3A7UL, SaltSub = 0x5B7A1C0FUL;
        // track memo cap (entities; P10-v4 RAM row 1 024); above it the memo is cleared (values unchanged)
        internal const int MemoCap = SkeletonLayout.TrackMemoEntities;
        // the tracks the memo holds from the last snapshot (forgotten when they are not alive at the next one); guarded by memoGate
        private readonly Dictionary<long, WeatherEntity> memoEntities = new Dictionary<long, WeatherEntity>();
        private readonly object memoGate = new object();

        internal readonly SkeletonBody Body;
        internal readonly ClimatologicalSteering Steering;
        internal readonly Advect Advect;
        private readonly double a;
        // the body's dynamics reference table (D-MOD-1 G1)
        private readonly DynamicsReferenceTable T;

        // trackWind: a test hook only (P16's injected-counter check): the wind Advect's tracks integrate, wrapped around the steering
        internal SkeletonCatalogue(SkeletonBody body, int bodyIndex = 1, Func<ISteeringWind, ISteeringWind> trackWind = null)
        {
            if (body == null) throw new ArgumentNullException("body");
            Body = body;
            T = body.Ref;
            a = body.RadiusM;
            Steering = new ClimatologicalSteering(body);
            ISteeringWind w = trackWind != null ? trackWind(Steering) : Steering;
            // the skeleton steering wind for G-OBJ, and for G-CU / G-F8 in the warp tier (P10-v4 2.5 "skeleton steering wind in W")
            Advect = new Advect(body.Seed, bodyIndex, a, w, w, w);
        }

        private static long IdOf(ulong h) { return (long)(h >> 1); }

        // the life window [OLD Generator.cs:439 with WindowRise 0.3]
        internal double LifeWindow(double u)
        {
            return DMath.SmoothStep(0.0, T.WindowRise, u) * DMath.SmoothStep(1.0, 1.0 - T.WindowRise, u);
        }

        // ================================================================ extratropical cyclones

        private struct CycloneDraw
        {
            internal bool Empty, HeadOnly, ShapiroKeyser;
            internal double Life, Tb, LatBirthAbs, LonBirth, Scale;
            internal ulong Hg;
        }

        // [OLD TemplateTrack, Generator.cs:295-328] one generation of a slot: life (reference 3-7 days / s_t), birth, comb longitude at birth
        // in the rigid pattern frame, birth latitude (the old mid-life latitude moved back by half the life's poleward drift), scale, kinds
        private CycloneDraw Cyclone(int h, int j, long gen)
        {
            var c = new CycloneDraw();
            int hs = h == 0 ? 1 : -1;
            int n = T.CycloneSlots;
            ulong hj = Hash.Of(Body.Seed ^ SaltCyclone, h * 64 + j, 0, 11);
            c.Life = Body.BodyTime(T.CycloneLifeMinE + (T.CycloneLifeMaxE - T.CycloneLifeMinE) * Hash.Draw(hj, 0));
            double off = Hash.Draw(hj, 1) * c.Life;
            c.Tb = off + gen * c.Life;
            double tm = c.Tb + 0.5 * c.Life;
            ulong hg = Hash.Of(Body.Seed ^ SaltCyclone, h * 64 + j, gen, 12);
            c.Hg = hg;
            c.Scale = Body.BodyLength(T.CycloneScaleMinE * DMath.Exp(T.CycloneScaleSpread * Hash.Draw(hg, 20)));
            c.HeadOnly = Hash.Draw(hg, 33) < T.CutOffShare;
            c.ShapiroKeyser = !c.HeadOnly && Hash.Draw(hg, 60) < T.ShapiroKeyserShare;
            double jetLat = Belts.JetLatitude(Body, hs, tm);
            double latMid = jetLat + (Hash.Draw(hg, 1) * 2.0 - 1.0) * T.CycloneLatScatter * c.Scale / a
                            - (c.HeadOnly ? 0.14 + 0.12 * Hash.Draw(hg, 34) : 0.0);
            double drift = Steering.PoleDriftMs * 0.5 * c.Life / a;
            double latMin = c.HeadOnly ? T.CutOffLatMinDeg : T.CycloneLatMinDeg;
            c.LatBirthAbs = DMath.Clamp(latMid - drift, latMin * SkeletonUnits.Deg, T.CycloneLatMaxDeg * SkeletonUnits.Deg);
            double comb = DMath.TwoPi * (j + 0.5 + 0.6 * (Hash.Draw(hg, 0) - 0.5)) / n;
            c.LonBirth = DMath.WrapPi(comb + Reduce(Steering.PatternOmega * c.Tb));
            c.Empty = Hash.Draw(hg, 35) < T.CycloneEmptyShare;
            return c;
        }

        // an angle reduced to [0, 2 pi) in double
        private static double Reduce(double x) { return x - DMath.TwoPi * DMath.Floor(x / DMath.TwoPi); }

        // THE ANALYTIC REFERENCE DRIFT (PRE-P18 2a): inside the rigid band the track is a rotation at the pattern speed plus the uniform poleward
        // drift; the occupancy test uses this form (cheap, pure) instead of the integrated track.
        private void ReferenceDrift(double latBirthAbs, double lonBirth, double tb, double t, out double latAbs, out double lon)
        {
            latAbs = DMath.Min(latBirthAbs + Steering.PoleDriftMs * (t - tb) / a, T.PolarFadeLoDeg * SkeletonUnits.Deg);
            lon = DMath.WrapPi(lonBirth + Reduce(Steering.PatternOmega * (t - tb)));
        }

        // [OLD TemplateYields, Generator.cs:332-359] on the analytic reference drift: a generation yields to an occupied generation of a
        // lower slot that comes within CycloneSpacing (L_i + L_j) of it at any of 8 times of their common life
        private bool Yields(int h, int j, long gen)
        {
            CycloneDraw cj = Cyclone(h, j, gen);
            double t0 = cj.Tb, t1 = cj.Tb + cj.Life;
            for (int i = 0; i < j; i++)
            {
                CycloneDraw c0 = Cyclone(h, i, 0);
                double offI = c0.Tb;
                long g0 = (long)DMath.Floor((t0 - offI) / c0.Life), g1 = (long)DMath.Floor((t1 - offI) / c0.Life);
                for (long gi = g0; gi <= g1; gi++)
                {
                    CycloneDraw ci = Cyclone(h, i, gi);
                    if (ci.Empty) continue;
                    double s0 = DMath.Max(t0, ci.Tb), s1 = DMath.Min(t1, ci.Tb + ci.Life);
                    if (s1 <= s0) continue;
                    double reach = T.CycloneSpacing * (ci.Scale + cj.Scale);
                    for (int k = 0; k < 8; k++)
                    {
                        double t = s0 + (k + 0.5) / 8.0 * (s1 - s0);
                        double laJ, loJ, laI, loI;
                        ReferenceDrift(cj.LatBirthAbs, cj.LonBirth, cj.Tb, t, out laJ, out loJ);
                        ReferenceDrift(ci.LatBirthAbs, ci.LonBirth, ci.Tb, t, out laI, out loI);
                        double cosd = DMath.Sin(laJ) * DMath.Sin(laI) + DMath.Cos(laJ) * DMath.Cos(laI) * DMath.Cos(DMath.WrapPi(loJ - loI));
                        if (DMath.Acos(DMath.Clamp(cosd, -1.0, 1.0)) * a < reach) return true;
                    }
                }
            }
            return false;
        }

        private static WeatherEntity EntityOf(long id, double birth, double life, double latRad, double lonRad, double radiusM)
        {
            return new WeatherEntity
            {
                Id = id,
                BirthUt = birth,
                LifeSeconds = life,
                BirthAnchor = Sphere.FromLatLon(latRad / SkeletonUnits.Deg, lonRad / SkeletonUnits.Deg),
                AngularRate = 0.0,
                RadiusM = radiusM,
            };
        }

        private bool Place(WeatherEntity e, double ut, out Vec3d p, out double lat, out double lon)
        {
            TrackState st;
            p = new Vec3d();
            lat = lon = 0.0;
            if (!Advect.Tracks.TryTrack(e, ut, out st)) return false;
            p = st.Position;
            lat = DMath.Atan2(p.Z, DMath.Sqrt(p.X * p.X + p.Y * p.Y));
            lon = DMath.Atan2(p.Y, p.X);
            return true;
        }

        // the parent's template parameters of a generation
        private void ParentAmplitudes(CycloneDraw c, int hs, double ut, out double amp, out double pAmp, out double bk)
        {
            ulong hg = c.Hg;
            amp = (1.0 + 0.5 * Hash.Draw(hg, 36)) * (1.0 + 0.3 * Belts.Winter(Body, hs, ut));
            pAmp = T.CyclonePressureE * (0.85 + 0.55 * Hash.Draw(hg, 2));
            bk = T.FrontContrastK * (0.8 + 0.5 * Hash.Draw(hg, 5));
        }

        // the clip latitude: fronts fade over CycloneTemplates.ClipFade (10 deg) equatorward of the subtropical-high latitude phi_H (GEN-1
        // item 4, GENERATOR-DESIGN rev 3 5.4 C: the fade [phi_H - 10, phi_H] removes the 8-15 deg front tails; before it the fixed
        // SubtropicalLatDeg - 15 with a 15-deg fade [OLD Generator.cs:378]). phi_H is the seasonal one of PhiH (packed per template).
        private double ClipLat(int hs, double ut) { return PhiH(hs, ut); }

        // phi_H, the one definition the front clip and the secondary-wave gate share: |Belts.HighLatitude| of hemisphere hs at ut (rad,
        // positive; seasonal on a tilted body, SubtropicalLatDeg at obliquity 0)
        private double PhiH(int hs, double ut) { return hs * Belts.HighLatitude(Body, hs, Body.DeclinationLag(ut)); }

        // the tropical cyclone's extratropical fade width poleward of phi_H (deg) [CLAUDE: the old fixed 30-40 deg fade's width]
        internal const double TcFadeDeg = 10.0;

        private CycloneTemplate ParentTemplate(CycloneDraw c, int hs, double lat, double lon, double u, double ut)
        {
            double amp, pAmp, bk;
            ParentAmplitudes(c, hs, ut, out amp, out pAmp, out bk);
            return CycloneTemplates.Build(hs, lat, lon, c.Scale, u, LifeWindow(u), c.Hg, 21, amp, pAmp, bk, ClipLat(hs, ut), c.HeadOnly, c.ShapiroKeyser, a, Body.MinWidthM, T);
        }

        private void AddCyclones(SkeletonSnapshot snap, List<CycloneTemplate> templates, double ut)
        {
            int n = T.CycloneSlots;
            for (int h = 0; h < 2; h++)
            {
                int hs = h == 0 ? 1 : -1;
                for (int j = 0; j < n; j++)
                {
                    CycloneDraw c0 = Cyclone(h, j, 0);
                    long gen = (long)DMath.Floor((ut - c0.Tb) / c0.Life);
                    // the division can round across a border
                    CycloneDraw c = Cyclone(h, j, gen);
                    if (ut < c.Tb) c = Cyclone(h, j, --gen);
                    else if (ut >= c.Tb + c.Life) c = Cyclone(h, j, ++gen);
                    if (c.Empty || Yields(h, j, gen)) continue;
                    long pid = IdOf(c.Hg);
                    var pe = EntityOf(pid, c.Tb, c.Life, hs * c.LatBirthAbs, c.LonBirth, c.Scale);
                    Vec3d pp;
                    double plat, plon;
                    if (!Place(pe, ut, out pp, out plat, out plon)) continue;
                    double u = (ut - c.Tb) / c.Life;
                    CycloneTemplate pt = ParentTemplate(c, hs, plat, plon, u, ut);
                    var ps = new SkeletonSystem
                    {
                        Kind = c.ShapiroKeyser ? SystemKind.CycloneShapiroKeyser : SystemKind.CycloneNorwegian, Id = pid, ParentId = 0, Hs = hs, Entity = pe, Tracked = true,
                        Position = pp, LatRad = plat, LonRad = plon, Age = u, Window = LifeWindow(u), Stage = pt.StageName, RadiusM = c.Scale,
                        Template = templates.Count, DrawHash = c.Hg, HeadOnly = c.HeadOnly,
                    };
                    templates.Add(pt);
                    snap.Systems.Add(ps);
                    if (c.HeadOnly) continue;
                    // ---- POLAR LOW (old polar comma, now a type with its own anchor and parent id) [OLD Generator.cs:383-398]
                    if (Hash.Draw(c.Hg, 37) < T.PolarLowShare)
                        AddChild(snap, templates, c, hs, pe, pid, ut, u, true);
                    // ---- SECONDARY WAVE (an entry with a parent id; interaction template material, fallback (i)) [OLD Generator.cs:399-411]
                    if (Hash.Draw(c.Hg, 40) < T.SecondaryShare)
                        AddChild(snap, templates, c, hs, pe, pid, ut, u, false);
                }
            }
        }

        // GEN-1 item 4 (GENERATOR-DESIGN rev 3, 5.7 with check R5; D-P21D-6 / D-BODY-1: body-generic, from the parent's own triple point
        // and the body's own subtropical-high latitude). Polar lows (Ninomiya 1989 [S], Yanase et al. 2016 [V abstract]): 500-1 000 km
        // reference-equivalent poleward of T (4.5-9 deg on every body by the angle rule), then along -e_c onto the cold side of the cold
        // front's extension (n <= -2 Wc, the ColdSector onset); water >= 0.9 at the birth point, otherwise none. Scale >= 200 km
        // reference-equivalent (Rasmussen and Turner 2003 [S]).
        internal const double PolarLowOffsetMinE = 500000.0, PolarLowOffsetSpanE = 500000.0;
        internal const double PolarLowSideWc = 2.0, PolarLowWater = 0.9, PolarLowMinScaleE = 200000.0;
        // the step onto the cold side lands 0.02 Wc beyond the gate, so the frame round trip cannot put it back on the gate
        private const double PolarLowSideMarginWc = 0.02;

        // The child's birth point in the parent's frame at the child's birth UT tb; false = no child (a gate failed). Polar lows: the rule
        // above. Secondary waves: on the cold-front band at (0.3-0.5) Lc from T (before GEN-1 item 4: 0.7-0.9), born only poleward of the
        // subtropical-high latitude phi_H at tb (PhiH; [CLAUDE], the body-generic form of 30 deg). The wave sits on the band's straight
        // tangent at T (n_raw = 0), not on the curved band (n = 0 lies Kappa x along^2 toward the warm side, up to ~0.6 Wc at 0.5 Lc).
        // Both rules use the parent's own template at tb, before ChainFamily bends its band (ChainTo changes Kappa and Lc in the
        // snapshot), so "n <= -2 Wc" holds in the parent's own frame; kept so for determinism.
        private bool ChildBirthPoint(in CycloneTemplate pt, ulong hg, int hs, double tb, bool polar, out double clat, out double clon)
        {
            if (polar)
            {
                double d = Body.BodyLength(PolarLowOffsetMinE + PolarLowOffsetSpanE * Hash.Draw(hg, 38)) / a;
                double lat0 = DMath.Clamp(pt.LatT + hs * d, -88.0 * SkeletonUnits.Deg, 88.0 * SkeletonUnits.Deg);
                double px, py;
                CycloneTemplates.LatLonToFrame(pt, lat0, pt.LonT, out px, out py);
                double n = CycloneTemplates.FrontNormal(pt, px, py);
                if (n > -PolarLowSideWc * pt.Wc)
                {
                    double s = n + (PolarLowSideWc + PolarLowSideMarginWc) * pt.Wc;
                    px -= s * pt.CosTc;
                    py += s * pt.SinTc;
                }
                CycloneTemplates.FrameToLatLon(pt, px, py, out clat, out clon);
                return Body.WaterAt(clat, clon) >= PolarLowWater;
            }
            double along = (0.3 + 0.2 * Hash.Draw(hg, 53)) * pt.Lc;
            CycloneTemplates.FrameToLatLon(pt, along * -pt.SinTc, along * -pt.CosTc, out clat, out clon);
            return hs * clat >= PhiH(hs, tb);
        }

        // THE PARENT'S TEMPLATE AT ANY UT from its listed system (tests: the children's birth rules are checked against it). Null-safe:
        // false for a system that is not a frontal parent or has no track at ut.
        internal bool ParentTemplateAt(SkeletonSystem parent, double ut, out CycloneTemplate t)
        {
            t = default(CycloneTemplate);
            if (parent == null || (parent.Kind != SystemKind.CycloneNorwegian && parent.Kind != SystemKind.CycloneShapiroKeyser)) return false;
            WeatherEntity pe = parent.Entity;
            var c = new CycloneDraw
            {
                Life = pe.LifeSeconds, Tb = pe.BirthUt, Hg = parent.DrawHash, Scale = pe.RadiusM, HeadOnly = parent.HeadOnly,
                ShapiroKeyser = parent.Kind == SystemKind.CycloneShapiroKeyser,
            };
            Vec3d p;
            double lat, lon;
            if (!Place(pe, ut, out p, out lat, out lon)) return false;
            t = ParentTemplate(c, parent.Hs, lat, lon, (ut - c.Tb) / c.Life, ut);
            return true;
        }

        private void AddChild(SkeletonSnapshot snap, List<CycloneTemplate> templates, CycloneDraw c, int hs, WeatherEntity pe, long pid, double ut,
            double u, bool polar)
        {
            double birthAge = polar ? T.PolarLowBirthAge : T.SecondaryBirthAge;
            double endAge = polar ? T.PolarLowEndAge : 1.0;
            if (u < birthAge || u > endAge) return;
            double tb = c.Tb + birthAge * c.Life;
            // the birth anchor: the old parent-frame position at the child's birth UT (PRE-P18 C4)
            Vec3d bp;
            double blat, blon;
            if (!Place(pe, tb, out bp, out blat, out blon)) return;
            CycloneTemplate parentAtBirth = ParentTemplate(c, hs, blat, blon, birthAge, tb);
            double clat, clon;
            if (!ChildBirthPoint(parentAtBirth, c.Hg, hs, tb, polar, out clat, out clon)) return;
            ulong ch = Hash.Of(c.Hg, polar ? 0xC0AA11 : 0x5EC0DD, 0, 16);
            long cid = IdOf(ch);
            double life = (endAge - birthAge) * c.Life;
            // polar lows: at least 200 km reference-equivalent (Rasmussen and Turner 2003 [S]: 200-1 000 km; GEN-1 item 4, 5.7)
            double scale = polar
                ? DMath.Max(DMath.Max(c.Scale * (0.25 + 0.15 * Hash.Draw(c.Hg, 39)), 4.0 * Body.MinWidthM), Body.BodyLength(PolarLowMinScaleE))
                : 0.6 * c.Scale;
            var ce = EntityOf(cid, tb, life, clat, clon, scale);
            Vec3d cp;
            double lat, lon;
            if (!Place(ce, ut, out cp, out lat, out lon)) return;
            double amp, pAmp, bk;
            ParentAmplitudes(c, hs, ut, out amp, out pAmp, out bk);
            double w = LifeWindow(u);
            double wc, uc;
            if (polar)
            {
                // grows over 0.3 of the parent's life and fades with its decay [OLD Generator.cs:396]
                wc = w * DMath.SmoothStep(0.2, 0.5, u) * (1.0 - DMath.SmoothStep(0.8, 0.95, u));
                uc = 0.45;
            }
            else
            {
                wc = w * DMath.SmoothStep(0.4, 0.65, u);
                uc = DMath.Clamp((u - 0.4) * 1.2, 0.0, 0.5);
            }
            CycloneTemplate ct = CycloneTemplates.Build(hs, lat, lon, scale, uc, wc, c.Hg, polar ? 41 : 54, (polar ? 0.8 : 0.9) * amp,
                (polar ? 0.3 : 0.5) * pAmp, (polar ? 0.3 : 0.6) * bk, ClipLat(hs, ut), false, false, a, Body.MinWidthM, T);
            snap.Systems.Add(new SkeletonSystem
            {
                Kind = polar ? SystemKind.PolarLow : SystemKind.SecondaryWave, Id = cid, ParentId = pid, Hs = hs, Entity = ce, Tracked = true,
                Position = cp, LatRad = lat, LonRad = lon, Age = (ut - tb) / life, Window = wc, Stage = ct.StageName, RadiusM = scale,
                Template = templates.Count,
            });
            templates.Add(ct);
        }

        // THE FAMILY [OLD Generator.cs:542-553]: each parent's band runs to the triple point of the nearest parent to its WEST in the same
        // hemisphere (found in the catalogue by position, PRE-P18 "neighbour taken from the new catalogue (ids, not slot index)")
        private static void ChainFamily(SkeletonSnapshot snap, CycloneTemplate[] t)
        {
            var parents = new List<SkeletonSystem>();
            foreach (SkeletonSystem s in snap.Systems)
                if (s.Kind == SystemKind.CycloneNorwegian || s.Kind == SystemKind.CycloneShapiroKeyser) parents.Add(s);
            var lat = new double[t.Length];
            var lon = new double[t.Length];
            var amp = new double[t.Length];
            for (int i = 0; i < t.Length; i++) { lat[i] = t[i].LatT; lon[i] = t[i].LonT; amp[i] = t[i].Amp; }
            foreach (SkeletonSystem p in parents)
            {
                SkeletonSystem west = null;
                double best = double.MaxValue;
                foreach (SkeletonSystem q in parents)
                {
                    if (q == p || q.Hs != p.Hs || t[q.Template].HeadOnly) continue;
                    double dw = DMath.WrapPi(p.LonRad - q.LonRad);
                    if (dw > 0.0 && dw < best) { best = dw; west = q; }
                }
                if (west == null) continue;
                double qx, qy;
                CycloneTemplates.LatLonToFrame(t[p.Template], lat[west.Template], lon[west.Template], out qx, out qy);
                CycloneTemplates.ChainTo(ref t[p.Template], qx, qy, DMath.SmoothStep(0.0, 0.3, amp[west.Template]));
            }
        }

        // ================================================================ anticyclones

        private void AddSubtropicalHighs(SkeletonSnapshot snap, double ut)
        {
            int nh = T.SubtropicalHighsPerHemisphere;
            double ax = Belts.HighSemiAxisM(Body);
            for (int h = 0; h < 2; h++)
            {
                int hs = h == 0 ? 1 : -1;
                double lat = Belts.HighLatitude(Body, hs, snap.DeclinationLag);
                for (int k = 0; k < nh; k++)
                {
                    ulong hk = Hash.Of(Body.Seed ^ SaltSub, h * 64 + k, 0, 17);
                    // the ellipse's maximum sits 0.3 semi-axis east of the listed longitude [OLD Generator.cs:680]
                    double lon = DMath.WrapPi(Body.HighLongitudes[h * nh + k] + 0.3 * ax / (a * DMath.Cos(lat)));
                    var e = EntityOf(IdOf(hk), double.NegativeInfinity, double.PositiveInfinity, lat, lon, ax);
                    snap.Systems.Add(new SkeletonSystem
                    {
                        Kind = SystemKind.SubtropicalHigh, Id = IdOf(hk), Hs = hs, Entity = e, Tracked = false, Position = e.BirthAnchor,
                        LatRad = lat, LonRad = lon, Age = 0.5, Window = 1.0, Stage = "quasi-stationary", RadiusM = ax,
                        PressurePa = T.SubtropicalHighPressureE, AxisEastM = ax, AxisNorthM = 0.45 * ax,
                    });
                }
            }
        }

        // MIGRATORY HIGHS [NEW]: one candidate per gap of the storm-track comb and generation, in the gap between slots j and j + 1, 8 deg
        // equatorward of the jet; tracked by the same steering, so it stays in its gap.
        private void AddMigratoryHighs(SkeletonSnapshot snap, double ut)
        {
            int n = T.CycloneSlots;
            for (int h = 0; h < 2; h++)
            {
                int hs = h == 0 ? 1 : -1;
                for (int j = 0; j < n; j++)
                {
                    ulong hj = Hash.Of(Body.Seed ^ SaltHigh, h * 64 + j, 0, 13);
                    double life = Body.BodyTime(T.CycloneLifeMinE + (T.CycloneLifeMaxE - T.CycloneLifeMinE) * Hash.Draw(hj, 0));
                    double off = Hash.Draw(hj, 1) * life;
                    long gen = (long)DMath.Floor((ut - off) / life);
                    double tb = off + gen * life;
                    if (ut < tb) { gen--; tb = off + gen * life; }
                    else if (ut >= tb + life) { gen++; tb = off + gen * life; }
                    ulong hg = Hash.Of(Body.Seed ^ SaltHigh, h * 64 + j, gen, 14);
                    if (Hash.Draw(hg, 0) >= T.MigratoryHighShare) continue;
                    double scale = Body.BodyLength(T.CycloneScaleMinE * (0.8 + 0.4 * Hash.Draw(hg, 1)) * DMath.Exp(T.CycloneScaleSpread * Hash.Draw(hg, 2)));
                    double latMid = Belts.JetLatitude(Body, hs, tb + 0.5 * life) - (T.MigratoryHighLatOffsetDeg + 4.0 * (Hash.Draw(hg, 3) - 0.5)) * SkeletonUnits.Deg;
                    double latB = DMath.Clamp(latMid - Steering.PoleDriftMs * 0.5 * life / a, T.RigidBandHiDeg * SkeletonUnits.Deg, T.CycloneLatMaxDeg * SkeletonUnits.Deg);
                    double comb = DMath.TwoPi * (j + 1.0 + 0.2 * (Hash.Draw(hg, 4) - 0.5)) / n;
                    double lonB = DMath.WrapPi(comb + Reduce(Steering.PatternOmega * tb));
                    long id = IdOf(hg);
                    var e = EntityOf(id, tb, life, hs * latB, lonB, scale);
                    Vec3d p;
                    double lat, lon;
                    if (!Place(e, ut, out p, out lat, out lon)) continue;
                    double u = (ut - tb) / life;
                    snap.Systems.Add(new SkeletonSystem
                    {
                        Kind = SystemKind.MigratoryHigh, Id = id, Hs = hs, Entity = e, Tracked = true, Position = p, LatRad = lat, LonRad = lon,
                        Age = u, Window = LifeWindow(u), Stage = "migratory", RadiusM = scale,
                        PressurePa = T.MigratoryHighPressureE * (0.8 + 0.4 * Hash.Draw(hg, 5)), AxisEastM = scale, AxisNorthM = scale,
                    });
                }
            }
        }

        // ================================================================ tropical cyclones (NEW)

        private void AddTropicalCyclones(SkeletonSnapshot snap, double ut)
        {
            double bucket = Body.BodyTime(T.TcBucketE);
            double lifeMin = Body.BodyTime(T.TcLifeMinE), lifeMax = Body.BodyTime(T.TcLifeMaxE);
            int backs = 1 + (int)DMath.Floor(lifeMax / bucket);
            long bF = (long)DMath.Floor(ut / bucket);
            double sector = DMath.TwoPi / T.TcSectors;
            for (int h = 0; h < 2; h++)
            {
                int hs = h == 0 ? 1 : -1;
                for (long bk = bF - backs; bk <= bF; bk++)
                {
                    for (int k = 0; k < T.TcSectors; k++)
                    {
                        ulong hk = Hash.Of(Body.Seed ^ SaltTc, h * 64 + k, bk, 15);
                        double draw = Hash.Draw(hk, 0);
                        if (draw >= T.TcGenesisShare) continue;
                        double t0 = bk * bucket + bucket * Hash.Draw(hk, 1);
                        double life = lifeMin + (lifeMax - lifeMin) * Hash.Draw(hk, 2);
                        if (ut < t0 || ut > t0 + life) continue;
                        double lat0 = hs * (T.TcGenesisLatMinDeg + (T.TcGenesisLatMaxDeg - T.TcGenesisLatMinDeg) * Hash.Draw(hk, 3)) * SkeletonUnits.Deg;
                        double lon0 = -DMath.Pi + (k + Hash.Draw(hk, 4)) * sector;
                        // genesis over warm water: the draw lies below the share times the water share at the birth place, in the hemisphere's
                        // warm season [CLAUDE: no season for an obliquity-0 body]
                        double season = 1.0 - 0.5 * Belts.Winter(Body, hs, t0);
                        if (draw >= T.TcGenesisShare * Body.WaterAt(lat0, lon0) * season) continue;
                        long id = IdOf(hk);
                        var e = EntityOf(id, t0, life, lat0, lon0, 0.0);
                        Vec3d p;
                        double lat, lon;
                        if (!Place(e, ut, out p, out lat, out lon)) continue;
                        double v = (ut - t0) / life;
                        // intensity: the life window, weakened over land and in the extratropics [CLAUDE]: the extratropical fade runs over
                        // [phi_H, phi_H + 10 deg] of the body's seasonal subtropical-high latitude (generator audit 2026-12-21 #10; before
                        // it the fixed 30-40 deg, the same on an obliquity-0 body)
                        double la = lat < 0.0 ? -lat : lat;
                        double phiH = PhiH(hs, ut);
                        double w = DMath.SmoothStep(0.0, 0.3, v) * (1.0 - DMath.SmoothStep(0.7, 1.0, v)) * (0.3 + 0.7 * Body.WaterAt(lat, lon))
                                   * (1.0 - DMath.SmoothStep(phiH, phiH + TcFadeDeg * SkeletonUnits.Deg, la));
                        TropicalCycloneState tc = TropicalCyclones.Build(Body, hs, lat, lon, hk, w);
                        e.RadiusM = tc.ReachM;
                        snap.Systems.Add(new SkeletonSystem
                        {
                            Kind = SystemKind.TropicalCyclone, Id = id, Hs = hs, Entity = e, Tracked = true, Position = p, LatRad = lat, LonRad = lon,
                            Age = v, Window = w, Stage = v < 0.3 ? "intensifying" : (v < 0.7 ? "mature" : "decaying"), RadiusM = tc.ReachM, Tc = tc,
                        });
                    }
                }
            }
        }

        // ================================================================ MCS and squall lines

        // [OLD BuildRowBirths, Generator.cs:2154-2216] births per (row, column, bucket) with values FROZEN AT BIRTH; presence = the belt at the
        // birth place and time (skeleton-level, P2 116-119; the old itczM factor is gone with itczM); sites fixed in the body frame (no
        // co-moving index), positions from Advect tracks.
        private void AddMcs(SkeletonSnapshot snap, double ut)
        {
            double rowH = Body.BodyLength(T.McsRowE) / a;
            double bucket = Body.BodyTime(T.McsBucketE);
            double lifeMin = Body.BodyTime(T.McsLifeMinE), lifeSpan = Body.BodyTime(T.McsLifeMaxE - T.McsLifeMinE);
            int backs = 1 + (int)DMath.Floor((lifeMin + lifeSpan) / bucket);
            long bF = (long)DMath.Floor(ut / bucket);
            double latMax = T.McsLatMaxDeg * SkeletonUnits.Deg;
            long jMax = (long)DMath.Floor(latMax / rowH);
            double share = T.McsShare;
            for (long bk = bF - backs; bk <= bF; bk++)
            {
                for (long j = -jMax - 1; j <= jMax; j++)
                {
                    double latC = (j + 0.5) * rowH;
                    if (latC > latMax || latC < -latMax) continue;
                    double cosC = DMath.Cos(latC);
                    long nj = (long)DMath.Floor(DMath.TwoPi * cosC / rowH);
                    if (nj < 1) nj = 1;
                    double dlon = DMath.TwoPi / nj;
                    for (long ci = 0; ci < nj; ci++)
                    {
                        ulong hs = Hash.Of(Body.Seed ^ SaltMcs, j, ci, bk);
                        double draw = Hash.Draw(hs, 0);
                        if (draw >= share) continue;
                        double t0 = bk * bucket + bucket * Hash.Draw(hs, 2);
                        double life = lifeMin + lifeSpan * Hash.Draw(hs, 1);
                        if (ut < t0 || ut > t0 + life) continue;
                        double lon0 = DMath.WrapPi(-DMath.Pi + (ci + 0.5 + 0.7 * (Hash.Draw(hs, 3) - 0.5)) * dlon);
                        double lat0 = latC + 0.7 * (Hash.Draw(hs, 4) - 0.5) * rowH;
                        double belt0, sub0;
                        Belts.At(Body, lat0, lon0, t0, out belt0, out sub0);
                        double margin = share * belt0 - draw;
                        if (margin <= 0.0) continue;
                        bool squall = Hash.Draw(hs, 9) < T.SquallShare;
                        double radius = rowH * a * (T.McsRadiusMin + (T.McsRadiusMax - T.McsRadiusMin) * Hash.Draw(hs, 5));
                        double aspect = squall ? T.SquallAspectMin + T.SquallAspectSpan * Hash.Draw(hs, 10) : 1.0 + 0.8 * Hash.Draw(hs, 7);
                        // squall line: the line lies across the steering (zonal in the tropics: a north-south line) [CLAUDE]
                        double axis = squall ? DMath.HalfPi + 0.3 * (Hash.Draw(hs, 11) - 0.5) : DMath.Pi * Hash.Draw(hs, 6);
                        long id = IdOf(hs);
                        var e = EntityOf(id, t0, life, lat0, lon0, radius * aspect);
                        Vec3d p;
                        double lat, lon;
                        if (!Place(e, ut, out p, out lat, out lon)) continue;
                        double u = (ut - t0) / life;
                        double env = DMath.SmoothStep(0.0, 0.25, u) * (1.0 - DMath.SmoothStep(0.75, 1.0, u));
                        double se, sn;
                        Steering.AtLatitude(lat, out se, out sn);
                        snap.Systems.Add(new SkeletonSystem
                        {
                            Kind = squall ? SystemKind.SquallLine : SystemKind.Mcs, Id = id, Hs = lat >= 0.0 ? 1 : -1, Entity = e, Tracked = true,
                            Position = p, LatRad = lat, LonRad = lon, Age = u, Window = env,
                            Stage = u < 0.25 ? "growing" : (u < 0.75 ? "mature" : "dissipating"), RadiusM = radius * aspect,
                            AxisRad = axis, Aspect = aspect, McsRadiusM = radius, MotionEast = se >= 0.0 ? 1.0 : -1.0,
                            Strength = (0.75 + 0.5 * Hash.Draw(hs, 8)) * DMath.SmoothStep(0.0, 0.1 * share, margin),
                        });
                    }
                }
            }
        }

        // ================================================================ the snapshot

        // THE CATALOGUE AT ut (pure; the only state touched is the track memo). The list order is fixed: cyclones by hemisphere and slot,
        // subtropical highs, migratory highs, TCs, MCS.
        internal SkeletonSnapshot At(double ut)
        {
            if (double.IsNaN(ut) || double.IsInfinity(ut)) throw new ArgumentOutOfRangeException("ut");
            var snap = new SkeletonSnapshot { Ut = ut, DeclinationLag = Body.DeclinationLag(ut) };
            var templates = new List<CycloneTemplate>();
            AddCyclones(snap, templates, ut);
            snap.Templates = templates.ToArray();
            ChainFamily(snap, snap.Templates);
            // the envelope pairs' constants, the subtropical cut taken at the triple point (D-P18-2); then each template's own compensation
            // (GENERATOR-DESIGN 5.1 (C)), on the final band (after ChainFamily) and the final envelope amplitude
            double zM = T.WHeightRefM(1) / T.TroposphereE, zH = T.WHeightRefM(2) / T.TroposphereE;
            for (int i = 0; i < snap.Templates.Length; i++)
            {
                double belt, sub;
                Belts.At(Body, snap.Templates[i].LatT, snap.Templates[i].LonT, ut, out belt, out sub);
                CycloneTemplates.SetEnvelope(ref snap.Templates[i], sub);
                CycloneTemplates.SetCompensation(ref snap.Templates[i], T, zM, zH);
            }
            AddSubtropicalHighs(snap, ut);
            AddMigratoryHighs(snap, ut);
            AddTropicalCyclones(snap, ut);
            AddMcs(snap, ut);
            ForgetDead(snap);
            return snap;
        }

        // THE MEMO HYGIENE (P18 fix C2): every track the memo held from earlier snapshots that is not in this one is forgotten; then the cap.
        // Every track placed while building this snapshot belongs to a listed system (a child's birth reads its parent's track, and the
        // parent is listed), so after this call the memo holds the listed systems' tracks only (~60, each <= life / 300 s + 1 states).
        private void ForgetDead(SkeletonSnapshot snap)
        {
            lock (memoGate)
            {
                var alive = new HashSet<long>();
                foreach (SkeletonSystem s in snap.Systems)
                {
                    if (!s.Tracked) continue;
                    alive.Add(s.Id);
                    memoEntities[s.Id] = s.Entity;
                }
                var dead = new List<long>();
                foreach (KeyValuePair<long, WeatherEntity> kv in memoEntities)
                    if (!alive.Contains(kv.Key)) dead.Add(kv.Key);
                foreach (long id in dead)
                {
                    Advect.Tracks.Forget(memoEntities[id]);
                    memoEntities.Remove(id);
                }
                if (Advect.Tracks.MemoEntities > MemoCap)
                {
                    Advect.Tracks.Clear();
                    memoEntities.Clear();
                }
            }
        }
    }
}
