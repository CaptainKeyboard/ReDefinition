using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // THE SYSTEMS' MEAN ON DISK (D-GF-134 step 4): SystemMean.Compute costs ~0.4-0.5 s on 12 .NET workers per body (SystemMeanExplore), more
    // on Mono, so the game keeps it beside the field tables (WeatherHost.StoreDir) and a later start of the same body reads it: no new wait on
    // a quick load. The seed spread is noise-sized (rms 0.11-0.17 m/s against the model's own time-sd 0.8-1.8 of the zonal mean,
    // SystemMeanExplore), and the game's generator runs one canonical seed (WeatherHost.GeneratorSeed), so one table per body serves every
    // save. KEY = FNV-1a 64 over the inputs: StoreVersion, the seed, radius, obliquity, year, the sheet (s_h, s_v, s_t, reference), the raster's
    // water and h_eff bits, the ocean-without-raster switch, the surface temperature profile (the body's column sets the sourced rows the
    // steering reads), and the code's own numbers by value (JOINT2-CHECK F1, MixCode): the dynamics reference table and the skeleton
    // namespace's constants and static arrays, ClimateWindSource.Rows among them. BLIND SPOT, as in FieldTables: a changed METHOD (a formula of
    // the catalogue, the templates, the highs, the TCs, the balanced wind) with no changed number is not seen: StoreVersion must be bumped then.
    internal static class SystemMeanStore
    {
        // 1 (wind-table, D-GF-134): the first table (80 UTs x 36 longitudes, the clipped line trough)
        internal const int StoreVersion = 1;
        private const uint Magic = 0x4E4D5953u;   // "SYMN"
        private const ulong FnvOffset = 14695981039346656037UL, FnvPrime = 1099511628211UL;

        private static ulong Mix(ulong h, ulong v)
        {
            for (int i = 0; i < 8; i++)
            {
                h ^= (v >> (8 * i)) & 0xFF;
                h *= FnvPrime;
            }
            return h;
        }

        private static ulong Mix(ulong h, double v) { return Mix(h, (ulong)BitConverter.DoubleToInt64Bits(v)); }

        private static ulong MixFloats(ulong h, float[] a)
        {
            var b = new byte[a.Length * 4];
            Buffer.BlockCopy(a, 0, b, 0, b.Length);
            return MixFloats(h, b);
        }

        private static ulong MixFloats(ulong h, byte[] b)
        {
            for (int i = 0; i < b.Length; i++)
            {
                h ^= b[i];
                h *= FnvPrime;
            }
            return h;
        }

        internal static ulong Key(ScaleSheet sheet, double radiusM, double obliquityRad, double yearS, ulong seed, TerrainRaster raster,
            bool oceanWithoutRaster, SurfaceTemperatureProfile surface, DynamicsReferenceTable table = null)
        {
            ulong h = Mix(FnvOffset, (ulong)StoreVersion);
            h = Mix(h, seed);
            h = Mix(h, radiusM);
            h = Mix(h, obliquityRad);
            h = Mix(h, yearS);
            h = Mix(h, sheet.Sh);
            h = Mix(h, sheet.Sv);
            h = Mix(h, sheet.St);
            h = Mix(h, (ulong)sheet.Reference);
            h = Mix(h, oceanWithoutRaster ? 1UL : 0UL);
            if (raster != null && raster.Water != null)
            {
                h = MixFloats(h, raster.Water);
                if (raster.HEff != null) h = MixFloats(h, raster.HEff);
            }
            if (surface != null)
                for (int i = 0; i < surface.Count; i++) h = Mix(h, surface.ValueAt(i));
            // JOINT2-CHECK F1: the code's own numbers the mean reads, by value (as FieldTables.Key hashes its namespaces' statics); table: the
            // tests' changed copy (null: the body's own)
            if (table == null && DynamicsReferenceTable.Exists(sheet.Reference)) table = DynamicsReferenceTable.For(sheet.Reference);
            h = MixCode(h, table);
            return h;
        }

        // JOINT2-CHECK F1 THE CODE'S NUMBERS IN THE KEY: (1) the body's dynamics reference table, every instance field by name (life times,
        // pressures, friction, tilts, the steering band; private arrays included); (2) the constants and static readonly arrays of every type
        // in the skeleton's namespace (the catalogue, the templates, the highs, the TCs, the balanced wind - and ClimateWindSource.Rows, the
        // sourced wind rows that set StormSteerE and so every track). Static readonly SCALARS are skipped as in FieldTables (formulas of the
        // constants computed at type load: runtime-dependent bits). Pinned by SystemMeanStoreTests: a changed table value or row changes the key.
        // trace: each hashed static's full name (the tests' check that a source is in the key)
        internal static ulong MixCode(ulong h, DynamicsReferenceTable table, Action<string> trace = null)
        {
            h = MixTag(h, "table");
            // its fields, and those of the objects it holds (the parsed wind rows), by name
            if (table != null) h = MixObject(h, table);
            foreach (Type t in SkeletonTypes())
            {
                FieldInfo[] fields = t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                Array.Sort(fields, (a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (FieldInfo fi in fields)
                {
                    if (fi.Name.IndexOf('<') >= 0) continue;
                    object v;
                    if (fi.IsLiteral) v = fi.GetRawConstantValue();
                    else if (fi.IsInitOnly && fi.FieldType.IsArray) v = fi.GetValue(null);
                    else continue;
                    if (!Hashable(fi.FieldType)) continue;
                    h = MixTag(h, t.FullName + "." + fi.Name);
                    h = MixValue(h, v);
                    if (trace != null) trace(t.FullName + "." + fi.Name);
                }
            }
            return h;
        }

        // the types of the skeleton's namespace (SystemMean's), by name
        private static List<Type> SkeletonTypes()
        {
            Type[] all;
            try
            {
                all = typeof(SystemMean).Assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                all = e.Types;
            }
            string ns = typeof(SystemMean).Namespace;
            var list = new List<Type>();
            foreach (Type t in all)
                if (t != null && t.Namespace == ns && t.FullName.IndexOf('<') < 0 && !t.ContainsGenericParameters) list.Add(t);
            list.Sort((a, b) => string.CompareOrdinal(a.FullName, b.FullName));
            return list;
        }

        private static bool Hashable(Type t)
        {
            if (t.IsArray) return Hashable(t.GetElementType());
            return t.IsPrimitive || t.IsEnum || t == typeof(string);
        }

        private static ulong MixTag(ulong h, string s)
        {
            // each UTF-16 unit's two bytes, then a 0 terminator
            foreach (char c in s)
            {
                h = (h ^ (byte)c) * FnvPrime;
                h = (h ^ (byte)(c >> 8)) * FnvPrime;
            }
            return h * FnvPrime;
        }

        private static ulong MixValue(ulong h, object v)
        {
            if (v == null) return MixTag(h, "null");
            var arr = v as Array;
            if (arr != null)
            {
                h = Mix(h, (ulong)arr.Length);
                foreach (object e in arr) h = MixValue(h, e);
                return h;
            }
            if (v is double) return Mix(h, (double)v);
            if (v is float) return Mix(h, (double)(float)v);
            if (v is string) return MixTag(h, (string)v);
            if (v is bool) return Mix(h, (bool)v ? 1UL : 0UL);
            if (v is ulong) return Mix(h, (ulong)v);
            if (v is IConvertible) return Mix(h, unchecked((ulong)Convert.ToInt64(v, CultureInfo.InvariantCulture)));
            // an object the table holds (its parsed wind rows, WindClimatology): its instance fields by name, the same way
            return MixObject(h, v);
        }

        private static ulong MixObject(ulong h, object o)
        {
            FieldInfo[] fields = o.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Array.Sort(fields, (a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (FieldInfo fi in fields)
            {
                h = MixTag(h, fi.Name);
                h = MixValue(h, fi.GetValue(o));
            }
            return h;
        }

        internal static string PathFor(string dir, ulong key)
        {
            return Path.Combine(dir, "system-mean-" + key.ToString("x16", CultureInfo.InvariantCulture) + ".bin");
        }

        // the stored mean, or null (note: why)
        internal static SystemMean TryLoad(string dir, ulong key, out string note)
        {
            note = "no cache";
            if (dir == null) return null;
            string path = PathFor(dir, key);
            if (!File.Exists(path))
            {
                note = "miss (no file)";
                return null;
            }
            try
            {
                using (var r = new BinaryReader(File.OpenRead(path)))
                {
                    if (r.ReadUInt32() != Magic || r.ReadUInt64() != key || r.ReadInt32() != SystemMean.PackLength)
                    {
                        note = "miss (header)";
                        return null;
                    }
                    var a = new double[SystemMean.PackLength];
                    for (int i = 0; i < a.Length; i++) a[i] = r.ReadDouble();
                    note = "hit";
                    return SystemMean.FromPack(a);
                }
            }
            catch (Exception e)
            {
                note = "miss (" + e.GetType().Name + ")";
                return null;
            }
        }

        // written through a temporary file and a rename (no half file is ever read)
        internal static void Save(string dir, ulong key, SystemMean m)
        {
            Directory.CreateDirectory(dir);
            string path = PathFor(dir, key), tmp = path + ".tmp";
            using (var w = new BinaryWriter(File.Create(tmp)))
            {
                w.Write(Magic);
                w.Write(key);
                double[] a = m.Pack();
                w.Write(a.Length);
                foreach (double v in a) w.Write(v);
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
    }
}
