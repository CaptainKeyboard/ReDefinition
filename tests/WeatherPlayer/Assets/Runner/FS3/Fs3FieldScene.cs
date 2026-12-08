using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer.Fs3
{
    // FS3 REPRODUCTION (frozen 2026-12-05 after FS4 changed the shared field shader and the field's numbers): this scene is FS3's scene as
    // run (run 2, player build 19:28, run 19:31-19:48), recovered from the session's edit history; changed: the namespace
    // (ReDefinition.WeatherPlayer.Fs3, so DensityFieldSlice / FieldType / CoverTable / HeapRecipe / FieldWeatherMap resolve to the FROZEN FS3
    // COPIES in Runner/FS3/), the class name (Fs3FieldScene; Runner/FS3FieldScene.cs is now the fs4-field scene) and the compute resource
    // (ReDefinitionFS3FieldMarch, the frozen FS3 shader in FS3Resources/Resources/). The shared march (CloudMarchCore / CloudMarchLoop:
    // FS4's overlap macro, grazing gain and step split default to FS3's behaviour), the composite, the tiles, the poses (FS4 only added
    // names) and the stand-in light constants are the current shared files.
    //
    // S0 FS3 FIELD SHAPE, RAY RATE AND STEP COST (S0-PLAN FS3; FS2-CHECK.md; TVC-TECHNIQUES.md; DECISIONS D-FIELD-1: ONE 3D density field).
    // NATIVE 1920 x 1080 off-screen targets (window 1280 x 720). Product shaders: CloudDensityField.cginc + ReDefinitionAtmospheresFieldMarch
    // .compute on P05's shared loop and composite; CPU side src/Atmospheres/DensityField. Weather input: the FS1 STUB map with the FS3
    // mesoscale organisation ("stub"); light: STAND-IN.
    // Order: field build (W-h) -> staged parity -> 11 views (FieldSlicePoses.Fs2Names) -> the W-v field at low_above and flight_3km.
    // Per view: GUARD (drain; pilot with the overhead subtracted; > PilotSkipS raw skips; > TimedMaxS corrected not timed; strips <= H / 8
    // rows, a strip > StripAbortS aborts) -> VALUES (base, slice 0; PNG single) -> REFERENCE N_max 2048 (ReferenceViews) -> mean16 + std16
    // PNGs -> COVER at orbit_nadir (GPU mean alpha against the CPU fine sub-pixel reference and the map, per region) -> GHOST TESTS
    // (TemporalViews: static 3 x 3 floor, moving with the blur fit / ghost pixels by edge side, decay after emptying, point-sampled integer
    // control) -> TIMED cells (30 + 300 frames; per pass: merged distance, march, accumulate, depth write, composite + MV).
    // -mode scene -scene fs3-field. Output lines fs3.*. Pass bars: the constants below, written before the run.
    [WeatherScene("fs3-field")]
    public sealed class Fs3FieldScene : WeatherSceneBase
    {
        private const int W = 1920, H = 1080, DisplayH = 1080;
        private const int Warm = 30, Timed = 300, MeanSlices = 16, ProbePoints = 4096, MaxRows = H / 8;
        // TimedMaxS 0.4 s (was 0.25): the phase 2 run's pilot predicted 0.26-0.33 s for base cells whose timed frames were 35-48 ms, so 0.25 s
        // skipped six base cells; 0.4 s keeps 5 x margin to the 2 s TDR limit.
        private const double PilotSkipS = 4.0, StripAbortS = 0.6, TimedMaxS = 0.4;
        private const float Near00 = 0.21f, Far00 = 750000f, NearScaled = 0.2f, FarScaled = 1e9f;
        private const float CoveredAlpha = 0.01f;
        private const float ReferenceNMax = 2048f;
        // 3 x 3 reconstruction (S0-PLAN FS3 (2)): cell 3, a new-sample weight, and the slot order (Claude's: consecutive slots far apart;
        // not TVC's sequence).
        private const int Cell = 3;
        private const float NewWeight = 0.25f;
        private static readonly int[] SlotOrder = { 0, 4, 8, 1, 5, 6, 2, 3, 7 };
        // Stand-in light and background values (Claude; look values).
        private static readonly Vector4 SunColour = new Vector4(Mathf.PI * 1.0f, Mathf.PI * 0.97f, Mathf.PI * 0.92f, 1f);
        private static readonly Vector4 Ambient = new Vector4(0.25f, 0.30f, 0.40f, StandInLight.PowderFs2);
        private static readonly Color Sea = new Color(0.06f, 0.16f, 0.30f, 1f);
        private static readonly Color SkyZenith = new Color(0.25f, 0.45f, 0.80f, 1f), SkyHorizon = new Color(0.70f, 0.80f, 0.92f, 1f);

        // PASS BARS (S0-PLAN FS3 done criterion; written before the run, Claude):
        //   base vs ref N_max 2048: cap share covered <= 1 %, mean |d alpha| <= 0.005, share |d alpha| > 0.01 <= 1 %;
        //   ghosting (decomposed): blur sigma* along the motion <= 0.5 px; residual after the blur fit p99 and share > 0.05 <= 1.5 x the
        //     static 3 x 3 floor + 0.02 / + 0.005; ghost pixels (fresh < 0.02, accumulated > 0.1) <= 0.2 % of the frame and trailing /
        //     leading <= 2; decay after emptying: max alpha < 0.02 within 2 frames; point-sampled integer control: residual p99 and share <=
        //     1.5 x floor + allowances;
        //   cover at orbit_nadir: |GPU mean alpha - CPU fine sub-pixel cover| <= 0.02 per region (pre-filter); |CPU sub-pixel cover - map
        //     target| <= 0.02 on cu_field and sc_deck (calibration), cu_high reported with the decomposition.
        private const double RefCapShare = 0.01, RefMeanDa = 0.005, RefShareOver = 0.01;
        private const double BlurBar = 0.5, GhostFactor = 1.5, GhostP99Allow = 0.02, GhostShareAllow = 0.005, GhostPixelBar = 0.002, GhostAsym = 2.0;
        private const int DecayBar = 2;
        private const double CoverBar = 0.02;
        // FS3-PLAUSIBILITY C3 / C5 (written before the run): the static recon's SIGNED mean d alpha against the full-rate mean16 over covered
        // pixels within +-0.01 (the reconstruction must not change the cover); the trailing / leading asymmetry is judged only where the
        // trailing ghost pixels reach 1e-4 of the frame. Priming: 45 static recon frames before every floor read and moving run.
        private const double ReconBiasBar = 0.01, AsymFloor = 1e-4;
        private const int PrimeFrames = 45;
        // the wind-only cell (R2): the band winds sped up by this factor (a time-lapse) so the clouds move a few px per frame at low_above
        private const double WindTimeLapse = 30.0;
        // the static recon alpha of orbit_nadir (after priming), for the cover cell's recon mean alpha
        private float[] staticRecon;

        private static readonly Dictionary<string, string[]> Cells = new Dictionary<string, string[]>
        {
            { "ground_up", new[] { "base", "flat_light", "recon_9", "empty" } },
            { "flight_3km", new[] { "base", "flat_light", "recon_9" } },
            { "flight_20km", new[] { "base", "flat_light", "recon_9" } },
            { "orbit_nadir", new[] { "base", "flat_light", "recon_9", "empty", "base_noon" } },
            { "orbit_slant", new[] { "base", "flat_light", "recon_9" } },
            { "limb", new[] { "base", "flat_light", "recon_9" } },
            { "ground_up_high", new[] { "base", "flat_light", "recon_9" } },
            { "ground_up_deck", new[] { "base", "flat_light", "recon_9" } },
            { "low_above", new[] { "base", "flat_light", "recon_9" } },
            { "near_side", new[] { "base", "recon_9" } },
            { "deck_edge_above", new[] { "recon_9" } },
        };
        private static readonly HashSet<string> ReferenceViews = new HashSet<string>
        {
            "ground_up", "ground_up_high", "ground_up_deck", "low_above", "near_side", "flight_3km",
        };
        private static readonly HashSet<string> TemporalViews = new HashSet<string> { "flight_3km", "low_above", "orbit_nadir" };

        private ComputeShader cs;
        private int kMarch, kAccum, kProbe, kDump;
        private Material comp, bg;
        private RenderTexture colour, depth00, depthScaled, merged, cloud, stats, steps, mv, mask, bgCopy, accumA, accumB, distA, distB;
        private DensityFieldSlice field;
        private readonly List<UnityEngine.Object> owned = new List<UnityEngine.Object>();
        private MarchConstants current;
        private MarchCamera currentCam;
        private PlaceFrame place;
        private MarchSettings settings;
        private int interleave = 1;

        private static MarchSettings Fs3Settings()
        {
            // FS3 (S0-PLAN FS3 (3); FS2-CHECK 2d, 4): N_max 256, one re-query; the FS2 floors (1.5 m in cloud, 6 m clear, 8 remainder samples)
            return new MarchSettings { MinStepM = 1.5f, ClearFloorM = 6f, CapSamples = 8f, NMax = 256f, Requeries = 1f };
        }

        public override IEnumerator Run()
        {
            cs = Resources.Load<ComputeShader>("ReDefinitionFS3FieldMarch");
            Shader compShader = Shader.Find("Hidden/ReDefinition/AtmospheresComposite");
            Shader bgShader = Shader.Find("Hidden/ReDefinition/FS1Background");
            bool ready = cs != null && compShader != null && compShader.isSupported && bgShader != null && bgShader.isSupported;
            Sink.Flag("fs3.shaders_loaded", ready);
            Sink.Flag("fs3.timers_available", WeatherGpuTimer.Start());
            if (!ready) yield break;
            kMarch = cs.FindKernel("March");
            kAccum = cs.FindKernel("Accumulate");
            kProbe = cs.FindKernel("Probe");
            kDump = cs.FindKernel("StageDump");
            comp = new Material(compShader);
            bg = new Material(bgShader);

            var watch = System.Diagnostics.Stopwatch.StartNew();
            ScaleSheet sheet = Sheet(VerticalScaleVariant.WidthHorizontalSv30);
            StubI1 stub = Stub(sheet);
            field = DensityFieldSlice.Build(stub, recipe: CuRecipe.Heaps);
            Sink.Info("fs3.field_build_s", watch.Elapsed.TotalSeconds);
            Debug.Log("WEATHERPLAYER fs3: weather input = FS1 STUB map + FS3 mesoscale (" + StubI1.Label + "), light STAND-IN; " + StubPlace.ViewDataLine);
            SpatioTemporalBlueNoise noise = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
            yield return Frames(1);
            BindStbn(noise);
            Bind(field);
            cs.SetVector("_FsMeasure", Vector4.zero);
            SetInterleave(1, 0);

            bool parityOk = true;
            Parity(ref parityOk);
            yield return Frames(1);
            Sink.Flag("fs3.parity.gating_bars_pass", parityOk);
            if (!parityOk)
            {
                Debug.Log("WEATHERPLAYER fs3: a gating parity bar missed: the views are not run");
                yield break;
            }

            place = S0MarchPoses.Place;
            settings = Fs3Settings();
            CreateTargets();
            foreach (string view in FieldSlicePoses.Fs2Names)
            {
                IEnumerator g = Guarded("fs3." + view, View("fs3." + view, view, Region(stub), CoverUnion.DecorrelationLengthM(sheet), Cells[view]));
                while (g.MoveNext()) yield return g.Current;
            }

            // W-v beside W-h (D9-FREEZE-2 pending): low_above and flight_3km, pictures + base and recon_9 timing
            ScaleSheet sheetV = Sheet(VerticalScaleVariant.WidthVerticalSv35);
            StubI1 stubV = Stub(sheetV);
            watch.Reset();
            watch.Start();
            field = DensityFieldSlice.Build(stubV, recipe: CuRecipe.Heaps);
            Sink.Info("fs3.wv.field_build_s", watch.Elapsed.TotalSeconds);
            Bind(field);
            foreach (string view in new[] { "low_above", "flight_3km" })
            {
                IEnumerator g = Guarded("fs3.wv." + view, View("fs3.wv." + view, view, Region(stubV), CoverUnion.DecorrelationLengthM(sheetV),
                    new[] { "base", "recon_9" }));
                while (g.MoveNext()) yield return g.Current;
            }
            foreach (UnityEngine.Object o in owned) UnityEngine.Object.Destroy(o);
            Sink.Flag("fs3.run_completed", true);
        }

        private static ScaleSheet Sheet(VerticalScaleVariant v)
        {
            return ScaleSheet.ForHomeBody(S0FieldQueryCostScene.HomeRadiusM, S0FieldQueryCostScene.HomeSiderealDayS, true, true,
                S0FieldQueryCostScene.HomeSurfacePressureKpa, v);
        }

        private static StubI1 Stub(ScaleSheet sheet)
        {
            return StubI1.Paint(sheet, new SurfaceTemperatureProfile(S0FieldQueryCostScene.HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg));
        }

        private OccupiedRegion Region(StubI1 stub)
        {
            PlaceFrame p = S0MarchPoses.Place;
            FieldType cu = field.Types[0], sc = field.Types[1];
            double bottom = Math.Min(cu.BaseM, sc.BaseM), top = Math.Max(cu.TopM, sc.TopM);
            return new OccupiedRegion(bottom, top, p.Point(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, 0.5 * (bottom + top)),
                Math.Sqrt(2.0) * 0.5 * field.Map.Nx * field.Map.TexelM, stub.HEffM);
        }

        private IEnumerator Guarded(string key, IEnumerator v)
        {
            while (true)
            {
                bool more;
                try
                {
                    more = v.MoveNext();
                }
                catch (Exception e)
                {
                    Sink.Flag(key + ".completed", false);
                    Debug.Log("WEATHERPLAYER fs3 " + key + " failed: " + e);
                    yield break;
                }
                if (!more)
                {
                    Sink.Flag(key + ".completed", true);
                    yield break;
                }
                yield return v.Current;
            }
        }

        // ---------------------------------------------------------------- bindings

        private void BindStbn(SpatioTemporalBlueNoise noise)
        {
            var stbn = new Texture3D(noise.Size, noise.Size, noise.Slices, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Repeat };
            stbn.SetPixelData(noise.Values, 0);
            stbn.Apply(false, true);
            owned.Add(stbn);
            cs.SetTexture(kMarch, "_MarchStbn", stbn);
            cs.SetVector("_MarchStbnSize", new Vector4(noise.Size, noise.Size, noise.Slices, 0f));
            cs.SetVector("_MarchMeasure", Vector4.zero);
            cs.SetVector("_FsStrip", Vector4.zero);
        }

        private static Vector4[] Packed(float[][] h, float[][] a, int levelsH, int levelsA)
        {
            var v = new Vector4[8];
            for (int k = 0; k < 8; k++)
            {
                int lh = Math.Min(k, levelsH - 1), la = Math.Min(k, levelsA - 1);
                v[k] = new Vector4(h[0][lh], h[1][lh], a[2][la], a[3][la]);
            }
            return v;
        }

        private Texture2D HeapTexture(HeapTexture2D h)
        {
            var tex = new Texture2D(h.Size, h.Size, TextureFormat.RGHalf, true, true) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear };
            for (int k = 0; k < h.Levels; k++)
            {
                ushort[] m = h.Mips[k];
                var halves = new ushort[m.Length];
                for (int i = 0; i < m.Length; i++) halves[i] = HalfPrecision.ToBits(m[i] / 65535f);
                tex.SetPixelData(halves, k);
            }
            tex.Apply(false, true);
            owned.Add(tex);
            return tex;
        }

        private void Bind(DensityFieldSlice f)
        {
            Texture3D tileA = S0FieldQueryCostScene.Tile(f.A, owned), tileB = S0FieldQueryCostScene.Tile(f.B, owned);
            Texture2D heap = HeapTexture(f.H);
            cs.SetVector("_FqTile", new Vector4(1f / DensityFieldSlice.PeriodAM, 1f / DensityFieldSlice.PeriodBM, 1f / f.TexelAM, 1f / f.TexelBM));
            cs.SetVector("_FqTileLevels", new Vector4(f.A.Levels - 1, f.B.Levels - 1, 0f, 0f));
            cs.SetVector("_FqScaleC", new Vector4(f.H.Scale[0], f.H.Scale[1], f.A.Scale[2], f.A.Scale[3]));
            cs.SetVector("_FqBiasC", new Vector4(f.H.Bias[0], f.H.Bias[1], f.A.Bias[2], f.A.Bias[3]));
            cs.SetVector("_FqScaleF", S0FieldQueryCostScene.V(f.B.Scale));
            cs.SetVector("_FqBiasF", S0FieldQueryCostScene.V(f.B.Bias));
            cs.SetVectorArray("_FqVarC", Packed(f.H.MipVariance, f.A.MipVariance, f.H.Levels, f.A.Levels));
            cs.SetVectorArray("_FqCovC", Packed(f.H.MipCovariance, f.A.MipCovariance, f.H.Levels, f.A.Levels));
            cs.SetVectorArray("_FqMeanC", Packed(f.H.MeanOffset, f.A.MeanOffset, f.H.Levels, f.A.Levels));
            cs.SetVectorArray("_FqVarF", S0FieldQueryCostScene.Variances(f.B.MipVariance, f.B.Levels));
            cs.SetVectorArray("_FqCovF", S0FieldQueryCostScene.Variances(f.B.MipCovariance, f.B.Levels));
            cs.SetVectorArray("_FqMeanF", S0FieldQueryCostScene.Variances(f.B.MeanOffset, f.B.Levels));
            cs.SetVector("_FqVertical", new Vector4(f.VerticalFilterMaxM, f.GroundM, 0f, 0f));
            cs.SetVector("_FsTileInfo", new Vector4(1f / DensityFieldSlice.PeriodAM, 1f / DensityFieldSlice.PeriodBM, 1f / f.TexelBM, f.B.Levels - 1));
            cs.SetVector("_FsHeapInfo", new Vector4(1f / f.PeriodHM, DensityFieldSlice.HeapTopLod, 1f / DensityFieldSlice.TexelHM, DensityFieldSlice.HeapStepFactor));
            cs.SetVector("_FsHeapBias", new Vector4(1f / DensityFieldSlice.HeapBiasStartM, DensityFieldSlice.HeapBiasMax, StandInLight.FarLightFootprintM, 0f));
            Func<float, Vector2> cosSin = deg => new Vector2(Mathf.Cos(deg * Mathf.Deg2Rad), Mathf.Sin(deg * Mathf.Deg2Rad));
            Vector2 rh = cosSin(DensityFieldSlice.RotHDeg), ra = cosSin(DensityFieldSlice.RotADeg), rb = cosSin(DensityFieldSlice.RotBDeg);
            cs.SetVector("_FsRot", new Vector4(rh.x, rh.y, ra.x, ra.y));
            cs.SetVector("_FsRotB", new Vector4(rb.x, rb.y, 0f, 0f));

            FieldWeatherMap m = f.Map;
            var map = new Texture2D(m.Nx, m.Ny, TextureFormat.RGBA32, false, true) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            map.SetPixelData(m.Rgba, 0);
            map.Apply(false, true);
            owned.Add(map);
            cs.SetVector("_FsMapRect", new Vector4(m.OriginXM, m.OriginYM, 1f / (m.Nx * m.TexelM), 1f / (m.Ny * m.TexelM)));
            cs.SetVector("_FsMapInfo", new Vector4(m.TexelM, m.Nx, m.Ny, FieldWeatherMap.WarpAmplitudeM));

            int q = FieldType.QuantileSteps + 1, nt = f.Types.Length;
            var thr = new float[q * 3 * nt];
            for (int t = 0; t < nt; t++)
                for (int r = 0; r < 3; r++)
                    for (int i = 0; i < q; i++)
                        thr[(t * 3 + r) * q + i] = f.Types[t].Thresholds[r][i];
            var thrTex = new Texture2D(q, 3 * nt, TextureFormat.RFloat, false, true) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            thrTex.SetPixelData(thr, 0);
            thrTex.Apply(false, true);
            owned.Add(thrTex);

            var cover = new Texture2DArray(CoverTable.NBox, CoverTable.NT, nt * CoverTable.Slices, TextureFormat.RGBAHalf, false, true)
            {
                filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
            };
            var ranges = new Vector4[nt * CoverTable.Slices];
            for (int t = 0; t < nt; t++)
            {
                CoverTable ct = f.Types[t].Cover;
                for (int k = 0; k < CoverTable.Slices; k++)
                {
                    var px = new float[CoverTable.NBox * CoverTable.NT * 4];
                    float[] v = ct.Values[k];
                    for (int i = 0; i < CoverTable.NBox * CoverTable.NT; i++)
                    {
                        px[4 * i] = v[3 * i];
                        px[4 * i + 1] = v[3 * i + 1];
                        px[4 * i + 2] = v[3 * i + 2];
                    }
                    Texture2D slice = S0FieldQueryCostScene.Raw(px, CoverTable.NBox, CoverTable.NT, TextureFormat.RGBAHalf, FilterMode.Bilinear);
                    Graphics.CopyTexture(slice, 0, 0, cover, t * CoverTable.Slices + k, 0);
                    UnityEngine.Object.Destroy(slice);
                    ranges[t * CoverTable.Slices + k] = new Vector4(ct.NbLo[k], ct.NbHi[k], ct.ResidualMaxA[k], 0f);
                }
            }
            owned.Add(cover);
            // Accumulate reads the map since phase 2 (R2: the band of the cloud shift); an unbound texture drops the whole dispatch
            foreach (int kern in new[] { kMarch, kProbe, kDump, kAccum })
            {
                cs.SetTexture(kern, "_FqTileCoarse", tileA);
                cs.SetTexture(kern, "_FqTileFine", tileB);
                cs.SetTexture(kern, "_FsHeap", heap);
                cs.SetTexture(kern, "_FsMap", map);
                cs.SetTexture(kern, "_FsThreshold", thrTex);
                cs.SetTexture(kern, "_FsCover", cover);
            }
            cs.SetVectorArray("_FsCoverRange", ranges);
            cs.SetVector("_FsCoverT", new Vector4(f.Types[0].Cover.TMin, f.Types[0].Cover.TMax, f.Types[1].Cover.TMin, f.Types[1].Cover.TMax));
            var cmap = new float[40];
            for (int t = 0; t < nt; t++)
                for (int i = 0; i <= FieldType.CoverMapSteps; i++)
                    cmap[t * 20 + i] = f.Types[t].CoverMap[i];
            var cmv = new Vector4[10];
            for (int i = 0; i < 10; i++) cmv[i] = new Vector4(cmap[4 * i], cmap[4 * i + 1], cmap[4 * i + 2], cmap[4 * i + 3]);
            cs.SetVectorArray("_FsCoverMap", cmv);

            var layer = new Vector4[nt];
            var profile = new Vector4[nt];
            var ampBot = new Vector4[2 * nt];
            var ampTop = new Vector4[2 * nt];
            var shape = new Vector4[nt];
            for (int t = 0; t < nt; t++)
            {
                FieldType ty = f.Types[t];
                layer[t] = new Vector4(ty.BaseM, ty.TopM, ty.KappaPerM, ty.Plateau);
                profile[t] = new Vector4(ty.BaseP0, ty.Rise, ty.TopExponent, ty.ZJitter);
                ampBot[2 * t] = new Vector4(ty.AmpBottom[0], ty.AmpBottom[1], ty.AmpBottom[2], ty.AmpBottom[3]);
                ampBot[2 * t + 1] = new Vector4(ty.AmpBottom[4], ty.AmpBottom[5], ty.AmpBottom[6], ty.AmpBottom[7]);
                ampTop[2 * t] = new Vector4(ty.AmpTop[0], ty.AmpTop[1], ty.AmpTop[2], ty.AmpTop[3]);
                ampTop[2 * t + 1] = new Vector4(ty.AmpTop[4], ty.AmpTop[5], ty.AmpTop[6], ty.AmpTop[7]);
                shape[t] = new Vector4(ty.WidthM, ty.DepthM, ty.LipschitzA, ty.DetailBound);
            }
            cs.SetVectorArray("_FsLayer", layer);
            cs.SetVectorArray("_FsProfile", profile);
            cs.SetVectorArray("_FsAmpBot", ampBot);
            cs.SetVectorArray("_FsAmpTop", ampTop);
            cs.SetVectorArray("_FsShape", shape);
            cs.SetVector("_FsKnee", new Vector4(f.Types[0].KneeWidth, f.Types[1].KneeWidth, 0f, 0f));
            SetTime(0f);
            SetClear(true);
            SetLight(StandInLight.LightStepsFs2, FieldSlicePoses.SunElevationDeg);
            cs.SetVector("_FsMs", new Vector4(StandInLight.A, StandInLight.B, StandInLight.C, StandInLight.OctavesFs2));
            cs.SetVector("_FsPhase", new Vector4(StandInLight.G, StandInLight.LightStep0Fs2, StandInLight.StepGrowthFs2, 0f));
            cs.SetVector("_FsLight2", new Vector4(StandInLight.ReuseM, 0.4f, StandInLight.DiffuseAlbedo, StandInLight.DiffuseTau));
            cs.SetVector("_FsSunColour", SunColour);
            cs.SetVector("_FsAmbient", Ambient);
            cs.SetVector("_FsCloudShift", Vector4.zero);
            cs.SetVector("_FsCloudShift2", Vector4.zero);
            cs.SetVector("_FsProbeDir", Vector4.zero);
        }

        private void SetTime(float timeS)
        {
            var wind = new Vector4[field.Types.Length];
            for (int t = 0; t < field.Types.Length; t++)
                wind[t] = new Vector4(field.Types[t].WindEastMs * timeS, field.Types[t].WindNorthMs * timeS, 0f, 0f);
            cs.SetVectorArray("_FsWind", wind);
        }

        private void SetClear(bool on)
        {
            cs.SetVector("_FsClear", new Vector4(DensityFieldSlice.ClearCoverMargin, DensityFieldSlice.ClearMaxM, on ? 1f : 0f, on ? 1f : 0f));
        }

        private void SetLight(int lightSteps, double sunElevationDeg)
        {
            float e, n, u;
            FieldSlicePoses.SunLocal(sunElevationDeg, out e, out n, out u);
            cs.SetVector("_FsSun", new Vector4(e, n, u, lightSteps));
            if (place != null)
            {
                Double3 sun = place.East * e + place.North * n + place.Up * u;
                bg.SetVector("_SunBody", new Vector4((float)sun.X, (float)sun.Y, (float)sun.Z, 0f));
            }
        }

        // ---------------------------------------------------------------- staged twin parity (bias / mean bars gate, maxima reported)

        private void Parity(ref bool ok)
        {
            var r = new System.Random(17);
            var pts = new Vector4[ProbePoints];
            float[] ws = { 0.2f, 4f, 64f, 512f };
            for (int i = 0; i < ProbePoints; i++)
            {
                FieldType t = field.Types[i % 2];
                float x = t.Index == 0 ? (float)(-10000 + 30000 * r.NextDouble()) : (float)(30000 + 20000 * r.NextDouble());
                float y = t.Index == 0 ? (float)(-10000 + 20000 * r.NextDouble()) : (float)(-12000 + 12000 * r.NextDouble());
                float z = (float)(t.BaseM - 10 + (t.TopM - t.BaseM + 20) * r.NextDouble());
                pts[i] = new Vector4(x, y, z, ws[(i / 2) % ws.Length]);
            }
            var inBuf = new ComputeBuffer(ProbePoints, 16);
            var outBuf = new ComputeBuffer(ProbePoints, 16);
            var clearBuf = new ComputeBuffer(ProbePoints, 4);
            var stageBuf = new ComputeBuffer(ProbePoints, 16);
            var dumpBuf = new ComputeBuffer(ProbePoints * 6, 16);
            inBuf.SetData(pts);
            foreach (int kern in new[] { kProbe, kDump })
            {
                cs.SetBuffer(kern, "_FsProbeIn", inBuf);
                cs.SetBuffer(kern, "_FsProbeOut", outBuf);
                cs.SetBuffer(kern, "_FsProbeClear", clearBuf);
                cs.SetBuffer(kern, "_FsProbeStage", stageBuf);
                cs.SetBuffer(kern, "_FsDump", dumpBuf);
            }
            cs.SetInt("_FsProbeCount", ProbePoints);
            cs.Dispatch(kProbe, (ProbePoints + 63) / 64, 1, 1);
            cs.Dispatch(kDump, (ProbePoints + 63) / 64, 1, 1);
            var gpu = new Vector4[ProbePoints];
            var gclear = new float[ProbePoints];
            var dump = new Vector4[ProbePoints * 6];
            outBuf.GetData(gpu);
            clearBuf.GetData(gclear);
            dumpBuf.GetData(dump);
            foreach (ComputeBuffer b in new[] { inBuf, outBuf, clearBuf, stageBuf, dumpBuf }) b.Release();

            int nonFinite = 0, clearViolations = 0, clearChecked = 0, fN = 0, fOver = 0, fUnexplained = 0, cN = 0;
            double cMax = 0, cSum = 0, fMeanG = 0, fMeanT = 0, fSum = 0, dHeap = 0, dCoarse = 0, dZp = 0;
            var rr = new System.Random(29);
            var s2 = new float[2];
            for (int i = 0; i < ProbePoints; i++)
            {
                Vector4 p = pts[i];
                float clear;
                CoverageSample x = field.Sample(p.x, p.y, p.z, p.w, 0f, 0f, 0f, 1f, 0f, out clear);
                Vector4 g = gpu[i];
                if (float.IsNaN(g.x) || float.IsInfinity(g.x) || float.IsNaN(g.y) || float.IsNaN(gclear[i]))
                {
                    nonFinite++;
                    continue;
                }
                double dc = Math.Abs(g.x - x.CVol);
                if (p.w >= 64f)
                {
                    cMax = Math.Max(cMax, dc);
                    cSum += dc;
                    cN++;
                }
                else
                {
                    fMeanG += g.x;
                    fMeanT += x.CVol;
                    fSum += dc;
                    fN++;
                    if (dc > 0.02)
                    {
                        fOver++;
                        bool explained = x.CVol > 0.02f && x.CVol < 0.98f;
                        float dummy;
                        for (int k = 0; k < 4 && !explained; k++)
                        {
                            float ox = k == 0 ? 1f : (k == 1 ? -1f : 0f), oy = k == 2 ? 1f : (k == 3 ? -1f : 0f);
                            if (Math.Abs(field.Sample(p.x + ox, p.y + oy, p.z, p.w, 0f, 0f, 0f, 1f, 0f, out dummy).CVol - x.CVol) > 0.02f) explained = true;
                        }
                        if (!explained) fUnexplained++;
                    }
                }
                // stage dump: the blended heap at the GPU's own q and lod, the coarse N, the jittered height
                Vector4 d0 = dump[i * 6], d2 = dump[i * 6 + 2], d4 = dump[i * 6 + 4], d5 = dump[i * 6 + 5];
                if (d0.w >= 0)
                {
                    float hx, hy;
                    Rot(d5.x, d5.y, DensityFieldSlice.RotHDeg, out hx, out hy);
                    field.HeapCentred(hx, hy, d0.x, s2);
                    dHeap = Math.Max(dHeap, Math.Max(Math.Abs(d2.x - s2[0]), Math.Abs(d2.y - s2[1])));
                    FieldType t = field.Types[(int)d0.w];
                    float zr = (Math.Max(t.BaseM, Math.Min(t.TopM, p.z)) - t.BaseM) / (t.TopM - t.BaseM);
                    var amp = new float[FieldType.Channels];
                    for (int o = 0; o < FieldType.Channels; o++) amp[o] = t.Amplitude(o, zr);
                    float nA;
                    float lodA, lodB;
                    field.Lods(Math.Max(p.w, 0f), out lodA, out lodB);
                    field.N(amp, d5.x, d5.y, p.z, d0.x, lodA, lodB, out nA);
                    dCoarse = Math.Max(dCoarse, Math.Abs(nA - d5.z));
                    dZp = Math.Max(dZp, Math.Abs(FieldType.Clamp01(zr + t.ZJitter * field.LastPerlinA) - d4.w));
                }
                if (gclear[i] > 0f)
                {
                    clearChecked++;
                    for (int k = 0; k < 8; k++)
                    {
                        double a = rr.NextDouble() * 2 * Math.PI, cz = 2 * rr.NextDouble() - 1, sz = Math.Sqrt(1 - cz * cz);
                        float d = (float)(rr.NextDouble() * gclear[i] * 0.999);
                        float dummy;
                        if (field.Sample(p.x + d * (float)(sz * Math.Cos(a)), p.y + d * (float)(sz * Math.Sin(a)), p.z + d * (float)cz, p.w, 0f, 0f, 0f, 1f, 0f,
                                out dummy).CVol > 1e-3f) clearViolations++;
                    }
                }
            }
            double fineBias = fN > 0 ? Math.Abs(fMeanG - fMeanT) / fN : 0, fineMean = fN > 0 ? fSum / fN : 0, fineShare = fN > 0 ? fOver / (double)fN : 0;
            Sink.Info("fs3.parity.non_finite", nonFinite);
            Sink.Info("fs3.parity.coarse_mean_abs_dc", cN > 0 ? cSum / cN : 0);
            Sink.Info("fs3.parity.fine_abs_mean_bias", fineBias);
            Sink.Info("fs3.parity.fine_mean_abs_dc", fineMean);
            Sink.Info("fs3.parity.fine_share_over_0.02", fineShare);
            Sink.Info("fs3.parity.fine_unexplained", fUnexplained);
            Sink.Info("fs3.parity.clear_balls_checked", clearChecked);
            Sink.Info("fs3.parity.clear_violations", clearViolations);
            Sink.Info("fs3.parity.report_only.coarse_max_abs_dc", cMax);
            Sink.Info("fs3.stage_dump.heap_blended_centred_max_abs_diff", dHeap);
            Sink.Info("fs3.stage_dump.coarse_n_max_abs_diff", dCoarse);
            Sink.Info("fs3.stage_dump.z_jittered_max_abs_diff", dZp);
            ok = nonFinite == 0 && (cN == 0 || cSum / cN <= 2e-3) && fineBias <= 0.01 && fineMean <= 0.01 && fineShare <= 0.05 && fUnexplained == 0 &&
                 clearViolations == 0;
            ParityGrazing(pts);   // reported with its own flag; not gating the views (a miss there names the two-tap read, not the march)
        }

        // FS3-PLAUSIBILITY R4: the same points with a horizontal ray (east) and a 400 m step, so the two-tap heap read runs (w_F < 100 m);
        // the same bias / mean bars as the fine batch, over all footprints.
        private bool ParityGrazing(Vector4[] pts)
        {
            var inBuf = new ComputeBuffer(ProbePoints, 16);
            var outBuf = new ComputeBuffer(ProbePoints, 16);
            var clearBuf = new ComputeBuffer(ProbePoints, 4);
            var stageBuf = new ComputeBuffer(ProbePoints, 16);
            inBuf.SetData(pts);
            cs.SetBuffer(kProbe, "_FsProbeIn", inBuf);
            cs.SetBuffer(kProbe, "_FsProbeOut", outBuf);
            cs.SetBuffer(kProbe, "_FsProbeClear", clearBuf);
            cs.SetBuffer(kProbe, "_FsProbeStage", stageBuf);
            cs.SetVector("_FsProbeDir", new Vector4(1f, 0f, 0f, 400f));
            cs.Dispatch(kProbe, (ProbePoints + 63) / 64, 1, 1);
            cs.SetVector("_FsProbeDir", Vector4.zero);
            var gpu = new Vector4[ProbePoints];
            outBuf.GetData(gpu);
            foreach (ComputeBuffer b in new[] { inBuf, outBuf, clearBuf, stageBuf }) b.Release();
            double sumG = 0, sumT = 0, sumAbs = 0;
            int n = 0, over = 0, taps = 0, nonFinite = 0;
            for (int i = 0; i < ProbePoints; i++)
            {
                Vector4 p = pts[i];
                if (float.IsNaN(gpu[i].x) || float.IsInfinity(gpu[i].x))
                {
                    nonFinite++;
                    continue;
                }
                float clear;
                CoverageSample x = field.Sample(p.x, p.y, p.z, p.w, 400f, 1f, 0f, 0f, 0f, out clear);
                double d = Math.Abs(gpu[i].x - x.CVol);
                sumG += gpu[i].x;
                sumT += x.CVol;
                sumAbs += d;
                if (d > 0.02) over++;
                if (p.w < 100f) taps++;
                n++;
            }
            double bias = n > 0 ? Math.Abs(sumG - sumT) / n : 0, mean = n > 0 ? sumAbs / n : 0, share = n > 0 ? over / (double)n : 0;
            Sink.Info("fs3.parity.grazing.points_with_taps", taps);
            Sink.Info("fs3.parity.grazing.non_finite", nonFinite);
            Sink.Info("fs3.parity.grazing.abs_mean_bias", bias);
            Sink.Info("fs3.parity.grazing.mean_abs_dc", mean);
            Sink.Info("fs3.parity.grazing.share_over_0.02", share);
            bool pass = nonFinite == 0 && bias <= 0.01 && mean <= 0.01 && share <= 0.05;
            Sink.Flag("fs3.parity.grazing.pass", pass);
            return pass;
        }

        private static void Rot(float x, float y, float deg, out float rx, out float ry)
        {
            double a = deg * Math.PI / 180.0;
            float c = (float)Math.Cos(a), s = (float)Math.Sin(a);
            rx = c * x - s * y;
            ry = s * x + c * y;
        }

        // ---------------------------------------------------------------- one view

        private MarchCamera Camera(string name, double top)
        {
            MarchCamera c = FieldSlicePoses.Pose(name, top);
            return new MarchCamera(c.Position, c.Forward, c.Up, S0MarchPoses.FovYDeg, W, H);
        }

        private IEnumerator View(string key, string name, OccupiedRegion region, float lv, string[] cells)
        {
            MarchCamera cam = Camera(name, region.TopM);
            MarchConstants k = MarchConstants.Build(cam, DisplayH, place, region, settings, lv, 0);
            current = k;
            currentCam = cam;
            Upload(k, cam, k, Double3Zero());
            Sink.Info(key + ".camera_altitude_m", cam.Position.Length - place.RadiusM);
            SetTime(0f);
            SetClear(true);
            SetLight(StandInLight.LightStepsFs2, FieldSlicePoses.SunElevationDeg);
            cs.SetVector("_FsMeasure", Vector4.zero);
            cs.SetVector("_MarchMeasure", Vector4.zero);
            SetInterleave(1, 0);
            comp.SetTexture("_CloudColour", cloud);
            RecordInputs();

            Sink.Info(key + ".drain_before_s", Drain());
            double predictedRaw;
            Pilot(key, out predictedRaw);
            if (predictedRaw > PilotSkipS)
            {
                Sink.Info(key + ".skipped_predicted_s", predictedRaw);
                yield break;
            }

            // values (base, slice 0)
            SetSlice(0);
            if (!Strips())
            {
                Sink.Info(key + ".aborted", 1);
                yield break;
            }
            float[] cl0 = Read(cloud);
            Composite();
            float[] st = Read(stats), sb = Read(steps), fin = Read(colour);
            double capShareCovered = Stats(key, st, cl0, sb, fin);
            WritePng(fin, key + "-single.png");

            // reference N_max 2048 (values only) and its bar
            if (ReferenceViews.Contains(name) && !key.Contains(".wv."))
            {
                cs.SetVector("_MarchLimits", new Vector4(ReferenceNMax, k.Limits[1], k.Limits[2], 0f));
                double pr;
                Pilot(key + ".ref_nmax", out pr);
                if (pr <= PilotSkipS && Strips())
                {
                    float[] clR = Read(cloud), stR = Read(stats);
                    Sink.Info(key + ".ref_nmax.samples_per_screen_pixel", Mean(stR, 1));
                    Sink.Info(key + ".ref_nmax.cap_hit_share_marched", Mean(stR, 2));
                    double md, so;
                    AlphaDiff(key + ".base_vs_ref_nmax", cl0, clR, out md, out so);
                    Sink.Flag(key + ".bar.base_vs_ref_nmax_pass", capShareCovered <= RefCapShare && md <= RefMeanDa && so <= RefShareOver);
                }
                else Sink.Info(key + ".ref_nmax.not_run", 1);
                SetSlice(0);
            }

            // mean16 + std16
            float[] meanAlpha = null;
            {
                var mean = new float[W * H * 4];
                var sA = new double[W * H];
                var sA2 = new double[W * H];
                int done = 0;
                for (int s = 0; s < MeanSlices; s++)
                {
                    SetSlice(s);
                    if (!Strips()) break;
                    float[] c = Read(cloud);
                    Composite();
                    float[] fs = Read(colour);
                    for (int i = 0; i < W * H; i++)
                    {
                        for (int ch = 0; ch < 4; ch++) mean[4 * i + ch] += fs[4 * i + ch] / MeanSlices;
                        sA[i] += c[4 * i + 3];
                        sA2[i] += c[4 * i + 3] * c[4 * i + 3];
                    }
                    done++;
                    yield return Frames(1);
                }
                SetSlice(0);
                if (done == MeanSlices)
                {
                    WritePng(mean, key + "-mean16.png");
                    meanAlpha = new float[W * H];
                    var stdImg = new float[W * H * 4];
                    double std = 0;
                    int cov = 0;
                    for (int i = 0; i < W * H; i++)
                    {
                        double m = sA[i] / done;
                        meanAlpha[i] = (float)m;
                        double sd = Math.Sqrt(Math.Max(0, sA2[i] / done - m * m));
                        float v = (float)Math.Min(1.0, 10.0 * sd);
                        stdImg[4 * i] = stdImg[4 * i + 1] = stdImg[4 * i + 2] = v;
                        if (m < CoveredAlpha) continue;
                        std += sd;
                        cov++;
                    }
                    Sink.Info(key + ".temporal_std16.alpha_mean_covered", cov > 0 ? std / cov : 0);
                    WritePng(stdImg, key + "-std16.png");
                }
            }

            // ghost tests (they leave the primed static recon of the view in staticRecon)
            staticRecon = null;
            if (TemporalViews.Contains(name) && !key.Contains(".wv.") && meanAlpha != null)
            {
                IEnumerator gt = GhostTests(key, name, cam, region, lv, meanAlpha);
                while (gt.MoveNext()) yield return gt.Current;
            }

            // cover at orbit_nadir (FS3 (5); FS3-PLAUSIBILITY C4), with the static recon's mean alpha per region
            if (name == "orbit_nadir" && !key.Contains(".wv.") && meanAlpha != null) Cover(key + ".cover", cam, meanAlpha, staticRecon);

            // timed cells
            if (!WeatherGpuTimer.Available) yield break;
            foreach (string cell in cells)
            {
                IEnumerator tc = TimedCell(key, name, cell);
                while (tc.MoveNext()) yield return tc.Current;
            }
            SetClear(true);
            SetLight(StandInLight.LightStepsFs2, FieldSlicePoses.SunElevationDeg);
            cs.SetVector("_FsMeasure", Vector4.zero);
            cs.SetVector("_MarchMeasure", Vector4.zero);
        }

        // One timed cell: 30 + 300 frames, per pass ms (merged distance, march, accumulate, depth write, composite + MV).
        private IEnumerator TimedCell(string key, string name, string cell)
        {
            SetClear(true);
            SetLight(cell == "flat_light" ? 0 : StandInLight.LightStepsFs2, cell == "base_noon" ? 90.0 : FieldSlicePoses.SunElevationDeg);
            cs.SetVector("_FsMeasure", new Vector4(0f, cell == "empty" ? 1f : 0f, 0f, 0f));
            bool recon = cell == "recon_9";
            string ck = key + "." + cell;
            Sink.Info(ck + ".drain_before_s", Drain());
            double pcRaw;
            double pc = Pilot(ck, out pcRaw);
            double gate = recon ? pc / (Cell * Cell) : pc;
            if (pcRaw > PilotSkipS || gate > TimedMaxS)
            {
                Sink.Info(ck + ".not_timed_predicted_s", gate);
                yield break;
            }
            SetSlice(0);
            if (!Strips()) yield break;
            StepLog(ck, Read(stats), Read(steps));
            Sink.Info(ck + ".drain_before_timed_s", Drain());
            // two recorded frames for the reconstruction's ping-pong (history A -> accum B, then B -> A), alternated per frame
            var cmds = new CommandBuffer[2];
            for (int b = 0; b < 2; b++)
            {
                cmds[b] = new CommandBuffer { name = "fs3 timed " + b };
                Record(cmds[b], recon, b == 0 ? accumA : accumB, b == 0 ? distA : distB, b == 0 ? accumB : accumA, b == 0 ? distB : distA);
            }
            var seg = new float[8];
            var parts = new List<double>[6];
            for (int i = 0; i < 6; i++) parts[i] = new List<double>();
            if (recon) cs.SetVector("_FsTemporal", new Vector4(NewWeight, 1f, 0f, 0f));
            CommandBuffer attached = null;
            for (int i = 0; i < Warm + 3 * Timed && parts[5].Count < Timed; i++)
            {
                SetSlice(i % SpatioTemporalBlueNoise.DefaultSlices);
                if (recon) SetInterleave(Cell, SlotOrder[i % (Cell * Cell)]);
                CommandBuffer next = cmds[i & 1];
                if (attached != null) Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, attached);
                Cam.AddCommandBuffer(CameraEvent.AfterEverything, next);
                attached = next;
                comp.SetTexture("_CloudColour", recon ? ((i & 1) == 0 ? accumA : accumB) : cloud);
                // FS3-PLAUSIBILITY R3: in recon mode the depth write and the MV read the ACCUMULATED d_c, not the (stale) march stats
                comp.SetTexture("_CloudStats", recon ? ((i & 1) == 0 ? distA : distB) : stats);
                yield return Frames(1);
                float tot;
                int frame;
                if (!WeatherGpuTimer.Read(seg, out tot, out frame) || i < Warm) continue;
                // segments by marker: [1] merged distance (102), [5] march (106), [2] accumulate (103), [3] depth write (104), [4] composite + MV (105)
                if (seg[1] < 0f || seg[5] < 0f || seg[2] < 0f || seg[3] < 0f || seg[4] < 0f) continue;
                parts[0].Add(seg[1]);
                parts[1].Add(seg[5]);
                parts[2].Add(seg[2]);
                parts[3].Add(seg[3]);
                parts[4].Add(seg[4]);
                parts[5].Add(seg[1] + seg[5] + seg[2] + seg[3] + seg[4]);
            }
            if (attached != null) Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, attached);
            foreach (CommandBuffer c in cmds) c.Release();
            SetInterleave(1, 0);
            comp.SetTexture("_CloudColour", cloud);
            comp.SetTexture("_CloudStats", stats);
            SetSlice(0);
            string[] names = { "merged_distance", "march", "accumulate", "depth_write", "composite_mv", "total" };
            for (int i = 0; i < 6; i++)
            {
                parts[i].Sort();
                Sink.Info(ck + ".ms." + names[i] + ".frames", parts[i].Count);
                Sink.Info(ck + ".ms." + names[i] + ".median", parts[i].Count > 0 ? parts[i][parts[i].Count / 2] : double.NaN);
                Sink.Info(ck + ".ms." + names[i] + ".p99", parts[i].Count > 0 ? parts[i][Math.Min(parts[i].Count - 1, (int)(parts[i].Count * 0.99))] : double.NaN);
            }
            Sink.Info(ck + ".drain_after_s", Drain());
        }

        // ---------------------------------------------------------------- ghost tests (FS3 (5), FS2-CHECK 3)

        private IEnumerator GhostTests(string key, string name, MarchCamera cam, OccupiedRegion region, float lv, float[] meanAlpha)
        {
            // (a) static 3 x 3 floor: primed (FS3-PLAUSIBILITY C3: 45 frames), then 54 more frames, read at frame 99 against mean16; the blur
            // fit on the floor too; the floor's SIGNED mean d alpha over covered pixels against the bar
            IEnumerator pr = Prime(cam, false);
            while (pr.MoveNext()) yield return pr.Current;
            for (int i = 0; i < 54; i++)
            {
                SetSlice((PrimeFrames + i) % SpatioTemporalBlueNoise.DefaultSlices);
                SetInterleave(Cell, SlotOrder[(PrimeFrames + i) % 9]);
                if (!Strips()) break;
                AccumulateStep(true, NewWeight, false, false);
                if ((i & 7) == 7) yield return Frames(1);
            }
            SetInterleave(1, 0);
            float[] floorAcc = AlphaOf(Read(accumB));
            staticRecon = floorAcc;
            double floorP99, floorShare;
            Residual(key + ".ghost.static_floor", floorAcc, meanAlpha, out floorP99, out floorShare);
            double fs, fp, fsh;
            BlurFit(floorAcc, meanAlpha, null, out fs, out fp, out fsh);
            Sink.Info(key + ".ghost.static_floor.blur_sigma_px", fs);
            Sink.Info(key + ".ghost.static_floor.fitted_residual_p99", fp);
            Sink.Info(key + ".ghost.static_floor.fitted_residual_share_over_0.05", fsh);
            double bias = SignedBias(floorAcc, meanAlpha);
            Sink.Info(key + ".ghost.static_floor.signed_mean_d_alpha_covered", bias);
            Sink.Flag(key + ".bar.recon_bias_pass", Math.Abs(bias) <= ReconBiasBar);
            ComposeAccum(key + "-recon_static99.png");

            // (b) moving (primed at the start pose), then the decomposition against a fresh mean16 at the final pose
            IEnumerator mv = Moving(key + ".ghost.moving", name, cam, region, lv, false, false, false, floorP99, floorShare, key + "-recon_moving54.png");
            while (mv.MoveNext()) yield return mv.Current;

            // (b2) R1: the same motion with the 2 x 2 clamp box (orbit_nadir, flight_3km)
            if (name == "orbit_nadir" || name == "flight_3km")
            {
                IEnumerator m2 = Moving(key + ".ghost.moving_box2", name, cam, region, lv, false, true, false, floorP99, floorShare, key + "-recon_moving54_box2.png");
                while (m2.MoveNext()) yield return m2.Current;
            }

            // (b3) R2: the wind-only cell at low_above (static camera, the band winds x WindTimeLapse, the cloud shift per band)
            if (name == "low_above")
            {
                IEnumerator wd = Moving(key + ".ghost.wind_only", "wind", cam, region, lv, false, false, false, floorP99, floorShare, key + "-recon_wind54.png");
                while (wd.MoveNext()) yield return wd.Current;
            }

            // (c) the point-sampled integer control (flight_3km only: a yaw about the camera's own up by exactly one pixel angle per frame;
            // judged in the centre window where the shift is within 0.05 px of 1, FS3-PLAUSIBILITY C2)
            if (name == "flight_3km")
            {
                IEnumerator ctl = Moving(key + ".ghost.control_point_int", "yaw_one_px", cam, region, lv, true, false, true, floorP99, floorShare,
                    key + "-recon_control54.png");
                while (ctl.MoveNext()) yield return ctl.Current;
            }

            // (d) decay after emptying: static, 24 frames, then the field emptied; frames until the max alpha < 0.02
            BackToPose(cam, region, lv);
            for (int i = 0; i < 24 + 30; i++)
            {
                if (i == 24) cs.SetVector("_FsMeasure", new Vector4(0f, 1f, 0f, 0f));
                SetSlice(i % SpatioTemporalBlueNoise.DefaultSlices);
                SetInterleave(Cell, SlotOrder[i % 9]);
                if (!Strips()) break;
                AccumulateStep(i > 0, NewWeight, false, false);
                if (i >= 24)
                {
                    float[] a = AlphaOf(Read(accumB));
                    float mx = 0f;
                    foreach (float v in a) mx = Math.Max(mx, v);
                    if (i - 24 < 4) Sink.Info(key + ".ghost.decay.max_alpha_frame_" + (i - 23), mx);
                    if (mx < 0.02f)
                    {
                        Sink.Info(key + ".ghost.decay.frames_to_clear", i - 23);
                        Sink.Flag(key + ".bar.ghost_decay_pass", i - 23 <= DecayBar);
                        break;
                    }
                    if (i == 24 + 29)
                    {
                        Sink.Info(key + ".ghost.decay.frames_to_clear", 99);
                        Sink.Flag(key + ".bar.ghost_decay_pass", false);
                    }
                }
                if ((i & 7) == 7) yield return Frames(1);
            }
            cs.SetVector("_FsMeasure", Vector4.zero);
            SetInterleave(1, 0);
            BackToPose(cam, region, lv);
        }

        // A moving run of 54 frames with the 3 x 3 reconstruction, then: blur fit, residual, ghost pixels by edge side, bars.
        // FS3-PLAUSIBILITY C3: primed with 45 static frames at the start pose; box2 = the R1 2 x 2 clamp variant; centre = judge only the centre
        // window (C2, the integer control); motion "wind" = a static camera with the band winds sped up WindTimeLapse x (R2).
        private IEnumerator Moving(string key, string motion, MarchCamera cam, OccupiedRegion region, float lv, bool pointHistory, bool box2,
            bool centre, double floorP99, double floorShare, string png)
        {
            const double dt = 1.0 / 60.0;
            IEnumerator pr = Prime(cam, box2);
            while (pr.MoveNext()) yield return pr.Current;
            bool wind = motion == "wind";
            MarchCamera prev = cam;
            MarchConstants kPrev = current;
            for (int i = 0; i < 54; i++)
            {
                if (wind)
                {
                    SetTime((float)(i * dt * WindTimeLapse));
                    SetCloudShift(i > 0 ? dt * WindTimeLapse : 0.0);
                }
                MarchCamera ci = wind ? cam : MovingPose(motion, cam, i * dt, i);
                MarchConstants ki = MarchConstants.Build(ci, DisplayH, place, region, settings, lv, i % SpatioTemporalBlueNoise.DefaultSlices);
                current = ki;
                currentCam = ci;
                Upload(ki, ci, kPrev, ci.Position - prev.Position);
                RecordInputs();
                SetInterleave(Cell, SlotOrder[(PrimeFrames + i) % 9]);
                if (!Strips()) break;
                AccumulateStep(true, NewWeight, pointHistory, box2);
                prev = ci;
                kPrev = ki;
                if ((i & 7) == 7) yield return Frames(1);
            }
            SetInterleave(1, 0);
            float[] moved = AlphaOf(Read(accumB));
            ComposeAccum(png);
            // the content's screen motion per frame at the centre (sign of x), from two consecutive poses
            double cx0, cy0, cx1, cy1;
            if (wind)
            {
                // the Cu band's displacement per frame seen from the static camera, at a point 600 m ahead
                Double3 p0 = cam.Position + cam.Forward * 600.0, p1 = p0 + CuShiftPerFrame(dt * WindTimeLapse);
                cam.Project(p0 - cam.Position, out cx0, out cy0);
                cam.Project(p1 - cam.Position, out cx1, out cy1);
            }
            else
            {
                MarchCamera c0 = MovingPose(motion, cam, 52 * dt, 52), c1 = MovingPose(motion, cam, 53 * dt, 53);
                Double3 far = c0.Position + c0.Forward * 20000.0;
                c0.Project(far - c0.Position, out cx0, out cy0);
                c1.Project(far - c1.Position, out cx1, out cy1);
            }
            int dir = cx1 - cx0 >= 0 ? 1 : -1;
            Sink.Info(key + ".screen_motion_px_per_frame", cx1 - cx0);
            // C2: the centre window of the integer control (+-200 px)
            int[] win = centre ? new[] { W / 2 - 200, H / 2 - 200, W / 2 + 200, H / 2 + 200 } : null;
            // fresh mean16 at the final pose
            var fresh = new float[W * H];
            int got = 0;
            Upload(current, currentCam, current, Double3Zero());
            RecordInputs();
            for (int s = 0; s < MeanSlices; s++)
            {
                SetSlice(s);
                if (!Strips()) break;
                float[] c = Read(cloud);
                for (int i = 0; i < W * H; i++) fresh[i] += c[4 * i + 3] / MeanSlices;
                got++;
            }
            if (got == MeanSlices)
            {
                double sigma, p99, share;
                BlurFit(moved, fresh, win, out sigma, out p99, out share);
                Sink.Info(key + ".blur_sigma_px", sigma);
                Sink.Info(key + ".residual_p99", p99);
                Sink.Info(key + ".residual_share_over_0.05", share);
                double ghost, trailing, leading;
                GhostPixels(moved, fresh, dir, win, out ghost, out trailing, out leading);
                Sink.Info(key + ".ghost_pixel_share", ghost);
                Sink.Info(key + ".ghost_trailing_share", trailing);
                Sink.Info(key + ".ghost_leading_share", leading);
                bool residualOk = p99 <= GhostFactor * floorP99 + GhostP99Allow && share <= GhostFactor * floorShare + GhostShareAllow;
                // C5: the asymmetry counts only where the trailing ghost pixels reach AsymFloor of the (judged) area
                bool ghostOk = ghost <= GhostPixelBar && (trailing < AsymFloor || trailing <= GhostAsym * Math.Max(leading, 1e-5));
                Sink.Flag(key + ".bar.blur_pass", sigma <= BlurBar);
                Sink.Flag(key + ".bar.residual_pass", residualOk);
                Sink.Flag(key + ".bar.ghost_pixels_pass", ghostOk);
            }
            if (wind)
            {
                SetTime(0f);
                SetCloudShift(0.0);
            }
            BackToPose(cam, region, lv);
        }

        // 45 static recon frames at the view's pose from a cold history (FS3-PLAUSIBILITY C3).
        private IEnumerator Prime(MarchCamera cam, bool box2)
        {
            Upload(current, cam, current, Double3Zero());
            RecordInputs();
            for (int i = 0; i < PrimeFrames; i++)
            {
                SetSlice(i % SpatioTemporalBlueNoise.DefaultSlices);
                SetInterleave(Cell, SlotOrder[i % 9]);
                if (!Strips()) break;
                AccumulateStep(i > 0, NewWeight, false, box2);
                if ((i & 7) == 7) yield return Frames(1);
            }
            SetInterleave(1, 0);
        }

        // The Cu band's own displacement in body coordinates over dtS seconds of game time (the stub place's east / north).
        private Double3 CuShiftPerFrame(double dtS)
        {
            FieldType cu = field.Types[0];
            return place.East * (cu.WindEastMs * dtS) + place.North * (cu.WindNorthMs * dtS);
        }

        // The per-band cloud shifts of the reprojection (R2), dtS seconds of game time since the previous frame (0 = none).
        private void SetCloudShift(double dtS)
        {
            FieldType sc = field.Types[1];
            Double3 cuS = CuShiftPerFrame(dtS), scS = place.East * (sc.WindEastMs * dtS) + place.North * (sc.WindNorthMs * dtS);
            cs.SetVector("_FsCloudShift", new Vector4((float)cuS.X, (float)cuS.Y, (float)cuS.Z, 0f));
            cs.SetVector("_FsCloudShift2", new Vector4((float)scS.X, (float)scS.Y, (float)scS.Z, 0f));
        }

        // The signed mean (accumulated - reference) alpha over the pixels the reference covers (alpha >= CoveredAlpha).
        private static double SignedBias(float[] a, float[] f)
        {
            double sum = 0;
            int n = 0;
            for (int i = 0; i < W * H; i++)
            {
                if (f[i] < CoveredAlpha) continue;
                sum += a[i] - f[i];
                n++;
            }
            return n > 0 ? sum / n : 0;
        }

        private void BackToPose(MarchCamera cam, OccupiedRegion region, float lv)
        {
            MarchConstants k0 = MarchConstants.Build(cam, DisplayH, place, region, settings, lv, 0);
            current = k0;
            currentCam = cam;
            Upload(k0, cam, k0, Double3Zero());
            RecordInputs();
            SetSlice(0);
        }

        // flight_3km a yaw of 30 deg/s; low_above a lateral pass at 100 m/s; orbit_nadir the orbital translation; yaw_one_px exactly one pixel
        // angle per frame at the screen centre (the integer control).
        private MarchCamera MovingPose(string name, MarchCamera cam, double t, int frame)
        {
            Double3 up = cam.Position.Normalized;
            if (name == "flight_3km" || name == "yaw_one_px")
            {
                // the integer control turns about the CAMERA's own up by one pixel angle per frame (FS3-PLAUSIBILITY C2), the yaw about the
                // local vertical
                Double3 axis = name == "yaw_one_px" ? cam.Up : up;
                double a = name == "flight_3km" ? 30.0 * Math.PI / 180.0 * t : frame * Math.Atan(2.0 * cam.TanX / W);
                double ca = Math.Cos(a), sa = Math.Sin(a);
                Double3 f = cam.Forward;
                Double3 fr = f * ca + Double3.Cross(axis, f) * sa + axis * (Double3.Dot(axis, f) * (1.0 - ca));
                return new MarchCamera(cam.Position, fr, name == "yaw_one_px" ? cam.Up : up, S0MarchPoses.FovYDeg, W, H);
            }
            if (name == "low_above")
            {
                Double3 right = Double3.Cross(cam.Forward, up).Normalized;
                return cam.At(cam.Position + right * (100.0 * t));
            }
            Double3 east = Double3.Cross(place.North, up).Normalized;
            return cam.At(cam.Position + east * (S0MarchPoses.OrbitSpeedMs * t));
        }

        // sigma* of a horizontal Gaussian (0 .. 4 px, step 0.25) that best maps the fresh mean onto the accumulated alpha (mean |d|), and the
        // residual's p99 and share > 0.05 at sigma*.
        // win = {x0, y0, x1, y1} (exclusive) or null for the whole frame.
        private static bool InWin(int[] win, int i)
        {
            if (win == null) return true;
            int x = i % W, y = i / W;
            return x >= win[0] && x < win[2] && y >= win[1] && y < win[3];
        }

        private static void BlurFit(float[] a, float[] f, int[] win, out double sigma, out double p99, out double share)
        {
            double best = double.MaxValue;
            sigma = 0;
            float[] bestConv = f;
            for (double s = 0; s <= 4.0001; s += 0.25)
            {
                float[] g = s > 0 ? BlurX(f, s) : f;
                double sum = 0;
                for (int i = 0; i < W * H; i++)
                    if (InWin(win, i)) sum += Math.Abs(a[i] - g[i]);
                if (sum < best)
                {
                    best = sum;
                    sigma = s;
                    bestConv = g;
                }
            }
            var d = new List<float>(W * H);
            int over = 0;
            for (int i = 0; i < W * H; i++)
            {
                if (!InWin(win, i)) continue;
                float v = Math.Abs(a[i] - bestConv[i]);
                d.Add(v);
                if (v > 0.05f) over++;
            }
            d.Sort();
            p99 = d.Count > 0 ? d[(int)(0.99 * (d.Count - 1))] : 0;
            share = d.Count > 0 ? over / (double)d.Count : 0;
        }

        private static float[] BlurX(float[] f, double s)
        {
            int r = (int)Math.Ceiling(3 * s);
            var k = new float[2 * r + 1];
            double sum = 0;
            for (int i = -r; i <= r; i++)
            {
                k[i + r] = (float)Math.Exp(-0.5 * i * i / (s * s));
                sum += k[i + r];
            }
            for (int i = 0; i < k.Length; i++) k[i] /= (float)sum;
            var o = new float[W * H];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    float v = 0f;
                    for (int i = -r; i <= r; i++)
                    {
                        int xx = Math.Max(0, Math.Min(W - 1, x + i));
                        v += k[i + r] * f[y * W + xx];
                    }
                    o[y * W + x] = v;
                }
            return o;
        }

        // Ghost pixels: fresh < 0.02 and accumulated > 0.1; trailing = cloud within 6 px AHEAD along the content's screen motion (the place
        // the cloud just left), leading = cloud within 6 px BEHIND; shares of the frame.
        private static void GhostPixels(float[] a, float[] f, int dir, int[] win, out double ghost, out double trailing, out double leading)
        {
            int g = 0, tr = 0, le = 0;
            long area = win == null ? (long)W * H : (long)(win[2] - win[0]) * (win[3] - win[1]);
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int i = y * W + x;
                    if (!InWin(win, i)) continue;
                    if (!(f[i] < 0.02f && a[i] > 0.1f)) continue;
                    g++;
                    bool ahead = false, behind = false;
                    for (int j = 1; j <= 6; j++)
                    {
                        int xa = x + dir * j, xb = x - dir * j;
                        if (xa >= 0 && xa < W && f[y * W + xa] > 0.1f) ahead = true;
                        if (xb >= 0 && xb < W && f[y * W + xb] > 0.1f) behind = true;
                    }
                    if (ahead && !behind) tr++;
                    else if (behind && !ahead) le++;
                }
            ghost = g / (double)area;
            trailing = tr / (double)area;
            leading = le / (double)area;
        }

        private void Residual(string key, float[] a, float[] f, out double p99, out double share)
        {
            var d = new float[W * H];
            int over = 0;
            double sum = 0;
            for (int i = 0; i < W * H; i++)
            {
                d[i] = Math.Abs(a[i] - f[i]);
                sum += d[i];
                if (d[i] > 0.05f) over++;
            }
            Array.Sort(d);
            p99 = d[(int)(0.99 * (d.Length - 1))];
            share = over / (double)(W * H);
            Sink.Info(key + ".mean_abs_d_alpha", sum / (W * H));
            Sink.Info(key + ".p99_abs_d_alpha", p99);
            Sink.Info(key + ".share_over_0.05", share);
        }

        // ---------------------------------------------------------------- cover at orbit_nadir (FS3 (5); FS2-CHECK 2e)

        // Per region (by geometry: cu_high inside the high region's disc less the edge ramp, sc_deck inside the deck's ellipse less the ramp,
        // cu_field outside both plus the ramp), up to 1500 pixels within 12 deg of nadir: the GPU mean16 alpha; the CPU FINE sub-pixel cover
        // (4 x 4 sub-columns over the pixel's ground footprint at the Cu mid height, a sub-column covered when c > 0.5 at any of 16 heights
        // through both layers, footprint 0.5 m); the map target as the union 1 - (1 - Cu)(1 - Sc) of the pixel's map covers.
        // FS3-PLAUSIBILITY C4: the sub-rays run ALONG the pixel direction (4 x 4 per pixel), each type's layer sampled at 24 points along the
        // sub-ray, covered when c > 0.5 at any (union over both layers); the vertical 24-height value per type layer (the calibration's own
        // estimator) is logged beside it; the static recon's mean alpha per region (bar |recon - full-rate| <= ReconBiasBar) and the
        // per-region alpha histograms (10 bins) of the full-rate mean16. Caveat: alpha < 1 at thin edges counts optically, the reference
        // counts c > 0.5 geometrically.
        private void Cover(string key, MarchCamera cam, float[] alpha, float[] recon)
        {
            string[] names = { "cu_field", "cu_high", "sc_deck" };
            var nPx = new int[3];
            var sumA = new double[3];
            var sumRef = new double[3];
            var sumT = new double[3];
            var sumVert = new double[3];
            var sumRec = new double[3];
            var hist = new int[3, 10];
            FieldType cu = field.Types[0], sc = field.Types[1];
            double rMid = place.RadiusM + 0.5 * (cu.BaseM + cu.TopM);
            var m4 = new float[4];
            var rnd = new System.Random(5);
            Double3 nadir = (cam.Position * -1.0).Normalized;
            int tries = 0;
            while (tries++ < 200000 && (nPx[0] < 1500 || nPx[1] < 1500 || nPx[2] < 1500))
            {
                int px = rnd.Next(W), py = rnd.Next(H);
                Double3 d = cam.Ray(px + 0.5, py + 0.5);
                if (Double3.Dot(d, nadir) < Math.Cos(12.0 * Math.PI / 180.0)) continue;
                double t;
                if (!Hit(cam.Position, d, rMid, out t)) continue;
                double x, y, z;
                place.Chart(cam.Position + d * t, out x, out y, out z);
                int reg = RegionOf((float)x, (float)y);
                if (reg < 0 || nPx[reg] >= 1500) continue;
                // the pixel's ground footprint (for the vertical value): the angular pixel size x distance
                float side = (float)(t * cam.ThetaInternal);
                int hit = 0, hitV = 0;
                float clear;
                for (int sj = 0; sj < 4; sj++)
                    for (int si = 0; si < 4; si++)
                    {
                        // along the sub-ray
                        Double3 ds = cam.Ray(px + (si + 0.5) / 4.0, py + (sj + 0.5) / 4.0);
                        bool covered = false;
                        foreach (FieldType ty in field.Types)
                        {
                            double tTop, tBase;
                            if (covered || !Hit(cam.Position, ds, place.RadiusM + ty.TopM, out tTop) || !Hit(cam.Position, ds, place.RadiusM + ty.BaseM, out tBase))
                                continue;
                            for (int k = 0; k < 24 && !covered; k++)
                            {
                                double tk = tTop + (k + 0.5) / 24.0 * (tBase - tTop), qx, qy, qz;
                                place.Chart(cam.Position + ds * tk, out qx, out qy, out qz);
                                if (field.Sample((float)qx, (float)qy, (float)qz, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f) covered = true;
                            }
                        }
                        if (covered) hit++;
                        // the vertical 24-height value per type layer (the calibration's estimator), same sub-position on the ground
                        float sx = (float)x + ((si + 0.5f) / 4f - 0.5f) * side, sy = (float)y + ((sj + 0.5f) / 4f - 0.5f) * side;
                        bool coveredV = false;
                        foreach (FieldType ty in field.Types)
                            for (int k = 0; k < 24 && !coveredV; k++)
                            {
                                float zz = ty.BaseM + (k + 0.5f) / 24f * (ty.TopM - ty.BaseM);
                                if (field.Sample(sx, sy, zz, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f) coveredV = true;
                            }
                        if (coveredV) hitV++;
                    }
                field.Map.Sample((float)x, (float)y, m4);
                float a0 = alpha[py * W + px];
                nPx[reg]++;
                sumA[reg] += a0;
                if (recon != null) sumRec[reg] += recon[py * W + px];
                sumRef[reg] += hit / 16.0;
                sumVert[reg] += hitV / 16.0;
                sumT[reg] += 1.0 - (1.0 - m4[0]) * (1.0 - m4[1]);
                hist[reg, Math.Max(0, Math.Min(9, (int)(a0 * 10f)))]++;
            }
            bool pass = true, recPass = true;
            for (int r = 0; r < 3; r++)
            {
                string k = key + "." + names[r];
                Sink.Info(k + ".pixels", nPx[r]);
                if (nPx[r] < 1) continue;
                double a = sumA[r] / nPx[r], rf = sumRef[r] / nPx[r], tg = sumT[r] / nPx[r], vt = sumVert[r] / nPx[r];
                Sink.Info(k + ".gpu_mean_alpha", a);
                Sink.Info(k + ".cpu_subray_cover", rf);
                Sink.Info(k + ".cpu_vertical24_cover", vt);
                Sink.Info(k + ".map_target_union", tg);
                Sink.Info(k + ".d_gpu_vs_subray", a - rf);
                Sink.Info(k + ".d_subray_vs_target", rf - tg);
                Sink.Info(k + ".d_vertical24_vs_target", vt - tg);
                var hb = new System.Text.StringBuilder();
                int mid = 0;
                for (int b = 0; b < 10; b++)
                {
                    hb.Append(b == 0 ? "" : " ").Append((hist[r, b] / (double)nPx[r]).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
                    if (b >= 1 && b <= 8) mid += hist[r, b];
                }
                Debug.Log("WEATHERPLAYER fs3 " + k + " alpha histogram (10 bins 0..1): " + hb);
                Sink.Info(k + ".share_alpha_0.1_to_0.9", mid / (double)nPx[r]);
                pass &= Math.Abs(a - rf) <= CoverBar;
                if (r != 1) pass &= Math.Abs(rf - tg) <= CoverBar;
                if (recon != null)
                {
                    double rc = sumRec[r] / nPx[r];
                    Sink.Info(k + ".recon_mean_alpha", rc);
                    Sink.Info(k + ".d_recon_vs_gpu", rc - a);
                    recPass &= Math.Abs(rc - a) <= ReconBiasBar;
                }
            }
            Sink.Flag(key + ".bar.cover_pass", pass);
            if (recon != null) Sink.Flag(key + ".bar.recon_cover_pass", recPass);
        }

        private static int RegionOf(float x, float y)
        {
            float dh = (float)Math.Sqrt((x - FieldWeatherMap.HighX) * (x - FieldWeatherMap.HighX) + (y - FieldWeatherMap.HighY) * (y - FieldWeatherMap.HighY));
            float ex = (x - FieldWeatherMap.DeckX) / FieldWeatherMap.DeckA, ey = (y - FieldWeatherMap.DeckY) / FieldWeatherMap.DeckB;
            float de = ((float)Math.Sqrt(ex * ex + ey * ey) - 1f) * Math.Min(FieldWeatherMap.DeckA, FieldWeatherMap.DeckB);
            float ramp = FieldWeatherMap.EdgeWidthM + FieldWeatherMap.EdgeNoiseM;
            if (dh < FieldWeatherMap.HighR - ramp) return 1;
            if (de < -ramp) return 2;
            if (dh > FieldWeatherMap.HighR + ramp && de > ramp) return 0;
            return -1;
        }

        private static bool Hit(Double3 o, Double3 d, double r, out double t)
        {
            double b = Double3.Dot(o, d), c = Double3.Dot(o, o) - r * r, disc = b * b - c;
            t = 0;
            if (disc < 0) return false;
            t = -b - Math.Sqrt(disc);
            return t > 0;
        }

        // ---------------------------------------------------------------- temporal plumbing

        private void ComposeAccum(string png)
        {
            comp.SetTexture("_CloudColour", accumB);
            comp.SetTexture("_CloudStats", distB);
            Composite();
            WritePng(Read(colour), png);
            comp.SetTexture("_CloudColour", cloud);
            comp.SetTexture("_CloudStats", stats);
        }

        // One reconstruction step outside the timed loop: history accumB / distB -> accumA / distA, then swapped (accumB = newest).
        private void AccumulateStep(bool historyValid, float weight, bool pointHistory, bool box2)
        {
            cs.SetVector("_FsTemporal", new Vector4(weight, historyValid ? 1f : 0f, pointHistory ? 1f : 0f, box2 ? 1f : 0f));
            BindAccumulate(cs, accumB, distB, accumA, distA);
            cs.Dispatch(kAccum, (W + 7) / 8, (H + 7) / 8, 1);
            RenderTexture t = accumA;
            accumA = accumB;
            accumB = t;
            t = distA;
            distA = distB;
            distB = t;
        }

        private void BindAccumulate(ComputeShader c, RenderTexture hist, RenderTexture histDist, RenderTexture acc, RenderTexture accDist)
        {
            c.SetTexture(kAccum, "_MarchColour", cloud);
            c.SetTexture(kAccum, "_MarchStats", stats);
            c.SetTexture(kAccum, "_MarchDistance", merged);
            c.SetTexture(kAccum, "_FsHistory", hist);
            c.SetTexture(kAccum, "_FsHistDist", histDist);
            c.SetTexture(kAccum, "_FsAccum", acc);
            c.SetTexture(kAccum, "_FsAccumDist", accDist);
        }

        private static Double3 Double3Zero()
        {
            return new Double3(0.0, 0.0, 0.0);
        }

        private void SetInterleave(int n, int slot)
        {
            interleave = n;
            cs.SetVector("_FsInterleave", new Vector4(n, slot, 0f, 0f));
        }

        // ---------------------------------------------------------------- pipeline

        private void SetSlice(int s)
        {
            cs.SetVector("_MarchLimits", new Vector4(current.Limits[0], current.Limits[1], current.Limits[2], s));
        }

        private void Draw(CommandBuffer cmd, Material m, int pass)
        {
            cmd.DrawProcedural(Matrix4x4.identity, m, pass, MeshTopology.Triangles, 3, 1);
        }

        private void RecordInputs()
        {
            var cmd = new CommandBuffer { name = "fs3 inputs" };
            cmd.SetRenderTarget(colour, depth00);
            Draw(cmd, bg, 0);
            cmd.SetRenderTarget(colour, depthScaled);
            Draw(cmd, bg, 1);
            cmd.SetRenderTarget(merged);
            Draw(cmd, comp, 0);
            cmd.CopyTexture(colour, bgCopy);
            Graphics.ExecuteCommandBuffer(cmd);
            cmd.Release();
        }

        private void Composite()
        {
            var cmd = new CommandBuffer { name = "fs3 composite" };
            cmd.SetRenderTarget(colour, depth00);
            Draw(cmd, bg, 0);
            cmd.CopyTexture(bgCopy, colour);
            Draw(cmd, comp, 1);
            cmd.SetRenderTarget(colour);
            Draw(cmd, comp, 2);
            cmd.SetRenderTarget(new RenderTargetIdentifier[] { mv, mask }, mv);
            Draw(cmd, comp, 3);
            Graphics.ExecuteCommandBuffer(cmd);
            cmd.Release();
        }

        // The timed frame: background (untimed), merged distance, march (compact with the reconstruction), accumulate (history -> acc, no
        // copy), depth write, composite + MV. Markers 101 start, 102 merged, 106 march, 103 accumulate, 104 depth write, 105 composite + MV.
        private void Record(CommandBuffer cmd, bool recon, RenderTexture acc, RenderTexture accDist, RenderTexture hist, RenderTexture histDist)
        {
            cmd.SetRenderTarget(colour, depth00);
            Draw(cmd, bg, 0);
            cmd.SetRenderTarget(colour, depthScaled);
            Draw(cmd, bg, 1);
            WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabStart);
            cmd.SetRenderTarget(merged);
            Draw(cmd, comp, 0);
            WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabMarched);
            cmd.SetComputeVectorParam(cs, "_FsStrip", Vector4.zero);
            if (recon) cmd.DispatchCompute(cs, kMarch, (W / Cell + 7) / 8, (H / Cell + 7) / 8, 1);
            else cmd.DispatchCompute(cs, kMarch, (W + 7) / 8, (H + 7) / 8, 1);
            WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.MarchEnd);
            if (recon)
            {
                cmd.SetComputeTextureParam(cs, kAccum, "_MarchColour", cloud);
                cmd.SetComputeTextureParam(cs, kAccum, "_MarchStats", stats);
                cmd.SetComputeTextureParam(cs, kAccum, "_MarchDistance", merged);
                cmd.SetComputeTextureParam(cs, kAccum, "_FsHistory", hist);
                cmd.SetComputeTextureParam(cs, kAccum, "_FsHistDist", histDist);
                cmd.SetComputeTextureParam(cs, kAccum, "_FsAccum", acc);
                cmd.SetComputeTextureParam(cs, kAccum, "_FsAccumDist", accDist);
                cmd.DispatchCompute(cs, kAccum, (W + 7) / 8, (H + 7) / 8, 1);
            }
            WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabComposited);
            cmd.SetRenderTarget(colour, depth00);
            Draw(cmd, comp, 1);
            WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.PraecipitatioStart);
            cmd.CopyTexture(colour, bgCopy);
            cmd.SetRenderTarget(colour);
            Draw(cmd, comp, 2);
            cmd.SetRenderTarget(new RenderTargetIdentifier[] { mv, mask }, mv);
            Draw(cmd, comp, 3);
            WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.PraecipitatioEnd);
        }

        private void DispatchRows(int y0, int rows)
        {
            cs.SetVector("_FsStrip", new Vector4(0f, y0, 0f, 0f));
            cs.Dispatch(kMarch, (W + 7) / 8, (rows + 7) / 8, 1);
        }

        private double Drain()
        {
            var w = System.Diagnostics.Stopwatch.StartNew();
            AsyncGPUReadback.Request(stats, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
            return w.Elapsed.TotalSeconds;
        }

        private List<int> GrazingRows(double r)
        {
            var rows = new List<int>();
            double prev = LimbReference.SignedDistance(currentCam, W * 0.5, 0.5, r);
            for (int y = 1; y < H; y++)
            {
                double s = LimbReference.SignedDistance(currentCam, W * 0.5, y + 0.5, r);
                if (Math.Sign(s) != Math.Sign(prev)) rows.Add(y);
                prev = s;
            }
            return rows;
        }

        // PILOT: 8 strips + the grazing strips; the per-strip overhead (strips below the frame) subtracted for the timing gate.
        private double Pilot(string key, out double raw)
        {
            SetInterleave(1, 0);
            var over = new List<double>();
            for (int i = 0; i < 3; i++)
            {
                var w0 = System.Diagnostics.Stopwatch.StartNew();
                DispatchRows(H, 8);
                AsyncGPUReadback.Request(stats, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
                over.Add(w0.Elapsed.TotalSeconds);
            }
            over.Sort();
            double overhead = over[1];
            var rows = new List<int>();
            for (int i = 0; i < 8; i++) rows.Add(i * H / 8 + H / 16 - 4);
            int horizon = 0;
            foreach (double r in new[] { place.RadiusM + current.ShellTopM, place.RadiusM + current.ShellBottomM, place.RadiusM })
                foreach (int y in GrazingRows(r))
                {
                    rows.Add(Math.Max(0, Math.Min(H - 8, y - 4)));
                    horizon++;
                }
            double worst = 0;
            foreach (int y in rows)
            {
                var w = System.Diagnostics.Stopwatch.StartNew();
                DispatchRows(y, 8);
                AsyncGPUReadback.Request(stats, 0, 0, 1, y, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
                worst = Math.Max(worst, w.Elapsed.TotalSeconds);
                if (worst > 0.5) break;
            }
            cs.SetVector("_FsStrip", Vector4.zero);
            raw = worst * (H / 8.0);
            double corrected = Math.Max(0.0, worst - overhead) * (H / 8.0);
            Sink.Info(key + ".pilot_horizon_strips", horizon);
            Sink.Info(key + ".pilot_predicted_frame_s_raw", raw);
            Sink.Info(key + ".pilot_predicted_frame_s", corrected);
            return corrected;
        }

        // The frame in strips with a readback each (> StripAbortS aborts); with the interleave the compact dispatch in lattice rows.
        private bool Strips()
        {
            int n = interleave;
            int rowsTotal = (H + n - 1) / n, step = Math.Max(8, MaxRows / n), cols = (W / n + 7) / 8;
            for (int y0 = 0; y0 < rowsTotal; y0 += step)
            {
                var w = System.Diagnostics.Stopwatch.StartNew();
                int cnt = Math.Min(step, rowsTotal - y0);
                cs.SetVector("_FsStrip", new Vector4(0f, y0, 0f, 0f));
                cs.Dispatch(kMarch, cols, (cnt + 7) / 8, 1);
                int py = Math.Min(H - 1, n * y0);
                AsyncGPUReadback.Request(stats, 0, 0, 1, py, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
                if (w.Elapsed.TotalSeconds > StripAbortS)
                {
                    cs.SetVector("_FsStrip", Vector4.zero);
                    return false;
                }
            }
            cs.SetVector("_FsStrip", Vector4.zero);
            return true;
        }

        private static Vector4 V(float[] a)
        {
            return new Vector4(a[0], a[1], a[2], a[3]);
        }

        private void Upload(MarchConstants k, MarchCamera cam, MarchConstants prev, Double3 delta)
        {
            var pairs = new[]
            {
                new KeyValuePair<string, float[]>("_MarchCamHi", k.CamHi), new KeyValuePair<string, float[]>("_MarchCamLo", k.CamLo),
                new KeyValuePair<string, float[]>("_MarchCamFwd", k.CamFwd), new KeyValuePair<string, float[]>("_MarchCamRight", k.CamRight),
                new KeyValuePair<string, float[]>("_MarchCamUp", k.CamUp), new KeyValuePair<string, float[]>("_MarchTarget", k.Target),
                new KeyValuePair<string, float[]>("_MarchShellC", k.ShellC), new KeyValuePair<string, float[]>("_MarchShellR", k.ShellR),
                new KeyValuePair<string, float[]>("_MarchPlaceE", k.PlaceE), new KeyValuePair<string, float[]>("_MarchPlaceN", k.PlaceN),
                new KeyValuePair<string, float[]>("_MarchPlaceU", k.PlaceU), new KeyValuePair<string, float[]>("_MarchPlaceA", k.PlaceA),
                new KeyValuePair<string, float[]>("_MarchPlaceP", k.PlaceP), new KeyValuePair<string, float[]>("_MarchPlaceLat", k.PlaceLat),
                new KeyValuePair<string, float[]>("_MarchBounds", k.Bounds), new KeyValuePair<string, float[]>("_MarchFootprint", k.Footprint),
                new KeyValuePair<string, float[]>("_MarchStep", k.Step), new KeyValuePair<string, float[]>("_MarchLimits", k.Limits),
                new KeyValuePair<string, float[]>("_MarchLight", k.Light), new KeyValuePair<string, float[]>("_MarchOverlap", k.Overlap),
                new KeyValuePair<string, float[]>("_MarchFloor2", k.Floor2),
            };
            foreach (KeyValuePair<string, float[]> p in pairs)
            {
                cs.SetVector(p.Key, V(p.Value));
                comp.SetVector(p.Key, V(p.Value));
                bg.SetVector(p.Key, V(p.Value));
            }
            comp.SetVector("_PrevFwd", V(prev.CamFwd));
            comp.SetVector("_PrevRight", V(prev.CamRight));
            comp.SetVector("_PrevUp", V(prev.CamUp));
            comp.SetVector("_PrevDelta", new Vector4((float)delta.X, (float)delta.Y, (float)delta.Z, 1f / 60f));
            cs.SetVector("_FsPrevFwd", V(prev.CamFwd));
            cs.SetVector("_FsPrevRight", V(prev.CamRight));
            cs.SetVector("_FsPrevUp", V(prev.CamUp));
            cs.SetVector("_FsPrevDelta", new Vector4((float)delta.X, (float)delta.Y, (float)delta.Z, 0f));
            bg.SetVector("_Sky", new Vector4((float)(cam.Position.Length - place.RadiusM), 60000f, 0f, 0f));
        }

        private void CreateTargets()
        {
            colour = Rt(RenderTextureFormat.ARGBHalf, false, "fs3 target (Gamma ARGBHalf)");
            depth00 = new RenderTexture(W, H, 32, RenderTextureFormat.Depth) { name = "fs3 camera 00 depth" };
            depth00.Create();
            depthScaled = new RenderTexture(W, H, 32, RenderTextureFormat.Depth) { name = "fs3 scaled depth" };
            depthScaled.Create();
            merged = Rt(RenderTextureFormat.RFloat, false, "fs3 merged distance R32F");
            cloud = Rt(RenderTextureFormat.ARGBHalf, true, "fs3 march colour");
            stats = Rt(RenderTextureFormat.ARGBFloat, true, "fs3 march stats");
            steps = Rt(RenderTextureFormat.ARGBFloat, true, "fs3 march step bounds");
            mv = Rt(RenderTextureFormat.RGHalf, false, "fs3 motion vectors");
            mask = Rt(RenderTextureFormat.R8, false, "fs3 mask");
            bgCopy = Rt(RenderTextureFormat.ARGBHalf, false, "fs3 background copy");
            accumA = Rt(RenderTextureFormat.ARGBHalf, true, "fs3 accumulation A");
            accumB = Rt(RenderTextureFormat.ARGBHalf, true, "fs3 accumulation B");
            distA = Rt(RenderTextureFormat.RFloat, true, "fs3 accumulated distance A");
            distB = Rt(RenderTextureFormat.RFloat, true, "fs3 accumulated distance B");
            foreach (RenderTexture r in new[] { colour, depth00, depthScaled, merged, cloud, stats, steps, mv, mask, bgCopy, accumA, accumB, distA, distB })
                owned.Add(r);
            comp.SetTexture("_Depth00", depth00);
            comp.SetTexture("_DepthScaled", depthScaled);
            comp.SetTexture("_MergedDistance", merged);
            comp.SetTexture("_CloudColour", cloud);
            comp.SetTexture("_CloudStats", stats);
            comp.SetTexture("_Background", bgCopy);
            comp.SetTexture("_Final", colour);
            comp.SetVector("_MvRule", new Vector4(MotionVectorRule.FeaturelessGradient, MotionVectorRule.DifferPx, MotionVectorRule.AMin, 0f));
            comp.SetVector("_CloudVelocity", Vector4.zero);
            foreach (Material m in new[] { comp, bg })
            {
                m.SetVector("_Depth00Range", new Vector4(Near00, Far00, 0f, 0f));
                m.SetVector("_DepthScaledRange", new Vector4(NearScaled, FarScaled, (float)MarchCamera.ScaledSpaceFactor, 0f));
            }
            bg.SetVector("_Sea", Sea);
            bg.SetVector("_SkyZenith", SkyZenith);
            bg.SetVector("_SkyHorizon", SkyHorizon);
            cs.SetTexture(kMarch, "_MarchDistance", merged);
            cs.SetTexture(kMarch, "_MarchColour", cloud);
            cs.SetTexture(kMarch, "_MarchStats", stats);
            cs.SetTexture(kMarch, "_MarchSteps", steps);
            BindAccumulate(cs, accumB, distB, accumA, distA);
            float e, n, u;
            FieldSlicePoses.SunLocal(out e, out n, out u);
            Double3 sun = place.East * e + place.North * n + place.Up * u;
            bg.SetVector("_SunBody", new Vector4((float)sun.X, (float)sun.Y, (float)sun.Z, 0f));
        }

        private static RenderTexture Rt(RenderTextureFormat f, bool random, string name)
        {
            var r = new RenderTexture(W, H, 0, f, RenderTextureReadWrite.Linear) { name = name, enableRandomWrite = random, filterMode = FilterMode.Point };
            r.Create();
            return r;
        }

        private static float[] Read(RenderTexture rt)
        {
            AsyncGPUReadbackRequest req = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBAFloat);
            req.WaitForCompletion();
            if (req.hasError) throw new InvalidOperationException("readback failed: " + rt.name);
            NativeArray<float> data = req.GetData<float>();
            return data.ToArray();
        }

        // ---------------------------------------------------------------- measurements

        private static double Mean(float[] rgba, int ch)
        {
            double s = 0;
            for (int i = 0; i < W * H; i++) s += rgba[4 * i + ch];
            return s / (W * H);
        }

        private static float[] AlphaOf(float[] rgba)
        {
            var a = new float[W * H];
            for (int i = 0; i < W * H; i++) a[i] = rgba[4 * i + 3];
            return a;
        }

        private double Stats(string key, float[] st, float[] cl, float[] sb, float[] fin)
        {
            int covered = 0, capped = 0, marched = 0, nonFinite = 0, cappedMarched = 0;
            double alphaSum = 0, samples = 0, samplesCovered = 0, luma = 0;
            for (int i = 0; i < W * H; i++)
            {
                for (int c = 0; c < 4; c++)
                    if (float.IsNaN(cl[i * 4 + c]) || float.IsInfinity(cl[i * 4 + c]) || float.IsNaN(st[i * 4 + c]) || float.IsNaN(fin[i * 4 + c]) ||
                        float.IsInfinity(fin[i * 4 + c]))
                        nonFinite++;
                float a = cl[i * 4 + 3], n = st[i * 4 + 1];
                alphaSum += a;
                if (n > 0f)
                {
                    marched++;
                    samples += n;
                    if (st[i * 4 + 2] > 0f) cappedMarched++;
                }
                if (a < CoveredAlpha) continue;
                covered++;
                samplesCovered += n;
                if (st[i * 4 + 2] > 0f) capped++;
                luma += a > 1e-4f ? (0.2126 * cl[i * 4] + 0.7152 * cl[i * 4 + 1] + 0.0722 * cl[i * 4 + 2]) / a : 0;
            }
            Sink.Info(key + ".pixels_marched", marched);
            Sink.Info(key + ".pixels_cloud_covered", covered);
            Sink.Info(key + ".alpha_mean_screen", alphaSum / (W * H));
            Sink.Info(key + ".cloud_luma_mean_covered", covered > 0 ? luma / covered : 0);
            Sink.Info(key + ".samples_per_screen_pixel", samples / (W * H));
            Sink.Info(key + ".samples_covered_mean", covered > 0 ? samplesCovered / covered : 0.0);
            Sink.Info(key + ".cap_hit_share_covered", covered > 0 ? capped / (double)covered : 0.0);
            Sink.Info(key + ".cap_hit_share_marched", marched > 0 ? cappedMarched / (double)marched : 0.0);
            Sink.Info(key + ".canary_non_finite", nonFinite);
            StepLog(key, st, sb);
            return covered > 0 ? capped / (double)covered : 0.0;
        }

        private void StepLog(string key, float[] st, float[] sb)
        {
            double px = 0, samples = 0, req = 0, nA = 0, nB = 0, nC = 0, nSteps = 0;
            for (int i = 0; i < W * H; i++)
            {
                float n = st[i * 4 + 1];
                if (!(n > 0f)) continue;
                px++;
                samples += n;
                req += sb[i * 4];
                nA += sb[i * 4 + 1];
                nB += sb[i * 4 + 2];
                nC += sb[i * 4 + 3];
                nSteps += n - sb[i * 4] - st[i * 4 + 2];
            }
            string k = key + ".steps";
            Sink.Info(k + ".samples_mean", px > 0 ? samples / px : 0.0);
            Sink.Info(k + ".requeries_mean", px > 0 ? req / px : 0.0);
            Sink.Info(k + ".share_a", nSteps > 0 ? nA / nSteps : 0.0);
            Sink.Info(k + ".share_b", nSteps > 0 ? nB / nSteps : 0.0);
            Sink.Info(k + ".share_c", nSteps > 0 ? nC / nSteps : 0.0);
            Sink.Info(k + ".share_floor_end_or_skip", nSteps > 0 ? (nSteps - nA - nB - nC) / nSteps : 0.0);
        }

        private void AlphaDiff(string key, float[] a, float[] b, out double meanAbs, out double shareOver)
        {
            double max = 0, sum = 0;
            int over = 0;
            for (int i = 0; i < W * H; i++)
            {
                double d = Math.Abs(a[4 * i + 3] - b[4 * i + 3]);
                if (double.IsNaN(d)) d = 1;
                max = Math.Max(max, d);
                sum += d;
                if (d > 0.01) over++;
            }
            meanAbs = sum / (W * H);
            shareOver = over / (double)(W * H);
            Sink.Info(key + ".max_abs_d_alpha", max);
            Sink.Info(key + ".mean_abs_d_alpha", meanAbs);
            Sink.Info(key + ".share_over_0.01", shareOver);
        }

        private void WritePng(float[] rgba, string file)
        {
            var tex = new Texture2D(W, H, TextureFormat.RGBA32, false, true);
            var px = new Color32[W * H];
            for (int i = 0; i < W * H; i++)
                px[i] = new Color32(B(rgba[i * 4]), B(rgba[i * 4 + 1]), B(rgba[i * 4 + 2]), 255);
            tex.SetPixels32(px);
            tex.Apply();
            string path = Path.Combine(Output, file);
            File.WriteAllBytes(path, tex.EncodeToPNG());
            UnityEngine.Object.Destroy(tex);
            Debug.Log("WEATHERPLAYER fs3 picture (stub map, stand-in light): " + path);
        }

        private static byte B(float v)
        {
            return (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);
        }
    }
}
