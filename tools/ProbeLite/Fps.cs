using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Profiling;

namespace ProbeLite
{
    // The frame sampler of the fps scenario (tools/vanilla_ground.py variant tvc1080, .local/work/s0/BASELINE-1080-PLAN.md section 4).
    // One timestamp per frame in the Update of a behaviour that lives through the scenes: the frame time is the difference of two consecutive
    // timestamps. With vsync off and no frame cap that is the rendered frame time; a window's mean is exactly its span over its frames, the
    // single frame carries the jitter of Unity's Update order only. Per frame also the Recorder "Gfx.WaitForPresentOnGfxThread" (the main
    // thread waiting for the GPU; valid in KSP's release player: G0 row G0.C09.recorders_valid, K-G0 start 2026-12-04 12:41).
    internal sealed class FpsSampler : MonoBehaviour
    {
        internal static FpsSampler Instance;

        private long last;
        private bool haveLast;
        private Recorder gpuWait;
        internal bool RecorderValid { get; private set; }

        // The frames of the running window (ms), its GPU waits (ms, NaN without the recorder), and every frame since the last ClearRecent
        // (the settle rule reads these).
        internal readonly List<double> Frames = new List<double>(16384);
        internal readonly List<double> GpuWaits = new List<double>(16384);
        internal readonly List<double> Recent = new List<double>(65536);
        internal bool Recording;

        // Log lines while a window records (written from any thread).
        private int logErrors, logLines, foreignLines;
        internal int LogErrors { get { return logErrors; } }
        internal int LogLines { get { return logLines; } }
        internal int ForeignLines { get { return foreignLines; } }
        internal string FirstError = "";

        // Called every frame after the timestamp (the scenario's per-frame guard, e.g. EVE kept clean in the pass without clouds).
        internal Action PerFrame;

        // KSP's reference frame in the flight (FlightGlobals.RefFrameIsRotating), and its switches while a window records
        // (BASELINE-1080-PLAUSIBILITY C2: a hold near the rotating-frame threshold could toggle it).
        internal int FrameSwitches;
        internal string RefFrame = "-";
        private int lastRotating = -1;

        // The held pod in the body's frame while a window records (decided after start 3: the pod must stand still; > 1 m/s is flagged): the path it
        // moved frame by frame (positions from latitude, longitude and altitude, both put at the body's current rotation, so the body's turning is not
        // movement), the largest single-frame speed, the start point; and Firefly (its strongest effect, its AtmoFxCamera) sampled every 30 frames.
        internal double PodPathM, PodMaxMps, FireflyMax, AtmoFxCams;
        internal double PodStartLat = double.NaN, PodStartLon, PodStartAlt;
        private double podLat, podLon, podAlt;
        private bool podHave;
        private int recordedFrames;

        internal static FpsSampler Ensure()
        {
            if (Instance != null) return Instance;
            var go = new GameObject("ProbeLite.FpsSampler");
            DontDestroyOnLoad(go);
            Instance = go.AddComponent<FpsSampler>();
            return Instance;
        }

        private void Awake()
        {
            try
            {
                gpuWait = Recorder.Get("Gfx.WaitForPresentOnGfxThread");
                RecorderValid = gpuWait != null && gpuWait.isValid;
                if (RecorderValid) gpuWait.enabled = true;
            }
            catch (Exception)
            {
                RecorderValid = false;
            }
            Application.logMessageReceivedThreaded += OnLog;
            Lite.Say("fps sampler: Stopwatch " + Stopwatch.Frequency + " Hz (high resolution " + Stopwatch.IsHighResolution + "), recorder Gfx.WaitForPresentOnGfxThread valid " + RecorderValid);
        }

        private void OnDestroy()
        {
            Application.logMessageReceivedThreaded -= OnLog;
        }

        private void OnLog(string condition, string stackTrace, LogType type)
        {
            if (!Recording) return;
            Interlocked.Increment(ref logLines);
            if (condition == null || !condition.StartsWith(Lite.Tag, StringComparison.Ordinal)) Interlocked.Increment(ref foreignLines);
            if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert)
            {
                if (Interlocked.Increment(ref logErrors) == 1) FirstError = (type + ": " + condition).Replace('\t', ' ').Replace('\n', ' ');
            }
        }

