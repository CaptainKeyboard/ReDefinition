using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using ReDefinition.Atmospheres.BodyParameters;

namespace ReDefinition.Atmospheres
{
    // THE GRID-L0 TERRAIN RASTERS OF THE BODIES (S0-PLAN P11; D9-WP2 P-3; D10; P1-v3 2.4 / I10; branch atmo/s0).
    // From the main menu on (the first scene with the bodies and their PQS, G0 C07): the home body first (GameGlobals.HomeBody =
    // FlightGlobals.GetHomeBody(), no name), then every other body with a PQS and an atmosphere in the bodies' order. Per body:
    //   1. FINGERPRINT: the PQS height at TerrainFingerprint's 1 024 points, on the main thread in slices (RasterSlicer);
    //   2. CACHE: the key (game version, layout, body, fingerprint hash) against PluginData/terrain/terrain-<body>.bin, read on a worker
    //      thread (Stopwatch = the "cache load" of the done-criterion); the previous start's fingerprint is compared first (mismatch count);
    //   3. on a miss BUILD: the PQS height at every L0Cube texel centre on the main thread, MenuSliceMs per frame in the main menu,
    //      SceneSliceMs in any later scene (R38 "no stall at scene load" overrides a blocking completion, D9-WP2 P-3), nothing while a
    //      scene loads; an exception or a non-finite height fails the body (no cache, no raster; KSP.log says why);
    //   4. on a WORKER: the cache written (miss), the raster's content hash (D10's raster hash), and for the home body h_eff with the home
    //      body's scale sheet (the product variant, as S0FieldHost); then the body is READY (the D10 gate: no weather of a body before).
    // Worker threads never call the PQS (G0 C07: workers give mismatches and exceptions); they get the finished arrays only.
    // Hold: the test DLL's pause (S0Probe holds the rasters until its menu cell measures the frame time with and without them).
    [AtmospheresModule(958)]
    internal sealed class TerrainRasterModule : IAtmospheresModule
    {
        internal const double MenuSliceMs = 4.0;
        internal const double SceneSliceMs = 1.0;

        internal enum Stage { Fingerprint, Load, Build, Finish, Ready, Failed }

        // One body's raster and the numbers of its way there (S0Probe's rows read them).
        internal sealed class BodyRaster
        {
            internal CelestialBody Body;
            internal string Name;
            internal bool Home;
            internal bool Ocean;
            // the body's scale sheet (every body, its s_v from I6: BodyWeather.SheetOf, D-MOD-1 G4)
            internal ScaleSheet Sheet;
            internal volatile Stage Stage;
            internal string Note = "";
            internal double[] Fingerprint;
            internal ulong FingerprintHash;
            internal double FingerprintWorkMs;
            internal int FingerprintSlices;
            internal double FingerprintMaxSliceMs;
            internal ulong Key;
            // The previous start's file: "none" / "hit" / why it was not taken; mismatches of its fingerprint against this start's (-1 none).
            internal string CacheNote = "";
            internal int PreviousMismatches = -1;
            internal bool FromCache;
            internal double LoadMs = double.NaN;
            internal double BuildWorkMs = double.NaN, BuildWallS = double.NaN, BuildMaxSliceMs = double.NaN;
            internal int BuildSlices;
            internal int Exceptions, NonFinite;
            internal string FirstError = "";
            internal double WriteMs = double.NaN, DeriveMs = double.NaN;
            internal TerrainRaster Raster;
            internal ulong RasterHash;
            internal RasterSlicer Slicer;
            internal float[] Heights;
            internal Stopwatch Wall;
        }

        private static volatile bool hold;
        private static readonly List<BodyRaster> bodies = new List<BodyRaster>();
        private static bool listed;
        private static string gameVersion = "";
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private Thread worker;

        // The test DLL's pause (no slice runs while held; a running worker finishes).
        internal static bool Hold
        {
            get { return hold; }
            set { hold = value; }
        }

        // The bodies in their build order (home first); empty before the main menu.
        internal static IList<BodyRaster> Bodies
        {
            get { return bodies.AsReadOnly(); }
        }

        internal static BodyRaster HomeState
        {
            get { return bodies.Count > 0 && bodies[0].Home ? bodies[0] : null; }
        }

