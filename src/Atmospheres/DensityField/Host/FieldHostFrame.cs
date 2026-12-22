using System;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // S0 P07 (P4-v4 WP1 FRAME CORE, cut to S0's flight camera): the CPU side of the game's S0 field host, in DOUBLE and without an engine
    // call, so the unit tests run it against the weather player's harness values (FieldScene). Per frame it turns the game's world pose
    // (camera, body, sun; KSP's floating origin and the body's rotation included) into the BODY FRAME of MarchCamera (+Z north pole, +X
    // latitude 0 / longitude 0, +Y latitude 0 / longitude 90 E, metres from the body centre), builds the march constants with
    // MarchConstants.Build (the shell constants c = |o|^2 - r^2 in double, o as two floats), the previous frame's camera for the
    // reprojection, the STBN slice, the reconstruction slot and the Halton jitter exactly as FieldScene's timed recon_9 cell does, and
    // the sun in the stub place's local frame (I9 stand-in: the game's sun direction, no sky light model).
    //
    // NOT here (named so the stand-ins are not mistaken for the plan's parts): I12 (P15: RenderUt / WeatherUt / rate classes; the host
    // passes the game's UT as RenderUt's stand-in, FieldScene.SetTime(double)'s role), the map-view / tracking-station camera (scaled space,
    // MarchCamera.BodyFrameFromScaled; P07 draws in flight only) and the footprint mode's Cut ramp (P16 / P15). The history reset at a
    // camera cut is CutReset (A1 R2), fed by the game host from the shared frame.
    // THE BODY FRAME FROM THE GAME'S OWN GEOGRAPHY (P07 review B1). Unity's world is LEFT-handed: numerically transform.right =
    // Cross(up, forward), and with KSP's east-positive longitudes the longitude-90 point lies at -Cross(north, lon0). The body frame's
    // axes are therefore taken from the game's three surface points each (X = longitude 0, Y = longitude 90 E, Z = north, orthonormalised
    // by Gram-Schmidt), NOT Y = Cross(Z, X): the world -> body map then has determinant -1 in Unity's world and turns its left-handed
    // numbers into the right-handed body frame MarchCamera computes in (Right = Cross(Forward, up)). The camera's right, the geography,
    // the wind and the sun come out together. WorldHandedness records the world's numeric handedness (-1 in Unity, +1 in a right-handed
    // world); it is information, the camera check (HostFrame.RightAgreement) is the gate.
    internal sealed class BodyFrame
    {
        internal readonly Double3 Origin, X, Y, Z;
        // sign of Cross(Z, X) . Y in world numbers: -1 = a left-handed world (Unity, KSP), +1 = right-handed
        internal readonly double WorldHandedness;
        // the game's longitude-90 direction against the orthonormalised Y (1 = the three points are orthogonal as a sphere's are)
        internal readonly double Orthogonality;
        // S0 P09 (I11-S capture): the game's three surface points as given, so a capture rebuilds the frame bit for bit
        internal readonly Double3 Lat0Lon0, Lat0Lon90, NorthPole;

        private BodyFrame(Double3 origin, Double3 x, Double3 y, Double3 z, double handedness, double orthogonality, Double3 p0, Double3 p90, Double3 pn)
        {
            Origin = origin;
            X = x;
            Y = y;
            Z = z;
            WorldHandedness = handedness;
            Orthogonality = orthogonality;
            Lat0Lon0 = p0;
            Lat0Lon90 = p90;
            NorthPole = pn;
        }

        // From the body's world position and three world points the game names: latitude 0 / longitude 0, latitude 0 / longitude 90 and
        // the north pole (CelestialBody.GetWorldSurfacePosition at altitude 0).
        internal static BodyFrame FromSurfacePoints(Double3 bodyWorld, Double3 lat0Lon0, Double3 lat0Lon90, Double3 northPole)
        {
            Double3 z = (northPole - bodyWorld).Normalized;
            Double3 a = lat0Lon0 - bodyWorld;
            Double3 x = (a - z * Double3.Dot(a, z)).Normalized;
            Double3 b = lat0Lon90 - bodyWorld;
            Double3 y = (b - z * Double3.Dot(b, z) - x * Double3.Dot(b, x)).Normalized;
            double hand = Math.Sign(Double3.Dot(Double3.Cross(z, x), y));
            return new BodyFrame(bodyWorld, x, y, z, hand, Double3.Dot(b.Normalized, y), lat0Lon0, lat0Lon90, northPole);
        }

        // A world point in the body frame (double).
        internal Double3 Point(Double3 world)
        {
            Double3 r = world - Origin;
            return new Double3(Double3.Dot(r, X), Double3.Dot(r, Y), Double3.Dot(r, Z));
        }

        // A world direction in the body frame.
        internal Double3 Direction(Double3 world)
        {
            return new Double3(Double3.Dot(world, X), Double3.Dot(world, Y), Double3.Dot(world, Z));
        }
    }

    // The world pose of one frame as the game gives it (Unity world, double where the game has double).
    internal struct HostPose
    {
        internal Double3 CameraWorld, ForwardWorld, UpWorld, RightWorld;
        internal Double3 SunWorld;          // the lighting star's world position (GameGlobals.StarOf of the body)
        internal double SunRadiusM;         // GF2 fix: the star's radius (the game's CelestialBody.Radius; 0 = a point sun)
        internal BodyFrame Body;
        internal double FovYDeg;
        internal int Width, Height;         // the camera's internal pixels (the march's resolution)
        internal double DisplayHeight;      // the display's rows (theta_disp, D3-P05 THETA_DISP)
        internal double RenderUt;           // the game's UT (stand-in for P15's RenderUt)
    }

    // One frame's result for the renderer.
    internal sealed class HostFrame
    {
        internal MarchCamera Camera;
        internal MarchConstants Constants, Previous;
        internal Double3 Delta;             // o - o_prev in the body frame (m)
        internal float SunEast, SunNorth, SunUp;
        // GF2 fix: sin of the star's angular radius seen from the body (its disc sets in over +-alpha at a sample's limb; 0 = a point)
        internal float SunSinRadius;
        internal int Slice, Slot, Cell;
        internal float JitterX, JitterY;
        internal bool HistoryValid;
        internal double DtUt;               // game seconds since the previous frame (the clouds' reprojection shift)
        internal double RightAgreement;     // dot(the game camera's right in the body frame, MarchCamera.Right): +1 expected
        internal long Index;                // the frame core's frame index of this frame (slice, slot and jitter follow from it)
    }

    internal sealed class FieldHostFrame
    {
        // FieldScene's reconstruction (S0-PLAN FS3 (2), recon_9): cell 3, new-sample weight 0.25, the slot order.
        internal const int Cell = 3;
        internal const float NewWeight = 0.25f;
        internal static readonly int[] SlotOrder = { 0, 4, 8, 1, 5, 6, 2, 3, 7 };
        // gf-pkg-5 item 4 (owner-approved lever "fewer rays per frame", a switch until measured; default the cell above): SparseCell 4 marches
        // one pixel of every 4 x 4 block per frame (1/16 of the screen instead of 1/9, 44 % fewer rays); the rest is the temporal
        // reconstruction's as today (Accumulate, the lattice layout and the fade are written for any cell n). [CLAUDE] the 4 x 4 slot
        // order: the Bayer matrix's ranks (each 2 x 2 quarter visited once in every 4 frames)
        // gf-pkg-6 item 3 (weather player field-i1 -fiMotion, a 20 deg/s pan and a 300 m/s flight at 60 fps against each cell's converged
        // still): cell 4 smears under motion, sharpness (opacity gradients, moving / still) flight_20km .82-.88 vs cell 3's .93-.95,
        // low_above .76-.79 vs .93-.95, error +5-26 %; the bar [CLAUDE] (error <= 1.25 x cell 3's and sharpness >= cell 3's - .05) is
        // missed, so the default stayed off.
        // D-GF-80 (OWNER 12-21 "Überall + V1b"; SAV-1, sav0 071553: cell 4 saves 3.0-3.7 ms march in the heavy poses): cell 4 with the V1b
        // variance clip (FieldHostRenderer.ReconVarianceClip) is THE PRODUCT DEFAULT everywhere; cell 3 (the box clamp) stays a compare
        // switch (SparseRays off, ReconVarianceClip off: the S0 state coarse_cell3)
        internal const int SparseCell = 4;
        internal static readonly int[] SlotOrder4 = { 0, 10, 2, 8, 5, 15, 7, 13, 1, 11, 3, 9, 4, 14, 6, 12 };
        internal const bool SparseRaysDefault = true;
        internal static volatile bool SparseRays = SparseRaysDefault;

        // SAV-1 item 0 (d) THE MOTION TOOL'S REFERENCE (SAVINGS-DESIGN rev 2 6: R = the pose rendered still with cell 1, every pixel marched
        // every frame, >= 64 accumulated jittered frames): a player-only switch, over SparseRays; never set in the game
        internal const int FullCell = 1;
        internal static volatile bool FullRays;

        // the cell of the next frame (the switch read once per frame)
        internal static int ActiveCell { get { return FullRays ? FullCell : SparseRays ? SparseCell : Cell; } }

        // the slot of frame index i in a cell n (1: 0, 3: SlotOrder, 4: SlotOrder4)
        internal static int SlotOf(long i, int n)
        {
            if (n == FullCell) return 0;
            return n == SparseCell ? SlotOrder4[(int)(i % 16)] : SlotOrder[(int)(i % 9)];
        }
        // FieldScene's temporal weight under motion (_FsTemporalMotion): 0.5 over 0.5 .. 1 px / frame.
        internal const float MotionWeight = 0.5f, MotionPx = 0.5f;

        private PlaceFrame place;
        private OccupiedRegion region;
        private readonly MarchSettings settings;
        private readonly float lvM;
        private MarchCamera prevCam;
        private MarchConstants prevK;
        private double prevUt = double.NaN;
        private long frame;

        internal FieldHostFrame(PlaceFrame place, OccupiedRegion region, MarchSettings settings, float lvM)
        {
            this.place = place;
            this.region = region;
            this.settings = settings;
            this.lvM = lvM;
        }

        // R3 (global-feed DESIGN 5 R3; D-BATCH-1): the march bound widened to the whole atmosphere shell (MarchConstants.WidenToShell), a
        // measurement switch on today's chart (beyond it the map's edge texels are clamped); GF3's coarse level draws there for real
        internal bool WideBound;
        // GF-PKG-4 item 1: the largest lift the shader can draw this frame (FieldHostRenderer.LiftMaxM; m): the shell-wide bound reaches the
        // lifted top (MarchConstants.WidenToShell) instead of cutting every segment over lifted tiles at the flat top
        internal double WideLiftM;
        // The shell-wide bound's float margin above the lifted top: the shader's bound test is the plain form r^2 - (|c|^2 - (c . d)^2) in
        // float with |c| the camera's distance from the body's centre (no stable form as the shell spheres'), so its entry moves by up to
        // ~ 4 eps |c|^2 / (2 r) (7 m at 5 000 km on Kerbin, more toward the limb); a bound at the very top would shave the layer's top by
        // that. [CLAUDE] 100 m: above that error in the far views of a Kerbin-size body, far below the lift (the bound only stops cutting;
        // the shell spheres and the lift walk clip the segment). Here, not in CloudRender: that namespace's statics are in the tables' key.
        internal const double WideBoundMarginM = 100.0;
        // GF-PKG-4 code check F4: the error grows with |c|^2 / r (map zoom-out: ~500 m at 50 Mm), so the margin follows it with a factor of
        // safety. [CLAUDE] 1e-6: ~16 x the float epsilon's 4 eps / 2; 37 m at 5 000 km, 340 m at 15 Mm, 3.7 km at 50 Mm on Kerbin (the bound
        // only stops cutting; the shell spheres clip the segment, so a larger margin costs nothing visible)
        internal const double WideBoundErrorK = 1e-6;

        // gf-pkg-6 (D-GF-6 (2): V8 is judged on the inner, nadir ring of the disc against the drawable cover; the whole disc's slant rays
        // see the field's sides): the ring's radius as a share of the disc's angular radius [CLAUDE] (at 0.35 the ray meets the layer at
        // <= ~20 deg incidence from 5 000 km on Kerbin)
        internal const double DiscInnerShare = 0.35;

        internal static double WideBoundMargin(double camDistM, double shellTopM)
        {
            if (!(shellTopM > 0.0)) return WideBoundMarginM;
            return Math.Max(WideBoundMarginM, WideBoundErrorK * camDistM * camDistM / shellTopM);
        }

        // GF-PKG-3 item 1 DIAGNOSIS SWITCH (the test DLL's k20b V8 state coarse_fine; off by default, never set by the host): the march with
        // a fine step rule, to separate the step allocation from the rest of the far cover loss: FineVerticalCells cells across the shell
        // (h_cell / 4), c_step 1, N_max FineNMax, FineCapSamples remainder samples
        internal static volatile bool FineSteps;
        internal const int FineVerticalCells = 16;
        internal const float FineCStep = 1f, FineNMax = 2048f, FineCapSamples = 16f;

        internal static MarchSettings Fine(MarchSettings s)
        {
            return new MarchSettings
            {
                AlphaMax = s.AlphaMax, CStep = FineCStep, KLod = s.KLod, MinStepM = s.MinStepM, TMin = s.TMin, NMax = FineNMax, Requeries = s.Requeries,
                VerticalCells = FineVerticalCells, FootprintBlend = s.FootprintBlend, Omega0 = s.Omega0, FlatJ = s.FlatJ, ClearFloorM = s.ClearFloorM,
                CapSamples = FineCapSamples,
            };
        }

        internal PlaceFrame Place { get { return place; } }
        internal OccupiedRegion Region { get { return region; } }
        internal MarchSettings Settings { get { return settings; } }
        internal float OverlapM { get { return lvM; } }
        internal long FrameIndex { get { return frame; } }

        // GF1 (D-GF-1 F4): the chart moved: the place and the region of the new chart from this frame on, and the history forgotten (the
        // previous frame's constants hold the old chart's axes; the reprojection is not proven chart-free).
        // GF2 keepHistory (the re-anchor's cross-fade, D-GF-2 revised): the previous camera kept. The reprojection reads only the previous
        // CAMERA of those constants (_FsPrevFwd / Right / Up, Delta: body frame) and this frame's d_c and wind shift (body frame), so it is
        // chart-free; the chart axes in the previous constants are not read by the accumulate.
        internal void SetChart(PlaceFrame newPlace, OccupiedRegion newRegion, bool keepHistory = false)
        {
            place = newPlace;
            region = newRegion;
            if (!keepHistory) Reset();
        }

        // Forgets the previous frame (a camera cut, the host switched on): the next frame starts a fresh history.
        internal void Reset()
        {
            prevCam = null;
            prevK = null;
            prevUt = double.NaN;
        }

        // A1 R2 (audit 2026-12-21 renderer #2) THE HISTORY RESET AT A CUT, called before this frame's Step: resetReason is the shared frame's
        // (ReDefinition.Api.Frame.HistoryResetReason, SharedFrame.ResetReason: CameraCuts' flight-camera target / parent / IVA change, a
        // mod's RequestHistoryReset, the weather cut; null = none), mapView whether this frame draws through the map camera. A reason, or a
        // switch between the flight and the map camera (another camera, no cut the flight camera reports), forgets the previous frame, so
        // this frame's HistoryValid is false. True where it reset.
        internal bool CutReset(string resetReason, bool mapView)
        {
            bool cut = resetReason != null || (mapViewKnown && mapView != lastMapView);
            lastMapView = mapView;
            mapViewKnown = true;
            if (cut) Reset();
            return cut;
        }

        private bool lastMapView, mapViewKnown;

        // S0 P09 (I11-S replay): the core as the game's stood before the frame with this index. With the pose of the frame before it, that
        // frame is stepped again (its constants are a pure function of the pose and its index), so the next Step's previous camera,
        // constants, Delta and DtUt are the game's; without one (the game's core had been reset) the next frame starts without history.
        internal void Resume(long index, HostPose? previous)
        {
            Reset();
            if (previous.HasValue)
            {
                frame = index - 1;
                Step(previous.Value);
            }
            frame = index;
        }

        // The quality tiers by the numeric value of ReDefinition.Core.QualityTier (0 Auto, 1 Low, 2 Medium, 3 High, 4 Ultra, 5 Max); ints
        // here because the weather player links this file without the tier enum. Reference: the tier whose N_max is FS3's 256 (FieldScene.Fs3Settings),
        // which the player's FS3-reference scenes and the frame-core tests run.
        internal const int TierAuto = 0, TierLow = 1, TierMedium = 2, TierHigh = 3, TierUltra = 4, TierMax = 5, ReferenceTier = TierHigh;

        // P4-v4 L4-6 / WP10 / C13: N_max, the only F4 tier knob, per quality tier. Medium 192 (owner decision D-FPS-2, 2026-12-14: closes the
        // 48 fps gap of flight_20km and low_above on the A4500; accepted cost the far-band grey smear of distant holes in low_above). Low
        // 192 as well (Claude (D-FPS-4), not an owner decision: a lower tier is never slower than Medium). P4-v4 names no value for the other
        // tiers; High and above keep the product's 256 (FS3). Auto is read as Medium, as TierRows.For reads it.
        internal const float NMaxProduct = 256f, NMaxMedium = 192f;

        internal static float NMaxForTier(int tier)
        {
            return tier == TierMedium || tier == TierAuto || tier == TierLow ? NMaxMedium : NMaxProduct;
        }

        // FieldScene.Fs3Settings at the tier's N_max: the product march settings (one re-query, 1.5 m in-cloud floor, FS18's clear floor
        // and early termination from FieldCost, 8 remainder samples; N_max from NMaxForTier, FS3's 256 at ReferenceTier).
        internal static MarchSettings ProductSettings(int tier)
        {
            return new MarchSettings { MinStepM = 1.5f, ClearFloorM = FieldCost.ClearFloorM, CapSamples = 8f, NMax = NMaxForTier(tier), Requeries = 1f, TMin = FieldCost.TMin };
        }

        // FieldScene.Region: the occupied region of the stub field (the types' [base, top], a sphere over the map's half diagonal about the
        // stub place at mid height, the stub's ground).
        // GF1: about the map's rect centre in the place's chart (the stub's rect: the place itself, bit for bit as before).
        internal static OccupiedRegion RegionOf(DensityFieldSlice field, PlaceFrame place, float hEffM)
        {
            FieldType cu = field.Types[0], sc = field.Types[1];
            double bottom = Math.Min(cu.BaseM, sc.BaseM), top = Math.Max(cu.TopM, sc.TopM);
            FieldWeatherMap m = field.Map;
            double radius = Math.Sqrt(2.0) * 0.5 * m.Nx * m.TexelM;
            double cx = m.OriginXM + 0.5 * m.Nx * m.TexelM, cy = m.OriginYM + 0.5 * m.Ny * m.TexelM;
            Double3 up = cx == 0.0 && cy == 0.0 ? place.Up : place.Inverse(cx, cy);
            // S0 P17 (P17-CHECK C1): the region stays the flat layer's with a vertical map too; the march extends a ray's segment only over
            // lifted ground (the lift max chain, CloudDensityField.cginc FieldShellLift), so sea views march as before
            return new OccupiedRegion(bottom, top, up * (place.RadiusM + 0.5 * (bottom + top)), radius, hEffM);
        }

        // The stub place's frame on a body of this radius (the stub is painted about StubPlace on the home body).
        internal static PlaceFrame PlaceOn(double radiusM)
        {
            return new PlaceFrame(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, radiusM);
        }

        // Halton (2, 3) at index i (FieldScene.Halton): the sub-pixel jitter of STBN slice s is Halton(s + 1) - 1/2.
        internal static float Halton(int i, int b)
        {
            float f = 1f, r = 0f;
            while (i > 0)
            {
                f /= b;
                r += f * (i % b);
                i /= b;
            }
            return r;
        }

        // The body-frame camera of a pose (double).
        internal static MarchCamera CameraOf(HostPose p)
        {
            Double3 pos = p.Body.Point(p.CameraWorld);
            Double3 fwd = p.Body.Direction(p.ForwardWorld), up = p.Body.Direction(p.UpWorld);
            return new MarchCamera(pos, fwd, up, p.FovYDeg, p.Width, p.Height);
        }

        // The sun's unit direction in the stub place's local frame (east, north, up), from the body centre to the sun: the stub field is a
        // chart about one place, so one direction serves it (the place's frame, not the camera's).
        internal void SunLocal(HostPose p, out float east, out float north, out float up)
        {
            Double3 s = p.Body.Direction(p.SunWorld - p.Body.Origin).Normalized;
            east = (float)Double3.Dot(s, place.East);
            north = (float)Double3.Dot(s, place.North);
            up = (float)Double3.Dot(s, place.Up);
        }

        // GF2 fix: sin of the star's angular radius from the body's centre (radius / distance, the game's values; 0 without a radius)
        internal static float SunSinRadius(HostPose p)
        {
            double d = (p.SunWorld - p.Body.Origin).Length;
            return d > p.SunRadiusM && p.SunRadiusM > 0.0 ? (float)(p.SunRadiusM / d) : 0f;
        }

        // The next frame: constants, the previous frame's, the slice / slot / jitter of this frame index (FieldScene TimedCell: slice
        // = i mod STBN slices, slot = SlotOf(i, cell): D-GF-80 the product's cell 4 SlotOrder4[i mod 16], the cell 3 compare SlotOrder[i mod 9];
        // jitter Halton(slice + 1) - 1/2).
        internal HostFrame Step(HostPose p)
        {
            var o = new HostFrame();
            MarchCamera cam = CameraOf(p);
            o.Camera = cam;
            o.Index = frame;
            o.Slice = (int)(frame % SpatioTemporalBlueNoise.DefaultSlices);
            o.Cell = ActiveCell;
            o.Slot = SlotOf(frame, o.Cell);
            o.JitterX = Halton(o.Slice + 1, 2) - 0.5f;
            o.JitterY = Halton(o.Slice + 1, 3) - 0.5f;
            o.Constants = MarchConstants.Build(cam, p.DisplayHeight, place, region, FineSteps ? Fine(settings) : settings, lvM, o.Slice);
            if (WideBound) o.Constants.WidenToShell(cam.Position, WideLiftM + WideBoundMargin(cam.Position.Length, o.Constants.ShellR[0]));
            o.HistoryValid = prevK != null;
            o.Previous = prevK ?? o.Constants;
            o.Delta = prevCam != null ? cam.Position - prevCam.Position : new Double3(0.0, 0.0, 0.0);
            o.DtUt = double.IsNaN(prevUt) ? 0.0 : p.RenderUt - prevUt;
            SunLocal(p, out o.SunEast, out o.SunNorth, out o.SunUp);
            o.SunSinRadius = SunSinRadius(p);
            Double3 right = p.Body.Direction(p.RightWorld);
            o.RightAgreement = Double3.Dot(right.Normalized, cam.Right);
            prevCam = cam;
            prevK = o.Constants;
            prevUt = p.RenderUt;
            frame++;
            return o;
        }
    }

    // What the host records in a frame (the renderer records exactly these passes, in this order). OFF: nothing (no command buffer is
    // attached; the screen is the game's own, difference 0). ON but not ready (the field's tables, the bind, or the light volume's first
    // lay not done; not the home body; no flight camera): nothing either, except the light volume's lay chunks once the field is bound.
    internal static class FieldHostPlan
    {
        internal const string LightLay = "light_lay", MergedDistance = "merged_distance", LightFill = "light_fill", March = "march",
            Accumulate = "accumulate", DepthWrite = "depth_write", Composite = "composite";

        private static readonly string[] None = new string[0];
        private static readonly string[] LayOnly = { LightLay };
        private static readonly string[] Product = { MergedDistance, LightFill, March, Accumulate, DepthWrite, Composite };

        // laid: a COMPLETE light volume exists (only the first lay after the bind is undrawn; a re-lay fills the other volume while the
        // complete one is drawn, LightLaySchedule). The arrays are shared: do not change them.
        internal static string[] Passes(bool enabled, bool bound, bool laid, bool homeBody, bool camera)
        {
            if (!enabled || !bound || !homeBody || !camera) return None;
            if (!laid) return LayOnly;
            return Product;
        }

        // Whether a pass list draws into the camera's target (the colour or the depth the game sees).
        internal static bool TouchesScreen(string[] passes)
        {
            foreach (string s in passes)
                if (s == DepthWrite || s == Composite) return true;
            return false;
        }
    }

    // THE LIGHT VOLUME'S LAY WITHOUT A BLANK (P07 review B2). Two volumes: the DRAWN one (complete, its windows' origins) and, while a
    // re-lay runs, the FILLED one (the new windows, one chunk of SlicesPerFrame slices of every cascade per frame, FieldScene.LayLightAt's
    // chunk). The march keeps reading the drawn volume; when the last chunk is recorded the two swap in the same frame. Without a re-lay the
    // drawn volume gets FieldScene's round-robin fill (FieldLightVolume.FirstSlice(c, frame)), which follows the current sun (_FsSun), so
    // the sun needs no re-lay at any warp rate; a re-lay starts only when the lay centre (FieldLightVolume.LayCentre, FieldScene's rule)
    // left the quarter of cascade 0's window or the sun turned by more than RelaySunDeg against the sun of the drawn lay. A re-lay that runs
    // is never restarted. Only the first lay after a bind is undrawn (FieldHostPlan: laid false). Engine-free (unit tests).
    internal sealed class LightLaySchedule
    {
        internal const float MoveShare = 0.25f;
        internal const double RelaySunDeg = 10.0;
        private static readonly double RelaySunCos = Math.Cos(RelaySunDeg * Math.PI / 180.0);

        // per cascade x, y origin (chart m), z voxel (m), w the first slice this fill writes (FieldScene's _FsLvOrigin layout)
        internal readonly float[] DrawOrigins = new float[4 * FieldLightVolume.Cascades];
        internal readonly float[] FillOrigins = new float[4 * FieldLightVolume.Cascades];

        private FieldLightVolume drawLay, fillLay;
        private int drawIdx = -1, fillIdx, layNext, fillFrame;
        private float drawSunE, drawSunN, drawSunU, fillSunE, fillSunN, fillSunU;
        // the lay centres (FieldLightVolume.LayCentre) of the drawn and the filling lay
        private float drawCx, drawCy, fillCx, fillCy;

        // This frame's work, valid after Next.
        internal int FillVolume, FillFirstSlice, DrawVolume = -1, Relays;
        internal bool FillIsLay, Swapped;
        internal float FillCamX, FillCamY, DrawCamX, DrawCamY;

        internal bool Laid { get { return drawLay != null; } }
        internal bool Relaying { get { return fillLay != null; } }

        // S0 P17 (P17-CHECK C7): the field's vertical map while it is drawn (FieldHostRenderer's switch), null otherwise: the lays' volumes
        // stand in its frame and LayCentre compares the camera with the real volume top above it
        internal Terrain.FieldVerticalMap Vertical;

        // A re-lay is asked for (a chart move; before GPF-1 also every weather change): the next frame without a running re-lay starts one
        // (the drawn volume stays drawn until it is complete, as for any re-lay).
        private bool relayAsked;

        internal void RequestRelay()
        {
            relayAsked = true;
        }

        // gf-pkg-6: set before Next; true = no NEW re-lay starts this frame (a running one goes on; the first lay after a bind is never held)
        internal bool HoldStart;

        // GF1 (D-GF-1 F4): the chart moved by (dx, dy) (every body point's chart position p_new = p_old - (dx, dy)): the lays' windows,
        // centres and camera points move with it in the same frame, so every voxel keeps its body point (exact for a shift; the re-lay the
        // weather change asks for follows, the drawn volume stays drawn until it is complete).
        internal void Shift(float dx, float dy)
        {
            if (dx == 0f && dy == 0f) return;
            for (int c = 0; c < FieldLightVolume.Cascades; c++)
            {
                DrawOrigins[4 * c] -= dx;
                DrawOrigins[4 * c + 1] -= dy;
                FillOrigins[4 * c] -= dx;
                FillOrigins[4 * c + 1] -= dy;
            }
            foreach (FieldLightVolume v in new[] { drawLay, fillLay })
            {
                if (v == null) continue;
                for (int c = 0; c < FieldLightVolume.Cascades; c++)
                {
                    v.OriginX[c] -= dx;
                    v.OriginY[c] -= dy;
                }
                v.CameraX -= dx;
                v.CameraY -= dy;
            }
            drawCx -= dx;
            drawCy -= dy;
            fillCx -= dx;
            fillCy -= dy;
        }

        // Plans this frame's fill and draw for the camera, the field's z range and the sun (place frame).
        internal void Next(MarchCamera cam, PlaceFrame place, float zb, float zt, float sunE, float sunN, float sunU)
        {
            Swapped = false;
            if (fillLay == null && !(HoldStart && drawLay != null))
            {
                float cx, cy;
                FieldLightVolume.LayCentre(cam, place, zt, 0.5f * (zb + zt), out cx, out cy, Vertical);
                float window = FieldLightVolume.GridN * FieldLightVolume.VoxelOf(0);
                // against the drawn lay's CENTRE (P07-CHECK note 1: the lay's CameraX / Y hold the camera's chart point, km behind the centre
                // for views from above the layer)
                bool need = drawLay == null || relayAsked
                            || Math.Abs(cx - drawCx) + Math.Abs(cy - drawCy) >= MoveShare * window
                            || (double)drawSunE * sunE + (double)drawSunN * sunN + (double)drawSunU * sunU < RelaySunCos;
                if (need)
                {
                    relayAsked = false;
                    double camX, camY, camZ;
                    place.Chart(cam.Position, out camX, out camY, out camZ);
                    fillLay = new FieldLightVolume(cx, cy, zb, zt, sunE, sunN, sunU) { CameraX = (float)camX, CameraY = (float)camY, Vertical = Vertical };
                    fillIdx = drawIdx < 0 ? 0 : 1 - drawIdx;
                    fillCx = cx;
                    fillCy = cy;
                    layNext = 0;
                    fillSunE = sunE;
                    fillSunN = sunN;
                    fillSunU = sunU;
                    for (int c = 0; c < FieldLightVolume.Cascades; c++)
                    {
                        FillOrigins[4 * c] = fillLay.OriginX[c];
                        FillOrigins[4 * c + 1] = fillLay.OriginY[c];
                        FillOrigins[4 * c + 2] = FieldLightVolume.VoxelOf(c);
                    }
                    Relays++;
                }
            }
            if (fillLay != null)
            {
                // one lay chunk into the other volume: every cascade from slice layNext
                FillIsLay = true;
                FillVolume = fillIdx;
                FillFirstSlice = layNext;
                FillCamX = fillLay.CameraX;
                FillCamY = fillLay.CameraY;
                for (int c = 0; c < FieldLightVolume.Cascades; c++) FillOrigins[4 * c + 3] = layNext;
                layNext += FieldLightVolume.SlicesPerFrame;
                if (layNext >= FieldLightVolume.GridNz)
                {
                    // complete: drawn from this frame on (the march is recorded after this chunk)
                    drawLay = fillLay;
                    drawIdx = fillIdx;
                    Array.Copy(FillOrigins, DrawOrigins, DrawOrigins.Length);
                    drawSunE = fillSunE;
                    drawSunN = fillSunN;
                    drawSunU = fillSunU;
                    drawCx = fillCx;
                    drawCy = fillCy;
                    fillLay = null;
                    fillFrame = 0;
                    Swapped = true;
                }
            }
            else
            {
                // the round-robin refresh of the drawn volume
                FillIsLay = false;
                FillVolume = drawIdx;
                FillFirstSlice = FieldLightVolume.FirstSlice(fillFrame);
                FillCamX = drawLay.CameraX;
                FillCamY = drawLay.CameraY;
                Array.Copy(DrawOrigins, FillOrigins, FillOrigins.Length);
                for (int c = 0; c < FieldLightVolume.Cascades; c++) FillOrigins[4 * c + 3] = FieldLightVolume.FirstSlice(c, fillFrame);
                fillFrame++;
            }
            DrawVolume = drawLay != null ? drawIdx : -1;
            if (drawLay != null)
            {
                DrawCamX = drawLay.CameraX;
                DrawCamY = drawLay.CameraY;
            }
        }

        // Forgets every lay (a new bind).
        internal void Reset()
        {
            drawLay = null;
            fillLay = null;
            drawIdx = -1;
            DrawVolume = -1;
            relayAsked = false;
        }

        // S0 P09 (I11-S): the schedule's whole state between two frames (the lays' centres, suns, camera points and volumes, the re-lay's
        // next slice, the round-robin counter): what a capture carries so that a replay plans the same fills and draws (the volumes' GPU
        // contents travel beside it). Taken before Next of a frame, restored before Next of the replay's first frame.
        internal sealed class State
        {
            internal bool HasDraw, HasFill;
            internal float ZBaseM, ZTopM;
            internal float DrawCx, DrawCy, DrawCamX, DrawCamY, DrawSunE, DrawSunN, DrawSunU;
            internal float FillCx, FillCy, FillCamX, FillCamY, FillSunE, FillSunN, FillSunU;
            internal int DrawIdx, FillIdx, LayNext, FillFrame, Relays;
            internal float[] DrawOrigins = new float[4 * FieldLightVolume.Cascades], FillOrigins = new float[4 * FieldLightVolume.Cascades];
        }

        internal State Snapshot()
        {
            var s = new State
            {
                HasDraw = drawLay != null, HasFill = fillLay != null, DrawIdx = drawIdx, FillIdx = fillIdx, LayNext = layNext, FillFrame = fillFrame,
                Relays = Relays, DrawCx = drawCx, DrawCy = drawCy, DrawSunE = drawSunE, DrawSunN = drawSunN, DrawSunU = drawSunU, FillCx = fillCx,
                FillCy = fillCy, FillSunE = fillSunE, FillSunN = fillSunN, FillSunU = fillSunU,
            };
            FieldLightVolume any = drawLay ?? fillLay;
            if (any != null)
            {
                s.ZBaseM = any.ZBaseM;
                s.ZTopM = any.ZTopM;
            }
            if (drawLay != null)
            {
                s.DrawCamX = drawLay.CameraX;
                s.DrawCamY = drawLay.CameraY;
            }
            if (fillLay != null)
            {
                s.FillCamX = fillLay.CameraX;
                s.FillCamY = fillLay.CameraY;
            }
            Array.Copy(DrawOrigins, s.DrawOrigins, DrawOrigins.Length);
            Array.Copy(FillOrigins, s.FillOrigins, FillOrigins.Length);
            return s;
        }

        // The lays are rebuilt from their centres and suns (the constructor's windows are a pure function of them); their camera points
        // and the origins' slice columns are the snapshot's.
        internal void Restore(State s)
        {
            drawLay = s.HasDraw ? new FieldLightVolume(s.DrawCx, s.DrawCy, s.ZBaseM, s.ZTopM, s.DrawSunE, s.DrawSunN, s.DrawSunU) { CameraX = s.DrawCamX, CameraY = s.DrawCamY, Vertical = Vertical } : null;
            fillLay = s.HasFill ? new FieldLightVolume(s.FillCx, s.FillCy, s.ZBaseM, s.ZTopM, s.FillSunE, s.FillSunN, s.FillSunU) { CameraX = s.FillCamX, CameraY = s.FillCamY, Vertical = Vertical } : null;
            drawIdx = s.DrawIdx;
            fillIdx = s.FillIdx;
            layNext = s.LayNext;
            fillFrame = s.FillFrame;
            Relays = s.Relays;
            drawCx = s.DrawCx;
            drawCy = s.DrawCy;
            drawSunE = s.DrawSunE;
            drawSunN = s.DrawSunN;
            drawSunU = s.DrawSunU;
            fillCx = s.FillCx;
            fillCy = s.FillCy;
            fillSunE = s.FillSunE;
            fillSunN = s.FillSunN;
            fillSunU = s.FillSunU;
            Array.Copy(s.DrawOrigins, DrawOrigins, DrawOrigins.Length);
            Array.Copy(s.FillOrigins, FillOrigins, FillOrigins.Length);
            DrawVolume = drawLay != null ? drawIdx : -1;
        }
    }

    // The camera's depth decode from its PROJECTION (P07 review S1; memory 2026-11-27: KSP's flight camera renders with a float32 projection
    // whose far term stands for ~880 km, not the camera's 750 km far plane, so a decode with nearClipPlane / farClipPlane reads far depth
    // km too near). The composite decodes reversed Z as z = f n / (d (f - n) + n) = a / (d + b) with a = f n / (f - n), b = n / (f - n);
    // from the projection (OpenGL form, P22 = -(f + n) / (f - n), P23 = -2 f n / (f - n)): a = -P23 / 2, b = (-1 - P22) / 2 (as
    // SceneEyeDepth). The effective planes handed to the shader are n = a / (1 + b), f = a / b, so the unchanged shader decodes with the
    // GPU's own terms.
    internal static class DepthPlanes
    {
        // D-GF-71 (SAV1-METRIC-CHECK F7): a far / near ratio beyond float makes P22 exactly -1 (b = 0, far = inf, and the composite's
        // decode inf / inf = NaN lets no scene depth end a ray); b is held at MinB at least (far <= a / MinB, finite). KSP's flight camera
        // (b ~ 3e-7) is untouched
        internal const double MinB = 1e-8;

        internal static void FromProjection(float p22, float p23, out float near, out float far)
        {
            double a = -0.5 * p23, b = Math.Max(MinB, 0.5 * (-1.0 - p22));
            near = (float)(a / (1.0 + b));
            far = (float)(a / b);
        }
    }
}