        private void Update()
        {
            long now = Stopwatch.GetTimestamp();
            if (haveLast)
            {
                double ms = (now - last) * 1000.0 / Stopwatch.Frequency;
                if (Recent.Count < Recent.Capacity) Recent.Add(ms);
                if (Recording)
                {
                    Frames.Add(ms);
                    GpuWaits.Add(RecorderValid ? gpuWait.elapsedNanoseconds / 1e6 : double.NaN);
                }
            }
            last = now;
            haveLast = true;
            if (HighLogic.LoadedSceneIsFlight)
            {
                int rot = FlightGlobals.RefFrameIsRotating ? 1 : 0;
                if (Recording && lastRotating >= 0 && rot != lastRotating) FrameSwitches++;
                lastRotating = rot;
                RefFrame = rot == 1 ? "rotating" : "inertial";
                if (Recording && haveLast) TrackPod(Frames.Count > 0 ? Frames[Frames.Count - 1] : double.NaN);
            }
            else
            {
                lastRotating = -1;
                RefFrame = "-";
            }
            Action a = PerFrame;
            if (a != null) a();
        }

        private void TrackPod(double frameMs)
        {
            Vessel v = FlightGlobals.ActiveVessel;
            if (v == null || v.mainBody == null) return;
            CelestialBody body = v.mainBody;
            double lat, lon, alt;
            body.GetLatLonAlt(v.GetWorldPos3D(), out lat, out lon, out alt);
            if (podHave)
            {
                double d = (body.GetRelSurfacePosition(lat, lon, alt) - body.GetRelSurfacePosition(podLat, podLon, podAlt)).magnitude;
                PodPathM += d;
                if (frameMs > 0.0) PodMaxMps = Math.Max(PodMaxMps, d / (frameMs / 1000.0));
            }
            else
            {
                PodStartLat = lat; PodStartLon = lon; PodStartAlt = alt;
            }
            podLat = lat; podLon = lon; podAlt = alt; podHave = true;
            if (recordedFrames++ % 30 == 0)
            {
                FireflyMax = Math.Max(FireflyMax, FireflyLite.Strength(v));
                AtmoFxCams = Math.Max(AtmoFxCams, FireflyLite.Cameras());
            }
        }

        // The net distance of the pod from where the window began (m), NaN outside the flight.
        internal double PodNetM()
        {
            Vessel v = FlightGlobals.ActiveVessel;
            if (!podHave || v == null || v.mainBody == null || double.IsNaN(PodStartLat)) return double.NaN;
            return (v.mainBody.GetRelSurfacePosition(podLat, podLon, podAlt) - v.mainBody.GetRelSurfacePosition(PodStartLat, PodStartLon, PodStartAlt)).magnitude;
        }

        internal void ClearRecent()
        {
            Recent.Clear();
        }

        internal void BeginWindow()
        {
            Frames.Clear();
            GpuWaits.Clear();
            logErrors = logLines = foreignLines = 0;
            FrameSwitches = 0;
            PodPathM = PodMaxMps = FireflyMax = AtmoFxCams = 0.0;
            PodStartLat = double.NaN;
            podHave = false;
            recordedFrames = 0;
            FirstError = "";
            Recording = true;
        }