        // GF5 (D-BODY-1 multi-planet): the listed raster of a body (home first, then every body with a PQS and an atmosphere), null when the
        // body is not listed (no PQS, no atmosphere, or the list not made yet)
        internal static BodyRaster StateOf(CelestialBody body)
        {
            if (body == null) return null;
            foreach (BodyRaster b in bodies)
                if (ReferenceEquals(b.Body, body)) return b;
            return null;
        }

        // D10's gate for any listed body: its raster and h_eff exist
        internal static bool ReadyOf(CelestialBody body)
        {
            BodyRaster b = StateOf(body);
            return b != null && b.Stage == Stage.Ready;
        }

        // D10's gate for the home body: its raster and h_eff exist.
        internal static bool HomeReady
        {
            get
            {
                BodyRaster h = HomeState;
                return h != null && h.Stage == Stage.Ready;
            }
        }

        // Every listed body finished (ready or failed).
        internal static bool AllDone
        {
            get
            {
                if (!listed) return false;
                foreach (BodyRaster b in bodies)
                    if (b.Stage != Stage.Ready && b.Stage != Stage.Failed) return false;
                return true;
            }
        }

        internal static string CacheDir
        {
            get
            {
                return Path.Combine(KSPUtil.ApplicationRootPath, Path.Combine("GameData", Path.Combine("ReDefinition",
                    Path.Combine("Atmospheres", Path.Combine("PluginData", TerrainRasterCache.Folder)))));
            }
        }

        // The PQS height (m above the PQS radius) at a latitude and longitude, on the main thread; NaN with the exception counted.
        internal static double Query(CelestialBody body, double latDeg, double lonDeg, ref int exceptions, ref string firstError)
        {
            try
            {
                PQS pqs = body.pqsController;
                return pqs.GetSurfaceHeight(body.GetRelSurfaceNVector(latDeg, lonDeg)) - pqs.radius;
            }
            catch (Exception e)
            {
                if (exceptions++ == 0) firstError = e.GetType().Name + ": " + e.Message;
                return double.NaN;
            }
        }

        // The fingerprint of a body now, in one go on the main thread (~11 ms on the home body; S0Probe's flight cell).
        internal static double[] FingerprintNow(CelestialBody body, out int exceptions)
        {
            var f = new double[TerrainFingerprint.Count];
            exceptions = 0;
            string first = "";
            for (int k = 0; k < f.Length; k++)
            {
                double lat, lon;
                TerrainFingerprint.Point(k, out lat, out lon);
                f[k] = Query(body, lat, lon, ref exceptions, ref first);
            }
            return f;
        }

        public void Init()
        {
        }

        public void OnBodyChanged(CelestialBody oldBody, CelestialBody newBody)
        {
        }

        public void Shutdown()
        {
        }

        public void Tick(float dt)
        {
            if (hold) return;
            GameScenes scene = HighLogic.LoadedScene;
            if (scene == GameScenes.LOADING || scene == GameScenes.LOADINGBUFFER) return;
            if (!listed)
            {
                if (scene != GameScenes.MAINMENU) return;
                if (!List()) return;
            }
            // one body at a time, in order; while its worker runs nothing else is done
            if (worker != null && worker.IsAlive) return;
            double budget = scene == GameScenes.MAINMENU ? MenuSliceMs : SceneSliceMs;
            foreach (BodyRaster b in bodies)
            {
                if (b.Stage == Stage.Ready || b.Stage == Stage.Failed) continue;
                Step(b, budget);
                return;
            }
        }

        // The bodies in the build order: home first, then every other body with a PQS and an atmosphere (gas giants have no PQS).
        private bool List()
        {
            List<CelestialBody> all = GameGlobals.Bodies;
            CelestialBody home = GameGlobals.HomeBody;
            if (all == null || all.Count == 0 || home == null || home.pqsController == null) return false;
            gameVersion = Versioning.GetVersionString();
            bodies.Add(New(home, true));
            foreach (CelestialBody b in all)
            {
                if (b == null || b == home || b.pqsController == null || !b.atmosphere) continue;
                bodies.Add(New(b, false));
            }
            listed = true;
            var names = new List<string>();
            foreach (BodyRaster b in bodies) names.Add(b.Name);
            AtmospheresLog.Say("terrain raster: bodies " + string.Join(", ", names.ToArray()) + " (home first); game " + gameVersion
                               + "; cache " + CacheDir);
            return true;
        }

