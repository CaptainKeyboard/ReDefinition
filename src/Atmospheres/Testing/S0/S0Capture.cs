using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using ReDefinition.Atmospheres.CameraPose;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Atmospheres
{
    // S0 P09 THE COMPOSITE-POINT CAPTURE (P9-v4 2.2 R35, I11-S subset; S0-PLAN P09 "scene colour + depth + constants"). One folder:
    //   capture.txt      the record below, one line per entry ("key<TAB>values", numbers invariant, doubles G17 / floats G9: exact round trip)
    //   *.npy            float32 (NumPy 1.0, rows bottom first as Unity reads back): the scene colour at the composite point of the last
    //                    frame (the census event, before our passes) and the depth its merged distance read (_Depth00 as bound, raw;
    //                    S0CaptureWriter's T1b fix: before it, game captures held the colour's red channel here), and the last frame's outputs (the composited colour,
    //                    the accumulated cloud colour and d_c, the merged distance)
    //   *.bin            the bound resources the frames read as the game held them before the first frame (the history colour and d_c, both
    //                    light volumes), raw texel bytes in the texture's own format (exact restore)
    // THE RECORD: what the S0 field was built from (FieldBuildInputs: body facts, the game's surface temperature profile, the raster hash;
    // the definition hash and the tables' note), the camera's pixel size, projection and target kind, the frame core's index of the first
    // frame and the pose of the frame before it (I12 stand-in: the game's UT per pose), H = 64 frames each with its world pose, the frame
    // core's index / history / dt and the per-frame constants exactly as the renderer uploaded them (FieldHostRenderer.Uploaded), the
    // renderer's state before the first frame (ping-pong, live history, the light volumes' lay schedule), and the stub label.
    // Not carried (named, I11-S beyond the subset): the I11-Force list (none in K1), I7 / I8 terms (no aerial perspective yet), the motion
    // vectors' wall-clock dt (_PrevDelta.w, pass 3 only), Scatterer's inputs (our composite does not write into Scatterer's targets).
    internal sealed class S0CaptureFrame
    {
        internal HostPose Pose;
        internal long Index;
        internal bool HistoryValid;
        internal double DtUt;
        internal int UnityFrame;
        internal SortedDictionary<string, float[]> Constants = new SortedDictionary<string, float[]>(StringComparer.Ordinal);
    }

    internal sealed class S0CaptureBlob
    {
        internal string Name, File, Format;
        internal int Width, Height, Depth;
    }

    internal sealed class S0Capture
    {
        internal const string Magic = "I11-S S0 composite-point capture v1";
        internal const string RecordFile = "capture.txt";
        // P9-v4 3.6 T3: "after H = 64 frames"; equal to the light volume's full refresh cycle (FieldLightVolume.FullRefreshFrames).
        internal const int H = 64;

        // blob names
        internal const string HistoryColour = "history_colour", HistoryDistance = "history_distance", Volume0 = "volume0", Volume1 = "volume1";
        // GF-BLOCKS (D-GF-51): the light volumes' column frames (absent in captures made before)
        internal const string Frame0 = "frame0", Frame1 = "frame1";
        internal const string SceneColour = "scene_colour", SceneDepth = "scene_depth";
        internal const string OutColour = "out_colour", OutCloud = "out_cloud", OutDistance = "out_distance", OutMerged = "out_merged";

        internal string Source = "", Start = "", View = "", Label = "";
        internal FieldBuildInputs Inputs = new FieldBuildInputs();
        internal ulong DefinitionHash;
        internal string TablesNote = "";
        internal int Width, Height;
        internal float[] Projection = new float[16];
        internal bool Hdr;
        internal string ColourSpace = "";
        internal long FirstIndex;
        internal HostPose? Previous;
        internal readonly List<S0CaptureFrame> Frames = new List<S0CaptureFrame>();
        internal FieldHostRenderer.State State = new FieldHostRenderer.State { Lay = new LightLaySchedule.State() };
        internal int DepthChangedPixels = -1;
        internal readonly List<S0CaptureBlob> Blobs = new List<S0CaptureBlob>();

        internal S0CaptureBlob Blob(string name)
        {
            foreach (S0CaptureBlob b in Blobs)
                if (b.Name == name) return b;
            return null;
        }

        // --- the record ----------------------------------------------------------------------------------------------------------------

        internal void Save(string folder)
        {
            Directory.CreateDirectory(folder);
            var w = new StringBuilder();
            w.Append(Magic).Append('\n');
            Line(w, "source", Text(Source));
            Line(w, "start", Text(Start));
            Line(w, "view", Text(View));
            Line(w, "label", Text(Label));
            Line(w, "build.body", D(Inputs.RadiusM) + " " + D(Inputs.SiderealDayS) + " " + D(Inputs.SurfaceKpa) + " " + (Inputs.Solid ? 1 : 0) + " " + (Inputs.Ocean ? 1 : 0));
            Line(w, "build.surface_k", Ds(Inputs.SurfaceK));
            Line(w, "build.raster_hash", Inputs.RasterHash.ToString("x16"));
            Line(w, "build.definition_hash", DefinitionHash.ToString("x16"));
            Line(w, "build.tables", Text(TablesNote));
            Line(w, "camera.size", Width + " " + Height);
            Line(w, "camera.projection", Fs(Projection));
            Line(w, "camera.hdr", Hdr ? "1" : "0");
            Line(w, "camera.colour_space", Text(ColourSpace));
            Line(w, "core.first_index", FirstIndex.ToString(CultureInfo.InvariantCulture));
            if (Previous.HasValue) Line(w, "core.previous_pose", Ds(PoseNumbers(Previous.Value)));
            Line(w, "renderer.state", (State.PingPong ? "1" : "0") + " " + (State.HistoryLive ? "1" : "0"));
            Line(w, "renderer.lay", Fs(LayNumbers(State.Lay)));
            Line(w, "renderer.lay_origins", Fs(State.Lay.DrawOrigins) + " " + Fs(State.Lay.FillOrigins));
            Line(w, "depth_changed_px", DepthChangedPixels.ToString(CultureInfo.InvariantCulture));
            Line(w, "frames", Frames.Count.ToString(CultureInfo.InvariantCulture));
            for (int k = 0; k < Frames.Count; k++)
            {
                S0CaptureFrame f = Frames[k];
                string p = "frame." + k + ".";
                Line(w, p + "pose", Ds(PoseNumbers(f.Pose)));
                Line(w, p + "core", f.Index.ToString(CultureInfo.InvariantCulture) + " " + (f.HistoryValid ? 1 : 0) + " " + D(f.DtUt) + " " + f.UnityFrame);
                foreach (KeyValuePair<string, float[]> kv in f.Constants) Line(w, p + "const." + kv.Key, Fs(kv.Value));
            }
            foreach (S0CaptureBlob b in Blobs)
                Line(w, "blob." + b.Name, b.File + " " + b.Format + " " + b.Width + " " + b.Height + " " + b.Depth);
            File.WriteAllText(Path.Combine(folder, RecordFile), w.ToString(), Encoding.ASCII);
        }

        internal static S0Capture Load(string folder)
        {
            string path = Path.Combine(folder, RecordFile);
            string[] lines = File.ReadAllLines(path, Encoding.ASCII);
            if (lines.Length == 0 || lines[0] != Magic) throw new InvalidDataException(path + " is not an " + Magic);
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            var order = new List<string>();
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
                int tab = lines[i].IndexOf('\t');
                if (tab <= 0) throw new InvalidDataException(path + " line " + (i + 1) + " has no key");
                string key = lines[i].Substring(0, tab);
                if (map.ContainsKey(key)) throw new InvalidDataException(path + ": the key " + key + " stands twice");
                map[key] = lines[i].Substring(tab + 1);
                order.Add(key);
            }
            var c = new S0Capture
            {
                Source = Get(map, "source"), Start = Get(map, "start"), View = Get(map, "view"), Label = Get(map, "label"),
                TablesNote = Get(map, "build.tables"), ColourSpace = Get(map, "camera.colour_space"),
            };
            double[] body = ParseD(Get(map, "build.body"));
            if (body.Length != 5) throw new InvalidDataException("build.body needs 5 numbers");
            c.Inputs = new FieldBuildInputs
            {
                RadiusM = body[0], SiderealDayS = body[1], SurfaceKpa = body[2], Solid = body[3] != 0.0, Ocean = body[4] != 0.0,
                SurfaceK = ParseD(Get(map, "build.surface_k")), RasterHash = Hex(Get(map, "build.raster_hash")),
            };
            c.DefinitionHash = Hex(Get(map, "build.definition_hash"));
            string[] size = Words(Get(map, "camera.size"));
            c.Width = int.Parse(size[0], CultureInfo.InvariantCulture);
            c.Height = int.Parse(size[1], CultureInfo.InvariantCulture);
            c.Projection = ParseF(Get(map, "camera.projection"));
            if (c.Projection.Length != 16) throw new InvalidDataException("camera.projection needs 16 numbers");
            c.Hdr = Get(map, "camera.hdr") == "1";
            c.FirstIndex = long.Parse(Get(map, "core.first_index"), CultureInfo.InvariantCulture);
            string prev;
            if (map.TryGetValue("core.previous_pose", out prev)) c.Previous = PoseOf(ParseD(prev));
            string[] st = Words(Get(map, "renderer.state"));
            c.State = new FieldHostRenderer.State { PingPong = st[0] == "1", HistoryLive = st[1] == "1", Lay = LayOf(ParseF(Get(map, "renderer.lay"))) };
            float[] origins = ParseF(Get(map, "renderer.lay_origins"));
            int no = c.State.Lay.DrawOrigins.Length;
            if (origins.Length != 2 * no) throw new InvalidDataException("renderer.lay_origins needs " + 2 * no + " numbers");
            Array.Copy(origins, 0, c.State.Lay.DrawOrigins, 0, no);
            Array.Copy(origins, no, c.State.Lay.FillOrigins, 0, no);
            c.DepthChangedPixels = int.Parse(Get(map, "depth_changed_px"), CultureInfo.InvariantCulture);
            int frames = int.Parse(Get(map, "frames"), CultureInfo.InvariantCulture);
            for (int k = 0; k < frames; k++)
            {
                string p = "frame." + k + ".";
                string[] core = Words(Get(map, p + "core"));
                var f = new S0CaptureFrame
                {
                    Pose = PoseOf(ParseD(Get(map, p + "pose"))),
                    Index = long.Parse(core[0], CultureInfo.InvariantCulture),
                    HistoryValid = core[1] == "1",
                    DtUt = double.Parse(core[2], CultureInfo.InvariantCulture),
                    UnityFrame = int.Parse(core[3], CultureInfo.InvariantCulture),
                };
                string cp = p + "const.";
                foreach (string key in order)
                    if (key.StartsWith(cp, StringComparison.Ordinal)) f.Constants[key.Substring(cp.Length)] = ParseF(map[key]);
                c.Frames.Add(f);
            }
            foreach (string key in order)
            {
                if (!key.StartsWith("blob.", StringComparison.Ordinal)) continue;
                string[] b = Words(map[key]);
                c.Blobs.Add(new S0CaptureBlob
                {
                    Name = key.Substring(5), File = b[0], Format = b[1], Width = int.Parse(b[2], CultureInfo.InvariantCulture),
                    Height = int.Parse(b[3], CultureInfo.InvariantCulture), Depth = int.Parse(b[4], CultureInfo.InvariantCulture),
                });
            }
            return c;
        }

        // --- poses and the lay state as numbers ------------------------------------------------------------------------------------------

        internal const int PoseLength = 32;

        internal static double[] PoseNumbers(HostPose p)
        {
            var v = new List<double>(PoseLength);
            foreach (Double3 d in new[] { p.CameraWorld, p.ForwardWorld, p.UpWorld, p.RightWorld, p.SunWorld, p.Body.Origin, p.Body.Lat0Lon0, p.Body.Lat0Lon90, p.Body.NorthPole })
            {
                v.Add(d.X);
                v.Add(d.Y);
                v.Add(d.Z);
            }
            v.Add(p.FovYDeg);
            v.Add(p.Width);
            v.Add(p.Height);
            v.Add(p.DisplayHeight);
            v.Add(p.RenderUt);
            return v.ToArray();
        }

        internal static HostPose PoseOf(double[] v)
        {
            if (v.Length != PoseLength) throw new InvalidDataException("a pose needs " + PoseLength + " numbers, not " + v.Length);
            Func<int, Double3> d = i => new Double3(v[3 * i], v[3 * i + 1], v[3 * i + 2]);
            return new HostPose
            {
                CameraWorld = d(0), ForwardWorld = d(1), UpWorld = d(2), RightWorld = d(3), SunWorld = d(4),
                Body = CameraPose.BodyFrame.FromSurfacePoints(d(5), d(6), d(7), d(8)),
                FovYDeg = v[27], Width = (int)v[28], Height = (int)v[29], DisplayHeight = v[30], RenderUt = v[31],
            };
        }

        internal static float[] LayNumbers(LightLaySchedule.State s)
        {
            return new[]
            {
                s.HasDraw ? 1f : 0f, s.HasFill ? 1f : 0f, s.ZBaseM, s.ZTopM,
                s.DrawCx, s.DrawCy, s.DrawCamX, s.DrawCamY, s.DrawSunE, s.DrawSunN, s.DrawSunU,
                s.FillCx, s.FillCy, s.FillCamX, s.FillCamY, s.FillSunE, s.FillSunN, s.FillSunU,
                s.DrawIdx, s.FillIdx, s.LayNext, s.FillFrame, s.Relays,
            };
        }

        internal static LightLaySchedule.State LayOf(float[] v)
        {
            if (v.Length != 23) throw new InvalidDataException("renderer.lay needs 23 numbers");
            return new LightLaySchedule.State
            {
                HasDraw = v[0] != 0f, HasFill = v[1] != 0f, ZBaseM = v[2], ZTopM = v[3],
                DrawCx = v[4], DrawCy = v[5], DrawCamX = v[6], DrawCamY = v[7], DrawSunE = v[8], DrawSunN = v[9], DrawSunU = v[10],
                FillCx = v[11], FillCy = v[12], FillCamX = v[13], FillCamY = v[14], FillSunE = v[15], FillSunN = v[16], FillSunU = v[17],
                DrawIdx = (int)v[18], FillIdx = (int)v[19], LayNext = (int)v[20], FillFrame = (int)v[21], Relays = (int)v[22],
            };
        }

        // --- files ---------------------------------------------------------------------------------------------------------------------

        // A float32 .npy with its shape (height, width[, channels]): PinReplayScene.ReadNpy's header reading (taken over; S0-PLAN P09 "only
        // PinReplayScene's depth/camera loading taken over"), with the channel count.
        internal static float[] ReadNpy(string path, out int height, out int width, out int channels)
        {
            byte[] bytes = System.IO.File.ReadAllBytes(path);
            if (bytes.Length < 10 || bytes[0] != 0x93 || bytes[1] != (byte)'N' || bytes[6] != 1) throw new InvalidDataException(path + " is not a NumPy 1.0 file");
            int headerLength = bytes[8] | (bytes[9] << 8);
            string header = Encoding.ASCII.GetString(bytes, 10, headerLength);
            if (header.IndexOf("'<f4'", StringComparison.Ordinal) < 0) throw new InvalidDataException(path + " is not float32");
            int open = header.IndexOf("'shape': (", StringComparison.Ordinal) + 10, close = header.IndexOf(')', open);
            string[] dims = header.Substring(open, close - open).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            height = int.Parse(dims[0].Trim(), CultureInfo.InvariantCulture);
            width = int.Parse(dims[1].Trim(), CultureInfo.InvariantCulture);
            channels = dims.Length > 2 ? int.Parse(dims[2].Trim(), CultureInfo.InvariantCulture) : 1;
            var values = new float[(bytes.Length - 10 - headerLength) / 4];
            if (values.Length != height * width * channels) throw new InvalidDataException(path + ": " + values.Length + " values for the shape " + header);
            Buffer.BlockCopy(bytes, 10 + headerLength, values, 0, values.Length * 4);
            return values;
        }

        // A float32 image as a blob of this capture (npy).
        internal void WriteImage(string folder, string name, int width, int height, int channels, float[] values)
        {
            string file = name + ".npy";
            ReDefinition.Atmospheres.PinFiles.WriteFloat32(Path.Combine(folder, file), height, width, channels, values);
            Blobs.Add(new S0CaptureBlob { Name = name, File = file, Format = "f32x" + channels, Width = width, Height = height, Depth = 1 });
        }

        internal float[] ReadImage(string folder, string name, out int channels)
        {
            S0CaptureBlob b = Blob(name);
            if (b == null) throw new InvalidDataException("the capture has no " + name);
            int h, w;
            float[] v = ReadNpy(Path.Combine(folder, b.File), out h, out w, out channels);
            if (h != b.Height || w != b.Width) throw new InvalidDataException(name + ": " + w + "x" + h + " in the file, " + b.Width + "x" + b.Height + " in the record");
            return v;
        }

        // Raw texel bytes in the texture's own format (format = the GraphicsFormat's name).
        internal void WriteRaw(string folder, string name, string format, int width, int height, int depth, byte[] bytes)
        {
            string file = name + ".bin";
            System.IO.File.WriteAllBytes(Path.Combine(folder, file), bytes);
            Blobs.Add(new S0CaptureBlob { Name = name, File = file, Format = format, Width = width, Height = height, Depth = depth });
        }

        internal byte[] ReadRaw(string folder, string name)
        {
            S0CaptureBlob b = Blob(name);
            if (b == null) throw new InvalidDataException("the capture has no " + name);
            return System.IO.File.ReadAllBytes(Path.Combine(folder, b.File));
        }

        // --- text helpers --------------------------------------------------------------------------------------------------------------

        private static void Line(StringBuilder w, string key, string value)
        {
            w.Append(key).Append('\t').Append(value).Append('\n');
        }

        private static string Text(string s)
        {
            return (s ?? "").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
        }

        private static string Get(Dictionary<string, string> map, string key)
        {
            string v;
            if (!map.TryGetValue(key, out v)) throw new InvalidDataException("the capture record has no " + key);
            return v;
        }

        // Negative zero is written "-0" and read back with its sign (.NET Framework and Mono print and parse it as "0").
        private static string D(double v)
        {
            if (v == 0.0 && BitConverter.DoubleToInt64Bits(v) != 0L) return "-0";
            return v.ToString("G17", CultureInfo.InvariantCulture);
        }

        private static string F(float v)
        {
            if (v == 0f && BitConverter.ToInt32(BitConverter.GetBytes(v), 0) != 0) return "-0";
            return v.ToString("G9", CultureInfo.InvariantCulture);
        }

        private static string Ds(double[] v)
        {
            var b = new StringBuilder();
            for (int i = 0; i < v.Length; i++) b.Append(i > 0 ? " " : "").Append(D(v[i]));
            return b.ToString();
        }

        private static string Fs(float[] v)
        {
            var b = new StringBuilder();
            for (int i = 0; i < v.Length; i++) b.Append(i > 0 ? " " : "").Append(F(v[i]));
            return b.ToString();
        }

        private static string[] Words(string s)
        {
            return s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static double[] ParseD(string s)
        {
            string[] w = Words(s);
            var v = new double[w.Length];
            for (int i = 0; i < w.Length; i++)
                v[i] = w[i] == "-0" ? BitConverter.Int64BitsToDouble(long.MinValue) : double.Parse(w[i], NumberStyles.Float, CultureInfo.InvariantCulture);
            return v;
        }

        private static float[] ParseF(string s)
        {
            string[] w = Words(s);
            var v = new float[w.Length];
            for (int i = 0; i < w.Length; i++)
                v[i] = w[i] == "-0" ? BitConverter.ToSingle(BitConverter.GetBytes(int.MinValue), 0) : float.Parse(w[i], NumberStyles.Float, CultureInfo.InvariantCulture);
            return v;
        }

        private static ulong Hex(string s)
        {
            return ulong.Parse(s.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }
    }
}