        internal void EndWindow()
        {
            Recording = false;
        }
    }

    // The process's working set (Windows' K32GetProcessMemoryInfo, as src/Atmospheres/Testing/Census/G0Memory.cs reads it).
    internal static class Memory
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCountersEx
        {
            public uint Cb;
            public uint PageFaultCount;
            public UIntPtr PeakWorkingSetSize;
            public UIntPtr WorkingSetSize;
            public UIntPtr QuotaPeakPagedPoolUsage;
            public UIntPtr QuotaPagedPoolUsage;
            public UIntPtr QuotaPeakNonPagedPoolUsage;
            public UIntPtr QuotaNonPagedPoolUsage;
            public UIntPtr PagefileUsage;
            public UIntPtr PeakPagefileUsage;
            public UIntPtr PrivateUsage;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool K32GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCountersEx counters, uint size);

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

        // The machine's available physical memory (GlobalMemoryStatusEx ullAvailPhys), GB; NaN where it cannot be read.
        internal static double AvailableGb()
        {
            try
            {
                var s = new MemoryStatusEx { Length = (uint)Marshal.SizeOf(typeof(MemoryStatusEx)) };
                if (GlobalMemoryStatusEx(ref s)) return s.AvailPhys / 1073741824.0;
            }
            catch (Exception)
            {
                // NaN below.
            }
            return double.NaN;
        }

        internal static double WorkingSetGb()
        {
            try
            {
                ProcessMemoryCountersEx c;
                if (K32GetProcessMemoryInfo(GetCurrentProcess(), out c, (uint)Marshal.SizeOf(typeof(ProcessMemoryCountersEx))))
                    return c.WorkingSetSize.ToUInt64() / 1073741824.0;
            }
            catch (Exception)
            {
                // Not on Windows or the call is missing: NaN.
            }
            return double.NaN;
        }
    }

    // Settle, windows, rows, raw frame files and pictures. Everything goes under PluginData/fps: windows.tsv (one row per window or skipped view),
    // frames/<pass>_<view>_<window>.txt (the window's frame times, ms, one per line; tools/vanilla_ground.py fpstable computes the statistics from
    // these), pictures/<pass>_<view>.png.
    internal static class FpsWindows
    {
        internal const string Header = "pass\tview\twindow\tfile\tstart_s\tseconds\tframes\tmean_ms\tfps\tgpu_wait_ms\tgc0\tlog_errors\tlog_lines_per_s\tforeign_lines_per_s\t"
                                       + "vessels_loaded\teve_clouds\teve_renderers\ttemporal\tsun_elev_deg\tcam_lat\tcam_lon\tcam_alt_m\tcam_az_deg\tcam_el_deg\tscreen\tcam_px\t"
                                       + "fov\tws_gb\tsettle_s\tsettle\tsun_p_deg\taim_err_deg\tpos_err_m\tavail_gb\tref_frame\tframe_switches\ttufx\t"
                                       + "pod_net_m\tpod_mean_mps\tpod_max_mps\tfirefly\tatmofx_cams\tfrozen_parts\tnote";

        // The flight view whose pose the rows compare the camera with (null outside the flight and in the map view).
        internal static FpsView CurrentView;

        // The angle between the camera's view and the view's planned direction (deg) and the distance of the camera from its planned place (m);
        // NaN where there is no planned pose.
        internal static void PoseError(out double aimDeg, out double posM)
        {
            aimDeg = posM = double.NaN;
            FpsView v = CurrentView;
            if (v == null || v.Map || !HighLogic.LoadedSceneIsFlight || MapView.MapIsEnabled || FlightCamera.fetch == null || FlightCamera.fetch.mainCamera == null) return;
            Vector3d pos, fwd, up;
            if (!Fps.Camera(v, out pos, out fwd, out up)) return;
            Transform t = FlightCamera.fetch.mainCamera.transform;
            double dot = Math.Max(-1.0, Math.Min(1.0, Vector3d.Dot(fwd.normalized, ((Vector3d)t.forward).normalized)));
            aimDeg = Math.Acos(dot) * 180.0 / Math.PI;
            posM = (pos - (Vector3d)t.position).magnitude;
        }

        internal static string Folder { get { return Path.Combine(Lite.Data, "fps"); } }

        // Context the rows carry, set by the scene's flow before a view.
        internal static double SunElevation = double.NaN;
        internal static string Settle = "";
        internal static double SettleS = double.NaN;

        // The settle rule: at least Lite.SettleMinS, then until the mean frame time of the last two 2 s blocks differs by less than 3 %, at most
        // Lite.SettleMaxS. Yields are the caller's to pass on.
        internal static IEnumerable SettleFrames()
        {
            FpsSampler s = FpsSampler.Ensure();
            s.ClearRecent();
            double t0 = Time.realtimeSinceStartup;
            double nextCheck = 0;
            Settle = "limit";
            while (true)
            {
                yield return null;
                double el = Time.realtimeSinceStartup - t0;
                if (el >= Lite.SettleMinS && el >= nextCheck)
                {
                    nextCheck = el + 0.5;
                    double a, b;
                    if (LastTwoBlocks(s.Recent, 2000.0, out a, out b) && Math.Abs(a - b) / b < 0.03)
                    {
                        Settle = "stable";
                        break;
                    }
                }
                if (el >= Lite.SettleMaxS) break;
            }
            SettleS = Time.realtimeSinceStartup - t0;
        }

        // The mean frame time of the last block of blockMs and of the block before it; false where the frames do not fill two blocks.
        internal static bool LastTwoBlocks(List<double> frames, double blockMs, out double last, out double before)
        {
            last = before = double.NaN;
            double sum = 0;
            int n = 0, i = frames.Count - 1;
            for (; i >= 0 && sum < blockMs; i--) { sum += frames[i]; n++; }
            if (sum < blockMs || n == 0) return false;
            last = sum / n;
            double sum2 = 0;
            int n2 = 0;
            for (; i >= 0 && sum2 < blockMs; i--) { sum2 += frames[i]; n2++; }
            if (sum2 < blockMs || n2 == 0) return false;
            before = sum2 / n2;
            return true;
        }

        // One window of Lite.WindowS seconds; then its row and its frame file.
        internal static IEnumerable Window(string pass, string view, string window, string note)
        {
            FpsSampler s = FpsSampler.Ensure();
            int gc0 = GC.CollectionCount(0);
            double start = Time.realtimeSinceStartup;
            long t0 = Stopwatch.GetTimestamp();
            s.BeginWindow();
            while ((Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency < Lite.WindowS) yield return null;
            s.EndWindow();
            double seconds = (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;
            gc0 = GC.CollectionCount(0) - gc0;
            WriteRow(pass, view, window, start, seconds, s, gc0, note);
        }

        private static string F(double v)
        {
            return double.IsNaN(v) ? "nan" : v.ToString("0.####", CultureInfo.InvariantCulture);
        }

        private static void WriteRow(string pass, string view, string window, double start, double seconds, FpsSampler s, int gc0, string note)
        {
            int n = s.Frames.Count;
            double sum = 0, gw = 0;
            int ng = 0;
            for (int i = 0; i < n; i++)
            {
                sum += s.Frames[i];
                double g = s.GpuWaits[i];
                if (!double.IsNaN(g)) { gw += g; ng++; }
            }
            double mean = n > 0 ? sum / n : double.NaN;
            string file = pass + "_" + view + "_" + window + ".txt";
            Directory.CreateDirectory(Path.Combine(Folder, "frames"));
            var sb = new StringBuilder(n * 8);
            for (int i = 0; i < n; i++) sb.Append(s.Frames[i].ToString("0.000", CultureInfo.InvariantCulture)).Append('\n');
            File.WriteAllText(Path.Combine(Path.Combine(Folder, "frames"), file), sb.ToString());

            double az, el, alt, lat, lon;
            Camera cam = Fps.MainCamera();
            bool read = Fps.ReadCamera(out az, out el, out alt, out lat, out lon);
            string fov = cam != null ? F(cam.fieldOfView) : "nan";
            string px = cam != null ? cam.pixelWidth + "x" + cam.pixelHeight : "none";
            if (!read) { az = el = alt = double.NaN; }
            double aimErr, posErr;
            PoseError(out aimErr, out posErr);
            string tufx = TufxLite.Current();
            string[] cells =
            {
                pass, view, window, file, F(start), F(seconds), n.ToString(CultureInfo.InvariantCulture), F(mean), F(n > 0 ? n / seconds : double.NaN),
                F(ng > 0 ? gw / ng : double.NaN), gc0.ToString(CultureInfo.InvariantCulture), s.LogErrors.ToString(CultureInfo.InvariantCulture),
                F(s.LogLines / seconds), F(s.ForeignLines / seconds), Fps.LoadedVessels().ToString(CultureInfo.InvariantCulture),
                EveLite.CloudCount().ToString(CultureInfo.InvariantCulture), EveLite.RendererCount().ToString(CultureInfo.InvariantCulture), EveLite.Temporal(),
                F(SunElevation), F(lat), F(lon), F(alt), F(az), F(el), Screen.width + "x" + Screen.height, px, fov, F(Memory.WorkingSetGb()), F(SettleS), Settle,
                F(Fps.SunElevationAt(Fps.PLat, Fps.PLon)), F(aimErr), F(posErr), F(Memory.AvailableGb()), s.RefFrame,
                s.FrameSwitches.ToString(CultureInfo.InvariantCulture), tufx,
                F(HighLogic.LoadedSceneIsFlight ? s.PodNetM() : double.NaN), F(HighLogic.LoadedSceneIsFlight ? s.PodPathM / seconds : double.NaN),
                F(HighLogic.LoadedSceneIsFlight ? s.PodMaxMps : double.NaN), F(s.FireflyMax), F(s.AtmoFxCams), Hover.FrozenParts.ToString(CultureInfo.InvariantCulture),
                (note + (s.LogErrors > 0 ? " first error: " + s.FirstError : "")).Replace('\t', ' ').Trim()
            };
            AppendRow(string.Join("\t", cells));
            Lite.Say("window " + pass + "/" + view + "/" + window + ": " + n + " frames in " + F(seconds) + " s = " + F(n / seconds) + " fps, mean " + F(mean) + " ms, gpu wait "
                     + F(ng > 0 ? gw / ng : double.NaN) + " ms, log errors " + s.LogErrors + ", vessels " + Fps.LoadedVessels() + ", EVE clouds " + EveLite.CloudCount()
                     + ", temporal " + EveLite.Temporal() + ", TUFX " + tufx + ", frame " + s.RefFrame + " (" + s.FrameSwitches + " switches), aim error " + F(aimErr)
                     + " deg, place error " + F(posErr) + " m, pod path " + F(s.PodPathM) + " m (net " + F(s.PodNetM()) + " m, max " + F(s.PodMaxMps) + " m/s), Firefly "
                     + F(s.FireflyMax) + ", AtmoFx cameras " + F(s.AtmoFxCams) + ", working set " + F(Memory.WorkingSetGb()) + " GB, available " + F(Memory.AvailableGb()) + " GB");
        }

        // A view that was not measured: a row with no frames and the reason.
        internal static void Skipped(string pass, string view, string reason)
        {
            AppendRow(pass + "\t" + view + "\t-\tskipped\t" + F(Time.realtimeSinceStartup) + "\t0\t0\tnan\tnan\tnan\t0\t0\tnan\tnan\t0\t0\t0\t-\tnan\tnan\tnan\tnan\tnan\tnan\t-\t-\tnan\tnan\tnan\t-\t"
                      + "nan\tnan\tnan\tnan\t-\t0\t-\tnan\tnan\tnan\tnan\tnan\t0\t" + ("skipped: " + reason).Replace('\t', ' '));
            Lite.Say("view " + pass + "/" + view + " skipped: " + reason);
        }

        private static void AppendRow(string row)
        {
            Directory.CreateDirectory(Folder);
            string path = Path.Combine(Folder, "windows.tsv");
            string text = (File.Exists(path) ? "" : Header + "\n") + row + "\n";
            File.AppendAllText(path, text);
        }

        // One picture of the screen as it stands (UI hidden by the caller), outside every window.
        internal static IEnumerable Picture(string pass, string view)
        {
            yield return new WaitForEndOfFrame();
            Texture2D tex = null;
            try
            {
                tex = ScreenCapture.CaptureScreenshotAsTexture();
                string dir = Path.Combine(Folder, "pictures");
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(Path.Combine(dir, pass + "_" + view + ".png"), tex.EncodeToPNG());
            }
            catch (Exception e)
            {
                Lite.Warn("picture " + pass + "/" + view + " not written: " + e.Message);
            }
            if (tex != null) UnityEngine.Object.Destroy(tex);
        }
    }
}
