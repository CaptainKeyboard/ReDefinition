using System;
using System.Globalization;
using System.IO;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // THE SYSTEMS' MEAN ON DISK (D-GF-134 step 4): SystemMean.Compute costs ~0.4-0.5 s on 12 .NET workers per body (SystemMeanExplore), more
    // on Mono, so the game keeps it beside the field tables (S0FieldHost.CacheDir) and a later start of the same body reads it: no new wait on
    // a quick load. The seed spread is noise-sized (rms 0.11-0.17 m/s against the model's own time-sd 0.8-1.8 of the zonal mean,
    // SystemMeanExplore), and the game's generator runs one canonical seed (S0FieldHost.GeneratorSeed), so one table per body serves every
    // save. KEY = FNV-1a 64 over everything the catalogue and the systems' wind read: StoreVersion, the seed, radius, obliquity, year, the
    // sheet (s_h, s_v, s_t, reference), the raster's water and h_eff bits, the ocean-without-raster switch, and the surface temperature profile
    // (the body's column sets the sourced rows the steering reads). BLIND SPOT, as in FieldTables: a changed METHOD (the catalogue, the
    // templates, the highs, the TCs, the balanced wind) with no changed input is not seen: StoreVersion must be bumped then.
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
            bool oceanWithoutRaster, SurfaceTemperatureProfile surface)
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
