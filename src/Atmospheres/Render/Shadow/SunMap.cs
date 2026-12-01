using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres
{
    // ITEM 4, STEP 2 (konzepte/4.md section 3): the sun transmittance clipmap on the GPU. Levels 0..Levels-1 of SunMapMath.N^2 texels (39 m x 2^k), three
    // Texture2DArrays (the layers' transmittances, the centroids of their optical depth, the spreads; one slice a level), filled by the cloud shadow
    // shader's pass 6 with the shadow's own extinction. The plane is anchored in the BODY's frame (SunMapMath.Anchor) and anchored anew when the sun has
    // turned past SunMapMath.MaxTurnRad or the body changed (a cut). SunMapSchedule picks the regions a frame fills within the texel budget.
    // Step 3 (12-01): the ground's shadow (pass 1) reads it by default (shadow.sunMapRead); the sea, the disc and the light pass's taps follow. The fill
    // runs whenever the read is on, or alone on shadow.sunMap 1.
    internal sealed class SunMap
    {
        internal const string TuneKey = "shadow.sunMap";
        internal const int PassFill = CloudShadowRenderer.PassSunMapFill;
        internal const int Levels = 7;
        // texels a frame (128 rows of a level; the strips of a moving focus come on top)
        internal const int BudgetTexels = 1 << 17;

        internal static readonly int IdT = Shader.PropertyToID("_SunMapT"), IdC = Shader.PropertyToID("_SunMapC"), IdS = Shader.PropertyToID("_SunMapS"),
            IdP0 = Shader.PropertyToID("_SmP0"), IdE1 = Shader.PropertyToID("_SmE1"), IdE2 = Shader.PropertyToID("_SmE2"),
            IdLevel = Shader.PropertyToID("_SmLevel"), IdRegion = Shader.PropertyToID("_SmRegion"),
            IdN0 = Shader.PropertyToID("_SmN0"), IdFocus = Shader.PropertyToID("_SunMapFocus"), IdValid = Shader.PropertyToID("_SunMapValid"),
            IdLevels = Shader.PropertyToID("_SunMapLevels"), IdPixAngle = Shader.PropertyToID("_SunMapPixAngle"), IdRead = Shader.PropertyToID("_SunMapRead");
        // Step 3: 1 reads the ground's shadow from the map (pass 1) instead of marching it; implies the fill. 2: A3a's dev view (both, the ground
        // darkened by 4 x their difference; 0.5 grey where no level holds the point).
        internal const string TuneReadKey = "shadow.sunMapRead";
        // The read is the default since 12-01 (PRUEFPROTOKOLL 482: the map agrees with the march but for thin edge outlines, and saves about 1 ms under
        // deep clouds); 0 marches the ground's shadow as before (the probe's variant sunmarch).
        internal const float ReadDefault = 1f;
        private readonly Vector4[] focusArray = new Vector4[8];

        private RenderTexture texT, texC, texS;
        private readonly SunMapSchedule schedule = new SunMapSchedule(Levels);
        private SunMapMath.Anchor anchor;
        private int anchorBody = -1;
        private readonly CommandBuffer buffer = new CommandBuffer { name = "ReDefinition sun map (fill)" };
        private readonly RenderTargetIdentifier[] targets = new RenderTargetIdentifier[3];
        private double lastUt = double.NaN, skyNow, lastFocusU, lastFocusV;
        private int lastFrame = -1;

        // The fastest cloud speed the refill allows for (m/s): the layers' drift is not read yet (step 2 open point), 30 m/s covers the jet-level layers.
        internal double VMaxMs = 30.0;
        // The last frame's numbers for the log and the probe.
        internal int LastTexels, LastRegions;
        internal string Problem { get; private set; }

        internal SunMapSchedule Schedule { get { return schedule; } }
        internal RenderTexture TextureT { get { return texT; } }

        private bool Ensure()
        {
            if (texT != null && texT.IsCreated()) return true;
            Release();
            try
            {
                texT = Make("T"); texC = Make("C"); texS = Make("S");
                schedule.Cut();
                return true;
            }
            catch (Exception e)
            {
                Problem = "the sun map's textures: " + e.Message;
                Release();
                return false;
            }
        }

        private static RenderTexture Make(string what)
        {
            var rt = new RenderTexture(SunMapMath.N, SunMapMath.N, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = "ReDefinition sun map " + what,
                dimension = TextureDimension.Tex2DArray,
                volumeDepth = Levels,
                useMipMap = false,
                autoGenerateMips = false,
                // the ring buffer: a bilinear read across the ring's seam takes its neighbour on the other side, which is the world's neighbour
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear
            };
            rt.Create();
            return rt;
        }

        internal void Release()
        {
            if (texT != null) { texT.Release(); UnityEngine.Object.Destroy(texT); texT = null; }
            if (texC != null) { texC.Release(); UnityEngine.Object.Destroy(texC); texC = null; }
            if (texS != null) { texS.Release(); UnityEngine.Object.Destroy(texS); texS = null; }
        }

        internal void Dispose()
        {
            Release();
            buffer.Release();
        }

        // The read's switch and the camera's pixel angle (rad; the footprint of a ground point is its distance times this), set before each scene camera.
        internal static void SetRead(float mode, float pixelAngle)
        {
            Shader.SetGlobalFloat(IdRead, mode);
            Shader.SetGlobalFloat(IdPixAngle, pixelAngle);
        }

        // The read's globals for a frame's space (the scene's before its cameras, the disc's before the scaled camera): the anchored plane turned from the
        // body's frame into that space (metres, relative to the planet's centre), each level's focus, the readable levels, the arrays. False where the map
        // holds nothing yet (no anchor, no textures): the caller then switches the read off for that camera.
        internal bool SetReadGlobals(CloudShadowFrame f)
        {
            if (anchor == null || texT == null) return false;
            Matrix4x4 toWorld = f.WorldToMap.transpose;
            Shader.SetGlobalTexture(IdT, texT);
            Shader.SetGlobalTexture(IdC, texC);
            Shader.SetGlobalTexture(IdS, texS);
            Shader.SetGlobalVector(IdN0, toWorld.MultiplyVector(new Vector3((float)anchor.N0[0], (float)anchor.N0[1], (float)anchor.N0[2])));
            Shader.SetGlobalVector(IdP0, toWorld.MultiplyVector(new Vector3((float)anchor.P0[0], (float)anchor.P0[1], (float)anchor.P0[2])));
            Shader.SetGlobalVector(IdE1, toWorld.MultiplyVector(new Vector3((float)anchor.U[0], (float)anchor.U[1], (float)anchor.U[2])));
            Shader.SetGlobalVector(IdE2, toWorld.MultiplyVector(new Vector3((float)anchor.V[0], (float)anchor.V[1], (float)anchor.V[2])));
            for (int k = 0; k < focusArray.Length; k++) focusArray[k] = new Vector4((float)lastFocusU, (float)lastFocusV, 0f, 0f);
            Shader.SetGlobalVectorArray(IdFocus, focusArray);
            Shader.SetGlobalFloat(IdValid, schedule.ValidBits());
            Shader.SetGlobalFloat(IdLevels, Levels);
            return true;
        }

        // Every level invalid (a load, a vessel switch, a jump of the clock): the map fills again, coarse to fine.
        internal void Cut() { schedule.Cut(); }

        // Fills this frame's regions (once a frame, whatever the number of scene cameras), with the material the shadow renderer has just applied
        // (Apply(frame): the layers, the maps, the noise and the sun are on it). focusWorld: the view's focus on the ground, in the frame's space.
        internal void Fill(Material material, CloudShadowFrame f, int bodyIndex, Vector3 focusWorld, double ut, double warp)
        {
            if (material == null || Time.frameCount == lastFrame) return;
            lastFrame = Time.frameCount;
            if (!Ensure()) return;
            // the sky clock (SkyClock's rule): game seconds at 1x, capped at 60 a real second under warp; a jump of the clock is a cut
            double dUt = double.IsNaN(lastUt) ? 0.0 : ut - lastUt;
            lastUt = ut;
            if (dUt < 0.0 || dUt > 600.0) { schedule.Cut(); dUt = 0.0; }
            double dS = dUt * Math.Min(1.0, 60.0 / Math.Max(1.0, warp));
            skyNow += dS;

            Matrix4x4 toMap = f.WorldToMap, toWorld = f.WorldToMap.transpose;
            double mpu = f.MetresPerUnit;
            Vector3 sunMapF = toMap.MultiplyVector(f.TowardsSun).normalized;
            double[] sun = { sunMapF.x, sunMapF.y, sunMapF.z };
            Vector3 focusMapF = toMap.MultiplyVector((focusWorld - f.PlanetCenter) * (float)mpu);
            double[] focus = { focusMapF.x, focusMapF.y, focusMapF.z };
            if (anchor == null || bodyIndex != anchorBody || anchor.TurnRad(sun) > SunMapMath.MaxTurnRad)
            {
                anchor = new SunMapMath.Anchor(focus, sun);
                anchorBody = bodyIndex;
                schedule.Cut();
            }
            double fu, fv, fd;
            anchor.Project(focus, sun, out fu, out fv, out fd);
            lastFocusU = fu; lastFocusV = fv;
            // the read's globals in the scene's frame (step 3; the readable levels as they stand before this frame's fill: a band filled now is read next frame)
            SetReadGlobals(f);
            List<SunMapSchedule.Region> regions = schedule.Plan(fu, fv, skyNow, dS, VMaxMs, BudgetTexels);
            LastRegions = regions.Count;
            LastTexels = 0;
            if (regions.Count == 0) return;

            buffer.Clear();
            Vector3 p0 = toWorld.MultiplyVector(new Vector3((float)anchor.P0[0], (float)anchor.P0[1], (float)anchor.P0[2]));
            Vector3 e1 = toWorld.MultiplyVector(new Vector3((float)anchor.U[0], (float)anchor.U[1], (float)anchor.U[2]));
            Vector3 e2 = toWorld.MultiplyVector(new Vector3((float)anchor.V[0], (float)anchor.V[1], (float)anchor.V[2]));
            buffer.SetGlobalVector(IdP0, p0);
            buffer.SetGlobalVector(IdE1, e1);
            buffer.SetGlobalVector(IdE2, e2);
            int boundLevel = -1;
            foreach (SunMapSchedule.Region r in regions)
            {
                if (r.Level != boundLevel)
                {
                    targets[0] = new RenderTargetIdentifier(texT, 0, CubemapFace.Unknown, r.Level);
                    targets[1] = new RenderTargetIdentifier(texC, 0, CubemapFace.Unknown, r.Level);
                    targets[2] = new RenderTargetIdentifier(texS, 0, CubemapFace.Unknown, r.Level);
                    // (the slice must be the overload's argument: an MRT array of identifiers with their own slices bound slice 0 for every level, the
                    // dump of 12-01 showed level 0 as a patchwork of all levels' bands, K-T2-20261201-053814)
                    buffer.SetRenderTarget(targets, targets[0], 0, CubemapFace.Unknown, r.Level);
                    double t = SunMapMath.LevelTexelM(r.Level);
                    buffer.SetGlobalVector(IdLevel, new Vector4((float)t, (float)(Math.Floor(fu / t) - SunMapMath.N / 2),
                        (float)(Math.Floor(fv / t) - SunMapMath.N / 2), SunMapMath.N));
                    boundLevel = r.Level;
                }
                buffer.SetGlobalVector(IdRegion, new Vector4(r.X, r.Y, r.W, r.H));
                buffer.DrawProcedural(Matrix4x4.identity, material, PassFill, MeshTopology.Triangles, 6);
                LastTexels += r.Texels;
            }
            Graphics.ExecuteCommandBuffer(buffer);
        }

        // The dev view: level k's slices read back and written beside the probe's pictures: a PNG of the layers' product (grey, 1 white) and a raw file of
        // the three slices of level 0 (N x N x 4 half floats each, T then C then S; little-endian float16, .raw16).
        internal void Dump(int level, string pathNoExt, Action<string> log)
        {
            if (texT == null || level < 0 || level >= Levels) return;
            var got = new float[3][];
            int pending = 3;
            RenderTexture[] src = { texT, texC, texS };
            for (int i = 0; i < 3; i++)
            {
                int which = i;
                AsyncGPUReadback.Request(src[i], 0, 0, SunMapMath.N, 0, SunMapMath.N, level, 1, TextureFormat.RGBAFloat, req =>
                {
                    if (req.hasError) { log("sun map dump: level " + level + " slice " + which + " read back with an error"); return; }
                    got[which] = req.GetData<float>().ToArray();
                    if (--pending > 0) return;
                    Write(level, pathNoExt, got, log);
                });
            }
        }

        private void Write(int level, string pathNoExt, float[][] got, Action<string> log)
        {
            int n = SunMapMath.N;
            var tex = new Texture2D(n, n, TextureFormat.RGB24, false);
            var px = new Color32[n * n];
            double minT = 1.0, sumT = 0.0; int nan = 0;
            // the picture in the world's order (the ring unrolled from the level's lowest global texel, the focus in the middle; u to the right, v up)
            double t = SunMapMath.LevelTexelM(level);
            long baseU = (long)Math.Floor(lastFocusU / t) - n / 2, baseV = (long)Math.Floor(lastFocusV / t) - n / 2;
            int ru = (int)(((baseU % n) + n) % n), rv = (int)(((baseV % n) + n) % n);
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    int i = ((y + rv) % n) * n + (x + ru) % n;
                    float prod = 1f;
                    for (int c = 0; c < 4; c++) prod *= got[0][4 * i + c];
                    if (float.IsNaN(prod)) { nan++; prod = 0f; }
                    minT = Math.Min(minT, prod); sumT += prod;
                    byte b = (byte)Mathf.Clamp(Mathf.RoundToInt(prod * 255f), 0, 255);
                    px[y * n + x] = new Color32(b, b, b, 255);
                }
            tex.SetPixels32(px);
            tex.Apply(false);
            File.WriteAllBytes(pathNoExt + ".png", tex.EncodeToPNG());
            UnityEngine.Object.Destroy(tex);
            // the raw slices only for level 0 (A1 is judged there), as half floats: 24 MB a dump instead of 48 for every level
            if (level == 0)
                using (var w = new BinaryWriter(File.Create(pathNoExt + ".raw16")))
                    for (int s = 0; s < 3; s++) foreach (float v in got[s]) w.Write(Mathf.FloatToHalf(v));
            log("sun map dump: level " + level + " (" + t.ToString("0") + " m texels), valid " + schedule.Valid(level) + ", the ring's offset " + ru + ", " + rv + " (the raw file in ring order), the layers' product: mean "
                + (sumT / (n * n)).ToString("0.000") + ", min " + minT.ToString("0.000") + ", NaN texels " + nan + " -> " + pathNoExt + ".png");
        }
    }
}
