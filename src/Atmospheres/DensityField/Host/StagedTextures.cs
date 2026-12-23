using System;
using System.Collections.Generic;
using ReDefinition.Atmospheres.TimeBase;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // GF-BUGS-4 REBIND FIX - A TEXTURE STAGED OVER FRAMES (the engine half of StagedUpload): a GPU-only render texture with the old texture's
    // format, size, levels, filter and wrap is created in one step; then the StagedUpload pieces are copied in on the GPU (Graphics.CopyTexture
    // from a small staging texture of the target's own dimension: Texture2D -> 2D, Texture2DArray -> 2D array, Texture3D -> 3D, so no
    // copy between texture types is needed), a range of pieces per frame (StagedStart.AddUnits); then the caller binds it. Where the platform
    // cannot copy textures into render textures (3D: Copy3D too) or render the format, the caller keeps its one-step texture (Stage's
    // fallback), as the footprint field's tiles did (GF-BIND, check F9).
    // GF-BUGS-4 split check: L3 the staging textures are reused (a small pool by shape) instead of a native create and release per piece;
    // F4 a failed render texture creation takes the fallback, a throwing copy releases its staging texture; F3 a step whose pieces have
    // nothing to do ends at once; L1 the caller may name a session-cache slot (BindTextureCache): a body-independent texture made before
    // with the same data is taken as it is, no upload.
    internal static class StagedTextures
    {
        // the graphics format of a linear texture of that format (Texture2D / Texture2DArray with linear true, Texture3D: Unity's
        // Texture3D(TextureFormat) constructor takes GetGraphicsFormat(format, false), read from UnityEngine.CoreModule's IL)
        internal static GraphicsFormat FormatOf(TextureFormat f) { return GraphicsFormatUtility.GetGraphicsFormat(f, false); }

        // GF-BUGS-4 split check F2: the debug switch that makes every Stage take the one-step texture (the before picture of a staged
        // start; off by default, the player's scenes may set it)
        internal static volatile bool ForceOneStep;

        // GF-BUGS-4 split check F2: a texture the staged path made (not a cache hit, not the fallback), handed over in its bind step with
        // the one-step texture's maker; the player's staged-readback scene compares the two per level. null (the default): nothing.
        internal struct Staged
        {
            internal string Label;
            internal Texture Texture;
            internal Func<Texture> OneStep;
            internal TextureDimension Dim;
            internal int Width, Height, Depth, Levels, TexelBytes;
            internal TextureFormat Format;
        }

        internal static Action<Staged> Witness;

        // L1: the session-cache slot of a staged texture (Key: the data's fingerprint, asked in the target step; Shared: the renderer's list
        // of the cached textures it uses - counted in its GPU rows, never released by it)
        internal sealed class CacheUse
        {
            internal string Slot;
            internal Func<long> Key;
            internal List<Texture> Shared;
        }

        internal static bool CanStage(TextureDimension dim, TextureFormat f)
        {
            CopyTextureSupport need = CopyTextureSupport.Basic | CopyTextureSupport.TextureToRT;
            if (dim == TextureDimension.Tex3D) need |= CopyTextureSupport.Copy3D;
            if ((SystemInfo.copyTextureSupport & need) != need) return false;
            GraphicsFormat g = FormatOf(f);
            return g != GraphicsFormat.None && SystemInfo.IsFormatSupported(g, FormatUsage.Render) && SystemInfo.IsFormatSupported(g, FormatUsage.Sample);
        }

        // the target: w x h (x d slices or layers), `levels` mip levels, not written yet; null when the platform could not create it (split
        // check F4: out of VRAM - the caller takes the fallback)
        internal static RenderTexture Target(string name, TextureDimension dim, int w, int h, int d, int levels, TextureFormat f, FilterMode filter, TextureWrapMode wrap)
        {
            var desc = new RenderTextureDescriptor(w, h, FormatOf(f), 0, levels)
            {
                dimension = dim, volumeDepth = dim == TextureDimension.Tex2D ? 1 : d, msaaSamples = 1, useMipMap = levels > 1, autoGenerateMips = false,
            };
            var rt = new RenderTexture(desc) { name = name, filterMode = filter, wrapMode = wrap };
            if (rt.Create()) return rt;
            UnityEngine.Object.DestroyImmediate(rt);
            return null;
        }

        // ---------------------------------------------------------------- L3 the staging pool

        // [CLAUDE] the pool: staging textures of at most 1 MB are kept for reuse (a frame's merged copy at h <= ~16 ms), at most 8 MB and 16
        // textures together (each holds its CPU copy too: readable, so SetPixelData works again); larger ones (the player's whole-level copies)
        // are released right after their copy (split check F8: DestroyImmediate, no frame-end pile-up)
        internal const long PoolItemMaxBytes = 1L << 20, PoolMaxBytes = 8L << 20;
        internal const int PoolMaxItems = 16;

        private sealed class Staging
        {
            internal Texture Tex;
            internal TextureDimension Dim;
            internal TextureFormat Format;
            internal int W, H, N;
            internal long Bytes;
        }

        private static readonly List<Staging> pool = new List<Staging>();
        private static long poolBytes;

        // staging textures made and reused since the session started (rows: the reuse works)
        internal static long StagingMade { get; private set; }
        internal static long StagingReused { get; private set; }
        internal static int PoolCount { get { return pool.Count; } }
        // the pooled staging textures' bytes (GPU; each holds the same again as its CPU copy). S0Probe rows (split check rev 2 R3)
        internal static long PoolBytes { get { return poolBytes; } }

        private static Staging Acquire(TextureDimension dim, TextureFormat f, int w, int h, int n, int texelBytes)
        {
            for (int i = pool.Count - 1; i >= 0; i--)
            {
                Staging p = pool[i];
                if (p.Tex == null)
                {
                    poolBytes -= p.Bytes;
                    pool.RemoveAt(i);
                    continue;
                }
                if (p.Dim != dim || p.Format != f || p.W != w || p.H != h || p.N != n) continue;
                pool.RemoveAt(i);
                poolBytes -= p.Bytes;
                StagingReused++;
                return p;
            }
            Texture t;
            if (dim == TextureDimension.Tex3D) t = new Texture3D(w, h, n, f, false);
            else if (dim == TextureDimension.Tex2DArray) t = new Texture2DArray(w, h, n, f, false, true);
            else t = new Texture2D(w, h, f, false, true);
            t.name = "ReDefinition staging";
            t.hideFlags = HideFlags.HideAndDontSave;
            StagingMade++;
            return new Staging { Tex = t, Dim = dim, Format = f, W = w, H = h, N = n, Bytes = (long)w * h * n * texelBytes };
        }

        private static void Return(Staging s)
        {
            if (s.Tex == null) return;
            if (s.Bytes > PoolItemMaxBytes)
            {
                UnityEngine.Object.DestroyImmediate(s.Tex);
                return;
            }
            pool.Add(s);
            poolBytes += s.Bytes;
            while (pool.Count > 0 && (poolBytes > PoolMaxBytes || pool.Count > PoolMaxItems))
            {
                Staging old = pool[0];
                pool.RemoveAt(0);
                poolBytes -= old.Bytes;
                if (old.Tex != null) UnityEngine.Object.DestroyImmediate(old.Tex);
            }
        }

        // releases the pool (the host's off, failure and shutdown)
        internal static void ReleaseStaging()
        {
            foreach (Staging p in pool)
                if (p.Tex != null) UnityEngine.Object.Destroy(p.Tex);
            pool.Clear();
            poolBytes = 0;
        }

        // Copies pieces [first, first + count) of plan (StagedUpload.Plan of dst's size) from levels (cpt array elements per texel) into dst
        // through staging textures of format f (the target's format), one per merged op. The op's staging textures are distinct within the
        // call (no texture written twice before its copy) and go back to the pool at its end, also when a copy throws (split check F4).
        internal static void Upload<T>(IList<StagedUpload.Piece> plan, int first, int count, T[][] levels, int cpt, TextureFormat f, int texelBytes, Texture dst) where T : struct
        {
            if (dst == null) throw new InvalidOperationException("the staged target was not created");
            TextureDimension dim = dst.dimension;
            var used = new List<Staging>(2);
            try
            {
                foreach (StagedUpload.Piece op in StagedUpload.Ops(plan, first, count))
                {
                    int w = op.Width, rh = op.Rows, n = op.Elements, start = checked((int)(op.Start * cpt));
                    T[] data = levels[op.Level];
                    Staging st = Acquire(dim, f, w, rh, n, texelBytes);
                    used.Add(st);
                    if (dim == TextureDimension.Tex3D)
                    {
                        var t = (Texture3D)st.Tex;
                        t.SetPixelData(data, 0, start);
                        t.Apply(false, false);
                    }
                    else if (dim == TextureDimension.Tex2DArray)
                    {
                        var t = (Texture2DArray)st.Tex;
                        int slice = checked(w * op.Height * cpt);
                        for (int j = 0; j < n; j++) t.SetPixelData(data, 0, j, start + j * slice);
                        t.Apply(false, false);
                    }
                    else
                    {
                        var t = (Texture2D)st.Tex;
                        t.SetPixelData(data, 0, start);
                        t.Apply(false, false);
                    }
                    for (int j = 0; j < n; j++) Graphics.CopyTexture(st.Tex, j, 0, 0, 0, w, rh, dst, op.Element + j, op.Level, 0, op.Y);
                }
            }
            finally
            {
                foreach (Staging st in used) Return(st);
            }
        }

        // A texture as staged steps: name_target (the render texture, mb its bytes), name_upload (the pieces, a divisible step), then got(the
        // texture) in the step `name`; or, where CanStage says no, staged is false or ForceOneStep is set, one step `name` that makes the old
        // texture (fallback) and hands it to got. keep: the owner's list the texture goes into. cache (may be null): L1's session-cache slot
        // (a hit skips the target and the pieces; a texture made here goes into the cache at its bind step and out of keep).
        internal static void Stage<T>(StagedStart s, string name, bool staged, TextureDimension dim, int w, int h, int d, int levels, TextureFormat f,
            FilterMode filter, TextureWrapMode wrap, T[][] data, int cpt, int texelBytes, double mb, Func<Texture> fallback, Action<Texture> got,
            List<UnityEngine.Object> keep, string label, CacheUse cache = null) where T : struct
        {
            if (!(staged && !ForceOneStep && CanStage(dim, f)))
            {
                s.Add(name, () =>
                {
                    Texture t = fallback();
                    if (keep != null) keep.Add(t);
                    got(t);
                }, mb);
                return;
            }
            List<StagedUpload.Piece> plan = StagedUpload.Plan(w, h, d, dim == TextureDimension.Tex3D, levels, texelBytes);
            Texture target = null;
            bool oneStep = false, reused = false;
            long key = 0;
            s.Add(name + "_target", () =>
            {
                if (cache != null)
                {
                    key = cache.Key();
                    Texture hit = BindTextureCache.Get(cache.Slot, key);
                    if (hit != null)
                    {
                        target = hit;
                        reused = true;
                        return;
                    }
                }
                RenderTexture rt = Target(label, dim, w, h, d, levels, f, filter, wrap);
                if (rt == null || rt.mipmapCount != levels || rt.width != w || rt.height != h || (dim != TextureDimension.Tex2D && rt.volumeDepth != d))
                {
                    // the platform made another shape (e.g. no mips on a 3D target) or none (split check F4): the one-step texture instead,
                    // the pieces are skipped
                    Debug.LogWarning("[ReDefinition] staged " + label + ": " + (rt == null ? "the render texture could not be created"
                                         : "the render texture has " + rt.mipmapCount + " of " + levels + " levels") + "; the one-step upload instead");
                    if (rt != null) UnityEngine.Object.Destroy(rt);
                    Texture t = fallback();
                    if (keep != null) keep.Add(t);
                    target = t;
                    oneStep = true;
                    return;
                }
                if (keep != null) keep.Add(rt);
                target = rt;
            }, mb);
            s.AddUnits(name + "_upload", plan.Count, StagedUpload.UnitMb, (a, c) => Upload(plan, a, c, data, cpt, f, texelBytes, target), () => oneStep || reused);
            s.Add(name, () =>
            {
                if (cache != null && !oneStep)
                {
                    if (!reused)
                    {
                        if (keep != null) keep.Remove(target);
                        BindTextureCache.Put(cache.Slot, key, target);
                    }
                    if (cache.Shared != null) cache.Shared.Add(target);
                }
                Action<Staged> witness = Witness;
                if (witness != null && !oneStep && !reused)
                    witness(new Staged
                    {
                        Label = label, Texture = target, OneStep = fallback, Dim = dim, Width = w, Height = h, Depth = d, Levels = levels,
                        TexelBytes = texelBytes, Format = f,
                    });
                got(target);
            });
        }
    }
}
