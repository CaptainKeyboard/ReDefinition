using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres
{
    // One frame as the sampler saw it: when it began (Stopwatch seconds), its length from one early Update to the next, the main thread's
    // busy time (physics steps, then the earliest Update to the end of the frame's rendering on the main thread), the stand-in loop's real
    // length, the sampler's own main-thread time, and Unity's PlayerLoop recorder where this player has one (NaN otherwise).
    internal struct G0FrameSample
    {
        internal double Time, FrameMs, MainMs, PhysicsMs, CpuLoadMs, InstrMs, RecorderMs;
    }

    // One frame of the proxy's GPU timestamps (read a few frames after it ran): the time from the Present before to this frame's Present
    // (GPU idle included), from the frame's first marker to its Present, the dummy pass between its two markers, the empty marker pair
    // (the profiler's own cost) and the bracketed probe work (D3D12 round trip). NaN where a marker is missing.
    internal struct G0GpuSample
    {
        internal double Time, PresentToPresentMs, SpanMs, DummyMs, PairMs, BracketMs;
        // S0 P08: the named segments of a pass (G0Sampler.MarkSegment): Segments[k] = the GPU ms from the segment marker before k to marker k
        // (NaN where marker k or its predecessor is missing), SegmentSpanMs = the first segment marker to the last; null / NaN in a frame
        // without segment markers.
        internal double[] Segments;
        internal double SegmentSpanMs;
        // A3 H5: the weather chain's mix between its two markers (FieldChainGpu.MixMark); NaN in a frame without a mix
        internal double ChainMixMs;
    }

    // The samples of one window.
    internal sealed class G0Window
    {
        internal double Start, End;
        internal G0FrameSample[] Frames;
        internal G0GpuSample[] Gpu;

        // Errors, exceptions and asserts the game logged during the window (any thread), and the first of them (fix round 2: EVE's
        // exceptions ran through the base windows of the first full start).
        internal int LogErrors;
        internal string FirstLogError = "";

        // Every line other code than ours logged during the window, and the lines per source (fix round 3).
        internal int ForeignLogLines;
        internal readonly Dictionary<string, int> LogSources = new Dictionary<string, int>();

        internal double Seconds
        {
            get { return End - Start; }
        }

        // The batch means of one quantity of the frames over this window.
        internal double[] FrameBatches(Func<G0FrameSample, double> pick)
        {
            var t = new double[Frames.Length];
            var v = new double[Frames.Length];
            for (int i = 0; i < Frames.Length; i++)
            {
                t[i] = Frames[i].Time;
                v[i] = pick(Frames[i]);
            }
            return G0Stats.BatchMeans(t, v, Start, Math.Max(1e-6, Seconds));
        }

        internal double[] GpuBatches(Func<G0GpuSample, double> pick)
        {
            var t = new double[Gpu.Length];
            var v = new double[Gpu.Length];
            for (int i = 0; i < Gpu.Length; i++)
            {
                t[i] = Gpu[i].Time;
                v[i] = pick(Gpu[i]);
            }
            return G0Stats.BatchMeans(t, v, Start, Math.Max(1e-6, Seconds));
        }

        // The batch means of segment k (S0 P08), and of the span from the first segment marker to the last.
        internal double[] SegmentBatches(int k)
        {
            return GpuBatches(g => g.Segments != null && k >= 0 && k < g.Segments.Length ? g.Segments[k] : double.NaN);
        }

        internal double[] SegmentSpanBatches()
        {
            return GpuBatches(g => g.SegmentSpanMs);
        }

        // The GPU frames of the window that carried segment k.
        internal int SegmentFrames(int k)
        {
            int n = 0;
            foreach (G0GpuSample g in Gpu)
            {
                if (g.Segments != null && k >= 0 && k < g.Segments.Length && !double.IsNaN(g.Segments[k])) n++;
            }
            return n;
        }
    }

    // The in-process timer of the measured base (P9-v4 3.1, method (a) plus GPU timestamps; PresentMon is not installed): per frame the
    // frame time, the main thread's busy time and, through the dxgi proxy's D3D11 timestamp queries (src/DxgiProxy/Diagnostics/
    // GpuProfiler.cpp), the GPU times between markers of its own; and the stand-in load: a fixed GPU dummy pass (ping-pong blits of a
    // float target, executed each frame in LateUpdate between two markers) and a main-thread busy loop of a fixed length.
    //
    // The proxy is reached by its exports, as the main mod's GpuProfiler reaches it; KspProfRead hands out the last complete frame without
    // consuming it, so this timer and the main mod's profiler can read side by side. The marker ids of this timer lie at 900001 and up,
    // far from the main profiler's (which count from 2) and below the proxy's own (1000000 and up); no label is set for them (a label
    // would grow the proxy's label table to the id).
    //
    // [VERIFY] The main-thread time is the earliest Update (KSP TimingManager, ObscenelyEarly) to WaitForEndOfFrame plus the physics steps
    // before it; Unity's input handling and the wait for the render thread lie outside it by construction (the wait is what is left out
    // on purpose, P9-v4 2.1); whether WaitForEndOfFrame comes after the main thread's last render submission in KSP's player is taken from
    // Unity's documented player loop, not measured here.
    // [VERIFY] The GPU span (frame marker to Present) is the GPU busy time only while the GPU has no idle gap inside the frame; the
    // Present-to-Present time includes the idle gap at the frame's start. Both are written.
    internal sealed class G0Sampler : MonoBehaviour
    {
        private const string Proxy = "dxgi.dll";

        [DllImport(Proxy, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr KspProfGetMarkerFunc();

        [DllImport(Proxy, CallingConvention = CallingConvention.Cdecl)]
        private static extern void KspProfSetEnabled(int enabled);

        [DllImport(Proxy, CallingConvention = CallingConvention.Cdecl)]
        private static extern int KspProfRead([Out] int[] ids, [Out] float[] ms, int capacity, out int frameNumber);

        internal const int PresentId = 1;
        internal const int FrameBeginId = 900001, DummyBeginId = 900002, DummyEndId = 900003, PairBeginId = 900004, PairEndId = 900005;
        internal const int BracketBeginId = 900006, BracketEndId = 900007;
        // A3 H5: the weather chain's mix (FieldChainGpu.MixMark: before its dispatches, after them)
        internal const int ChainMixBeginId = 900008, ChainMixEndId = 900009;
        // S0 P08: the segment markers of a pass (FieldHostRenderer.SegmentMark: index 0 before the first pass, i after pass i), at 900100 + i.
        internal const int SegmentBaseId = 900100, SegmentSlots = 16;
        private const int Capacity = 4096;

        private static G0Sampler instance;

        private IntPtr markerFunc = IntPtr.Zero;
        private bool enabledHere;

        // Null while the proxy's timestamps run; else why there are none.
        internal string GpuProblem { get; private set; }

        // Proxy frames read so far (a few frames after the start they must grow, else the proxy measures nothing).
        internal int GpuFramesRead { get; private set; }

        // Whether Unity's PlayerLoop recorder is valid in this player (P9-v4 2.1: to be checked in WP1).
        internal bool RecorderValid { get; private set; }
        private UnityEngine.Profiling.Recorder playerLoop;

        private readonly int[] readIds = new int[Capacity];
        private readonly float[] readMs = new float[Capacity];
        private int lastProxyFrame = -1;

        // The stand-in load.
        private bool dummyOn, cpuOn;
        private double cpuLoadMs = 1.0;
        private CommandBuffer dummyBuffer, pairBuffer, bracketBuffer;
        private RenderTexture[] ping;
        internal int DummyBlits { get; private set; }
        internal int DummyWidth { get; private set; }
        internal int DummyHeight { get; private set; }

        // The frame's clock.
        private TimingManager.UpdateAction onEarly, onFixedEarly;
        private bool hooked;
        private int earlyFrame = -1, hookTries;
        private long frameStart, fixedStart, physicsTicks, instrTicks;
        private double pendingMain = double.NaN, pendingCpu, pendingRecorder = double.NaN;
        private bool endSeen;
        internal int Rehooks { get; private set; }

        // Read on the log's threads too.
        private volatile bool recording;
        private double windowStart;
        private readonly List<G0FrameSample> frames = new List<G0FrameSample>(4096);
        private readonly List<G0GpuSample> gpu = new List<G0GpuSample>(4096);

        // APPLY-COST-ANALYSIS (gf-pkg-6, ported from branch apply-cost): EVERY frame, also outside the recording windows, kept by its Unity
        // frame number: its length and main-thread time (closed at the next early Update) and, through a frame tag marker (TagBaseId + frame
        // mod TagSlots, issued right after the frame marker), its GPU span (frame marker to Present), Present-to-Present time and the field's
        // segments (light fill, march, span). Read by S0Probe for the frames around each field apply. [CLAUDE] 2^17 frames: a k20 ends near
        // frame 60 000.
        internal const int TagBaseId = 900200, TagSlots = 64;
        private const int FrameRing = 1 << 17;
        private readonly int[] ringCpuNo = new int[FrameRing], ringGpuNo = new int[FrameRing];
        private readonly float[] ringFrameMs = new float[FrameRing], ringMainMs = new float[FrameRing];
        private readonly float[] ringSpanMs = new float[FrameRing], ringP2pMs = new float[FrameRing], ringFillMs = new float[FrameRing],
            ringMarchMs = new float[FrameRing], ringSegMs = new float[FrameRing];

        internal struct FrameRow
        {
            internal double FrameMs, MainMs, GpuSpanMs, PresentToPresentMs, LightFillMs, MarchMs, SegSpanMs;
        }

        // the frame's row (NaN where the ring holds no value for that frame: overwritten, not read, or no proxy)
        internal FrameRow RowOf(int frame)
        {
            var r = new FrameRow
            {
                FrameMs = double.NaN, MainMs = double.NaN, GpuSpanMs = double.NaN, PresentToPresentMs = double.NaN, LightFillMs = double.NaN,
                MarchMs = double.NaN, SegSpanMs = double.NaN
            };
            if (frame <= 0) return r;
            int k = frame & (FrameRing - 1);
            if (ringCpuNo[k] == frame)
            {
                r.FrameMs = ringFrameMs[k];
                r.MainMs = ringMainMs[k];
            }
            if (ringGpuNo[k] == frame)
            {
                r.GpuSpanMs = ringSpanMs[k];
                r.PresentToPresentMs = ringP2pMs[k];
                r.LightFillMs = ringFillMs[k];
                r.MarchMs = ringMarchMs[k];
                r.SegSpanMs = ringSegMs[k];
            }
            return r;
        }

        private void RingCpu(int frame, double frameMs, double mainMs)
        {
            if (frame <= 0) return;
            int k = frame & (FrameRing - 1);
            ringCpuNo[k] = frame;
            ringFrameMs[k] = (float)frameMs;
            ringMainMs[k] = (float)mainMs;
        }

        // the proxy frame just read: its tag names the Unity frame (the newest frame at or before now with that residue)
        private void RingGpu(int count, double present, double[] seg, double segSpan)
        {
            int tag = -1;
            for (int i = 0; i < count; i++)
            {
                int t = readIds[i] - TagBaseId;
                if (t >= 0 && t < TagSlots)
                {
                    tag = t;
                    break;
                }
            }
            if (tag < 0) return;
            int now = Time.frameCount;
            int frame = now - ((now - tag) & (TagSlots - 1));
            if (frame <= 0) return;
            int k = frame & (FrameRing - 1);
            ringGpuNo[k] = frame;
            ringSpanMs[k] = (float)Between(count, FrameBeginId, PresentId);
            ringP2pMs[k] = (float)present;
            ringFillMs[k] = seg != null ? (float)seg[1] : float.NaN;
            ringMarchMs[k] = seg != null ? (float)seg[3] : float.NaN;
            ringSegMs[k] = seg != null ? (float)segSpan : float.NaN;
        }

        private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;

        internal static double NowSeconds()
        {
            return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        }

        internal static G0Sampler Get()
        {
            if (instance != null) return instance;
            var go = new GameObject("ReDefinition G0 sampler");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<G0Sampler>();
            return instance;
        }

        internal static void Release()
        {
            if (instance == null) return;
            Destroy(instance.gameObject);
            instance = null;
        }

        private void Awake()
        {
            onEarly = OnEarlyUpdate;
            onFixedEarly = OnEarlyFixedUpdate;
            try
            {
                markerFunc = KspProfGetMarkerFunc();
                KspProfSetEnabled(1);
                enabledHere = true;
                if (markerFunc == IntPtr.Zero) GpuProblem = "the proxy gave no marker callback";
            }
            catch (Exception e)
            {
                // Without the proxy the name resolves to the system's dxgi.dll, which has none of these exports.
                markerFunc = IntPtr.Zero;
                GpuProblem = "no GPU timestamps: the dxgi.dll proxy's profiler exports are not reachable (" + e.GetType().Name + ")";
            }
            try
            {
                playerLoop = UnityEngine.Profiling.Recorder.Get("PlayerLoop");
                RecorderValid = playerLoop != null && playerLoop.isValid;
                if (RecorderValid) playerLoop.enabled = true;
            }
            catch (Exception)
            {
                RecorderValid = false;
            }
            pairBuffer = new CommandBuffer { name = "ReDefinition G0 marker pair" };
            if (markerFunc != IntPtr.Zero)
            {
                pairBuffer.IssuePluginEvent(markerFunc, PairBeginId);
                pairBuffer.IssuePluginEvent(markerFunc, PairEndId);
            }
            Hook();
            Application.logMessageReceivedThreaded += OnLog;
            StartCoroutine(AfterPhysics());
            StartCoroutine(EndOfFrame());
        }

        private void Hook()
        {
            try
            {
                if (hooked)
                {
                    TimingManager.UpdateRemove(TimingManager.TimingStage.ObscenelyEarly, onEarly);
                    TimingManager.FixedUpdateRemove(TimingManager.TimingStage.ObscenelyEarly, onFixedEarly);
                }
                TimingManager.UpdateAdd(TimingManager.TimingStage.ObscenelyEarly, onEarly);
                TimingManager.FixedUpdateAdd(TimingManager.TimingStage.ObscenelyEarly, onFixedEarly);
                hooked = true;
            }
            catch (Exception)
            {
                // No TimingManager in this scene yet: Update tries again.
                hooked = false;
            }
        }

        private void OnEarlyFixedUpdate()
        {
            fixedStart = Stopwatch.GetTimestamp();
        }

        private IEnumerator AfterPhysics()
        {
            var wait = new WaitForFixedUpdate();
            while (true)
            {
                yield return wait;
                if (fixedStart != 0)
                {
                    physicsTicks += Stopwatch.GetTimestamp() - fixedStart;
                    fixedStart = 0;
                }
            }
        }

        // The start of a frame: the previous frame is closed with its length, the GPU frame marker goes into the render stream.
        private void OnEarlyUpdate()
        {
            // Started already in this frame (by Update's fallback, where TimingManager runs after this component).
            if (earlyFrame == Time.frameCount) return;
            long now = Stopwatch.GetTimestamp();
            // APPLY-COST: the closing frame (earlyFrame) into the ring, recording or not
            if (frameStart != 0 && endSeen) RingCpu(earlyFrame, (now - frameStart) * TickMs, pendingMain + physicsTicks * TickMs);
            if (frameStart != 0 && endSeen && recording)
            {
                frames.Add(new G0FrameSample
                {
                    Time = frameStart / (double)Stopwatch.Frequency,
                    FrameMs = (now - frameStart) * TickMs,
                    // The physics steps that ran inside this frame's interval (before the next early Update) belong to it.
                    MainMs = pendingMain + physicsTicks * TickMs,
                    PhysicsMs = physicsTicks * TickMs,
                    CpuLoadMs = pendingCpu,
                    InstrMs = instrTicks * TickMs,
                    RecorderMs = pendingRecorder
                });
            }
            frameStart = now;
            physicsTicks = 0;
            instrTicks = 0;
            pendingCpu = 0.0;
            endSeen = false;
            earlyFrame = Time.frameCount;
            if (markerFunc != IntPtr.Zero)
            {
                GL.IssuePluginEvent(markerFunc, FrameBeginId);
                GL.IssuePluginEvent(markerFunc, TagBaseId + (Time.frameCount & (TagSlots - 1)));
            }
            instrTicks += Stopwatch.GetTimestamp() - now;
        }

        private void Update()
        {
            // The early hook did not run in this frame: TimingManager was rebuilt with the scene (or not there yet). Hooked again, and
            // the frame's start taken here so that the frame is not lost.
            if (earlyFrame == Time.frameCount) return;
            hookTries++;
            FallbackFrames++;
            if (hookTries % 30 == 1)
            {
                Hook();
                Rehooks++;
            }
            OnEarlyUpdate();
        }

        // Frames whose start was taken in Update instead of the early hook.
        internal int FallbackFrames { get; private set; }

        private void LateUpdate()
        {
            if (cpuOn)
            {
                long t0 = Stopwatch.GetTimestamp();
                long ticks = (long)(cpuLoadMs / TickMs);
                while (Stopwatch.GetTimestamp() - t0 < ticks)
                {
                }
                pendingCpu = (Stopwatch.GetTimestamp() - t0) * TickMs;
            }
            if (dummyOn && dummyBuffer != null) Graphics.ExecuteCommandBuffer(dummyBuffer);
            long i0 = Stopwatch.GetTimestamp();
            if (markerFunc != IntPtr.Zero)
            {
                Graphics.ExecuteCommandBuffer(pairBuffer);
                ReadProxy();
            }
            instrTicks += Stopwatch.GetTimestamp() - i0;
        }

        private IEnumerator EndOfFrame()
        {
            var wait = new WaitForEndOfFrame();
            while (true)
            {
                yield return wait;
                long now = Stopwatch.GetTimestamp();
                pendingMain = frameStart != 0 ? (now - frameStart) * TickMs : double.NaN;
                pendingRecorder = double.NaN;
                if (RecorderValid)
                {
                    try
                    {
                        pendingRecorder = playerLoop.elapsedNanoseconds / 1e6;
                    }
                    catch (Exception)
                    {
                        RecorderValid = false;
                    }
                }
                endSeen = true;
            }
        }

        private void ReadProxy()
        {
            int frame;
            int count;
            try
            {
                count = KspProfRead(readIds, readMs, Capacity, out frame);
            }
            catch (Exception e)
            {
                GpuProblem = "the proxy's frame could not be read (" + e.GetType().Name + ")";
                markerFunc = IntPtr.Zero;
                return;
            }
            if (frame == lastProxyFrame || count < 2) return;
            lastProxyFrame = frame;
            GpuFramesRead++;
            double present = readIds[count - 1] == PresentId ? readMs[count - 1] : double.NaN;
            double span;
            double[] seg = SegmentsOf(readIds, readMs, count, out span);
            // APPLY-COST: every proxy frame into the ring by its Unity frame (recording or not)
            RingGpu(count, present, seg, span);
            if (!recording) return;
            gpu.Add(new G0GpuSample
            {
                Time = NowSeconds(),
                PresentToPresentMs = present,
                SpanMs = Between(count, FrameBeginId, PresentId),
                DummyMs = Between(count, DummyBeginId, DummyEndId),
                PairMs = Between(count, PairBeginId, PairEndId),
                BracketMs = Between(count, BracketBeginId, BracketEndId),
                Segments = seg,
                SegmentSpanMs = span,
                ChainMixMs = Between(count, ChainMixBeginId, ChainMixEndId)
            });
        }

        // The segments of the frame read (S0 P08): per segment marker the ms from the segment marker before it; null where the frame has none.
        internal static double[] SegmentsOf(int[] ids, float[] ms, int count, out double span)
        {
            double[] seg = null;
            span = double.NaN;
            double first = double.NaN, prev = double.NaN;
            for (int i = 0; i < count; i++)
            {
                int k = ids[i] - SegmentBaseId;
                if (k < 0 || k >= SegmentSlots) continue;
                if (seg == null)
                {
                    seg = new double[SegmentSlots];
                    for (int j = 0; j < SegmentSlots; j++) seg[j] = double.NaN;
                }
                double t = ms[i] >= 0f ? ms[i] : double.NaN;
                seg[k] = t - prev;
                if (double.IsNaN(first)) first = t;
                prev = t;
                span = t - first;
            }
            return seg;
        }

        // Puts segment marker k into a buffer (FieldHostRenderer.SegmentMark); nothing without the proxy.
        internal void MarkSegment(CommandBuffer buffer, int k)
        {
            if (markerFunc != IntPtr.Zero && k >= 0 && k < SegmentSlots) buffer.IssuePluginEvent(markerFunc, SegmentBaseId + k);
        }

        // A3 H5: the weather chain mix's markers (FieldChainGpu.MixMark; end false before its dispatches, true after); nothing without the proxy
        internal void MarkChainMix(CommandBuffer buffer, bool end)
        {
            if (markerFunc != IntPtr.Zero) buffer.IssuePluginEvent(markerFunc, end ? ChainMixEndId : ChainMixBeginId);
        }

        // The milliseconds from the first marker of id a to the first marker of id b after it, in the frame read; NaN where one is missing.
        private double Between(int count, int a, int b)
        {
            for (int i = 0; i < count; i++)
            {
                if (readIds[i] != a) continue;
                for (int j = i + 1; j < count; j++)
                {
                    if (readIds[j] == b) return readMs[j] >= 0f && readMs[i] >= 0f ? readMs[j] - readMs[i] : double.NaN;
                }
                return double.NaN;
            }
            return double.NaN;
        }

        // --- the stand-in load -------------------------------------------------------------------------------------------------------

        // The dummy GPU pass: blits ping-pong between two float targets of the given size, between the dummy's two markers.
        internal void BuildDummy(int blits, int width, int height)
        {
            ReleaseDummy();
            DummyBlits = Math.Max(1, blits);
            DummyWidth = width;
            DummyHeight = height;
            ping = new RenderTexture[2];
            for (int i = 0; i < 2; i++)
            {
                ping[i] = new RenderTexture(width, height, 0, RenderTextureFormat.ARGBFloat) { name = "ReDefinition G0 dummy " + i };
                ping[i].Create();
            }
            dummyBuffer = new CommandBuffer { name = "ReDefinition G0 dummy load" };
            if (markerFunc != IntPtr.Zero) dummyBuffer.IssuePluginEvent(markerFunc, DummyBeginId);
            for (int i = 0; i < DummyBlits; i++) dummyBuffer.Blit(ping[i % 2], ping[(i + 1) % 2]);
            if (markerFunc != IntPtr.Zero) dummyBuffer.IssuePluginEvent(markerFunc, DummyEndId);
        }

        private void ReleaseDummy()
        {
            dummyOn = false;
            if (dummyBuffer != null) dummyBuffer.Release();
            dummyBuffer = null;
            if (ping == null) return;
            foreach (RenderTexture rt in ping)
            {
                if (rt == null) continue;
                rt.Release();
                Destroy(rt);
            }
            ping = null;
        }

        internal bool DummyOn
        {
            get { return dummyOn; }
            set { dummyOn = value && dummyBuffer != null; }
        }

        internal bool CpuLoadOn
        {
            get { return cpuOn; }
            set { cpuOn = value; }
        }

        internal double CpuLoadMs
        {
            get { return cpuLoadMs; }
            set { cpuLoadMs = Math.Max(0.0, value); }
        }

        // Executes work recorded by fill between the bracket's two markers (the D3D12 round trip); the work's GPU time is in BracketMs.
        internal void ExecuteBracketed(Action<CommandBuffer> fill)
        {
            if (bracketBuffer == null) bracketBuffer = new CommandBuffer { name = "ReDefinition G0 bracket" };
            bracketBuffer.Clear();
            if (markerFunc != IntPtr.Zero) bracketBuffer.IssuePluginEvent(markerFunc, BracketBeginId);
            fill(bracketBuffer);
            if (markerFunc != IntPtr.Zero) bracketBuffer.IssuePluginEvent(markerFunc, BracketEndId);
            Graphics.ExecuteCommandBuffer(bracketBuffer);
        }

        internal bool GpuTimed
        {
            get { return markerFunc != IntPtr.Zero && GpuProblem == null; }
        }

        // --- windows -----------------------------------------------------------------------------------------------------------------

        internal void BeginWindow()
        {
            frames.Clear();
            gpu.Clear();
            lock (logLock)
            {
                windowLogErrors = 0;
                windowFirstLogError = "";
                windowForeignLines = 0;
                windowSources.Clear();
            }
            windowStart = NowSeconds();
            recording = true;
        }

        // The GPU frames of the running window that pass the test (S0 P10: frames with every unit kernel's segment).
        internal int GpuCount(Func<G0GpuSample, bool> pick)
        {
            int n = 0;
            foreach (G0GpuSample g in gpu)
                if (pick(g)) n++;
            return n;
        }

        internal G0Window EndWindow()
        {
            recording = false;
            var window = new G0Window { Start = windowStart, End = NowSeconds(), Frames = frames.ToArray(), Gpu = gpu.ToArray() };
            lock (logLock)
            {
                window.LogErrors = windowLogErrors;
                window.FirstLogError = windowFirstLogError;
                window.ForeignLogLines = windowForeignLines;
                foreach (KeyValuePair<string, int> kv in windowSources) window.LogSources[kv.Key] = kv.Value;
            }
            return window;
        }

        // The game's log, every thread: errors, exceptions and asserts counted while a window records.
        private readonly object logLock = new object();
        private int windowLogErrors;
        private string windowFirstLogError = "";

        // Every line the game logs while a window records, but ours (ATMORESULT and the mod's own "[ReDefinition]" lines), counted by its
        // source: the leading "[tag]" of the line, else its first 40 characters (fix round 3: another mod's log spam is main-thread work
        // inside M and must be visible).
        private readonly Dictionary<string, int> windowSources = new Dictionary<string, int>();
        private int windowForeignLines;

        internal static string LogSource(string condition)
        {
            if (string.IsNullOrEmpty(condition)) return "(empty)";
            string line = condition.TrimStart();
            if (line.StartsWith("[", StringComparison.Ordinal))
            {
                int close = line.IndexOf(']');
                if (close > 0 && close < 60) return line.Substring(0, close + 1);
            }
            int end = line.IndexOf('\n');
            if (end < 0) end = line.Length;
            return line.Substring(0, Math.Min(40, end));
        }

        internal static bool IsOwnLine(string condition)
        {
            return condition != null && (condition.StartsWith(AtmoResult.Tag, StringComparison.Ordinal) || condition.StartsWith("[ReDefinition]", StringComparison.Ordinal));
        }

        private void OnLog(string condition, string stackTrace, LogType type)
        {
            if (!recording) return;
            if (!IsOwnLine(condition))
            {
                string source = LogSource(condition);
                lock (logLock)
                {
                    windowForeignLines++;
                    int n;
                    windowSources.TryGetValue(source, out n);
                    if (n == 0 && windowSources.Count >= 200) source = "(other sources)";
                    windowSources.TryGetValue(source, out n);
                    windowSources[source] = n + 1;
                }
            }
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
            lock (logLock)
            {
                if (windowLogErrors++ == 0)
                {
                    string first = (condition ?? "") + (string.IsNullOrEmpty(stackTrace) ? "" : " | " + stackTrace.Split('\n')[0]);
                    windowFirstLogError = first.Length > 300 ? first.Substring(0, 300) : first;
                }
            }
        }

        private void OnDestroy()
        {
            Application.logMessageReceivedThreaded -= OnLog;
            ReleaseDummy();
            if (pairBuffer != null) pairBuffer.Release();
            if (bracketBuffer != null) bracketBuffer.Release();
            try
            {
                TimingManager.UpdateRemove(TimingManager.TimingStage.ObscenelyEarly, onEarly);
                TimingManager.FixedUpdateRemove(TimingManager.TimingStage.ObscenelyEarly, onFixedEarly);
            }
            catch (Exception)
            {
                // The game is quitting.
            }
            // The proxy's queries stay on where the main mod's profiler runs (-redefinitionGpuProfile); they are switched off only where
            // this timer switched them on alone.
            if (enabledHere && !Viewer.GpuCostSource.ProfilerOn)
            {
                try
                {
                    KspProfSetEnabled(0);
                }
                catch (Exception)
                {
                    // Quitting.
                }
            }
            if (playerLoop != null && RecorderValid) playerLoop.enabled = false;
        }
    }
}
