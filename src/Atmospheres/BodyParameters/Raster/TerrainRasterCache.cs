using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // THE TERRAIN RASTER'S DISK CACHE (D9-WP2 P-3; WP2-REST 4 step 3; S0-PLAN P11 "minimal: write, read, fingerprint check; load <= 50 ms per
    // body"). Engine-free (the player reads it). One file per body, PluginData/terrain/terrain-<body>.bin:
    //   magic "RDTR", FileVersion, key (ulong), body name, flags (bit 0 ocean, bit 1 home body), L0Cube.LayoutVersion, N,
    //   the 1 024 fingerprint heights (double), the L0Cube.Count heights (float32), FNV-1a 64 of every byte before it.
    // KEY = FNV-1a 64 of the game's version text, L0Cube.LayoutVersion, N, FileVersion, the body name and the fingerprint's hash (WP2-REST:
    // "hash(game version, raster layout version, PQS fingerprint)"): a game update, a layout change or other terrain gives another key and
    // the raster is built again. The fingerprint heights are kept so that a start can count how many of them differ from the previous
    // start's (S0-PLAN P11 done: "fingerprint 0 mismatches ... vs the previous start").
    internal static class TerrainRasterCache
    {
        internal const string Folder = "terrain";
        internal const uint Magic = 0x52545244; // "RDTR"
        internal const int FileVersion = 1;
        private const int FlagOcean = 1, FlagHome = 2;

        private const ulong FnvOffset = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        // What a cache file holds (Read / Peek).
        internal sealed class Entry
        {
            internal ulong Key;
            internal string BodyName;
            internal bool Ocean;
            internal bool Home;
            internal double[] Fingerprint;
            // null from Peek
            internal TerrainRaster Raster;
        }

        internal static ulong Key(string gameVersion, string bodyName, ulong fingerprintHash)
        {
            ulong h = FnvOffset;
            h = Text(h, gameVersion ?? "");
            h = Bytes(h, (uint)L0Cube.LayoutVersion, 4);
            h = Bytes(h, (uint)L0Cube.N, 4);
            h = Bytes(h, (uint)FileVersion, 4);
            h = Text(h, bodyName ?? "");
            h = Bytes(h, fingerprintHash, 8);
            return h;
        }

        // The file of a body: its name with every character outside [A-Za-z0-9_-] replaced by '_'.
        internal static string PathFor(string dir, string bodyName)
        {
            var sb = new StringBuilder();
            foreach (char c in bodyName ?? "")
                sb.Append(char.IsLetterOrDigit(c) && c < 128 || c == '_' || c == '-' ? c : '_');
            return Path.Combine(dir, "terrain-" + sb + ".bin");
        }

        internal static void Write(string path, ulong key, TerrainRaster raster, bool home, double[] fingerprint)
        {
            if (raster == null)
                throw new ArgumentNullException("raster");
            if (fingerprint == null || fingerprint.Length != TerrainFingerprint.Count)
                throw new ArgumentException("a fingerprint has " + TerrainFingerprint.Count + " heights", "fingerprint");
            byte[] body;
            using (var ms = new MemoryStream(L0Cube.Count * 4 + TerrainFingerprint.Count * 8 + 256))
            {
                using (var w = new BinaryWriter(ms, Encoding.UTF8))
                {
                    w.Write(Magic);
                    w.Write(FileVersion);
                    w.Write(key);
                    w.Write(raster.BodyName);
                    w.Write((byte)((raster.Ocean ? FlagOcean : 0) | (home ? FlagHome : 0)));
                    w.Write(L0Cube.LayoutVersion);
                    w.Write(L0Cube.N);
                    foreach (double v in fingerprint) w.Write(v);
                    var heights = new byte[L0Cube.Count * 4];
                    Buffer.BlockCopy(raster.Heights, 0, heights, 0, heights.Length);
                    w.Write(heights);
                    w.Flush();
                    body = ms.ToArray();
                }
            }
            ulong check = Checksum(body, body.Length);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + ".tmp";
            using (var f = File.Create(tmp))
            {
                f.Write(body, 0, body.Length);
                f.Write(BitConverter.GetBytes(check), 0, 8);
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        // Reads a body's file and accepts it only with the expected key: (true, entry with the raster) or (false, why).
        internal static bool TryRead(string path, ulong expectedKey, out Entry entry, out string why)
        {
            if (!Parse(path, true, out entry, out why)) return false;
            if (entry.Key != expectedKey)
            {
                why = "key mismatch (file " + entry.Key.ToString("x16", CultureInfo.InvariantCulture) + ", expected "
                      + expectedKey.ToString("x16", CultureInfo.InvariantCulture) + "): another game version or other terrain";
                entry = null;
                return false;
            }
            why = "hit";
            return true;
        }

        // Reads a file without a key check, the raster included (the player, the tables warm-up) or not (Peek: the previous start's
        // fingerprint before the file is rebuilt).
        internal static bool TryLoad(string path, out Entry entry, out string why)
        {
            return Parse(path, true, out entry, out why);
        }

        internal static bool Peek(string path, out Entry entry, out string why)
        {
            return Parse(path, false, out entry, out why);
        }

        // The home body's file in a folder (the flag the game wrote), or null.
        internal static string HomeFile(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            var names = new List<string>(Directory.GetFiles(dir, "terrain-*.bin"));
            names.Sort(StringComparer.Ordinal);
            foreach (string p in names)
            {
                Entry e;
                string why;
                if (Peek(p, out e, out why) && e.Home) return p;
            }
            return null;
        }

        // The home body's raster hash from a cache folder (the player and the S0 tables warm-up build the game's definition hash with it):
        // 0 with a note when the folder holds no readable home file.
        internal static ulong HomeRasterHash(string dir, out string note)
        {
            string path = HomeFile(dir);
            if (path == null)
            {
                note = "no home body raster in " + (dir ?? "(none)") + ": raster hash 0";
                return 0UL;
            }
            Entry e;
            string why;
            if (!TryLoad(path, out e, out why))
            {
                note = Path.GetFileName(path) + " unreadable (" + why + "): raster hash 0";
                return 0UL;
            }
            ulong h = e.Raster.ContentHash();
            note = "home raster " + Path.GetFileName(path) + " (" + e.BodyName + "), raster hash " + h.ToString("x16", CultureInfo.InvariantCulture);
            return h;
        }

        private static bool Parse(string path, bool withRaster, out Entry entry, out string why)
        {
            entry = null;
            if (!File.Exists(path))
            {
                why = "no file";
                return false;
            }
            byte[] all;
            try
            {
                all = File.ReadAllBytes(path);
            }
            catch (Exception e)
            {
                why = "unreadable (" + e.GetType().Name + ")";
                return false;
            }
            if (all.Length < 8 + 16)
            {
                why = "truncated";
                return false;
            }
            int bodyLength = all.Length - 8;
            if (withRaster && BitConverter.ToUInt64(all, bodyLength) != Checksum(all, bodyLength))
            {
                why = "corrupt (checksum)";
                return false;
            }
            try
            {
                using (var r = new BinaryReader(new MemoryStream(all, 0, bodyLength, false), Encoding.UTF8))
                {
                    if (r.ReadUInt32() != Magic || r.ReadInt32() != FileVersion)
                    {
                        why = "not a terrain raster file of this version";
                        return false;
                    }
                    var e = new Entry { Key = r.ReadUInt64(), BodyName = r.ReadString() };
                    int flags = r.ReadByte();
                    e.Ocean = (flags & FlagOcean) != 0;
                    e.Home = (flags & FlagHome) != 0;
                    if (r.ReadInt32() != L0Cube.LayoutVersion || r.ReadInt32() != L0Cube.N)
                    {
                        why = "another raster layout";
                        return false;
                    }
                    e.Fingerprint = new double[TerrainFingerprint.Count];
                    for (int i = 0; i < e.Fingerprint.Length; i++) e.Fingerprint[i] = r.ReadDouble();
                    if (withRaster)
                    {
                        byte[] bytes = r.ReadBytes(L0Cube.Count * 4);
                        if (bytes.Length != L0Cube.Count * 4 || r.BaseStream.Position != bodyLength)
                        {
                            why = "truncated";
                            return false;
                        }
                        var heights = new float[L0Cube.Count];
                        Buffer.BlockCopy(bytes, 0, heights, 0, bytes.Length);
                        e.Raster = new TerrainRaster(e.BodyName, e.Ocean, heights);
                    }
                    entry = e;
                    why = "read";
                    return true;
                }
            }
            catch (EndOfStreamException)
            {
                why = "truncated";
                return false;
            }
        }

        private static ulong Checksum(byte[] data, int length)
        {
            ulong h = FnvOffset;
            for (int i = 0; i < length; i++)
                h = (h ^ data[i]) * FnvPrime;
            return h;
        }

        private static ulong Text(ulong h, string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            h = Bytes(h, (uint)b.Length, 4);
            foreach (byte x in b)
                h = (h ^ x) * FnvPrime;
            return h;
        }

        private static ulong Bytes(ulong h, ulong value, int count)
        {
            for (int i = 0; i < count; i++)
                h = (h ^ (byte)(value >> (8 * i))) * FnvPrime;
            return h;
        }
    }
}