        private static BodyRaster New(CelestialBody body, bool home)
        {
            var r = new BodyRaster { Body = body, Name = body.bodyName, Home = home, Ocean = body.ocean, Stage = Stage.Fingerprint };
            // every body's sheet from its facts on the main thread, its s_v from I6 (BodyWeather.SheetOf; D-MOD-1 G4: not only the home body's,
            // so every raster gets its h_eff); the worker gets the finished sheet
            r.Sheet = BodyWeather.SheetOf(new GeneratorFacts
            {
                RadiusM = body.Radius, SiderealDayS = body.rotationPeriod, HasSolidSurface = body.hasSolidSurface, HasOcean = body.ocean,
                SurfacePressureKpa = body.atmospherePressureSeaLevel,
            });
            r.Fingerprint = new double[TerrainFingerprint.Count];
            double[] f = r.Fingerprint;
            r.Slicer = new RasterSlicer(TerrainFingerprint.Count, k =>
            {
                double lat, lon;
                TerrainFingerprint.Point(k, out lat, out lon);
                return Query(body, lat, lon, ref r.Exceptions, ref r.FirstError);
            }, (k, v) => f[k] = v, () => Clock.Elapsed.TotalMilliseconds);
            return r;
        }

        private void Step(BodyRaster b, double budget)
        {
            switch (b.Stage)
            {
                case Stage.Fingerprint:
                    b.Slicer.Run(budget);
                    if (!b.Slicer.Complete) return;
                    b.FingerprintWorkMs = b.Slicer.WorkMs;
                    b.FingerprintSlices = b.Slicer.Slices;
                    b.FingerprintMaxSliceMs = b.Slicer.MaxSliceMs;
                    if (!Finite(b, b.Fingerprint, "fingerprint")) return;
                    b.FingerprintHash = TerrainFingerprint.Hash(b.Fingerprint);
                    b.Key = TerrainRasterCache.Key(gameVersion, b.Name, b.FingerprintHash);
                    b.Stage = Stage.Load;
                    StartWorker(b, Load);
                    return;
                case Stage.Load:
                case Stage.Finish:
                    // the worker runs (Tick waits for it) or has just set the next stage
                    return;
                case Stage.Build:
                    if (b.Wall == null) b.Wall = Stopwatch.StartNew();
                    b.Slicer.Run(budget);
                    if (!b.Slicer.Complete) return;
                    b.BuildWallS = b.Wall.Elapsed.TotalSeconds;
                    b.BuildWorkMs = b.Slicer.WorkMs;
                    b.BuildSlices = b.Slicer.Slices;
                    b.BuildMaxSliceMs = b.Slicer.MaxSliceMs;
                    int badHeights = 0;
                    foreach (float v in b.Heights)
                        if (float.IsNaN(v) || float.IsInfinity(v)) badHeights++;
                    if (!Accept(b, badHeights, "build")) return;
                    b.Raster = new TerrainRaster(b.Name, b.Ocean, b.Heights);
                    AtmospheresLog.Say("terrain raster: " + b.Name + " built, " + L0Cube.Count + " texels, " + Ms(b.BuildWorkMs) + " ms of main-thread work in "
                                       + b.BuildSlices + " slices (largest " + Ms(b.BuildMaxSliceMs) + " ms), " + b.BuildWallS.ToString("0.0", CultureInfo.InvariantCulture) + " s wall");
                    b.Stage = Stage.Finish;
                    StartWorker(b, Finish);
                    return;
            }
        }

        // The heights the PQS gave must be finite and without exceptions; otherwise the body fails (no cache, no raster).
        private static bool Finite(BodyRaster b, double[] values, string what)
        {
            int bad = 0;
            foreach (double v in values)
                if (double.IsNaN(v) || double.IsInfinity(v)) bad++;
            return Accept(b, bad, what);
        }

        private static bool Accept(BodyRaster b, int bad, string what)
        {
            b.NonFinite += bad;
            if (bad == 0 && b.Exceptions == 0) return true;
            b.Stage = Stage.Failed;
            b.Note = what + ": " + b.Exceptions + " exceptions (" + b.FirstError + "), " + bad + " non-finite heights";
            AtmospheresLog.Say("terrain raster: " + b.Name + " FAILED in the " + b.Note + "; its weather stays off (D10 gate)");
            return false;
        }

