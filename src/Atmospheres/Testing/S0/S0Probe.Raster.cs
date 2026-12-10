using System;
using System.Collections.Generic;
using System.Diagnostics;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Sites;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // S0 P11's cells of the probe (S0-PLAN P11 done, measured in K1 and K2a; rows tests/series/rows/S0-P11.json):
    //   loading    before the main menu, every frame: whether the bodies and the home body's PQS exist in the loading screen, and one PQS
    //              query there (D9-WP2 P-3 "whether bodies exist in the loading screen"; WP2-REST 4: unclear until measured)
    //   menu.raster  the rasters held until this cell (TerrainRasterModule.Hold): a frame window without them, then the build (or the
    //              fingerprint and cache load of a later start) with a frame window over it, until every body is done or RasterCapS;
    //              the rows per body (fingerprint, cache, previous start's fingerprint, Stopwatch of the build and of the load, slices), the
    //              cache read back in the cell (round trip and load ms after a build), the home body's h_eff numbers
    //   flight.fingerprint  the fingerprint of every body again in the flight, bit for bit against the main menu's
    internal sealed partial class S0Probe
    {
        // The cell waits this long for every body (WP2-REST 4: all four bodies 34-50 s wall at 4 ms slices); what is left continues in the
        // later scenes at 1 ms slices.
        internal const double RasterCapS = 90.0;
        internal const double RasterBaseWindowS = 5.0;
        // WP2-REST 4: 1.65-4.34 s of CPU per body (G0's per-call times x 393 216); the done-criterion allows 2x either way.
        internal const double Wp2RestCpuMinS = 1.65, Wp2RestCpuMaxS = 4.34;

        private bool loadingSeen, loadingHomePqs, loadingQueried, loadingQueryFinite, loadingRowsDone;
        private double loadingFirstSeenS = double.NaN;
        private int loadingSamples;

        // Called every frame while the probe waits for the main menu.
        private void SampleLoading()
        {
            if (HighLogic.LoadedScene == GameScenes.MAINMENU || loadingQueried) return;
            loadingSamples++;
            try
            {
                List<CelestialBody> list = PSystemManager.Instance != null ? PSystemManager.Instance.localBodies : null;
                if (list == null || list.Count == 0) return;
                if (!loadingSeen)
                {
                    loadingSeen = true;
                    loadingFirstSeenS = Elapsed;
                }
                CelestialBody home = list.Find(b => b != null && b.isHomeWorld);
                if (home == null || home.pqsController == null) return;
                loadingHomePqs = true;
                loadingQueried = true;
                int ex = 0;
                string first = "";
                double h = TerrainRasterModule.Query(home, 0.0, 0.0, ref ex, ref first);
                loadingQueryFinite = ex == 0 && !double.IsNaN(h) && !double.IsInfinity(h);
                if (!loadingQueryFinite) Say("loading screen: the home body's PQS query gave " + h + " (" + first + ")");
            }
            catch (Exception e)
            {
                Say("loading screen: the bodies could not be read (" + e.GetType().Name + ")");
            }
        }

        private void LoadingRows()
        {
            if (loadingRowsDone) return;
            loadingRowsDone = true;
            Emit("S0.raster.loading.bodies_before_menu", loadingSeen);
            Emit("S0.raster.loading.first_seen_s", loadingFirstSeenS);
            Emit("S0.raster.loading.home_pqs_before_menu", loadingHomePqs);
            Emit("S0.raster.loading.query_finite", loadingQueryFinite);
            Emit("S0.raster.loading.samples", loadingSamples);
        }

        private IEnumerable<ProbeWait> RasterCell(string p)
        {
            LoadingRows();
            Emit(p + "held_until_cell", TerrainRasterModule.Hold);
            var baseList = new List<G0Window>();
            sampler.BeginWindow();
            yield return ProbeWait.Seconds(RasterBaseWindowS);
            baseList.Add(sampler.EndWindow());
            double t0 = Elapsed;
            TerrainRasterModule.Hold = false;
            var buildList = new List<G0Window>();
            sampler.BeginWindow();
            foreach (ProbeWait w in scenes.WaitFor(() => TerrainRasterModule.AllDone, RasterCapS)) yield return w;
            buildList.Add(sampler.EndWindow());
            Emit(p + "all_done", scenes.Waited);
            Emit(p + "wall_s", Elapsed - t0);
            BatchSummary frameBase = Pool(baseList, x => x.FrameBatches(f => f.FrameMs)), frameBuild = Pool(buildList, x => x.FrameBatches(f => f.FrameMs));
            BatchSummary mainBase = Pool(baseList, x => x.FrameBatches(f => f.MainMs)), mainBuild = Pool(buildList, x => x.FrameBatches(f => f.MainMs));
            Summary(p + "base.frame", frameBase);
            Summary(p + "build.frame", frameBuild);
            Diff(p + "frame_increase", G0Stats.Difference(frameBuild, frameBase));
            Diff(p + "main_increase", G0Stats.Difference(mainBuild, mainBase));
            double maxFrame = 0.0;
            foreach (G0Window w in buildList)
                foreach (G0FrameSample f in w.Frames)
                    maxFrame = Math.Max(maxFrame, f.FrameMs);
            Emit(p + "build.frame_max_ms", maxFrame);
            RasterRows();
        }

        // The rows of every body (S0.raster.<body>.*, the home body also as S0.raster.home.*) and the totals.
        private void RasterRows()
        {
            IList<TerrainRasterModule.BodyRaster> list = TerrainRasterModule.Bodies;
            Emit("S0.raster.bodies", list.Count);
            int ready = 0, built = 0, failed = 0;
            // two load conditions, two rows: the game's own load on a worker thread on a cached start (S0.raster.cache_load_ms_max) and the
            // cell's read-back on the main thread after a building start (S0.raster.readback_ms_max)
            double maxSlice = 0.0, maxLoad = double.NaN, maxReadback = double.NaN, cpuMin = double.NaN, cpuMax = double.NaN;
            foreach (TerrainRasterModule.BodyRaster b in list)
            {
                foreach (string q in b.Home ? new[] { "S0.raster." + b.Name + ".", "S0.raster.home." } : new[] { "S0.raster." + b.Name + "." })
                    BodyRows(q, b);
                if (b.Stage == TerrainRasterModule.Stage.Ready) ready++;
                if (b.Stage == TerrainRasterModule.Stage.Failed) failed++;
                maxSlice = Math.Max(maxSlice, Math.Max(Num(b.FingerprintMaxSliceMs), Num(b.BuildMaxSliceMs)));
                if (b.FromCache)
                {
                    if (!double.IsNaN(b.LoadMs)) maxLoad = double.IsNaN(maxLoad) ? b.LoadMs : Math.Max(maxLoad, b.LoadMs);
                }
                else
                {
                    double back = ReloadMs(b);
                    if (!double.IsNaN(back)) maxReadback = double.IsNaN(maxReadback) ? back : Math.Max(maxReadback, back);
                }
                if (!b.FromCache && !double.IsNaN(b.BuildWorkMs))
                {
                    built++;
                    double s = b.BuildWorkMs / 1000.0;
                    cpuMin = double.IsNaN(cpuMin) ? s : Math.Min(cpuMin, s);
                    cpuMax = double.IsNaN(cpuMax) ? s : Math.Max(cpuMax, s);
                }
            }
            Emit("S0.raster.ready", ready);
            Emit("S0.raster.failed", failed);
            Emit("S0.raster.all_ready", list.Count > 0 && ready == list.Count);
            Emit("S0.raster.built", built);
            Emit("S0.raster.max_slice_ms", maxSlice);
            if (!double.IsNaN(maxLoad)) Emit("S0.raster.cache_load_ms_max", maxLoad);
            if (!double.IsNaN(maxReadback)) Emit("S0.raster.readback_ms_max", maxReadback);
            if (built > 0)
            {
                Emit("S0.raster.build_cpu_s_min", cpuMin);
                Emit("S0.raster.build_cpu_s_max", cpuMax);
                // within 2x of WP2-REST's 1.65-4.34 s (S0-PLAN P11 done)
                Emit("S0.raster.build_cpu_within_2x", cpuMin >= Wp2RestCpuMinS / 2.0 && cpuMax <= Wp2RestCpuMaxS * 2.0);
            }
            int prevCompared = 0, prevMismatches = 0;
            foreach (TerrainRasterModule.BodyRaster b in list)
            {
                if (b.PreviousMismatches < 0) continue;
                prevCompared++;
                prevMismatches += b.PreviousMismatches;
            }
            Emit("S0.raster.previous_start_bodies", prevCompared);
            if (prevCompared > 0) Emit("S0.raster.previous_start_mismatches", prevMismatches);
        }

        private void BodyRows(string q, TerrainRasterModule.BodyRaster b)
        {
            EmitText(q + "stage", b.Stage + (b.Note.Length > 0 ? ": " + b.Note : ""));
            EmitText(q + "fingerprint", TerrainRasterModule.Hex(b.FingerprintHash));
            Emit(q + "fingerprint_ms", b.FingerprintWorkMs);
            Emit(q + "fingerprint_slices", b.FingerprintSlices);
            EmitText(q + "cache", b.CacheNote);
            Emit(q + "from_cache", b.FromCache);
            if (b.PreviousMismatches >= 0) Emit(q + "previous_start_mismatches", b.PreviousMismatches);
            Emit(q + "exceptions", b.Exceptions);
            Emit(q + "nonfinite", b.NonFinite);
            if (b.FromCache) Emit(q + "load_ms", b.LoadMs);
            if (!double.IsNaN(b.BuildWorkMs))
            {
                Emit(q + "build_cpu_s", b.BuildWorkMs / 1000.0);
                Emit(q + "build_wall_s", b.BuildWallS);
                Emit(q + "build_slices", b.BuildSlices);
                Emit(q + "build_max_slice_ms", b.BuildMaxSliceMs);
                Emit(q + "build_us_per_texel", b.BuildWorkMs * 1000.0 / L0Cube.Count);
                Emit(q + "write_ms", b.WriteMs);
            }
            Emit(q + "derive_ms", b.DeriveMs);
            if (b.Stage != TerrainRasterModule.Stage.Ready) return;
            EmitText(q + "raster_hash", TerrainRasterModule.Hex(b.RasterHash));
            TerrainRaster r = b.Raster;
            if (!b.Home) return;
            Emit(q + "heff_derived", r.HEff != null);
            EmitText(q + "heff_note", r.HEff != null ? "derived (s_v " + r.Sv + ", " + ReferenceHypsometry.EarthPopulation + ")" : r.HEffNote);
            Emit(q + "land_share", r.LandShare);
            Emit(q + "land_q50_m", r.BodyQuantile(0.5));
            Emit(q + "land_q90_m", r.BodyQuantile(0.9));
            Emit(q + "land_q99_m", r.BodyQuantile(0.99));
            Emit(q + "height_at_stub_m", r.HeightAt(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg));
            if (r.HEff == null) return;
            Emit(q + "heff_at_stub_m", r.HEffAt(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg));
            float max = 0f;
            foreach (float v in r.HEff) max = Math.Max(max, v);
            Emit(q + "heff_max_m", max);
        }

        // After a build: the body's file read back now (the "cache load" of the done-criterion on a build start) and compared with the
        // raster that was built (round trip). NaN when there is nothing to read.
        private double ReloadMs(TerrainRasterModule.BodyRaster b)
        {
            if (b.Stage != TerrainRasterModule.Stage.Ready || b.FromCache) return double.NaN;
            string path = TerrainRasterCache.PathFor(TerrainRasterModule.CacheDir, b.Name);
            var watch = Stopwatch.StartNew();
            TerrainRasterCache.Entry e;
            string why;
            bool ok = TerrainRasterCache.TryRead(path, b.Key, out e, out why);
            double ms = watch.Elapsed.TotalMilliseconds;
            string q = "S0.raster." + b.Name + ".";
            EmitText(q + "reload", why);
            Emit(q + "reload_ms", ms);
            Emit(q + "reload_same", ok && e.Raster.ContentHash() == b.RasterHash);
            if (b.Home)
            {
                Emit("S0.raster.home.reload_ms", ms);
                Emit("S0.raster.home.reload_same", ok && e.Raster.ContentHash() == b.RasterHash);
            }
            return ok ? ms : double.NaN;
        }

        // The fingerprint of every body again in the flight, against the main menu's (D9-WP2 P-3 "bit-exactness across menu / flight").
        private IEnumerable<ProbeWait> FlightFingerprint(string p)
        {
            int compared = 0, mismatches = 0, exceptions = 0;
            foreach (TerrainRasterModule.BodyRaster b in TerrainRasterModule.Bodies)
            {
                if (b.FingerprintHash == 0UL || b.Body == null) continue;
                var watch = Stopwatch.StartNew();
                int ex;
                double[] now = TerrainRasterModule.FingerprintNow(b.Body, out ex);
                double ms = watch.Elapsed.TotalMilliseconds;
                int m = TerrainFingerprint.Mismatches(b.Fingerprint, now);
                compared++;
                mismatches += m;
                exceptions += ex;
                Emit(p + b.Name + ".mismatches", m);
                Emit(p + b.Name + ".ms", ms);
                if (b.Home)
                {
                    Emit(p + "home.mismatches", m);
                    Emit(p + "home.ms", ms);
                }
                yield return ProbeWait.Frames(1);
            }
            Emit(p + "bodies", compared);
            Emit(p + "mismatches", mismatches);
            Emit(p + "exceptions", exceptions);
        }

        private static double Num(double v)
        {
            return double.IsNaN(v) ? 0.0 : v;
        }
    }
}
