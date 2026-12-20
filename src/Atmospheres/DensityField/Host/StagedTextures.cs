using System;
using System.Collections.Generic;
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
    internal static class StagedTextures
    {
        // the graphics format of a linear texture of that format (Texture2D / Texture2DArray with linear true, Texture3D: Unity's
        // Texture3D(TextureFormat) constructor takes GetGraphicsFormat(format, false), read from UnityEngine.CoreModule's IL)
        internal static GraphicsFormat FormatOf(TextureFormat f) { return GraphicsFormatUtility.GetGraphicsFormat(f, false); }

        internal static bool CanStage(TextureDimension dim, TextureFormat f)
        {
            CopyTextureSupport need = CopyTextureSupport.Basic | CopyTextureSupport.TextureToRT;
            if (dim == TextureDimension.Tex3D) need |= CopyTextureSupport.Copy3D;
            if ((SystemInfo.copyTextureSupport & need) != need) return false;
            GraphicsFormat g = FormatOf(f);
            return g != GraphicsFormat.None && SystemInfo.IsFormatSupported(g, FormatUsage.Render) && SystemInfo.IsFormatSupported(g, FormatUsage.Sample);
        }

        // the target: w x h (x d slices or layers), `levels` mip levels, not written yet
        internal static RenderTexture Target(string name, TextureDimension dim, int w, int h, int d, int levels, TextureFormat f, FilterMode filter, TextureWrapMode wrap)
        {
            var desc = new RenderTextureDescriptor(w, h, FormatOf(f), 0, levels)
            {
                dimension = dim, volumeDepth = dim == TextureDimension.Tex2D ? 1 : d, msaaSamples = 1, useMipMap = levels > 1, autoGenerateMips = false,
            };
            var rt = new RenderTexture(desc) { name = name, filterMode = filter, wrapMode = wrap };
            rt.Create();
            return rt;
        }

        // Copies pieces [first, first + count) of plan (StagedUpload.Plan of dst's size) from levels (cpt array elements per texel) into dst
        // through staging textures of format f (the target's format), one per merged op.
        internal static void Upload<T>(IList<StagedUpload.Piece> plan, int first, int count, T[][] levels, int cpt, TextureFormat f, Texture dst) where T : struct
        {
            if (dst == null) throw new InvalidOperationException("the staged target was not created");
            TextureDimension dim = dst.dimension;
            foreach (StagedUpload.Piece op in StagedUpload.Ops(plan, first, count))
            {
                int w = op.Width, rh = op.Rows, n = op.Elements, start = checked((int)(op.Start * cpt));
                T[] data = levels[op.Level];
                Texture st;
                if (dim == TextureDimension.Tex3D)
                {
                    var t = new Texture3D(w, rh, n, f, false);
                    t.SetPixelData(data, 0, start);
                    t.Apply(false, true);
                    st = t;
                }
                else if (dim == TextureDimension.Tex2DArray)
                {
                    var t = new Texture2DArray(w, rh, n, f, false, true);
                    int slice = checked(w * op.Height * cpt);
                    for (int j = 0; j < n; j++) t.SetPixelData(data, 0, j, start + j * slice);
                    t.Apply(false, true);
                    st = t;
                }
                else
                {
                    var t = new Texture2D(w, rh, f, false, true);
                    t.SetPixelData(data, 0, start);
                    t.Apply(false, true);
                    st = t;
                }
                for (int j = 0; j < n; j++) Graphics.CopyTexture(st, j, 0, 0, 0, w, rh, dst, op.Element + j, op.Level, 0, op.Y);
                UnityEngine.Object.Destroy(st);
            }
        }

        // A texture as staged steps: name_target (the render texture, mb its bytes), name_upload (the pieces, a divisible step), then got(the
        // texture) in the step `name`; or, where CanStage says no or staged is false, one step `name` that makes the old texture (fallback)
        // and hands it to got. keep: the owner's list the texture goes into.
        internal static void Stage<T>(StagedStart s, string name, bool staged, TextureDimension dim, int w, int h, int d, int levels, TextureFormat f,
            FilterMode filter, TextureWrapMode wrap, T[][] data, int cpt, int texelBytes, double mb, Func<Texture> fallback, Action<Texture> got,
            List<UnityEngine.Object> keep, string label) where T : struct
        {
            if (!(staged && CanStage(dim, f)))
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
            bool oneStep = false;
            s.Add(name + "_target", () =>
            {
                RenderTexture rt = Target(label, dim, w, h, d, levels, f, filter, wrap);
                if (rt.mipmapCount != levels || rt.width != w || rt.height != h || (dim != TextureDimension.Tex2D && rt.volumeDepth != d))
                {
                    // the platform made another shape (e.g. no mips on a 3D target): the one-step texture instead, the pieces are skipped
                    Debug.LogWarning("[ReDefinition] staged " + label + ": the render texture has " + rt.mipmapCount + " of " + levels
                                     + " levels; the one-step upload instead");
                    UnityEngine.Object.Destroy(rt);
                    Texture t = fallback();
                    if (keep != null) keep.Add(t);
                    target = t;
                    oneStep = true;
                    return;
                }
                if (keep != null) keep.Add(rt);
                target = rt;
            }, mb);
            s.AddUnits(name + "_upload", plan.Count, StagedUpload.UnitMb, (a, c) =>
            {
                if (!oneStep) Upload(plan, a, c, data, cpt, f, target);
            });
            s.Add(name, () => got(target));
        }
    }
}