        private void StartWorker(BodyRaster b, Action<BodyRaster> work)
        {
            worker = new Thread(() =>
            {
                try
                {
                    work(b);
                }
                catch (Exception e)
                {
                    b.Note = "worker: " + e.GetType().Name + ": " + e.Message;
                    b.Stage = Stage.Failed;
                    AtmospheresLog.Say("terrain raster: " + b.Name + " FAILED (" + b.Note + ")");
                }
            }) { IsBackground = true, Name = "ReDefinition terrain raster", Priority = System.Threading.ThreadPriority.BelowNormal };
            worker.Start();
        }

        // Worker: the previous start's fingerprint, then the file with this start's key, or the build.
        private void Load(BodyRaster b)
        {
            string path = TerrainRasterCache.PathFor(CacheDir, b.Name);
            TerrainRasterCache.Entry previous;
            string why;
            if (TerrainRasterCache.Peek(path, out previous, out why))
                b.PreviousMismatches = TerrainFingerprint.Mismatches(previous.Fingerprint, b.Fingerprint);
            var watch = Stopwatch.StartNew();
            TerrainRasterCache.Entry entry;
            bool hit = TerrainRasterCache.TryRead(path, b.Key, out entry, out why);
            double ms = watch.Elapsed.TotalMilliseconds;
            b.CacheNote = why;
            if (hit)
            {
                b.LoadMs = ms;
                b.FromCache = true;
                b.Raster = entry.Raster;
                AtmospheresLog.Say("terrain raster: " + b.Name + " from the cache in " + Ms(ms) + " ms (fingerprint " + Hex(b.FingerprintHash)
                                   + ", previous start's fingerprint " + b.PreviousMismatches + " of " + TerrainFingerprint.Count + " differ)");
                Finish(b);
                return;
            }
            AtmospheresLog.Say("terrain raster: " + b.Name + " not cached (" + why + "); building " + L0Cube.Count + " texels on the main thread");
            b.Heights = new float[L0Cube.Count];
            float[] heights = b.Heights;
            CelestialBody body = b.Body;
            b.Slicer = new RasterSlicer(L0Cube.Count, i =>
            {
                double lat, lon;
                L0Cube.LatLon(i, out lat, out lon);
                return Query(body, lat, lon, ref b.Exceptions, ref b.FirstError);
            }, (i, v) => heights[i] = (float)v, () => Clock.Elapsed.TotalMilliseconds);
            b.Stage = Stage.Build;
        }

        // Worker: the cache written after a build, the raster hash, h_eff for the home body; then ready.
        private void Finish(BodyRaster b)
        {
            if (!b.FromCache)
            {
                var w = Stopwatch.StartNew();
                try
                {
                    TerrainRasterCache.Write(TerrainRasterCache.PathFor(CacheDir, b.Name), b.Key, b.Raster, b.Home, b.Fingerprint);
                    b.WriteMs = w.Elapsed.TotalMilliseconds;
                }
                catch (Exception e)
                {
                    // the raster stands for this session; the next start builds it again
                    b.Note = "cache not written: " + e.GetType().Name + ": " + e.Message;
                    AtmospheresLog.Say("terrain raster: " + b.Name + ": " + b.Note);
                }
            }
            var d = Stopwatch.StartNew();
            b.RasterHash = b.Raster.ContentHash();
            if (b.Sheet != null) b.Raster.Derive(b.Sheet);
            b.DeriveMs = d.Elapsed.TotalMilliseconds;
            b.Stage = Stage.Ready;
            AtmospheresLog.Say("terrain raster: " + b.Name + " ready (raster hash " + Hex(b.RasterHash) + (b.Home ? ", h_eff " + (b.Raster.HEff != null ? "derived" : b.Raster.HEffNote)
                : ", no h_eff: only the home body has a scale sheet in S0") + ", " + Ms(b.DeriveMs) + " ms on the worker)");
        }

        private static string Ms(double ms)
        {
            return ms.ToString("0.0", CultureInfo.InvariantCulture);
        }

        internal static string Hex(ulong v)
        {
            return v.ToString("x16", CultureInfo.InvariantCulture);
        }
    }
}
