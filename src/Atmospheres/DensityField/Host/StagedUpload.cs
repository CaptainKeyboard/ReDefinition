using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // GF-BUGS-4 REBIND FIX - A TEXTURE UPLOAD IN PIECES (engine-free; StagedTextures runs the pieces). D-GF-53 open point: single start steps
    // above the heavy views' headroom (h ~0.13 ms .. a few ms) ran alone in their frame (the billow Texture3D ~9.6 MB, the terrain chain
    // ~8 MB, the footprint field's 2 MB tiles, the map and the ceiling table 4 MB each). A texture's texels (levels, each `elements` slices
    // or array layers of rows, x fastest - the layout SetPixelData takes) are cut into pieces of at most UnitBytes: whole slices stacked
    // where a slice fits, else whole rows of one slice. Every piece is a contiguous run of its level's data, so a piece needs no CPU repack
    // (SetPixelData from an offset). A StagedStart divisible step runs a range of pieces per frame; Ops merges the range's neighbours into
    // as few staging copies as stay rectangular.
    internal static class StagedUpload
    {
        // [CLAUDE] the piece size: 64 KiB, estimate StepBaseMs + 0.0625 ms (MsPerMb 1.0) = 0.11 ms <= the lowest pose's headroom 0.13 ms, so
        // one piece fits every view; larger headrooms take several pieces per frame in one staging copy (Ops)
        internal const long UnitBytes = 65536;
        internal const double UnitMb = UnitBytes / 1048576.0;

        internal struct Piece
        {
            // the mip level, the first slice / layer, the slices, the first row, the rows (a stack of whole slices: Y 0, Rows = Height)
            internal int Level, Element, Elements, Y, Rows;
            // the level's width and height (texels)
            internal int Width, Height;
            // the first texel in the level's data and the texels
            internal long Start, Texels;
        }

        // the level's side (Unity's mip rule: halved, at least 1)
        internal static int Side(int size, int level) { return Math.Max(1, size >> level); }

        // The pieces of a w x h x d texture's first `levels` levels (volume: a 3D texture, its depth halves per level; else d array layers or
        // 1) at texelBytes per texel, each at most unitBytes (one row at least), in the order of the data: level, slice, row.
        internal static List<Piece> Plan(int width, int height, int depth, bool volume, int levels, int texelBytes, long unitBytes = UnitBytes)
        {
            if (width < 1 || height < 1 || depth < 1 || levels < 1 || texelBytes < 1 || unitBytes < 1) throw new ArgumentOutOfRangeException();
            var p = new List<Piece>();
            for (int k = 0; k < levels; k++)
            {
                int w = Side(width, k), h = Side(height, k), d = volume ? Side(depth, k) : depth;
                long slice = (long)w * h, maxTexels = Math.Max(w, unitBytes / texelBytes);
                if (slice <= maxTexels)
                {
                    int per = (int)Math.Max(1, maxTexels / slice);
                    for (int e = 0; e < d; e += per)
                    {
                        int n = Math.Min(per, d - e);
                        p.Add(new Piece { Level = k, Element = e, Elements = n, Y = 0, Rows = h, Width = w, Height = h, Start = e * slice, Texels = n * slice });
                    }
                }
                else
                {
                    int rows = (int)Math.Max(1, maxTexels / w);
                    for (int e = 0; e < d; e++)
                        for (int y = 0; y < h; y += rows)
                        {
                            int r = Math.Min(rows, h - y);
                            p.Add(new Piece { Level = k, Element = e, Elements = 1, Y = y, Rows = r, Width = w, Height = h, Start = e * slice + (long)y * w, Texels = (long)r * w });
                        }
                }
            }
            return p;
        }

        // [CLAUDE] GF-BUGS-4 split check L1: the elements a fingerprint reads per level (all of a smaller level): ~30 000 reads over the
        // session-cached textures (~0.1 ms), in their target steps
        internal const int FingerprintSamples = 1024;

        // GF-BUGS-4 split check L1 THE DATA'S FINGERPRINT (the session cache's key, BindTextureCache): an FNV-1a-style 64-bit hash over the level count, each
        // level's length, up to `samples` elements per level spread evenly over it (rotating through 4 channels), and the given scalars (size,
        // levels, format, bake parameters). The cached textures are bakes of a few parameters, so a changed parameter changes nearly every
        // texel and the sampled elements with them; an identical bake gives the same key. Not a proof of equal data: a change of a few texels
        // only would not be seen (no such writer exists: the arrays are not written after their bake).
        internal static long Fingerprint<T>(T[][] levels, int samples, params double[] scalars) where T : struct
        {
            ulong hsh = 14695981039346656037UL;
            EqualityComparer<T> eq = EqualityComparer<T>.Default;
            hsh = Mix(hsh, levels != null ? (ulong)levels.Length : ulong.MaxValue);
            if (levels != null)
                foreach (T[] lv in levels)
                {
                    long n = lv != null ? lv.LongLength : -1;
                    hsh = Mix(hsh, (ulong)n);
                    if (n <= 0) continue;
                    if (n <= samples)
                        for (long i = 0; i < n; i++) hsh = Mix(hsh, (uint)eq.GetHashCode(lv[i]));
                    else
                        for (int i = 0; i < samples; i++)
                        {
                            long idx = Math.Min(n - 1, i * n / samples + (i & 3));
                            hsh = Mix(hsh, (uint)eq.GetHashCode(lv[idx]));
                        }
                }
            if (scalars != null)
                foreach (double v in scalars) hsh = Mix(hsh, (ulong)BitConverter.DoubleToInt64Bits(v));
            return (long)hsh;
        }

        // FNV-1a over a whole 64-bit word, with a fold so the high bits reach the low ones
        private static ulong Mix(ulong h, ulong v)
        {
            h ^= v;
            h *= 1099511628211UL;
            return h ^ (h >> 29);
        }

        // the bytes of a plan's pieces (= the texture's bytes over its levels)
        internal static long Bytes(IList<Piece> plan, int texelBytes)
        {
            long b = 0;
            foreach (Piece q in plan) b += q.Texels * texelBytes;
            return b;
        }

        // Pieces [first, first + count) merged into copies: neighbours of one level join when the rows of one slice continue, or when whole
        // slices continue (a stack). Each op is one staging texture (Width x Rows x Elements) and Elements copies.
        internal static List<Piece> Ops(IList<Piece> plan, int first, int count)
        {
            var ops = new List<Piece>();
            for (int i = first; i < first + count && i < plan.Count; i++)
            {
                Piece q = plan[i];
                if (ops.Count > 0)
                {
                    Piece last = ops[ops.Count - 1];
                    bool same = last.Level == q.Level;
                    bool rows = same && last.Elements == 1 && q.Elements == 1 && q.Element == last.Element && q.Y == last.Y + last.Rows;
                    bool stack = same && last.Y == 0 && last.Rows == last.Height && q.Y == 0 && q.Rows == q.Height && q.Element == last.Element + last.Elements;
                    if (rows)
                    {
                        last.Rows += q.Rows;
                        last.Texels += q.Texels;
                        ops[ops.Count - 1] = last;
                        continue;
                    }
                    if (stack)
                    {
                        last.Elements += q.Elements;
                        last.Texels += q.Texels;
                        ops[ops.Count - 1] = last;
                        continue;
                    }
                }
                ops.Add(q);
            }
            return ops;
        }
    }
}
