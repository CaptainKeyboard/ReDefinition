using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.TimeBase;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // GF-BUGS-4 SPLIT CHECK F2 - THE STAGED TEXTURES' GPU BIT IDENTITY: the game host's renderer binds the stub field through the staged path
    // (StagedTextures: GPU-only render textures filled by CopyTexture from staging textures, 64 KiB pieces); StagedTextures.Witness hands
    // over every texture the staged path made (STBN, footprint field, modulation, billow volume, weather map, ceiling cells; with
    // -terrainDir also the terrain chain through FieldChainBinding.StageTerrain) together with the maker of the old one-step texture. Per
    // texture and mip level both are read back slice by slice (AsyncGPUReadback, the target's own format) and compared byte for byte.
    // Rows per texture <t> (its label, lower case, '_' for spaces) and level <k>:
    //   sr.<t>.l<k>.differ_bytes  (gate: 0)      the bytes that differ between the staged texture and the one-step texture
    //   sr.<t>.l<k>.bytes                         the level's bytes compared (all slices)
    //   sr.<t>.format_same / sr.<t>.levels_same   graphics format (the billow sRGB question) and mip count equal
    //   sr.<t>.readback_ok                        every readback of both textures came back without error
    //   sr.textures               (gate: >= 6, >= 7 with the terrain chain) the staged textures seen
    //   sr.start_frames / sr.staging_made / sr.staging_reused   the Unity frames of the starts and the staging pool's use
    // The starts run as in the game (split check rev 2 R1): BindSteps / StageTerrain on a StagedStart, one piece per RunFrame(0), 8 per frame.
    // Table staged-readback.txt: one row per texture and level (size, bytes, differing bytes, the first differing byte).
    // -mode scene -scene staged-readback -atmoBundle <atmospheres.shaders> -tablesDir <folder> [-terrainDir <folder>]
    [WeatherScene("staged-readback")]
    public sealed class StagedReadbackScene : WeatherSceneBase
    {
        // [CLAUDE] the pieces (RunFrame(0) calls, one 64 KiB piece or one whole step each) per Unity frame: several, so pooled staging
        // textures are reused inside a frame, and few enough that the start spans many frames (reuse across frames too)
        private const int PiecesPerFrame = 8;

        public override IEnumerator Run()
        {
            string bundle = WeatherPass.Argument("-atmoBundle");
            if (string.IsNullOrEmpty(bundle) || !File.Exists(bundle))
            {
                Sink.Flag("sr.bundle_given", false);
                yield break;
            }
            AtmosphereShaders.Reset(bundle);
            string error;
            FieldHostRenderer renderer = FieldHostRenderer.Create(out error);
            Sink.Flag("sr.renderer_created", renderer != null);
            if (renderer == null)
            {
                Debug.Log("WEATHERPLAYER staged-readback: " + error);
                yield break;
            }
            var seen = new List<StagedTextures.Staged>();
            var keep = new List<UnityEngine.Object>();
            StagedTextures.ForceOneStep = false;
            StagedTextures.Witness = seen.Add;
            bool rasterLoaded = false;
            int frames = 0;
            try
            {
                FieldBuildInputs inputs = P09Player.HomeInputs();
                FieldBuild build = inputs.Build(WeatherPass.Argument("-tablesDir") ?? Path.Combine(Output, "field-tables"));
                Sink.Info("sr.field_build_s", build.Seconds);
                // split check rev 2 R1: the game's piece path, not RunAll's whole-level copies - the host's start (BindSteps) run one piece per
                // RunFrame(0) (h 0.13: row copies at dstY > 0, several copies per level, partial slice stacks), PiecesPerFrame of them per Unity
                // frame, so pooled staging textures are written again after a queued CopyTexture within and across frames (the L3 hazard)
                var s = new StagedStart { Costs = new UploadCostModel() };
                renderer.BindSteps(s, build.Field, build.Place(), build.Noise, build.Ceiling);
                while (!s.Done)
                {
                    for (int i = 0; i < PiecesPerFrame && !s.Done; i++) s.RunFrame(0.0, null);
                    frames++;
                    yield return null;
                }
                ScaleSheet sheet = ScaleSheet.ForHomeBody(S0FieldQueryCostScene.HomeRadiusM, S0FieldQueryCostScene.HomeSiderealDayS, true, true,
                    S0FieldQueryCostScene.HomeSurfacePressureKpa, ScaleSheet.ProductVariant);
                TerrainRaster raster = P20SceneCommon.Raster(sheet);
                rasterLoaded = raster != null && raster.Heights != null && raster.HEff != null;
                Sink.Info("sr.raster_loaded", rasterLoaded ? 1 : 0);
                if (rasterLoaded)
                {
                    FieldTerrainChain g = FieldTerrainChain.FromRasters(L0Cube.N, raster.Heights, raster.HEff, raster.Ocean);
                    var t = new StagedStart { Costs = new UploadCostModel() };
                    FieldChainBinding.StageTerrain(g, t, keep, x => { });
                    while (!t.Done)
                    {
                        for (int i = 0; i < PiecesPerFrame && !t.Done; i++) t.RunFrame(0.0, null);
                        frames++;
                        yield return null;
                    }
                }
            }
            finally
            {
                StagedTextures.Witness = null;
            }
            Sink.Info("sr.start_frames", frames);
            Sink.Info("sr.staging_made", StagedTextures.StagingMade);
            Sink.Info("sr.staging_reused", StagedTextures.StagingReused);
            // split check rev 2 R6: the scene cannot pass checking nothing (CanStage false or no witness: no differ rows)
            Sink.AtLeast("sr.textures", seen.Count, rasterLoaded ? 7 : 6);
            var table = new List<string> { "texture | level | size | bytes | differing bytes | first differing byte" };
            foreach (StagedTextures.Staged w in seen)
            {
                string tag = "sr." + w.Label.ToLowerInvariant().Replace(' ', '_');
                Texture old = w.OneStep();
                keep.Add(old);
                Sink.Flag(tag + ".format_same", old.graphicsFormat == w.Texture.graphicsFormat);
                Sink.Flag(tag + ".levels_same", old.mipmapCount >= w.Levels && w.Texture.mipmapCount == w.Levels);
                Debug.Log("WEATHERPLAYER staged-readback: " + w.Label + " staged " + w.Texture.graphicsFormat + " / one-step " + old.graphicsFormat);
                bool ok = true;
                for (int k = 0; k < w.Levels; k++)
                {
                    int lw = StagedUpload.Side(w.Width, k), lh = StagedUpload.Side(w.Height, k);
                    int ld = w.Dim == TextureDimension.Tex3D ? StagedUpload.Side(w.Depth, k) : w.Dim == TextureDimension.Tex2DArray ? w.Depth : 1;
                    long bytes = 0, differ = 0, first = -1;
                    for (int z = 0; z < ld; z++)
                    {
                        AsyncGPUReadbackRequest ra = AsyncGPUReadback.Request(w.Texture, k, 0, lw, 0, lh, z, 1, w.Format);
                        AsyncGPUReadbackRequest rb = AsyncGPUReadback.Request(old, k, 0, lw, 0, lh, z, 1, w.Format);
                        while (!ra.done || !rb.done) yield return null;
                        if (ra.hasError || rb.hasError)
                        {
                            ok = false;
                            continue;
                        }
                        NativeArray<byte> a = ra.GetData<byte>(), b = rb.GetData<byte>();
                        if (a.Length != b.Length) ok = false;
                        int n = Math.Min(a.Length, b.Length);
                        for (int i = 0; i < n; i++)
                            if (a[i] != b[i])
                            {
                                if (first < 0) first = bytes + i;
                                differ++;
                            }
                        bytes += n;
                    }
                    string lt = tag + ".l" + k.ToString(CultureInfo.InvariantCulture);
                    Sink.Info(lt + ".bytes", bytes);
                    Sink.AtMost(lt + ".differ_bytes", differ, 0.0);
                    table.Add(w.Label + " | " + k + " | " + lw + "x" + lh + "x" + ld + " | " + bytes + " | " + differ + " | " + (first < 0 ? "-" : first.ToString(CultureInfo.InvariantCulture)));
                }
                Sink.Flag(tag + ".readback_ok", ok);
            }
            File.WriteAllText(Path.Combine(Output, "staged-readback.txt"), string.Join(Environment.NewLine, table.ToArray()) + Environment.NewLine);
            foreach (UnityEngine.Object o in keep)
                if (o != null) UnityEngine.Object.Destroy(o);
            renderer.Dispose();
        }
    }
}
