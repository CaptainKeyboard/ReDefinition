using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres
{
    // Census items 7, 10, 11 and 13: the PQS height query on unstarted bodies (P1's T-I10 a-d), the D3D12 bridge round trip, the main
    // thread's upload cost, and KSP's time facts for F12 (P10's G0 contribution).
    internal sealed partial class G0Probe
    {
        // --- item 7: the PQS height query ---------------------------------------------------------------------------------------------

        // The bodies P1 names: the active Kerbin and unstarted ones (Eve, Duna, Laythe, the moons of Jool).
        private static readonly string[] PqsBodies =
            { "Kerbin", "Eve", "Duna", "Laythe", "Vall", "Tylo", "Bop", "Pol" };

        private const int PqsGrid = 100;
        private const int WorkerThreads = 4;
        private const double WorkerTimeoutS = 60.0;

        // The bodies of the planetary system: FlightGlobals where it stands, else the PSystemManager's list (the main menu). Which one
        // answered is the phase fact (d).
        private static List<CelestialBody> Bodies(out string source)
        {
            try
            {
                if (FlightGlobals.fetch != null && FlightGlobals.Bodies != null && FlightGlobals.Bodies.Count > 0)
                {
                    source = "FlightGlobals.Bodies";
                    return new List<CelestialBody>(FlightGlobals.Bodies);
                }
            }
            catch (Exception)
            {
                // Not in this scene.
            }

            try
            {
                if (PSystemManager.Instance != null && PSystemManager.Instance.localBodies != null)
                {
                    source = "PSystemManager.localBodies";
                    return new List<CelestialBody>(PSystemManager.Instance.localBodies);
                }
            }
            catch (Exception)
            {
                // Not there either.
            }

            source = "none";
            return new List<CelestialBody>();
        }

        // The query points: a 100 x 100 grid of latitude and longitude, as unit vectors in the body's frame (made on the main thread).
        private static Vector3d[] QueryPoints(CelestialBody body)
        {
            var points = new Vector3d[PqsGrid * PqsGrid];
            for (int i = 0; i < PqsGrid; i++)
            {
                double lat = -89.0 + 178.0 * (i + 0.5) / PqsGrid;
                for (int j = 0; j < PqsGrid; j++)
                {
                    double lon = -180.0 + 360.0 * (j + 0.5) / PqsGrid;
                    points[i * PqsGrid + j] = body.GetRelSurfaceNVector(lat, lon);
                }
            }

            return points;
        }

        // One run of the queries: the heights, the exceptions, the first exception's text.
        private sealed class QueryRun
        {
            internal double[] Heights;
            internal int Exceptions;
            internal string FirstError = "";

            internal double Seconds;

            // The calls made, and whether the time cap ended the run early (the heights after the last call are NaN).
            internal int Calls;
            internal bool Capped;
            internal volatile bool Done;
        }

        private static volatile bool cancelWorkers;

        // The most seconds the main thread's query of one body may take (fix round 1, F4): an unstarted PQS that throws per call or costs a
        // millisecond a call would otherwise freeze the frame for many seconds.
        private const double MainQueryCapSeconds = 5.0;

        private static QueryRun Query(PQS pqs, Vector3d[] points, double capSeconds = double.PositiveInfinity)
        {
            var run = new QueryRun { Heights = new double[points.Length] };
            for (int i = 0; i < run.Heights.Length; i++) run.Heights[i] = double.NaN;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < points.Length; i++)
            {
                if (cancelWorkers) break;
                if (sw.Elapsed.TotalSeconds > capSeconds)
                {
                    run.Capped = true;
                    break;
                }

                run.Calls++;
                try
                {
                    run.Heights[i] = pqs.GetSurfaceHeight(points[i]);
                }
                catch (Exception e)
                {
                    run.Heights[i] = double.NaN;
                    if (run.Exceptions++ == 0) run.FirstError = e.GetType().Name + ": " + e.Message;
                }
            }

            run.Seconds = sw.Elapsed.TotalSeconds;
            run.Done = true;
            return run;
        }

        private static QueryRun StartWorker(PQS pqs, Vector3d[] points)
        {
            var holder = new QueryRun { Heights = new double[points.Length] };
            var thread = new Thread(() =>
            {
                QueryRun r = Query(pqs, points);
                holder.Heights = r.Heights;
                holder.Exceptions = r.Exceptions;
                holder.FirstError = r.FirstError;
                holder.Seconds = r.Seconds;
                holder.Calls = r.Calls;
                holder.Done = true;
            }) { IsBackground = true, Name = "ReDefinition G0 PQS query" };
            thread.Start();
            return holder;
        }

        // How many heights differ in their bits from the main thread's, and the largest difference.
        private static int Mismatches(double[] main, double[] other, out double largest)
        {
            int n = 0;
            largest = 0.0;
            for (int i = 0; i < main.Length; i++)
            {
                if (BitConverter.DoubleToInt64Bits(main[i]) == BitConverter.DoubleToInt64Bits(other[i])) continue;
                n++;
                double d = Math.Abs(main[i] - other[i]);
                if (!double.IsNaN(d)) largest = Math.Max(largest, d);
            }

            return n;
        }

        // P1's T-I10: (a) 10 000 GetSurfaceHeight calls per body on the main thread (time per call, exceptions, non-finite and zero
        // results); (b) with workers, the same on one worker thread and on four at once, compared bit for bit with the main thread (unstarted
        // bodies only: the active body's PQS builds on the main thread meanwhile); (c) the scaled-space mesh's vertex count; (d) whether the
        // bodies and their PQS exist in this scene. Worker calls into KSP's PQS are not documented as thread-safe: an exception or a
        // difference is the answer, not a fault of the probe [VERIFY: P1's question].
        private IEnumerable<ProbeWait> PqsQueries(string where, bool workers)
        {
            string p = "G0.C07." + where + ".";
            string source;
            List<CelestialBody> bodies = Bodies(out source);
            EmitText(p + "bodies_source", source);
            Emit(p + "bodies", bodies.Count);
            Emit(p + "cores_unity", SystemInfo.processorCount);
            Emit(p + "cores_environment", Environment.ProcessorCount);
            CelestialBody active = null;
            try
            {
                if (HighLogic.LoadedSceneIsFlight) active = FlightGlobals.currentMainBody;
            }
            catch (Exception)
            {
                active = null;
            }

            var json = new ReconJson().BeginObject().Text("where", where).Text("bodiesSource", source)
                .Number("cores", SystemInfo.processorCount).BeginArray("bodies");
            foreach (string name in PqsBodies)
            {
                CelestialBody body = bodies.Find(b => b != null && b.bodyName == name);
                string bp = p + name + ".";
                json.BeginObject().Text("body", name).Flag("present", body != null);
                if (body == null)
                {
                    Emit(bp + "present", false);
                    json.EndObject();
                    continue;
                }

                PQS pqs = body.pqsController;
                Emit(bp + "pqs_present", pqs != null);
                json.Flag("pqs", pqs != null).Flag("active", body == active);
                try
                {
                    MeshFilter filter = body.scaledBody != null ? body.scaledBody.GetComponent<MeshFilter>() : null;
                    int vertices = filter != null && filter.sharedMesh != null ? filter.sharedMesh.vertexCount : -1;
                    Emit(bp + "scaled_vertices", vertices);
                    json.Number("scaledVertices", vertices);
                }
                catch (Exception e)
                {
                    EmitText(bp + "scaled_vertices_error", e.GetType().Name);
                }

                if (pqs == null)
                {
                    json.EndObject();
                    continue;
                }

                EmitText(bp + "pqs_state", PqsState(pqs));
                Vector3d[] points = QueryPoints(body);
                // A worker that timed out on the body before set the cancel flag; cleared here, or this body's main-thread query would end at
                // once with no heights (fix round 1, F4).
                cancelWorkers = false;
                QueryRun main = Query(pqs, points, MainQueryCapSeconds);
                Emit(bp + "main_calls", main.Calls);
                Emit(bp + "main_capped", main.Capped);
                if (main.Capped)
                    EmitText(bp + "main_cap",
                        "the main-thread query hit its cap of " + Num(MainQueryCapSeconds) + " s after " + main.Calls +
                        " of " + points.Length + " calls");
                int nonFinite = 0, zero = 0, flat = 0;
                double min = double.MaxValue, max = double.MinValue;
                for (int i = 0; i < main.Calls; i++)
                {
                    double h = main.Heights[i];
                    if (double.IsNaN(h) || double.IsInfinity(h))
                    {
                        nonFinite++;
                        continue;
                    }

                    if (h == 0.0) zero++;
                    if (Math.Abs(h - body.Radius) < 1e-9) flat++;
                    min = Math.Min(min, h - body.Radius);
                    max = Math.Max(max, h - body.Radius);
                }

                double usPerCall = main.Calls > 0 ? main.Seconds * 1e6 / main.Calls : double.NaN;
                Emit(bp + "main_us_per_call", usPerCall);
                Emit(bp + "main_exceptions", main.Exceptions);
                EmitText(bp + "main_first_error", main.FirstError);
                Emit(bp + "main_nonfinite", nonFinite);
                Emit(bp + "main_zero", zero);
                Emit(bp + "main_at_radius", flat);
                Emit(bp + "height_min_m", nonFinite < main.Calls ? min : double.NaN);
                Emit(bp + "height_max_m", nonFinite < main.Calls ? max : double.NaN);
                json.Number("mainUsPerCall", usPerCall).Number("mainExceptions", main.Exceptions)
                    .Text("mainFirstError", main.FirstError).Number("nonFinite", nonFinite)
                    .Number("zero", zero).Number("atRadius", flat).Number("heightMin", min).Number("heightMax", max);
                yield return ProbeWait.Frames(1);

                if (workers && body != active && main.Capped)
                {
                    EmitText(bp + "worker_skipped",
                        "the main-thread query was capped: no complete reference to compare the workers with");
                }
                else if (workers && body != active)
                {
                    cancelWorkers = false;
                    QueryRun single = StartWorker(pqs, points);
                    double end = Time.realtimeSinceStartup + WorkerTimeoutS;
                    while (!single.Done && Time.realtimeSinceStartup < end) yield return ProbeWait.Frames(1);
                    var many = new List<QueryRun>();
                    if (single.Done)
                    {
                        for (int k = 0; k < WorkerThreads; k++) many.Add(StartWorker(pqs, points));
                        end = Time.realtimeSinceStartup + WorkerTimeoutS;
                        while (!many.TrueForAll(r => r.Done) && Time.realtimeSinceStartup < end)
                            yield return ProbeWait.Frames(1);
                    }

                    bool timedOut = !single.Done || !many.TrueForAll(r => r.Done);
                    if (timedOut) cancelWorkers = true;
                    double largest1 = double.NaN, largestN = 0.0;
                    int mismatch1 = -1;
                    if (single.Done) mismatch1 = Mismatches(main.Heights, single.Heights, out largest1);
                    int mismatchN = 0, exceptionsN = 0;
                    string errorN = "";
                    foreach (QueryRun r in many)
                    {
                        if (!r.Done)
                        {
                            mismatchN = -1;
                            break;
                        }

                        double l;
                        mismatchN += Mismatches(main.Heights, r.Heights, out l);
                        largestN = Math.Max(largestN, l);
                        exceptionsN += r.Exceptions;
                        if (errorN.Length == 0) errorN = r.FirstError;
                    }

                    Emit(bp + "worker1_us_per_call", single.Done ? single.Seconds * 1e6 / points.Length : double.NaN);
                    Emit(bp + "worker1_exceptions", single.Exceptions);
                    EmitText(bp + "worker1_first_error", single.FirstError);
                    Emit(bp + "worker1_mismatches", mismatch1);
                    Emit(bp + "worker1_largest_diff_m", largest1);
                    Emit(bp + "worker" + WorkerThreads + "_mismatches", mismatchN);
                    Emit(bp + "worker" + WorkerThreads + "_largest_diff_m", largestN);
                    Emit(bp + "worker" + WorkerThreads + "_exceptions", exceptionsN);
                    EmitText(bp + "worker" + WorkerThreads + "_first_error", errorN);
                    Emit(bp + "worker_timed_out", timedOut);
                    json.Number("worker1Mismatches", mismatch1).Number("worker1Exceptions", single.Exceptions)
                        .Number("workersMismatches", mismatchN)
                        .Number("workersExceptions", exceptionsN).Flag("timedOut", timedOut);
                }

                json.EndObject();
                yield return ProbeWait.Frames(2);
            }

            json.EndArray().EndObject();
            Save(json, "pqs-" + where + ".json");
        }

        // The PQS's own state flags as text (the boolean fields whose names say started, active or built), read, never set.
        private static string PqsState(PQS pqs)
        {
            var sb = new StringBuilder();
            const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            foreach (FieldInfo f in typeof(PQS).GetFields(any))
            {
                if (f.FieldType != typeof(bool)) continue;
                string n = f.Name.ToLowerInvariant();
                if (n.Contains("start") || n.Contains("active") || n.Contains("built") || n.Contains("alive") ||
                    n.Contains("setup"))
                    sb.Append(f.Name).Append('=').Append(f.GetValue(pqs)).Append(' ');
            }

            sb.Append("gameObject.active=").Append(pqs.gameObject.activeInHierarchy);
            return sb.ToString();
        }

        // --- item 10: the D3D12 bridge round trip ----------------------------------------------------------------------------------------

        private const string D3d12Api = "ReDefinition.Api.D3D12";
        private const int RoundTripWidth = 1707, RoundTripHeight = 960;

        // A copy kernel: the colour (RGBA half) and the depth (R float) of the internal size into the shared write textures, so one dispatch
        // moves about 13 MB of colour and 6.5 MB of depth there and back. Run through the main mod's public API (reached by reflection: the
        // probes do not reference the main assembly) only where it says Direct3D 12 is available; otherwise its reason is the row (the
        // bridge needs the proxy to present through Direct3D 12, a start of its own per the testing rule).
        private const string RoundTripKernel =
            "Texture2D<float4> colourIn : register(t0);\n" +
            "Texture2D<float> depthIn : register(t1);\n" +
            "RWTexture2D<float4> colourOut : register(u0);\n" +
            "RWTexture2D<float> depthOut : register(u1);\n" +
            "[numthreads(8, 8, 1)]\n" +
            "void main(uint3 id : SV_DispatchThreadID)\n" +
            "{\n" +
            "    colourOut[id.xy] = colourIn[id.xy];\n" +
            "    depthOut[id.xy] = depthIn[id.xy];\n" +
            "}\n";

        private IEnumerable<ProbeWait> D3d12RoundTrip()
        {
            Type api = TypeLookupAny(D3d12Api);
            Emit("G0.C10.api_found", api != null);
            if (api == null) yield break;
            bool available = Convert.ToBoolean(StaticValue(api, "Available") ?? false);
            Emit("G0.C10.available", available);
            EmitText("G0.C10.problem", Convert.ToString(StaticValue(api, "Problem")) ?? "");
            if (!available) yield break;

            MethodInfo create = api.GetMethod("CreateComputePassFromSource", BindingFlags.Public | BindingFlags.Static);
            MethodInfo state = api.GetMethod("ComputePassState", BindingFlags.Public | BindingFlags.Static);
            MethodInfo dispatchInto = api.GetMethod("DispatchInto", BindingFlags.Public | BindingFlags.Static);
            MethodInfo destroy = api.GetMethod("DestroyComputePass", BindingFlags.Public | BindingFlags.Static);
            MethodInfo release = api.GetMethod("ReleaseTexture", BindingFlags.Public | BindingFlags.Static);
            if (create == null || state == null || dispatchInto == null || destroy == null || release == null)
            {
                EmitText("G0.C10.error", "a member of the API is missing");
                yield break;
            }

            int pass = (int)create.Invoke(null, new object[] { "ReDefinition G0 round trip", RoundTripKernel, "main" });
            Emit("G0.C10.pass", pass);
            if (pass <= 0)
            {
                EmitText("G0.C10.refusal",
                    Convert.ToString(StaticValue(api, "LastRefusal")) + " / " +
                    Convert.ToString(StaticValue(api, "LastCompilerMessages")));
                yield break;
            }

            double end = Time.realtimeSinceStartup + 10.0;
            int built = 0;
            string status = "";
            while (Time.realtimeSinceStartup < end)
            {
                object[] args = { pass, null };
                built = (int)state.Invoke(null, args);
                status = Convert.ToString(args[1]);
                if (built != 0) break;
                yield return ProbeWait.Frames(1);
            }

            Emit("G0.C10.built", built);
            EmitText("G0.C10.status", status);
            var colourIn = new RenderTexture(RoundTripWidth, RoundTripHeight, 0, RenderTextureFormat.ARGBHalf)
                { name = "ReDefinition G0 rt colour in" };
            var depthIn = new RenderTexture(RoundTripWidth, RoundTripHeight, 0, RenderTextureFormat.RFloat)
                { name = "ReDefinition G0 rt depth in" };
            var colourOut = new RenderTexture(RoundTripWidth, RoundTripHeight, 0, RenderTextureFormat.ARGBHalf)
                { name = "ReDefinition G0 rt colour out" };
            var depthOut = new RenderTexture(RoundTripWidth, RoundTripHeight, 0, RenderTextureFormat.RFloat)
                { name = "ReDefinition G0 rt depth out" };
            foreach (RenderTexture rt in new[] { colourIn, depthIn, colourOut, depthOut }) rt.Create();
            Emit("G0.C10.megabytes_each_way", (RoundTripWidth * RoundTripHeight * (8.0 + 4.0)) / 1048576.0);
            Action dispatchEachFrame = null;
            bool released = false;
            try
            {
                if (built == 1)
                {
                    var read = new[] { colourIn, depthIn };
                    var write = new[] { colourOut, depthOut };
                    int groupsX = (RoundTripWidth + 7) / 8, groupsY = (RoundTripHeight + 7) / 8;
                    string lastRefusal = null;
                    Action<CommandBuffer> fill = cb =>
                    {
                        object sent = dispatchInto.Invoke(null,
                            new object[] { cb, pass, read, write, null, groupsX, groupsY, 1, false });
                        if (!(sent is bool) || !(bool)sent)
                            lastRefusal = Convert.ToString(StaticValue(api, "LastRefusal"));
                    };
                    // Without, then with a dispatch every frame: the frame time's difference, and the GPU time between the bracket's markers.
                    var off = new List<G0Window>();
                    var on = new List<G0Window>();
                    sampler.BeginWindow();
                    yield return ProbeWait.Seconds(4.0);
                    off.Add(sampler.EndWindow());
                    dispatchEachFrame = () => sampler.ExecuteBracketed(fill);
                    host.PerFrame.Add(dispatchEachFrame);
                    yield return ProbeWait.Seconds(1.0);
                    sampler.BeginWindow();
                    yield return ProbeWait.Seconds(4.0);
                    on.Add(sampler.EndWindow());
                    host.PerFrame.Remove(dispatchEachFrame);
                    BatchSummary bracket = GpuPool(on, g => g.BracketMs);
                    BatchDifference frameDiff =
                        G0Stats.Difference(FramePool(on, f => f.FrameMs), FramePool(off, f => f.FrameMs));
                    Emit("G0.C10.gpu_bracket_ms", bracket.Mean);
                    Emit("G0.C10.gpu_bracket_hw_ms", bracket.HalfWidth);
                    Emit("G0.C10.frame_on_minus_off_ms", frameDiff.Mean);
                    Emit("G0.C10.frame_on_minus_off_hw_ms", frameDiff.HalfWidth);
                    EmitText("G0.C10.dispatch_refusal", lastRefusal ?? "");
                    yield return ProbeWait.Frames(3);
                }

                destroy.Invoke(null, new object[] { pass });
                foreach (RenderTexture rt in new[] { colourIn, depthIn, colourOut, depthOut })
                {
                    release.Invoke(null, new object[] { rt });
                }

                // The render thread past the release packets before the textures go.
                yield return ProbeWait.Frames(20);
                foreach (RenderTexture rt in new[] { colourIn, depthIn, colourOut, depthOut })
                {
                    rt.Release();
                    UnityEngine.Object.Destroy(rt);
                }

                released = true;
            }
            finally
            {
                // The step ended early (an exception): the dispatch off, the pass, the shared copies and the textures go at once (fix round 3).
                if (dispatchEachFrame != null) host.PerFrame.Remove(dispatchEachFrame);
                if (!released)
                {
                    try
                    {
                        destroy.Invoke(null, new object[] { pass });
                        foreach (RenderTexture rt in new[] { colourIn, depthIn, colourOut, depthOut })
                            release.Invoke(null, new object[] { rt });
                    }
                    catch (Exception)
                    {
                        // The proxy refused: the copies are freed by the proxy after ten seconds unused (D3D12.ReleaseTexture).
                    }

                    foreach (RenderTexture rt in new[] { colourIn, depthIn, colourOut, depthOut })
                    {
                        rt.Release();
                        UnityEngine.Object.Destroy(rt);
                    }
                }
            }
        }

        private static Type TypeLookupAny(string fullName)
        {
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = a.GetType(fullName, false);
                if (t != null) return t;
            }

            return null;
        }

        // A static property or field, or null.
        private static object StaticValue(Type t, string name)
        {
            const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
                                     BindingFlags.FlattenHierarchy;
            try
            {
                PropertyInfo p = t.GetProperty(name, any);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(null, null);
                FieldInfo f = t.GetField(name, any);
                return f != null ? f.GetValue(null) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // An instance or static property or field of an object, or null.
        private static object MemberValue(object target, string name)
        {
            if (target == null) return null;
            const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
                                     BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            try
            {
                Type t = target.GetType();
                PropertyInfo p = t.GetProperty(name, any);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(target, null);
                FieldInfo f = t.GetField(name, any);
                return f != null ? f.GetValue(target) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // --- item 11: main-thread upload cost per MB ------------------------------------------------------------------------------------

        // Texture3D.SetPixelData + Apply and ComputeBuffer.SetData of 1 to 16 MB, eight times each, Stopwatch on the main thread: the main
        // thread's share only; the copy to the GPU runs on the render thread afterwards [VERIFY: Unity's upload path is not measured here].
        private IEnumerable<ProbeWait> Uploads()
        {
            var json = new ReconJson().BeginObject().BeginArray("texture3d");
            int[][] textures = { new[] { 64, 4 }, new[] { 128, 1 }, new[] { 128, 4 } };
            foreach (int[] spec in textures)
            {
                int side = spec[0], bytesPerTexel = spec[1];
                TextureFormat format = bytesPerTexel == 1 ? TextureFormat.R8 : TextureFormat.RGBA32;
                var tex = new Texture3D(side, side, side, format, false) { name = "ReDefinition G0 upload" };
                var data = new byte[side * side * side * bytesPerTexel];
                for (int i = 0; i < data.Length; i++) data[i] = (byte)(i * 31);
                double mb = data.Length / 1048576.0;
                var times = new List<double>();
                try
                {
                    for (int rep = 0; rep < 8; rep++)
                    {
                        var sw = Stopwatch.StartNew();
                        tex.SetPixelData(data, 0, 0);
                        tex.Apply(false, false);
                        times.Add(sw.Elapsed.TotalMilliseconds);
                        yield return ProbeWait.Frames(1);
                    }
                }
                finally
                {
                    UnityEngine.Object.Destroy(tex);
                }

                double median = Median(times);
                string key = "G0.C11.texture3d_" + side + "_" + format;
                Emit(key + ".mb", mb);
                Emit(key + ".median_ms", median);
                Emit(key + ".ms_per_mb", median / mb);
                json.BeginObject().Text("format", format.ToString()).Number("side", side).Number("mb", mb)
                    .Number("medianMs", median).Number("msPerMb", median / mb).EndObject();
            }

            json.EndArray().BeginArray("computeBuffer");
            foreach (int mbSize in new[] { 1, 4, 16 })
            {
                int count = mbSize * 1048576 / 16;
                var buffer = new ComputeBuffer(count, 16);
                var data = new Vector4[count];
                for (int i = 0; i < count; i++) data[i] = new Vector4(i, i * 0.5f, i * 0.25f, 1f);
                var times = new List<double>();
                try
                {
                    for (int rep = 0; rep < 8; rep++)
                    {
                        var sw = Stopwatch.StartNew();
                        buffer.SetData(data);
                        times.Add(sw.Elapsed.TotalMilliseconds);
                        yield return ProbeWait.Frames(1);
                    }
                }
                finally
                {
                    buffer.Release();
                }

                double median = Median(times);
                Emit("G0.C11.compute_buffer_" + mbSize + "mb.median_ms", median);
                Emit("G0.C11.compute_buffer_" + mbSize + "mb.ms_per_mb", median / mbSize);
                json.BeginObject().Number("mb", mbSize).Number("medianMs", median).Number("msPerMb", median / mbSize)
                    .EndObject();
            }

            json.EndArray().EndObject();
            Save(json, "uploads.json");
        }

        private static double Median(List<double> values)
        {
            if (values.Count == 0) return double.NaN;
            var sorted = new List<double>(values);
            sorted.Sort();
            int n = sorted.Count;
            return n % 2 == 1 ? sorted[n / 2] : 0.5 * (sorted[n / 2 - 1] + sorted[n / 2]);
        }

        // --- item 13: KSP's time facts --------------------------------------------------------------------------------------------------

        // The game's seed, the clock, the fixed step, the warp tables and the members of TimeWarp that tell the target rate from the
        // current one (read in the Space Center).
        private void GameFacts()
        {
            Game game = HighLogic.CurrentGame;
            Emit("G0.C13.game_present", game != null);
            if (game != null)
            {
                Emit("G0.C13.game_seed", game.Seed);
                EmitText("G0.C13.game_title", game.Title ?? "");
            }

            Emit("G0.C13.ut", Planetarium.GetUniversalTime());
            Emit("G0.C13.unity_fixed_delta_s", Time.fixedDeltaTime);
            Emit("G0.C13.unity_max_delta_s", Time.maximumDeltaTime);
            object planetarium = Planetarium.fetch;
            Emit("G0.C13.planetarium_fixed_delta_s", ToDouble(MemberValue(planetarium, "fixedDeltaTime")));
            TimeWarp tw = TimeWarp.fetch;
            if (tw != null)
            {
                EmitText("G0.C13.warp_rates", Join(tw.warpRates));
                EmitText("G0.C13.physics_warp_rates", Join(tw.physicsWarpRates));
                EmitText("G0.C13.warp_altitude_limits_timewarp", Join(tw.altitudeLimits));
            }

            CelestialBody home = FlightGlobals.GetHomeBody();
            if (home != null)
            {
                EmitText("G0.C13.kerbin_time_warp_altitude_limits", Join(home.timeWarpAltitudeLimits));
                var limits = new StringBuilder();
                if (tw != null)
                {
                    for (int i = 0; i < tw.warpRates.Length; i++)
                        limits.Append(Num(tw.GetAltitudeLimit(i, home))).Append(' ');
                }

                EmitText("G0.C13.kerbin_get_altitude_limit", limits.ToString().Trim());
                Emit("G0.C13.kerbin_rotation_period_s", home.rotationPeriod);
                Emit("G0.C13.kerbin_solar_day_s", home.solarDayLength);
            }

            var json = new ReconJson().BeginObject().BeginArray("timeWarpMembers");
            foreach (G0MemberRow r in G0Reflect.AllDeclared(typeof(TimeWarp)))
            {
                string n = r.Member.ToLowerInvariant();
                if (n.Contains("rate") || n.Contains("warp") || n.Contains("delta") || n.Contains("mode"))
                    json.Text(null, r.ToString());
            }

            json.EndArray().BeginArray("planetariumMembers");
            foreach (G0MemberRow r in G0Reflect.AllDeclared(typeof(Planetarium)))
            {
                string n = r.Member.ToLowerInvariant();
                if (n.Contains("rotat") || n.Contains("frame") || n.Contains("delta") || n.Contains("time"))
                    json.Text(null, r.ToString());
            }

            json.EndArray().EndObject();
            Save(json, "time-members.json");
            EmitText("G0.C13.warp_to_member", Rows(G0Reflect.Members(typeof(TimeWarp), "WarpTo")));
            EmitText("G0.C13.tgt_rate_member", Rows(G0Reflect.Members(typeof(TimeWarp), "tgt_rate")));
        }

        private static string Join(float[] values)
        {
            if (values == null) return "";
            var sb = new StringBuilder();
            foreach (float v in values) sb.Append(Num(v)).Append(' ');
            return sb.ToString().Trim();
        }

        private static double ToDouble(object value)
        {
            try
            {
                return value == null
                    ? double.NaN
                    : Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return double.NaN;
            }
        }

        // The universal time read at the start and at the end of each physics step (KSP's TimingManager, ObscenelyEarly and
        // BetterLateThanNever), and per frame.
        private sealed class StepClock
        {
            internal readonly List<double> EarlyUt = new List<double>(),
                LateUt = new List<double>(),
                FrameUt = new List<double>(),
                FrameDt = new List<double>();

            internal TimingManager.UpdateAction Early, Late;
        }

        // UT per fixed step, Time.timeScale, the rate members and the rotation frame at each warp rate: rails (tracking station: 1x, 1000x,
        // 100000x) or physics (flight: 1x, 4x).
        private IEnumerable<ProbeWait> WarpFacts(string mode, double[] rates, bool physics)
        {
            TimeWarp tw = TimeWarp.fetch;
            if (tw == null)
            {
                EmitText("G0.C13." + mode + ".error", "no TimeWarp in this scene");
                yield break;
            }

            var clock = new StepClock();
            clock.Early = () => clock.EarlyUt.Add(Planetarium.GetUniversalTime());
            clock.Late = () => clock.LateUt.Add(Planetarium.GetUniversalTime());
            TimeWarp.Modes previousMode = tw.Mode;
            try
            {
                if (physics) tw.Mode = TimeWarp.Modes.LOW;
                TimingManager.FixedUpdateAdd(TimingManager.TimingStage.ObscenelyEarly, clock.Early);
                TimingManager.FixedUpdateAdd(TimingManager.TimingStage.BetterLateThanNever, clock.Late);
            }
            catch (Exception e)
            {
                EmitText("G0.C13." + mode + ".error", "the step hooks could not be set (" + e.GetType().Name + ")");
                yield break;
            }

            // The clock is put back afterwards: 100000x for a few seconds moves it by days, and the flight's views want the noon found before.
            double utBefore = Planetarium.GetUniversalTime();
            Action perFrame = () =>
            {
                clock.FrameUt.Add(Planetarium.GetUniversalTime());
                clock.FrameDt.Add(Time.unscaledDeltaTime);
            };
            host.PerFrame.Add(perFrame);
            var json = new ReconJson().BeginObject().Text("mode", mode).BeginArray("rates");
            foreach (double rate in rates)
            {
                float[] table = physics ? tw.physicsWarpRates : tw.warpRates;
                int index = -1;
                for (int i = 0; i < table.Length; i++)
                {
                    if (Math.Abs(table[i] - rate) < 1e-3) index = i;
                }

                string p = "G0.C13." + mode + ".x" + Num(rate) + ".";
                if (index < 0)
                {
                    EmitText(p + "error", "no rate " + rate + " in the table");
                    continue;
                }

                TimeWarp.SetRate(index, true, false);
                yield return ProbeWait.Seconds(1.5);
                clock.EarlyUt.Clear();
                clock.LateUt.Clear();
                clock.FrameUt.Clear();
                clock.FrameDt.Clear();
                yield return ProbeWait.Seconds(2.0);
                double perStep = MeanStep(clock.EarlyUt);
                double inStep = 0.0;
                int pairs = Math.Min(clock.EarlyUt.Count, clock.LateUt.Count);
                for (int i = 0; i < pairs; i++) inStep += clock.LateUt[i] - clock.EarlyUt[i];
                inStep = pairs > 0 ? inStep / pairs : double.NaN;
                double utPerRealSecond = double.NaN;
                if (clock.FrameUt.Count > 2)
                {
                    double dt = 0.0;
                    for (int i = 1; i < clock.FrameDt.Count; i++) dt += clock.FrameDt[i];
                    utPerRealSecond =
                        dt > 0 ? (clock.FrameUt[clock.FrameUt.Count - 1] - clock.FrameUt[0]) / dt : double.NaN;
                }

                bool rotating = false;
                try
                {
                    rotating = Planetarium.FrameIsRotating();
                }
                catch (Exception)
                {
                    rotating = false;
                }

                Emit(p + "ut_per_fixed_step_s", perStep);
                Emit(p + "ut_change_inside_step_s", inStep);
                Emit(p + "fixed_steps", clock.EarlyUt.Count);
                Emit(p + "ut_per_real_second", utPerRealSecond);
                Emit(p + "time_scale", Time.timeScale);
                Emit(p + "fixed_delta_s", Time.fixedDeltaTime);
                Emit(p + "current_rate", TimeWarp.CurrentRate);
                Emit(p + "current_rate_index", TimeWarp.CurrentRateIndex);
                Emit(p + "tgt_rate", ToDouble(MemberValue(tw, "tgt_rate")));
                Emit(p + "current_is_target", Convert.ToBoolean(MemberValue(tw, "CurrentRateIsTargetRate") ?? false));
                EmitText(p + "warp_mode", tw.Mode.ToString());
                Emit(p + "frame_is_rotating", rotating);
                CelestialBody home = FlightGlobals.GetHomeBody();
                if (home != null) Emit(p + "home_inverse_rotation", home.inverseRotation);
                json.BeginObject().Number("rate", rate).Number("index", index).Number("utPerFixedStep", perStep)
                    .Number("utChangeInsideStep", inStep)
                    .Number("utPerRealSecond", utPerRealSecond).Number("timeScale", Time.timeScale)
                    .Number("fixedDelta", Time.fixedDeltaTime)
                    .Flag("frameIsRotating", rotating).EndObject();
            }

            json.EndArray().EndObject();
            Save(json, "warp-" + mode + ".json");
            TimeWarp.SetRate(0, true, false);
            yield return ProbeWait.Seconds(1.0);
            host.PerFrame.Remove(perFrame);
            if (!physics)
            {
                Planetarium.SetUniversalTime(utBefore);
                Emit("G0.C13." + mode + ".ut_restored_to", utBefore);
            }

            try
            {
                TimingManager.FixedUpdateRemove(TimingManager.TimingStage.ObscenelyEarly, clock.Early);
                TimingManager.FixedUpdateRemove(TimingManager.TimingStage.BetterLateThanNever, clock.Late);
                tw.Mode = previousMode;
            }
            catch (Exception)
            {
                // The scene changed meanwhile.
            }
        }

        private static double MeanStep(List<double> uts)
        {
            if (uts.Count < 2) return double.NaN;
            return (uts[uts.Count - 1] - uts[0]) / (uts.Count - 1);
        }

        private void DumpEvents()
        {
            if (events == null) return;
            var json = new ReconJson().BeginObject().BeginArray("fires");
            var order = new StringBuilder();
            foreach (G0EventLog.Fire f in events.Fires)
            {
                json.BeginObject().Number("frame", f.Frame).Number("realTime", f.RealTime).Text("scene", f.Scene)
                    .Text("event", f.Event).Text("argument", f.Argument).EndObject();
                if (order.Length < 3000)
                    order.Append(f.Event).Append('(').Append(f.Argument).Append(")@").Append(f.Scene).Append(' ');
            }

            json.EndArray().EndObject();
            Save(json, "events.json");
            Emit("G0.C13.events_fired", events.Fires.Count);
            EmitText("G0.C13.event_order", order.ToString().Trim());
        }
    }
}