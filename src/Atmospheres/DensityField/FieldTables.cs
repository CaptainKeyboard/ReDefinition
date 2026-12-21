using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Atmospheres.DensityField
{
    // S0 P07 THE FIELD'S TABLES ON DISK (S0-REMAINING-MAP P07 risk (b): the threshold calibration takes ~255 s and the bakes ~15.7 s at
    // load; DECISIONS D-TABLES-1). Cached: the per-type threshold-cover table (FieldType.ThresholdCover, 13 x 16 floats per type,
    // DensityFieldSlice.CalibrateThreshold) and the dome ceiling's per-cell bake (DensityFieldSlice.CeilingTexels, read after the tables),
    // in a disk file keyed by the weather definition hash (WeatherDefinitionPart) together with everything else they read; a later start
    // with the same key loads them. The VALUES ARE UNCHANGED: a hit gives the float bits that were written, a miss runs Build's own
    // calibration (DensityFieldSlice.CalibrateThresholds) and the ceiling bake and writes them. (The FS5 knob's CoverTable is no product
    // table and is not cached.)
    //
    // KEY = FNV-1a 64 over the field's INPUTS only (S0 P20 R3, FIELD-I1-R3-REPORT 1): the definition hash; TablesVersion; the product build
    // flag; every const primitive field, every static switch (a non-readonly static) and every static readonly primitive ARRAY (a written
    // table) of the classes of the namespaces DensityField, DensityField.Stub, CloudRender (StepAllocator: the march twin's step rule) and
    // MarchLibrary (CoverageMarch: the step integrator), and of Sites.CoverUnion, Sites.StubI1 and Sites.StubPlace; the stub's records
    // (Cu, Sc: amount, base, top, tau_E) and its h_eff. NOT hashed: anything the runtime COMPUTES from those inputs (the FieldType
    // parameters, the baked mips, the map bytes, the march rule, static readonly scalars such as FieldLightVolume.Log2Ratio): their float
    // bits depend on the runtime (the warm-up runs on .NET Framework, the game on Unity's Mono, whose Debug and Release builds of 42c2b5e3
    // keyed one definition hash 3b4f9492f765616a as 6626cc3846c798fb and 53669bfb2b7d9d1b), so a key over them never matched across the
    // warm-up and the game; they are functions of the hashed inputs. Left out as well: the tables themselves (ThresholdCover), the
    // measurement override ThresholdCoverOverride, wall times (BakeMs), counters (long fields), per-sample values (names starting with
    // "Last"; the per-query statics FieldLight.TapXi and DensityFieldSlice.FillQuery), private scratch buffers. BLIND SPOT: a changed METHOD
    // (in any class the stub's painting, the field's build, the calibration or the ceiling bake reach, including classes outside those
    // namespaces) with no changed constant is not seen: TablesVersion must be bumped then. S0 P20 R4 (C1): the computed state's digest
    // (ComputedDigest) is pinned with TablesVersion by FieldTablesDigestTests: a changed computation of the type parameters, the bakes, the map or
    // the march rule fails that test until TablesVersion is bumped and the pin renewed.
    internal static class FieldTables
    {
        // Bump when CalibrateThreshold, MarchAlpha, CeilingTexels, the field's sampling or the march twin's step rule change in a way no
        // constant shows.
        // 3 (gf-pkg-7): the threshold calibration's near image over ThresholdCalNearColumns and the far fit's control variate.
        internal const int TablesVersion = 3;

        private const uint Magic = 0x54464452u;   // "RDFT"
        private const int FileVersion = 2;
        private const ulong FnvOffset = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        // The calibration the product's Build runs (a test replaces it to count the misses without the 255 s).
        internal static Action<DensityFieldSlice, StubI1> Calibrate = (f, stub) => f.CalibrateThresholds(stub);
        // The ceiling bake (a test replaces it as well).
        internal static Func<DensityFieldSlice, float[]> BakeCeiling = f => f.CeilingTexels();

        // The product field for a stub: Build without the calibration (the bakes), then the tables and the ceiling from the cache under the
        // key, else calibrated, baked and written. cacheDir null: no cache. note: "hit", "miss (..; written)", "miss (..; write failed:
        // ..)", "no cache". Pure CPU: the host runs it on a worker thread.
        internal static DensityFieldSlice BuildProduct(StubI1 stub, ulong definitionHash, string cacheDir, out float[] ceiling, out string note)
        {
            DensityFieldSlice f = DensityFieldSlice.Build(stub, calibrateCover: false);
            Fill(f, stub, definitionHash, cacheDir, out ceiling, out note);
            return f;
        }

        // The tables and the ceiling of an uncalibrated product field: from the cache, else calibrated, baked and written.
        internal static void Fill(DensityFieldSlice f, StubI1 stub, ulong definitionHash, string cacheDir, out float[] ceiling, out string note)
        {
            if (cacheDir == null)
            {
                Calibrate(f, stub);
                ceiling = BakeCeiling(f);
                note = "no cache";
                return;
            }
            ulong key = Key(f, stub, definitionHash);
            string path = PathFor(cacheDir, key);
            string why;
            if (TryRead(path, key, f, out ceiling, out why))
            {
                f.UnionLog.Add("threshold tables and ceiling from the cache " + path);
                note = "hit";
                return;
            }
            Calibrate(f, stub);
            ceiling = BakeCeiling(f);
            try
            {
                Write(path, key, f, ceiling);
                note = "miss (" + why + "; written)";
                // the key's inputs beside the file (a later miss elsewhere, e.g. warm-up against game, is read by comparing two traces)
                WriteKeyTrace(TracePathFor(path), f, stub, definitionHash);
            }
            catch (Exception e)
            {
                note = "miss (" + why + "; write failed: " + e.GetType().Name + ": " + e.Message + ")";
            }
        }

        internal static string PathFor(string cacheDir, ulong key)
        {
            return Path.Combine(cacheDir, "field-tables-" + key.ToString("x16", CultureInfo.InvariantCulture) + ".bin");
        }

        // The key trace beside a tables file: field-tables-<key>.key.txt.
        internal static string TracePathFor(string tablesPath)
        {
            return Path.ChangeExtension(tablesPath, ".key.txt");
        }

        // One line per hashed input with the hash of its value alone, the key on the first line (FIELD-I1-R3: the diagnosis of a key that
        // differs between the warm-up and the game). Best effort: a failed write is no failure of the tables.
        internal static void WriteKeyTrace(string tracePath, DensityFieldSlice f, StubI1 stub, ulong definitionHash)
        {
            try
            {
                var lines = new List<string>();
                ulong key = Key(f, stub, definitionHash, lines.Add);
                lines.Insert(0, "key " + key.ToString("x16", CultureInfo.InvariantCulture) + " definition " + definitionHash.ToString("x16", CultureInfo.InvariantCulture));
                File.WriteAllLines(tracePath, lines.ToArray());
            }
            catch (Exception)
            {
                // a trace is a diagnosis only
            }
        }

        // ---------------------------------------------------------------- the key

        private static readonly string FieldNamespace = typeof(DensityFieldSlice).Namespace;
        // the march twin's step rule (StepAllocator) and the step integrator (CoverageMarch) that MarchAlpha reaches (review S4)
        private static readonly string RenderNamespace = typeof(CloudRender.StepAllocator).Namespace;
        private static readonly string LibraryNamespace = typeof(MarchLibrary.CoverageMarch).Namespace;

        internal static ulong Key(DensityFieldSlice f, StubI1 stub, ulong definitionHash, Action<string> trace = null)
        {
            var h = new Hasher { Trace = trace };
            h.Tag("definition");
            h.U64(definitionHash);
            h.Tag("version");
            h.I32(TablesVersion);
            h.Tag("product");
            h.Bool(!f.HeapProfileForm && !f.Fs7DomeForm);
            Assembly asm = typeof(DensityFieldSlice).Assembly;
            var statics = new List<Type>();
            Type[] all;
            try
            {
                all = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                // a type of another part of the assembly that does not load (an optional mod's binding) is not one of the field's
                all = e.Types;
            }
            foreach (Type t in all)
            {
                // the field's namespace and its Stub namespace (the stub weather map); not the host (DensityField.Host: frame and renderer
                // values that do not reach the calibration)
                string ns = t != null ? t.Namespace : null;
                bool fieldNs = ns == FieldNamespace || ns == FieldNamespace + ".Stub" || ns == RenderNamespace || ns == LibraryNamespace;
                if (fieldNs && t.FullName.IndexOf('<') < 0 && !t.ContainsGenericParameters)
                    statics.Add(t);
            }
            statics.Add(typeof(CoverUnion));
            // the stub's painting constants (its amounts, reference heights, patch side, seed) and its place's constants (the const pad
            // coordinates; StubPlace.LatitudeDeg / LongitudeDeg are static readonly scalars computed from them and are skipped like every such
            // scalar)
            statics.Add(typeof(StubI1));
            statics.Add(typeof(StubPlace));
            statics.Sort((a, b) => string.CompareOrdinal(a.FullName, b.FullName));
            foreach (Type t in statics)
            {
                h.Tag(t.FullName);
                h.Fields(t, null, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            }
            // the field's weather input: the stub's records (single IEEE operations on the sheet's doubles and the painting's constants,
            // the same bits on every runtime) and its h_eff
            h.Object("stub", stub);
            h.Object("stub Cu", stub.Cu);
            h.Object("stub Sc", stub.Sc);
            return h.Value;
        }

        // S0 P20 R4 (FIELD-I1-R3-CHECK C1) THE COMPUTED STATE'S DIGEST: FNV-1a 64 over what the key no longer hashes because the runtime computes
        // it (the FieldType parameters, the footprint field with its mips, the billow volume, the weather map's bytes, the calibration's march
        // rule, and the static readonly scalars of the key's classes). Its bits are those of the runtime that computes it, so it is no key:
        // the tests pin it, in the test runtime, beside TablesVersion (FieldTablesDigestTests), so a changed computation without a version
        // bump fails there.
        internal static ulong ComputedDigest(DensityFieldSlice f, StubI1 stub, Action<string> trace = null)
        {
            var h = new Hasher { Trace = trace };
            foreach (FieldType t in f.Types)
                h.Object("type " + t.Name, t);
            h.Object("foot", f.Foot);
            h.Object("billow", f.Billow);
            h.Object("map", f.Map);
            float shell = Math.Max(f.Types[0].TopM, f.Types[1].TopM) - Math.Min(f.Types[0].BaseM, f.Types[1].BaseM);
            h.Object("rule", DensityFieldSlice.MarchRule(stub, shell));
            foreach (Type t in KeyClasses())
            {
                // the class's name only before its first hashed scalar (2026-12-21 gf-bugs-4: a class without one, e.g. the new
                // BodyNoiseLattice of 50b351c8, moved the digest by its name alone, with no computed value changed)
                bool tagged = false;
                foreach (FieldInfo fi in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (!fi.IsInitOnly || fi.FieldType.IsArray || !(fi.FieldType.IsPrimitive || fi.FieldType == typeof(string)) || fi.Name.IndexOf('<') >= 0) continue;
                    if (!tagged) h.Tag(t.FullName);
                    tagged = true;
                    h.Tag(fi.Name);
                    h.Value1(fi.GetValue(null));
                }
            }
            return h.Value;
        }

        // the classes whose statics the key reads (Key's list), by name
        private static List<Type> KeyClasses()
        {
            Type[] all;
            try
            {
                all = typeof(DensityFieldSlice).Assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                all = e.Types;
            }
            var list = new List<Type>();
            foreach (Type t in all)
            {
                string ns = t != null ? t.Namespace : null;
                bool fieldNs = ns == FieldNamespace || ns == FieldNamespace + ".Stub" || ns == RenderNamespace || ns == LibraryNamespace;
                if (fieldNs && t.FullName.IndexOf('<') < 0 && !t.ContainsGenericParameters) list.Add(t);
            }
            list.Add(typeof(CoverUnion));
            list.Add(typeof(StubI1));
            list.Add(typeof(StubPlace));
            list.Sort((a, b) => string.CompareOrdinal(a.FullName, b.FullName));
            return list;
        }

        // Per-query state that the CPU twin's march and light volume set and restore (FieldRayMarch: TapXi per ray; FieldLightVolume:
        // FillQuery per fill): not an input of the tables, and another thread's query could change it while a key is taken.
        private static readonly string[] PerQueryStatics =
        {
            typeof(FieldLight).FullName + ".TapXi",
            typeof(DensityFieldSlice).FullName + ".FillQuery",
        };

        private sealed class Hasher
        {
            internal ulong Value = FnvOffset;

            private void Byte(byte b)
            {
                Value = (Value ^ b) * FnvPrime;
            }

            private void Bytes(ulong v, int count)
            {
                for (int i = 0; i < count; i++)
                    Byte((byte)(v >> (8 * i)));
            }

            internal void Tag(string s)
            {
                foreach (byte b in Encoding.UTF8.GetBytes(s))
                    Byte(b);
                Byte(0);
            }

            internal void U64(ulong v) { Bytes(v, 8); }
            internal void Value1(object v) { Hash(v); }
            internal void I32(int v) { Bytes((uint)v, 4); }
            internal void Bool(bool v) { Byte(v ? (byte)1 : (byte)0); }

            internal void Object(string tag, object o)
            {
                Tag(tag);
                if (o == null)
                {
                    Tag("null");
                    return;
                }
                Fields(o.GetType(), o, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            }

            // The primitive fields (and primitive arrays, jagged included) of a type or object, by name order; the left-out names above.
            internal void Fields(Type t, object o, BindingFlags flags)
            {
                FieldInfo[] fields = t.GetFields(flags);
                Array.Sort(fields, (a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (FieldInfo fi in fields)
                {
                    if (Skipped(fi)) continue;
                    // a static readonly scalar is a formula of the constants (computed at type load: runtime-dependent bits); a static
                    // readonly array is a written table
                    if (fi.IsStatic && fi.IsInitOnly && !fi.FieldType.IsArray) continue;
                    if (fi.IsStatic && Array.IndexOf(PerQueryStatics, t.FullName + "." + fi.Name) >= 0) continue;
                    object v = fi.IsLiteral ? fi.GetRawConstantValue() : fi.GetValue(o);
                    if (!Hashable(fi.FieldType)) continue;
                    Tag(fi.Name);
                    Hash(v);
                    if (Trace != null)
                    {
                        var one = new Hasher();
                        one.Hash(v);
                        Trace(t.FullName + "." + fi.Name + " " + one.Value.ToString("x16", CultureInfo.InvariantCulture));
                    }
                }
            }

            // a line per hashed field with the hash of its value alone (the key's diagnosis: which input differs)
            internal Action<string> Trace;

            private static bool Skipped(FieldInfo fi)
            {
                string n = fi.Name;
                // private non-constant fields are scratch buffers of the sampling (FootprintField rs / tmp / vi .., BillowVolume tread ..),
                // whose content follows the last sample, not the field's definition
                return (fi.IsPrivate && !fi.IsLiteral) || fi.FieldType == typeof(long) || n == "BakeMs" || n == "ThresholdCover" || n == "ThresholdCoverOverride" || n.StartsWith("Last", StringComparison.Ordinal)
                       || n.IndexOf('<') >= 0;
            }

            private static bool Hashable(Type t)
            {
                if (t.IsArray) return Hashable(t.GetElementType());
                return t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal);
            }

            private void Hash(object v)
            {
                if (v == null)
                {
                    Tag("null");
                    return;
                }
                // the large arrays (baked mips, map bytes) without boxing every element
                var bytes = v as byte[];
                if (bytes != null)
                {
                    I32(bytes.Length);
                    foreach (byte b in bytes) Byte(b);
                    return;
                }
                var halves = v as ushort[];
                if (halves != null)
                {
                    I32(halves.Length);
                    foreach (ushort u in halves) Bytes(u, 2);
                    return;
                }
                var floats = v as float[];
                if (floats != null)
                {
                    I32(floats.Length);
                    foreach (float x in floats) Float(x);
                    return;
                }
                var arr = v as Array;
                if (arr != null)
                {
                    I32(arr.Length);
                    foreach (object e in (IEnumerable)arr)
                        Hash(e);
                    return;
                }
                if (v is float) { Float((float)v); return; }
                if (v is double) { Bytes((ulong)BitConverter.DoubleToInt64Bits((double)v), 8); return; }
                if (v is bool) { Bool((bool)v); return; }
                if (v is string) { Tag((string)v); return; }
                if (v is ulong) { Bytes((ulong)v, 8); return; }
                if (v is char) { Bytes((char)v, 2); return; }
                // every other integer and every enum (decimal: its integer part is enough for a key)
                Bytes(unchecked((ulong)Convert.ToInt64(v, CultureInfo.InvariantCulture)), 8);
            }

            private void Float(float x)
            {
                // the float's bits (net48 has no SingleToInt32Bits)
                byte[] b = BitConverter.GetBytes(x);
                for (int i = 0; i < 4; i++) Byte(b[i]);
            }
        }

        // ---------------------------------------------------------------- the file

        // The ceiling bake's length for a field (DensityFieldSlice.CeilingTexels: RGBAFloat 2 steps x steps per type).
        internal static int CeilingLength(DensityFieldSlice f)
        {
            return 4 * 2 * DensityFieldSlice.CeilingCoverSteps * DensityFieldSlice.CeilingCoverSteps * f.Types.Length;
        }

        internal static void Write(string path, ulong key, DensityFieldSlice f, float[] ceiling)
        {
            if (ceiling == null || ceiling.Length != CeilingLength(f)) throw new ArgumentException("the ceiling bake has the wrong length");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + ".tmp";
            using (var w = new BinaryWriter(File.Create(tmp)))
            {
                w.Write(Magic);
                w.Write(FileVersion);
                w.Write(key);
                w.Write(f.Types.Length);
                foreach (FieldType t in f.Types)
                {
                    if (t.ThresholdCover == null) throw new InvalidOperationException(t.Name + " has no threshold table to write");
                    w.Write(t.Name);
                    w.Write(t.ThresholdCover.Length);
                    foreach (float v in t.ThresholdCover) w.Write(v);
                }
                w.Write(ceiling.Length);
                foreach (float v in ceiling) w.Write(v);
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        // Reads the tables into the field's types when the file is whole and holds this key, these types and valid tables (finite, in
        // [0, 1], non-decreasing along every level's row); false with the reason otherwise (the field is left untouched).
        internal static bool TryRead(string path, ulong key, DensityFieldSlice f, out float[] ceiling, out string why)
        {
            ceiling = null;
            if (!File.Exists(path))
            {
                why = "no file";
                return false;
            }
            int n = FieldType.ThresholdCoverNodes, levels = FieldType.ThresholdCoverLevels;
            var tables = new float[f.Types.Length][];
            float[] cells;
            try
            {
                using (var r = new BinaryReader(File.OpenRead(path)))
                {
                    if (r.ReadUInt32() != Magic || r.ReadInt32() != FileVersion) { why = "not a table file of this version"; return false; }
                    if (r.ReadUInt64() != key) { why = "another key"; return false; }
                    if (r.ReadInt32() != f.Types.Length) { why = "another type count"; return false; }
                    for (int i = 0; i < f.Types.Length; i++)
                    {
                        if (r.ReadString() != f.Types[i].Name) { why = "another type order"; return false; }
                        int len = r.ReadInt32();
                        if (len != n * levels) { why = "another table size"; return false; }
                        var tab = new float[len];
                        for (int j = 0; j < len; j++)
                        {
                            float v = r.ReadSingle();
                            if (float.IsNaN(v) || v < 0f || v > 1f) { why = "a value outside [0, 1]"; return false; }
                            if (j % n > 0 && v < tab[j - 1]) { why = "a row that decreases"; return false; }
                            tab[j] = v;
                        }
                        tables[i] = tab;
                    }
                    int cl = r.ReadInt32();
                    if (cl != CeilingLength(f)) { why = "another ceiling size"; return false; }
                    cells = new float[cl];
                    for (int j = 0; j < cl; j++)
                    {
                        float v = r.ReadSingle();
                        if (float.IsNaN(v) || float.IsInfinity(v)) { why = "a ceiling value that is not finite"; return false; }
                        cells[j] = v;
                    }
                    if (r.BaseStream.Position != r.BaseStream.Length) { why = "trailing bytes"; return false; }
                }
            }
            catch (Exception e)
            {
                why = "unreadable (" + e.GetType().Name + ")";
                return false;
            }
            for (int i = 0; i < f.Types.Length; i++) f.Types[i].ThresholdCover = tables[i];
            ceiling = cells;
            why = null;
            return true;
        }
    }
}
