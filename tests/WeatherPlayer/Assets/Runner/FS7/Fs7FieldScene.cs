using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer.Fs7
{
    // FS7 REPRODUCTION (frozen 2026-12-06 before FS8 changes the field shaders, the march loop and the field's numbers): this scene is FS7's
    // product scene as of the freeze (Runner/FieldScene.cs as fs7-field); changed: the namespace (ReDefinition.WeatherPlayer.Fs7, so CuRecipe /
    // FieldType / DensityFieldSlice / CoverKey / CoverTable / FieldColumnUnion / FieldWeatherMap / HeapRecipe / HeapTexture2D / StandInLight /
    // FieldSlicePoses / FootprintField / BillowVolume / FieldLight / FieldLightVolume / DomeCeiling / CellularNoise resolve to the FROZEN FS7
    // COPIES in Runner/FS7/), the class name (Fs7FieldScene; Runner/FieldScene.cs is now the fs8-field scene), the compute resource
    // (ReDefinitionFS7FieldMarch, the frozen FS7 shader in FS7Resources/Resources/ with the product kernels March, Accumulate, Probe, StageDump,
    // LightFill, LightProbe only, on its own copy of the march loop CloudMarchLoopFs7.cginc), and the knob fields fs6form and fs5form removed
    // with their kernels (MarchFs6Form, MarchFs5, LightFillFs5: the form-knob compute is not frozen; FieldShaders holds the one frozen asset)
    // and with the fs5form-only bindings (BindFs5, BindUnion, BindSpan, RawHeapTexture, Packed). Shared: the march includes CloudMarchCore /
    // CoverageMarch / FieldQueryProcedural (FS8 additions must default to FS7's behaviour), the composite, the tiles (WaveletNoiseTile), the
    // background shader, WeatherSceneBase and helpers (S0FieldQueryCostScene, S0MarchPoses). Output keys stay fs7.*.
    //
    // THE DENSITY-FIELD PRODUCT SCENE (DECISIONS D-FIELD-1: ONE 3D density field). The scene key is fs7-field, output lines fs7.*. The
    // frozen earlier states run as fs3-field and fs6-field (Runner/FS3 and FS6 with their own copies of the code and shaders).
    // NATIVE 1920 x 1080 off-screen targets (window 1280 x 720). Product shaders: ReDefinitionAtmospheresFieldMarch.compute with
    // CloudDensityField.cginc (dome N CloudFieldDome.cginc, field light CloudFieldLight.cginc) on the shared march loop and composite;
    // CPU twin src/Atmospheres/DensityField. Form-knob kernels (MarchFs5, MarchFs6Form, LightFillFs5) come from the test asset
    // Runner/FieldKnobsResources/Resources/ReDefinitionAtmospheresFieldMarchFs5Form.compute. Weather input: the stub map with its
    // mesoscale organisation ("stub").
    // The field light: one near tap + the light volume (LightFill kernel, 19.5 m voxels, laid and fully filled per view by LayLight, 4
    // slices per timed frame with the GPU marker 107: <cell>.ms.light_fill, inside .ms.total) inside its window, the cheap taps outside;
    // the GPU light gate (LightGate, LightProbe kernel) after the density parity.
    // Order: field build -> staged parity -> light gate -> 12 views (FieldSlicePoses.Fs4Names) -> the W-v field at low_above and
    // flight_3km -> the knob fields.
    // Per view: GUARD (drain; pilot with the overhead subtracted; > PilotSkipS raw skips; > TimedMaxS corrected not timed; strips <= H / 8
    // rows, a strip > StripAbortS aborts) -> VALUES (base, slice 0; PNG single) -> REFERENCE N_max 2048 (ReferenceViews) -> mean16 + std16
    // PNGs -> COVER at orbit_nadir (GPU mean alpha against the CPU fine sub-pixel reference and the map, per region) -> GHOST TESTS
    // (TemporalViews: static 3 x 3 floor, moving with the blur fit / ghost pixels by edge side, decay after emptying, point-sampled integer
    // control) -> TIMED cells (30 + 300 frames; per pass: merged distance, march, accumulate, depth write, composite + MV).
    // -mode scene -scene fs7-field. Output lines fs7.*. Pass bars: the constants below, written before the run.
    [WeatherScene("fs7-field")]
    public sealed class Fs7FieldScene : WeatherSceneBase
    {
        private const int W = 1920, H = 1080, DisplayH = 1080;
        private const int Warm = 30, Timed = 300, MeanSlices = 16, ProbePoints = 4096, MaxRows = H / 8;
        // TimedMaxS back to 0.25 s (FS3 phase 2 had raised it to 0.4 s): FS4 (8) fixed the pilot instead (a measured frame, see Pilot).
        private const double PilotSkipS = 4.0, StripAbortS = 0.6, TimedMaxS = 0.25;
        private const float Near00 = 0.21f, Far00 = 750000f, NearScaled = 0.2f, FarScaled = 1e9f;
        private const float CoveredAlpha = 0.01f;
        private const float ReferenceNMax = 2048f;
        // 3 x 3 reconstruction (S0-PLAN FS3 (2)): cell 3, a new-sample weight, and the slot order (own choice: consecutive slots far
        // apart; not TVC's sequence).
        private const int Cell = 3;
        private const float NewWeight = 0.25f;
        private static readonly int[] SlotOrder = { 0, 4, 8, 1, 5, 6, 2, 3, 7 };
        // Light and background values (look values, no source).
        private static readonly Vector4 SunColour = new Vector4(Mathf.PI * 1.0f, Mathf.PI * 0.97f, Mathf.PI * 0.92f, 1f);
        private static readonly Vector4 Ambient = new Vector4(0.25f, 0.30f, 0.40f, 0f);
        private static readonly Color Sea = new Color(0.06f, 0.16f, 0.30f, 1f);
        private static readonly Color SkyZenith = new Color(0.25f, 0.45f, 0.80f, 1f), SkyHorizon = new Color(0.70f, 0.80f, 0.92f, 1f);

        // PASS BARS (S0-PLAN FS3 done criterion; written before the run):
        //   base vs ref N_max 2048: cap share covered <= 1 %, mean |d alpha| <= 0.005, share |d alpha| > 0.01 <= 1 %;
        //   ghosting (decomposed): blur sigma* along the motion <= 0.5 px; residual after the blur fit p99 and share > 0.05 <= 1.5 x the
        //     static 3 x 3 floor + 0.02 / + 0.005; ghost pixels (fresh < 0.02, accumulated > 0.1) <= 0.2 % of the frame and trailing /
        //     leading <= 2; decay after emptying: max alpha < 0.02 within 2 frames; point-sampled integer control: residual p99 and share <=
        //     1.5 x floor + allowances;
        //   cover at orbit_nadir: |GPU mean alpha - CPU fine sub-pixel cover| <= 0.02 per region (pre-filter); |CPU sub-pixel cover - map
        //     target| <= 0.02 on cu_field, cu_high and sc_deck (calibration).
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
        // Rebased temporal bars (written before the run): blur excess over the static floor in quadrature, ghost
        // asymmetry share; the moving run's cell (3, or 2 for the adaptive cell) and the static floor's fitted sigma.
        private const double BlurExcessBar = 0.5, GhostAsymBar = 0.0005;
        private static readonly int[] SlotOrder2 = { 0, 3, 1, 2 };
        private int movingCell = Cell;
        private double floorSigma;
        // the static recon alpha of orbit_nadir (after priming), for the cover cell's recon mean alpha
        private float[] staticRecon;

        private static readonly Dictionary<string, string[]> Cells = new Dictionary<string, string[]>
        {
            { "ground_up", new[] { "base", "flat_light", "recon_9", "empty" } },
            { "flight_3km", new[] { "base", "flat_light", "recon_9", "lever_req0", "lever_light" } },
            { "flight_20km", new[] { "base", "flat_light", "recon_9" } },
            { "orbit_nadir", new[] { "base", "flat_light", "recon_9", "empty", "base_noon" } },
            { "orbit_slant", new[] { "base", "flat_light", "recon_9" } },
            { "limb", new[] { "base", "flat_light", "recon_9" } },
            { "ground_up_high", new[] { "base", "flat_light", "recon_9" } },
            { "ground_up_deck", new[] { "base", "flat_light", "recon_9" } },
            { "low_above", new[] { "base", "flat_light", "recon_9", "lever_req0", "lever_light" } },
            { "near_side", new[] { "base", "recon_9" } },
            { "deck_edge_above", new[] { "recon_9" } },
            { "deck_nadir", new[] { "base", "recon_9" } },
        };
        private static readonly HashSet<string> ReferenceViews = new HashSet<string>
        {
            "ground_up", "ground_up_high", "ground_up_deck", "low_above", "near_side", "flight_3km",
        };
        private static readonly HashSet<string> TemporalViews = new HashSet<string> { "flight_3km", "low_above", "orbit_nadir" };
        // FS6 KNOB FIELDS (run after W-v, see Run): name -> configure action on the rebuilt field, the views it runs at, and the views among
        // them that get the timed cells base and recon_9.
        private sealed class Knob
        {
            public readonly string Name;
            public readonly Action<DensityFieldSlice> Configure;
            public readonly string[] Views, TimedViews;

            public Knob(string name, Action<DensityFieldSlice> configure, string[] views, string[] timedViews)
            {
                Name = name;
                Configure = configure;
                Views = views;
                TimedViews = timedViews;
            }
        }

        // FROZEN FS7: no knob fields. The product's fs6form and fs5form are removed with their kernels (MarchFs6Form, MarchFs5, LightFillFs5;
        // the form-knob compute is not frozen) and their view lists; the knob loop in Run stays and runs nothing.
        private static readonly Knob[] Knobs = { };

        // FROZEN FS7: the one frozen compute (ReDefinitionFS7FieldMarch: March, Accumulate, Probe, StageDump, LightFill, LightProbe) behind
        // FieldShaders.
        private FieldShaders cs;
        // kMarch, kFill: the bound field's march and light-fill kernels (Bind)
        private int kMarch, kAccum, kProbe, kDump, kFill, kLightProbe;
        // the march kernel: March (the dome N)
        private int kMarchN6;
        // the light-fill kernel: LightFill (the dome N)
        private int kFillProduct;

        // every march kernel (bindings go to all of them)
        private int[] MarchKernels { get { return new[] { kMarchN6 }; } }
        // every light-fill kernel
        private int[] FillKernels { get { return new[] { kFillProduct }; } }
        // the light volume (FieldLightVolume's layout), the laid window and the round-robin frame counter
        private RenderTexture lightVolume;
        private FieldLightVolume lightLay;
        private int lightFrame;
        private DensityFieldSlice productField;
        // the GPU marker after the light volume's fill (segment 6 = fill ms; the march segment 106 then starts after it)
        private const int LightFillMarker = 107;
        private Material comp, bg;
        private RenderTexture colour, depth00, depthScaled, merged, cloud, stats, steps, mv, mask, bgCopy, accumA, accumB, distA, distB, reject;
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
            // FROZEN FS7: the one frozen compute asset (the product kernels; no knob asset)
            cs = FieldShaders.Load("ReDefinitionFS7FieldMarch");
            Shader compShader = Shader.Find("Hidden/ReDefinition/AtmospheresComposite");
            Shader bgShader = Shader.Find("Hidden/ReDefinition/FS1Background");
            bool ready = cs != null && compShader != null && compShader.isSupported && bgShader != null && bgShader.isSupported;
            Sink.Flag("fs7.shaders_loaded", ready);
            Sink.Flag("fs7.timers_available", WeatherGpuTimer.Start());
            if (!ready) yield break;
            kMarchN6 = cs.FindKernel(FieldShaders.Product, "March");
            kMarch = kMarchN6;
            kAccum = cs.FindKernel(FieldShaders.Product, "Accumulate");
            kProbe = cs.FindKernel(FieldShaders.Product, "Probe");
            kDump = cs.FindKernel(FieldShaders.Product, "StageDump");
            kFillProduct = cs.FindKernel(FieldShaders.Product, "LightFill");
            kFill = kFillProduct;
            kLightProbe = cs.FindKernel(FieldShaders.Product, "LightProbe");
            comp = new Material(compShader);
            bg = new Material(bgShader);

            var watch = System.Diagnostics.Stopwatch.StartNew();
            ScaleSheet sheet = Sheet(VerticalScaleVariant.WidthHorizontalSv30);
            StubI1 stub = Stub(sheet);
            field = DensityFieldSlice.Build(stub, recipe: CuRecipe.Heaps);
            productField = field;
            Sink.Info("fs7.field_build_s", watch.Elapsed.TotalSeconds);
            foreach (string line in field.UnionLog) Debug.Log("WEATHERPLAYER fs7 union calibration: " + line);
            Debug.Log("WEATHERPLAYER fs7: weather input = FS1 STUB map + FS3 mesoscale (" + StubI1.Label + "), light STAND-IN; " + StubPlace.ViewDataLine);
            SpatioTemporalBlueNoise noise = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
            yield return Frames(1);
            BindStbn(noise);
            if (!TryBind(field, "fs7.product")) yield break;
            Sink.Flag("fs7.formats_supported", formatsOk);
            if (!formatsOk)
            {
                Debug.Log("WEATHERPLAYER fs7: a texture format flag is false: the run stops (FS6 plausibility F5)");
                yield break;
            }
            cs.SetVector("_FsMeasure", Vector4.zero);
            SetInterleave(1, 0);

            bool parityOk = true;
            Parity(ref parityOk);
            yield return Frames(1);
            Sink.Flag("fs7.parity.gating_bars_pass", parityOk);
            if (!parityOk)
            {
                Debug.Log("WEATHERPLAYER fs7: a gating parity bar missed: the views are not run");
                yield break;
            }
            // the march targets first: the light gate's fill drains through the stats target (Drain)
            place = S0MarchPoses.Place;
            settings = Fs3Settings();
            CreateTargets();
            // the GPU light gate (LightGate's bars), gating like the density parity
            bool lightOk = true;
            LightGate(ref lightOk);
            yield return Frames(1);
            if (!lightOk)
            {
                Debug.Log("WEATHERPLAYER fs7: a gating light bar missed: the views are not run");
                yield break;
            }

            foreach (string view in FieldSlicePoses.Fs4Names)
            {
                IEnumerator g = Guarded("fs7." + view, View("fs7." + view, view, Region(stub), CoverUnion.DecorrelationLengthM(sheet), Cells[view]));
                while (g.MoveNext()) yield return g.Current;
                if (lightVolumeEmpty)
                {
                    Debug.Log("WEATHERPLAYER fs7: the light volume is empty after its first fill: the run stops (FS6 plausibility F5)");
                    yield break;
                }
            }

            // FS6 (A): W-v first, then the knob fields (Knobs below). The FS4 / FS5 knob fields additive, heapshape, noearly, formoff,
            // fs4form, fs3rule, k1cap2 and k2 are removed (feature removed in FS6 or question answered; k2 was never run in FS5 and stays an
            // open question, not a cell here).
            ScaleSheet sheetV = Sheet(VerticalScaleVariant.WidthVerticalSv35);
            StubI1 stubV = Stub(sheetV);
            watch.Reset();
            watch.Start();
            field = DensityFieldSlice.Build(stubV, recipe: CuRecipe.Heaps);
            Sink.Info("fs7.wv.field_build_s", watch.Elapsed.TotalSeconds);
            if (!TryBind(field, "fs7.wv")) yield break;
            foreach (string view in new[] { "low_above", "flight_3km" })
            {
                IEnumerator g = Guarded("fs7.wv." + view, View("fs7.wv." + view, view, Region(stubV), CoverUnion.DecorrelationLengthM(sheetV),
                    new[] { "base", "recon_9" }));
                while (g.MoveNext()) yield return g.Current;
            }

            // FS6 KNOB FIELDS: each knob rebuilds the field with its configure action, binds it and runs its views; a view in TimedViews gets
            // the timed cells base and recon_9, every other view the values and pictures only. Output keys fs7.knob.<name>.<view>.*.
            foreach (Knob kn in Knobs)
            {
                watch.Reset();
                watch.Start();
                // a knob without a configure action runs the product field, no rebuild
                field = kn.Configure != null ? DensityFieldSlice.Build(stub, recipe: CuRecipe.Heaps, configure: kn.Configure) : productField;
                Sink.Info("fs7.knob." + kn.Name + ".field_build_s", watch.Elapsed.TotalSeconds);
                if (!TryBind(field, "fs7.knob." + kn.Name)) yield break;
                foreach (string view in kn.Views)
                {
                    string[] knobCells = Array.IndexOf(kn.TimedViews, view) >= 0 ? new[] { "base", "recon_9" } : new string[0];
                    IEnumerator g = Guarded("fs7.knob." + kn.Name + "." + view, View("fs7.knob." + kn.Name + "." + view, view, Region(stub),
                        CoverUnion.DecorrelationLengthM(sheet), knobCells));
                    while (g.MoveNext()) yield return g.Current;
                }
            }
            foreach (UnityEngine.Object o in owned) UnityEngine.Object.Destroy(o);
            Sink.Flag("fs7.run_completed", true);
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
                    Debug.Log("WEATHERPLAYER fs7 " + key + " failed: " + e);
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
            foreach (int km in MarchKernels) cs.SetTexture(km, "_MarchStbn", stbn);
            cs.SetVector("_MarchStbnSize", new Vector4(noise.Size, noise.Size, noise.Slices, 0f));
            cs.SetVector("_MarchMeasure", Vector4.zero);
            cs.SetVector("_FsStrip", Vector4.zero);
        }

        // The CPU holds the heap texture (FS5 N) and the footprint field (dome N) as UNorm16 values with their mips. Unity 2019.4 reports
        // R16G16_UNorm / R16G16B16A16_UNorm as unsupported for sampling on D3D11 (the 16-bit UNorm TextureFormats arrived in 2020.2), so the
        // values are uploaded as exact 32-bit floats v / 65535f (RGFloat 8 bytes / RGBAFloat 16 bytes per texel, twice a UNorm16 texture's
        // memory and fetch bandwidth): the CPU twin decodes m / 65535f, so CPU and GPU read the same values; the shader reads float4
        // whatever the format. Sampling and linear filtering of the float formats are logged and gate the run.
        private static bool FloatFormatOk(UnityEngine.Experimental.Rendering.GraphicsFormat g)
        {
            return SystemInfo.IsFormatSupported(g, UnityEngine.Experimental.Rendering.FormatUsage.Sample)
                   && SystemInfo.IsFormatSupported(g, UnityEngine.Experimental.Rendering.FormatUsage.Linear);
        }

        private static float[] Unorm16ToFloat(ushort[] u)
        {
            var f = new float[u.Length];
            for (int i = 0; i < u.Length; i++) f[i] = u[i] / 65535f;
            return f;
        }

        // The footprint field with its mips, uploaded as RGBAFloat (see above).
        private Texture2D RawFootTexture(FootprintField ff)
        {
            bool footOk = FloatFormatOk(UnityEngine.Experimental.Rendering.GraphicsFormat.R32G32B32A32_SFloat);
            Sink.Flag("fs7.foot_rgbafloat_sample_linear_supported", footOk);
            formatsOk &= footOk;
            var tex = new Texture2D(ff.Size, ff.Size, TextureFormat.RGBAFloat, true, true) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear };
            for (int k = 0; k < ff.Levels && k < tex.mipmapCount; k++)
                tex.SetPixelData(Unorm16ToFloat(ff.Mips[k]), k);
            tex.Apply(false, true);
            owned.Add(tex);
            return tex;
        }

        // FS6 (8c): the billow volume, RGBA8 UNorm 3D with its box mips (the CPU's bytes).
        private Texture3D BillowTexture(BillowVolume bv)
        {
            var tex = new Texture3D(bv.Size, bv.Size, bv.Size, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear };
            for (int k = 0; k < bv.Levels; k++)
                tex.SetPixelData(bv.Mips[k], k);
            tex.Apply(false, true);
            owned.Add(tex);
            return tex;
        }

        // The dome N's textures and constants (twin DensityFieldSlice.SampleDome / FootprintField / BillowVolume).
        private void BindDome(DensityFieldSlice f, int[] kernels)
        {
            Texture2D foot = RawFootTexture(f.Foot);
            Texture3D billow = BillowTexture(f.Billow);
            foreach (int kern in kernels)
            {
                cs.SetTexture(kern, "_FsFoot", foot);
                cs.SetTexture(kern, "_FsBillow", billow);
            }
            FootprintField ff = f.Foot;
            float rf = DensityFieldSlice.RotFDeg * (float)(Math.PI / 180.0);
            cs.SetVector("_FsFootInfo", new Vector4(1f / ff.PeriodM, ff.TexelM, ff.GridM, FootprintField.GRange));
            cs.SetVector("_FsFootLevelRot", new Vector4(ff.GradMax, ff.Levels - 1, (float)Math.Cos(rf), (float)Math.Sin(rf)));
            cs.SetVector("_FsFootBand", new Vector4(ff.GMean0, f.VStepFactor, f.BandFootFactor, f.FootLodK));
            var fv = new float[24];
            for (int k = 0; k < Math.Min(12, ff.Levels); k++)
            {
                fv[k] = ff.GVariance[k];
                fv[12 + k] = ff.GCovariance[k];
            }
            var fvv = new Vector4[6];
            for (int i = 0; i < 6; i++) fvv[i] = new Vector4(fv[4 * i], fv[4 * i + 1], fv[4 * i + 2], fv[4 * i + 3]);
            cs.SetVectorArray("_FsFootVar", fvv);
            cs.SetVector("_FsBillowInfo", new Vector4(f.BillowPeriodM, f.Billow.Levels, f.Billow.Size, f.OverlapLengthM));
            // _FsDome: 5 rows per type (CloudFieldDome.cginc FS_DOME_ROWS)
            var dome = new Vector4[f.Types.Length * 5];
            for (int t = 0; t < f.Types.Length; t++)
            {
                FieldType ty = f.Types[t];
                dome[5 * t] = new Vector4(ty.FootScale, ty.FootOffsetX, ty.FootOffsetY, ty.Aspect);
                dome[5 * t + 1] = new Vector4(ty.TopLo, ty.TopE0, ty.TopGain, ty.TopFill);
                dome[5 * t + 2] = new Vector4(ty.BaseLumpM, ty.BillowAmp, ty.BandM, ty.EdgePower);
                dome[5 * t + 3] = new Vector4(ty.CurlM, ty.WispHeight, ty.BillowPeriodM, ty.SetChordM);
                dome[5 * t + 4] = new Vector4(ty.TopMid, ty.TopCoverGain, ty.RimMaxM, 0f);
                Sink.Info("fs7.dome." + ty.Name + ".billow_period_m", ty.BillowPeriodM);
                Sink.Info("fs7.dome." + ty.Name + ".rim_at_cover_half_m", DensityFieldSlice.RimM(ty, 0.5f));
            }
            cs.SetVectorArray("_FsDome", dome);
            // the threshold-cover nodes per type (FieldType.ThresholdCover; identity where not calibrated, e.g. the knob fields)
            // levels x nodes per type (FieldType.ThresholdCoverLevels x ThresholdCoverNodes = 7 x 16: 28 float4 per type)
            const int perType = FieldType.ThresholdCoverLevels * FieldType.ThresholdCoverNodes / 4;
            var thr = new Vector4[f.Types.Length * perType];
            for (int t = 0; t < f.Types.Length; t++)
            {
                var nodes = new float[FieldType.ThresholdCoverLevels * FieldType.ThresholdCoverNodes];
                for (int i = 0; i < nodes.Length; i++)
                    nodes[i] = f.Types[t].ThresholdCover != null ? f.Types[t].ThresholdCover[i]
                        : (i % FieldType.ThresholdCoverNodes) / (float)(FieldType.ThresholdCoverNodes - 1);
                for (int k = 0; k < perType; k++) thr[perType * t + k] = new Vector4(nodes[4 * k], nodes[4 * k + 1], nodes[4 * k + 2], nodes[4 * k + 3]);
                Debug.Log("WEATHERPLAYER fs7 " + f.Types[t].Name + " threshold cover nodes: " + string.Join(" ", Array.ConvertAll(nodes, v => v.ToString("0.0000"))));
            }
            cs.SetVectorArray("_FsThresholdCover", thr);
            Sink.Info("fs7.dome.foot_bake_s", ff.BakeMs / 1000.0);
            Sink.Info("fs7.dome.billow_bake_s", f.Billow.BakeMs / 1000.0);
            Sink.Info("fs7.dome.foot_period_m", ff.PeriodM);
            Sink.Info("fs7.dome.billow_period_m", f.BillowPeriodM);
        }

        private void Bind(DensityFieldSlice f)
        {
            // the march and light-fill kernels of the bound field's N; FROZEN FS7: the product (dome) N only (the knob kernels MarchFs5,
            // LightFillFs5 and MarchFs6Form are not frozen)
            kMarch = kMarchN6;
            kFill = kFillProduct;
            Sink.Info("fs7.form.fs5", f.HeapProfileForm ? 1 : 0);
            Sink.Info("fs7.form.fs6", f.ExcessDomeForm ? 1 : 0);
            BindDome(f, new[] { kMarchN6, kProbe, kDump, kFillProduct, kLightProbe });
            cs.SetVector("_FqVertical", new Vector4(f.VerticalFilterMaxM, f.GroundM, 0f, 0f));

            FieldWeatherMap m = f.Map;
            var map = new Texture2D(m.Nx, m.Ny, TextureFormat.RGBA32, false, true) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            map.SetPixelData(m.Rgba, 0);
            map.Apply(false, true);
            owned.Add(map);
            cs.SetVector("_FsMapRect", new Vector4(m.OriginXM, m.OriginYM, 1f / (m.Nx * m.TexelM), 1f / (m.Ny * m.TexelM)));
            cs.SetVector("_FsMapInfo", new Vector4(m.TexelM, m.Nx, m.Ny, FieldWeatherMap.WarpAmplitudeM));
            // Accumulate reads the map (the band of the cloud shift); an unbound texture drops the whole dispatch
            foreach (int kern in new[] { kMarchN6, kProbe, kDump, kAccum, kFillProduct, kLightProbe })
                cs.SetTexture(kern, "_FsMap", map);

            int nt = f.Types.Length;
            var layer = new Vector4[nt];
            var shape = new Vector4[nt];
            for (int t = 0; t < nt; t++)
            {
                FieldType ty = f.Types[t];
                layer[t] = new Vector4(ty.BaseM, ty.TopM, ty.KappaPerM, ty.Plateau);
                shape[t] = new Vector4(ty.WidthM, ty.DepthM, ty.LipschitzA, ty.DetailBound);
            }
            cs.SetVectorArray("_FsLayer", layer);
            cs.SetVectorArray("_FsShape", shape);
            SetTime(0f);
            SetClear(true);
            SetLight(true, FieldSlicePoses.SunElevationDeg);
            // x the field light's phase g (FieldLight.G)
            cs.SetVector("_FsPhase", new Vector4(FieldLight.G, 0f, 0f, 0f));
            cs.SetVector("_FsLightReuse", new Vector4(FieldLight.ReuseM, 0f, 0f, 0f));
            cs.SetVector("_FsSunColour", SunColour);
            cs.SetVector("_FsAmbient", Ambient);
            cs.SetVector("_FsCloudShift", Vector4.zero);
            cs.SetVector("_FsCloudShiftSc", Vector4.zero);
            cs.SetVector("_FsProbeDir", Vector4.zero);
            cs.SetVector("_MarchStep2", Vector4.zero);
            SetTemporal2(true);
            SetRequery(true);
            BindLight(f);
        }

        // ---------------------------------------------------------------- the field light and its light volume

        // The light's constants (CloudFieldLight.cginc; FieldLight / FieldLightVolume): the near tap, the cheap taps, the mu0 floor, the
        // volume's grid and z range (FieldLightVolume.ShellRange); the volume texture (128 x 128 x 32 RGHalf: 19.5 m voxels, 2 MB) bound to
        // every march kernel and LightProbe (read) and LightFill (write). The window is laid per view (LayLight).
        private void BindLight(DensityFieldSlice f)
        {
            if (lightVolume == null)
            {
                // 2019.4 has no SupportsRandomWriteOnRenderTextureFormat; typed-UAV (load / store) support of R16G16_SFloat (= RGHalf) instead
                bool rghalfOk = SystemInfo.IsFormatSupported(UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16_SFloat,
                    UnityEngine.Experimental.Rendering.FormatUsage.LoadStore);
                // logged only: Unity's table can report typed-UAV LOAD support false although the fill only STORES; the gate is RGHalf
                // render-texture support plus the volume's content against the CPU fill (LightGate), the real test of the writes
                Sink.Info("fs7.light.rghalf_loadstore_supported", rghalfOk ? 1 : 0);
                bool rghalfRt = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGHalf) && SystemInfo.supportsComputeShaders;
                Sink.Flag("fs7.light.rghalf_rendertexture_supported", rghalfRt);
                formatsOk &= rghalfRt;
                lightVolume = new RenderTexture(FieldLightVolume.GridN, FieldLightVolume.GridN, 0, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear)
                {
                    name = "fs7light volume", dimension = TextureDimension.Tex3D, volumeDepth = FieldLightVolume.GridNz,
                    enableRandomWrite = true, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
                };
                lightVolume.Create();
                owned.Add(lightVolume);
                Sink.Info("fs7.light.near_m", FieldLight.NearM);
                Sink.Info("fs7.light.volume_bytes", FieldLightVolume.GridN * FieldLightVolume.GridN * FieldLightVolume.GridNz * 4);
            }
            foreach (int km in MarchKernels) cs.SetTexture(km, "_FsLv", lightVolume);
            cs.SetTexture(kLightProbe, "_FsLv", lightVolume);
            foreach (int kf in FillKernels) cs.SetTexture(kf, "_FsLvOut", lightVolume);
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            Sink.Info("fs7.light.volume_z_base_m", zb);
            Sink.Info("fs7.light.volume_z_top_m", zt);
            cs.SetVector("_FsLvGrid", new Vector4(FieldLightVolume.VoxelM0, 0f, FieldLightVolume.GridN, FieldLightVolume.GridNz));
            cs.SetVector("_FsLvZ", new Vector4(zb, zt, FieldLightVolume.FadeVoxels, FieldLightVolume.StoreK));
            cs.SetVector("_FsLvFill", new Vector4(0f, FieldLightVolume.SlicesPerFrame, FieldLightVolume.FillTapsMax, FieldLight.MaxPathM));
            cs.SetVector("_FsLightPath", new Vector4(FieldLight.CheapNearM, FieldLight.NearM, FieldLight.CheapTaps, FieldLight.MinMu));
            lightLay = null;
        }

        // FS6 plausibility F5: the run stops on a false format flag (heap R16G16, foot RGBA16 UNorm sample, RGHalf typed UAV) and when the
        // light volume is empty after its first fill (a never-written volume reads 0 -> tau at the stored floor -> dark clouds).
        private bool formatsOk = true, lightVolumeChecked, lightVolumeEmpty;

        // One readback of the whole volume: the texels (up, down) decoded to optical depths, [k][j][i]; null on a readback error.
        private float[][] ReadLightVolume()
        {
            int nx = lightVolume.width, ny = lightVolume.height, nz = lightVolume.volumeDepth;
            AsyncGPUReadbackRequest req = AsyncGPUReadback.Request(lightVolume, 0, 0, nx, 0, ny, 0, nz);
            req.WaitForCompletion();
            if (req.hasError) return null;
            var tex = new float[nz][];
            int k = 0;
            for (int layer = 0; layer < req.layerCount; layer++)
            {
                NativeArray<ushort> d = req.GetData<ushort>(layer);
                int per = nx * ny * 2;
                for (int o = 0; o + per <= d.Length && k < nz; o += per, k++)
                {
                    var s = new float[per];
                    for (int i = 0; i < per; i++) s[i] = Mathf.HalfToFloat(d[o + i]);
                    tex[k] = s;
                }
            }
            return k == nz ? tex : null;
        }

        // After the first fill: min, mean, max of the stored values (0 = never written).
        private void CheckLightVolume(string key)
        {
            lightVolumeChecked = true;
            float[][] tex = ReadLightVolume();
            if (tex == null)
            {
                Sink.Flag("fs7.light.volume_readback_ok", false);
                lightVolumeEmpty = true;
                return;
            }
            double sum = 0.0;
            float min = float.MaxValue, max = float.MinValue;
            long n = 0;
            foreach (float[] s in tex)
                foreach (float v in s)
                {
                    if (float.IsNaN(v)) continue;
                    if (v < min) min = v;
                    if (v > max) max = v;
                    sum += v;
                    n++;
                }
            Sink.Flag("fs7.light.volume_readback_ok", true);
            Debug.Log("WEATHERPLAYER fs7 light volume first fill at " + key);
            Sink.Info("fs7.light.volume_first_fill.min", n > 0 ? min : 0f);
            Sink.Info("fs7.light.volume_first_fill.mean", n > 0 ? sum / n : 0.0);
            Sink.Info("fs7.light.volume_first_fill.max", n > 0 ? max : 0f);
            Sink.Info("fs7.light.volume_first_fill.texels", n);
            lightVolumeEmpty = n == 0 || max <= 0f;
            Sink.Flag("fs7.light.volume_not_empty", !lightVolumeEmpty);
        }

        // ---------------------------------------------------------------- the GPU light gate (twin FieldLightVolume / FieldLight)

        // BARS (written before the first run, 2026-12-06; gating like the density parity: a miss stops the run before the views). The CPU
        // twin runs with the parity's filter emulation (ParityFilterBits); differences are in transmittance T = exp(-tau) (the light's
        // effect), relative for J:
        //   (1) the volume's texels (LightFill's writes, read back) vs the CPU FillTau of the same voxels, both channels: mean |dT| <= 0.01,
        //       share |dT| > 0.05 <= 2 %;
        //   (2) the read (LightProbe: FieldLvRead at the point) vs the CPU Read over the read-back texels: mean |dT| <= 0.003 (the
        //       hardware's 8-bit trilinear weights only), window weight |dw| <= 0.01 everywhere;
        //   (3) the fill at a probe point (FieldLvFillTau at the voxel footprint) vs the CPU DirectTau: mean |dT| <= 0.01;
        //   (4) tau_s and tau_c at lit probe points (LightProbe: the near tap + the volume inside, the cheap taps outside, the band) vs the
        //       CPU SunTauVolume over the read-back texels: mean |dT_s| <= 0.01, mean |dT_c| <= 0.01, share |dT_s| > 0.05 <= 2 %;
        //   (5) J at lit probe points vs the CPU Sources x the scene's colours: mean |dJ| / J <= 0.02, share > 0.05 <= 2 %;
        //   no non-finite value anywhere; the checks must not pass on clear air: at least 100 of the 2048 texel values (1024 texels x up,
        //   down) with tau > 0.1, at least 100 lit probe points, probe points inside the window, in its fade band and outside it.
        private const double LightTexelMean = 0.01, LightTexelShare = 0.02, LightReadMean = 0.003, LightWeightMax = 0.01, LightFillMean = 0.01,
            LightTauMean = 0.01, LightTauShare = 0.02, LightJMean = 0.02, LightJShare = 0.02;
        private const int LightProbePoints = 2048, LightMinShadowed = 100, LightMinLit = 100;

        private void LightGate(ref bool ok)
        {
            // the window about low_above's chart region (the CPU tests' centre), every slice filled
            const float cx = 3000f, cy = 6000f;
            LayLightAt("fs7.light_gate", cx, cy);
            float[][] tex = ReadLightVolume();
            if (tex == null)
            {
                Sink.Flag("fs7.light_gate.readback_ok", false);
                ok = false;
                return;
            }
            field.SetFilterEmulation(ParityFilterBits, true);
            float sx = lightSun.x, sy = lightSun.y, sz = lightSun.z;
            FieldLight.Extinction ext = (x, y, z, w) =>
            {
                float clr;
                CoverageSample s = field.Sample(x, y, z, w, 0f, sx, sy, sz, 0f, out clr);
                return s.CVol * s.K;
            };
            int n = FieldLightVolume.GridN;
            Func<int, int, int, float[]> stored = (i, j, k) =>
            {
                float[] s = tex[k];
                int o = 2 * (j * n + i);
                return new[] { s[o], s[o + 1] };
            };
            var r = new System.Random(53);
            int nonFinite = 0;
            // (1) texels
            double tSum = 0;
            int tN = 0, tOver = 0, tShadowed = 0;
            for (int q = 0; q < 1024; q++)
            {
                int i = r.Next(n), j = r.Next(n), k = r.Next(FieldLightVolume.GridNz);
                float up, down;
                lightLay.FillTau(i, j, k, ext, out up, out down);
                float[] g = stored(i, j, k);
                if (float.IsNaN(g[0]) || float.IsNaN(g[1]) || float.IsInfinity(g[0]) || float.IsInfinity(g[1]))
                {
                    nonFinite++;
                    continue;
                }
                double d0 = Math.Abs(Math.Exp(-FieldLightVolume.Decode(g[0])) - Math.Exp(-up));
                double d1 = Math.Abs(Math.Exp(-FieldLightVolume.Decode(g[1])) - Math.Exp(-down));
                tSum += d0 + d1;
                tN += 2;
                if (d0 > 0.05) tOver++;
                if (d1 > 0.05) tOver++;
                if (up > 0.1f) tShadowed++;
                if (down > 0.1f) tShadowed++;
            }
            // probe points: half inside the window's core, a quarter in or near the fade band, a quarter outside; z over the shell
            var pts = new Vector4[LightProbePoints];
            float half = 0.5f * FieldLightVolume.GridN * FieldLightVolume.VoxelM0;
            for (int q = 0; q < LightProbePoints; q++)
            {
                float reach = q % 4 < 2 ? 0.85f * half : (q % 4 == 2 ? half + 2f * FieldLightVolume.VoxelM0 : 2f * half);
                float x = cx + (float)(2 * r.NextDouble() - 1) * reach, y = cy + (float)(2 * r.NextDouble() - 1) * reach;
                float z = lightLay.ZBaseM + (float)r.NextDouble() * (lightLay.ZTopM - lightLay.ZBaseM);
                pts[q] = new Vector4(x, y, z, q % 3 == 0 ? 1f : (q % 3 == 1 ? 8f : 40f));
            }
            // the view ray of J: down and toward the sun's azimuth at 30 deg below the horizon (sun behind the camera)
            var view = new Vector3(-0.866f * sx, -0.866f * sy, -0.5f);
            float vn = Mathf.Sqrt(view.x * view.x + view.y * view.y + view.z * view.z);
            view /= Math.Max(vn, 1e-6f);
            var inBuf = new ComputeBuffer(LightProbePoints, 16);
            var outBuf = new ComputeBuffer(LightProbePoints * 3, 16);
            inBuf.SetData(pts);
            cs.SetBuffer(kLightProbe, "_FsProbeIn", inBuf);
            cs.SetBuffer(kLightProbe, "_FsLightProbeOut", outBuf);
            cs.SetInt("_FsProbeCount", LightProbePoints);
            cs.SetVector("_FsLightProbeView", new Vector4(view.x, view.y, view.z, 0f));
            cs.Dispatch(kLightProbe, (LightProbePoints + 63) / 64, 1, 1);
            var gpu = new Vector4[LightProbePoints * 3];
            outBuf.GetData(gpu);
            inBuf.Release();
            outBuf.Release();
            double rSum = 0, wMax = 0, fSum = 0, sSum = 0, cSum = 0, jSum = 0;
            int rN = 0, fN = 0, sN = 0, sOver = 0, jN = 0, jOver = 0, inside = 0, band = 0, outside = 0;
            // cos theta = dot(view ray, sun) (the shader's dot(v, _FsSun.xyz)), m = -(view ray).z
            float cosT = view.x * sx + view.y * sy + view.z * sz;
            for (int q = 0; q < LightProbePoints; q++)
            {
                Vector4 p = pts[q], g0 = gpu[3 * q], g1 = gpu[3 * q + 1], g2 = gpu[3 * q + 2];
                bool finite = true;
                foreach (Vector4 g in new[] { g0, g1, g2 })
                    finite &= !(float.IsNaN(g.x) || float.IsNaN(g.y) || float.IsNaN(g.z) || float.IsNaN(g.w) || float.IsInfinity(g.x) ||
                                float.IsInfinity(g.y) || float.IsInfinity(g.z) || float.IsInfinity(g.w));
                if (!finite)
                {
                    nonFinite++;
                    continue;
                }
                // (3) the fill at the point
                float fu, fd;
                lightLay.DirectTau(ext, p.x, p.y, p.z, lightLay.VoxelM, out fu, out fd);
                fSum += Math.Abs(Math.Exp(-g0.x) - Math.Exp(-fu)) + Math.Abs(Math.Exp(-g0.y) - Math.Exp(-fd));
                fN += 2;
                // (2) the read and the window weight
                float ru, rd, rw;
                lightLay.Read(p.x, p.y, p.z, stored, out ru, out rd, out rw);
                wMax = Math.Max(wMax, Math.Abs(g1.x - rw));
                if (rw > 0f)
                {
                    rSum += Math.Abs(Math.Exp(-g0.z) - Math.Exp(-ru)) + Math.Abs(Math.Exp(-g0.w) - Math.Exp(-rd));
                    rN += 2;
                }
                if (rw >= 1f) inside++;
                else if (rw > 0f) band++;
                else outside++;
                // (4), (5) at lit points
                float extLocal = ext(p.x, p.y, p.z, p.w);
                if (!FieldLight.Lit(extLocal)) continue;
                int taps;
                float tauC;
                float tauS = FieldLight.SunTauVolume(lightLay, stored, ext, p.x, p.y, p.z, p.w, extLocal, FieldLight.NearM, out tauC, out taps);
                double ds = Math.Abs(Math.Exp(-g1.y) - Math.Exp(-tauS)), dcc = Math.Abs(Math.Exp(-g1.z) - Math.Exp(-tauC));
                sSum += ds;
                cSum += dcc;
                sN++;
                if (ds > 0.05) sOver++;
                float sun, sky;
                FieldLight.Sources(cosT, tauS, tauC, lightLay.LightZ, sz, -view.z, out sun, out sky);
                var jc = new Vector3(SunColour.x * sun + Ambient.x * sky, SunColour.y * sun + Ambient.y * sky, SunColour.z * sun + Ambient.z * sky);
                double rel = (new Vector3(g2.x, g2.y, g2.z) - jc).magnitude / Math.Max(jc.magnitude, 1e-6f);
                jSum += rel;
                jN++;
                if (rel > 0.05) jOver++;
            }
            field.SetFilterEmulation(0, true);
            double texMean = tN > 0 ? tSum / tN : 0, texShare = tN > 0 ? tOver / (double)tN : 0, readMean = rN > 0 ? rSum / rN : 0;
            double fillMean = fN > 0 ? fSum / fN : 0, sMean = sN > 0 ? sSum / sN : 0, cMean = sN > 0 ? cSum / sN : 0, sShare = sN > 0 ? sOver / (double)sN : 0;
            double jMean = jN > 0 ? jSum / jN : 0, jShare = jN > 0 ? jOver / (double)jN : 0;
            Sink.Info("fs7.light_gate.non_finite", nonFinite);
            Sink.Info("fs7.light_gate.texel_mean_abs_dT", texMean);
            Sink.Info("fs7.light_gate.texel_share_over_0.05", texShare);
            Sink.Info("fs7.light_gate.texels_with_tau_over_0.1", tShadowed);
            Sink.Info("fs7.light_gate.read_mean_abs_dT", readMean);
            Sink.Info("fs7.light_gate.window_weight_max_abs_d", wMax);
            Sink.Info("fs7.light_gate.fill_mean_abs_dT", fillMean);
            Sink.Info("fs7.light_gate.points_inside", inside);
            Sink.Info("fs7.light_gate.points_band", band);
            Sink.Info("fs7.light_gate.points_outside", outside);
            Sink.Info("fs7.light_gate.lit_points", sN);
            Sink.Info("fs7.light_gate.tau_s_mean_abs_dT", sMean);
            Sink.Info("fs7.light_gate.tau_s_share_over_0.05", sShare);
            Sink.Info("fs7.light_gate.tau_c_mean_abs_dT", cMean);
            Sink.Info("fs7.light_gate.j_mean_rel", jMean);
            Sink.Info("fs7.light_gate.j_share_over_0.05", jShare);
            bool pass = nonFinite == 0 && tShadowed >= LightMinShadowed && texMean <= LightTexelMean && texShare <= LightTexelShare &&
                        readMean <= LightReadMean && wMax <= LightWeightMax && fillMean <= LightFillMean && sN >= LightMinLit &&
                        inside > 0 && band > 0 && outside > 0 && sMean <= LightTauMean && cMean <= LightTauMean &&
                        sShare <= LightTauShare && jMean <= LightJMean && jShare <= LightJShare;
            Sink.Flag("fs7.light_gate.pass", pass);
            ok &= pass;
        }

        // The texture creation of a Bind (RawHeapTexture, RawFootTexture, the billow volume, the light volume) inside a guard: an exception
        // is logged and stops the run instead of ending it unlogged (F5).
        private bool TryBind(DensityFieldSlice f, string key)
        {
            try
            {
                Bind(f);
                return true;
            }
            catch (Exception e)
            {
                Sink.Flag(key + ".bind_ok", false);
                Debug.Log("WEATHERPLAYER fs7 " + key + " bind failed: " + e);
                return false;
            }
        }

        // Lays the volume's window for the view and fills every slice (LayLightAt). The centre: the chart point where the camera's forward ray
        // reaches the shell's middle altitude (within 1000 km; else its point nearest to that altitude), so the window holds the clouds the
        // view looks at.
        private void LayLight(string key, MarchCamera cam)
        {
            float zb, zt;
            FieldLightVolume.ShellRange(field, out zb, out zt);
            double zMid = 0.5 * (zb + zt), alt0 = cam.Position.Length - place.RadiusM, best = double.MaxValue, tBest = 0.0;
            for (double t = 0.0; t <= 1.0e6; t += 250.0)
            {
                double a = (cam.Position + cam.Forward * t).Length - place.RadiusM;
                if ((alt0 - zMid) * (a - zMid) <= 0.0)
                {
                    tBest = t;
                    break;
                }
                if (Math.Abs(a - zMid) < best)
                {
                    best = Math.Abs(a - zMid);
                    tBest = t;
                }
            }
            float cx, cy;
            current.StubChart((float)tBest, (float)cam.Forward.X, (float)cam.Forward.Y, (float)cam.Forward.Z, out cx, out cy);
            LayLightAt(key, cx, cy);
            lightDirty = false;
            if (!lightVolumeChecked) CheckLightVolume(key);
        }

        // Lays the window about the chart point (cx, cy) for the sun of the last SetLight and fills every slice (in chunks of SlicesPerFrame
        // with a drain each: the TDR guard).
        private void LayLightAt(string key, float cx, float cy)
        {
            float zb, zt;
            FieldLightVolume.ShellRange(field, out zb, out zt);
            lightLay = new FieldLightVolume(cx, cy, zb, zt, lightSun.x, lightSun.y, lightSun.z);
            cs.SetVector("_FsLvOrigin", new Vector4(lightLay.OriginX, lightLay.OriginY, 0f, 0f));
            var w = System.Diagnostics.Stopwatch.StartNew();
            for (int g = 0; g < FieldLightVolume.GridNz; g += FieldLightVolume.SlicesPerFrame)
            {
                cs.SetVector("_FsLvFill", new Vector4(g, FieldLightVolume.SlicesPerFrame, FieldLightVolume.FillTapsMax, FieldLight.MaxPathM));
                cs.Dispatch(kFill, FieldLightVolume.GridN / 8, FieldLightVolume.GridN / 8, FieldLightVolume.SlicesPerFrame);
                Drain();
            }
            Sink.Info(key + ".light.lay_centre_x_m", cx);
            Sink.Info(key + ".light.lay_centre_y_m", cy);
            Sink.Info(key + ".light.lay_full_fill_wall_s", w.Elapsed.TotalSeconds);
            lightFrame = 0;
            SetLightFill(0);
        }

        // Re-lays the current window for a changed sun (the volume holds one light direction): a cell that changes the sun calls it before
        // and after its frames.
        private void RelayLight(string key)
        {
            if (lightLay == null) return;
            LayLightAt(key, lightLay.OriginX + 0.5f * FieldLightVolume.GridN * lightLay.VoxelM, lightLay.OriginY + 0.5f * FieldLightVolume.GridN * lightLay.VoxelM);
        }

        // This frame's round-robin slices (FieldLightVolume.FirstSlice): set before the frame whose command buffer dispatches LightFill.
        private void SetLightFill(int frame)
        {
            cs.SetVector("_FsLvFill", new Vector4(FieldLightVolume.FirstSlice(frame), FieldLightVolume.SlicesPerFrame, FieldLightVolume.FillTapsMax,
                FieldLight.MaxPathM));
        }

        // One round-robin refresh outside the timed loop (the wind cells: the clouds move, the volume follows at the product's rate).
        private void LightFillStep()
        {
            if (lightLay == null) return;
            SetLightFill(lightFrame++);
            cs.Dispatch(kFill, FieldLightVolume.GridN / 8, FieldLightVolume.GridN / 8, FieldLightVolume.SlicesPerFrame);
        }

        // Temporal weight under motion (_FsTemporal2): the marched pixels' new-sample weight ramps from NewWeight to MotionWeight 0.5 over
        // MotionPx .. 2 MotionPx px / frame of the pixel's reprojection offset at its own cloud distance (Accumulate); off = fixed weight.
        // Unmarched pixels keep the history unless the distance rejection fires.
        private const float MotionWeight = 0.5f, MotionPx = 0.5f;

        private void SetTemporal2(bool on)
        {
            cs.SetVector("_FsTemporalMotion", on ? new Vector4(0f, MotionWeight, MotionPx, 0f) : Vector4.zero);
        }

        // FS5 (6): the closed-form opacity bound and a re-query only above kappa alpha_max (on); off = FS4's bisection rule (no cell since FS6).
        private void SetRequery(bool fs5)
        {
            cs.SetVector("_MarchRequery", fs5 ? new Vector4(1f, FieldColumnUnion.RequeryOvershootKappa, 0f, 0f) : Vector4.zero);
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
            cs.SetVector("_FsClear", new Vector4(DensityFieldSlice.ClearCoverMargin, DensityFieldSlice.ClearMaxM, 0f, 0f));
        }

        // the sun of the last SetLight (local frame): the light volume is laid for it (LayLightAt); lightDirty: the volume holds a timed
        // cell's own state (noon sun or empty field)
        private Vector3 lightSun;
        private bool lightDirty;

        // fieldLight false: the flat J of the flat_light cell (_FsSun.w = 0)
        private void SetLight(bool fieldLight, double sunElevationDeg)
        {
            float e, n, u;
            FieldSlicePoses.SunLocal(sunElevationDeg, out e, out n, out u);
            lightSun = new Vector3(e, n, u);
            cs.SetVector("_FsSun", new Vector4(e, n, u, fieldLight ? 1f : 0f));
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
            var stage = new Vector4[ProbePoints];
            stageBuf.GetData(stage);
            foreach (ComputeBuffer b in new[] { inBuf, outBuf, clearBuf, stageBuf, dumpBuf }) b.Release();

            int nonFinite = 0, clearViolations = 0, clearChecked = 0, fN = 0, fOver = 0, fUnexplained = 0, cN = 0, fExplainedByQ = 0;
            double cMax = 0, cSum = 0, fMeanG = 0, fMeanT = 0, fSum = 0, dHeap = 0, dCoarse = 0, dZp = 0;
            var rr = new System.Random(29);
            // the twin emulates the hardware filter's 8-bit texel and mip weights (map, footprint field, billow volume) for the parity
            // comparison only (the product field and the CPU tests stay exact)
            field.SetFilterEmulation(ParityFilterBits, true);
            for (int i = 0; i < ProbePoints; i++)
            {
                Vector4 p = pts[i];
                float clear;
                CoverageSample x = field.Sample(p.x, p.y, p.z, p.w, 0f, 0f, 0f, 1f, 0f, out clear);
                // FS5 (9): the CPU stages of THIS sample, captured before the neighbour probes below overwrite them (FS4's diagnostic line
                // printed LastQx / LastQy of the last +-1 m probe: the "1.08 m" of run 2, FS4-CHECK 1)
                float cpuX = field.LastX, cpuTh = field.LastTh, cpuQx = field.LastQx, cpuQy = field.LastQy;
                int cpuType = field.LastType;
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
                        // explained only where the CPU reproduces the GPU's c: the GPU c lies within the range of the CPU's c at the point and
                        // at +-1 m in x and y (the map warp's 8-bit filter moves q by up to 2.35 m), +-0.02. A fractional CPU c or a steep
                        // neighbourhood alone does not explain a difference.
                        float dummy;
                        float lo = x.CVol, hi = x.CVol;
                        for (int k = 0; k < 4; k++)
                        {
                            float ox = k == 0 ? 1f : (k == 1 ? -1f : 0f), oy = k == 2 ? 1f : (k == 3 ? -1f : 0f);
                            float cn = field.Sample(p.x + ox, p.y + oy, p.z, p.w, 0f, 0f, 0f, 1f, 0f, out dummy).CVol;
                            lo = Math.Min(lo, cn);
                            hi = Math.Max(hi, cn);
                        }
                        bool explained = g.x >= lo - 0.02f && g.x <= hi + 0.02f;
                        if (!explained)
                        {
                            // explained when the CPU at the GPU's own measured stage q reproduces the GPU c within the fine tolerance (0.02);
                            // every such point is logged with its q difference
                            Vector4 sq = stage[i];
                            if (sq.z != 0f || sq.w != 0f)
                            {
                                field.UseForcedQ = true;
                                field.ForcedQx = sq.z;
                                field.ForcedQy = sq.w;
                                float cq = field.Sample(p.x, p.y, p.z, p.w, 0f, 0f, 0f, 1f, 0f, out dummy).CVol;
                                field.UseForcedQ = false;
                                double dq = Math.Sqrt((cpuQx - sq.z) * (cpuQx - sq.z) + (cpuQy - sq.w) * (cpuQy - sq.w));
                                if (Math.Abs(cq - g.x) <= 0.02f)
                                {
                                    explained = true;
                                    fExplainedByQ++;
                                    Debug.Log("WEATHERPLAYER fs7 parity point " + i + " explained at the GPU's q: q difference " + dq.ToString("0.00") + " m, GPU c " + g.x
                                        + ", CPU c at its own q " + x.CVol + ", at the GPU q " + cq);
                                }
                            }
                        }
                        if (!explained)
                        {
                            fUnexplained++;
                            // FS4 run diagnosis: the unexplained point with both sides' values and the GPU stages
                            Vector4 st = stage[i];
                            Debug.Log("WEATHERPLAYER fs7 parity unexplained point " + i + ": p (" + p.x + ", " + p.y + ", " + p.z + ") w " + p.w + "; GPU c " + g.x
                                + " k " + g.y + "; CPU c " + x.CVol + " k " + x.K + "; GPU stage x " + st.x + " th " + st.y + " q (" + st.z + ", " + st.w
                                + "); CPU stage x " + cpuX + " th " + cpuTh + " q (" + cpuQx + ", " + cpuQy + ") type " + cpuType);
                        }
                    }
                }
                // FS6 (8) stage dump of the dome N at the GPU's own q (vertical ray, delta 0): the footprint read's g, the distance D and the
                // share c (twin DensityFieldSlice.DomeShare)
                Vector4 d0 = dump[i * 6], d1 = dump[i * 6 + 1], d2 = dump[i * 6 + 2], d3 = dump[i * 6 + 3], d4 = dump[i * 6 + 4], d5 = dump[i * 6 + 5];
                if (d0.w >= 0 && d2 != Vector4.zero)
                {
                    FieldType t = field.Types[(int)d0.w];
                    float cover = t.Index == 0 ? d1.x : d1.y;
                    float cShare = field.DomeShare(t, cover, d5.x, d5.y, p.z, Math.Max(p.w, 1e-6f), 0f, 0f, true);
                    dHeap = Math.Max(dHeap, Math.Abs(d2.x - field.LastFoot[0]));
                    dCoarse = Math.Max(dCoarse, Math.Abs(Math.Max(-1f, Math.Min(1f, d3.x)) - Math.Max(-1f, Math.Min(1f, field.LastQOverB))));
                    dZp = Math.Max(dZp, Math.Abs(d4.x - cShare));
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
            // FS5 1c parity diagnosis: the 8 coarse points with the largest |dc|, with both sides' stages (GPU probe stage x, th, q and the
            // stage dump's lods, sigma, threshold, table c and z_p; the CPU's x, th, q, slice and z_s / key of the same sample)
            {
                var worst = new List<KeyValuePair<double, int>>();
                for (int i = 0; i < ProbePoints; i++)
                {
                    Vector4 p = pts[i];
                    if (p.w < 64f || float.IsNaN(gpu[i].x)) continue;
                    float dummy;
                    double dc = Math.Abs(gpu[i].x - field.Sample(p.x, p.y, p.z, p.w, 0f, 0f, 0f, 1f, 0f, out dummy).CVol);
                    worst.Add(new KeyValuePair<double, int>(dc, i));
                }
                worst.Sort((a, b) => b.Key.CompareTo(a.Key));
                for (int j = 0; j < Math.Min(8, worst.Count); j++)
                {
                    int i = worst[j].Value;
                    Vector4 p = pts[i];
                    float dummy;
                    CoverageSample xs = field.Sample(p.x, p.y, p.z, p.w, 0f, 0f, 0f, 1f, 0f, out dummy);
                    Vector4 st = stage[i], d0 = dump[i * 6], d2 = dump[i * 6 + 2], d3 = dump[i * 6 + 3], d4 = dump[i * 6 + 4], d5 = dump[i * 6 + 5];
                    // FS6 (8): the dome N's stages (GPU stage: D, excess e, q; dump: lods, footprint read, D, e, dome q, billow d, share)
                    Debug.Log("WEATHERPLAYER fs7 parity coarse worst " + j + ": point " + i + " p (" + p.x + ", " + p.y + ", " + p.z + ") w " + p.w + "; |dc| "
                        + worst[j].Key.ToString("0.00000") + "; GPU c " + gpu[i].x + " stage D " + st.x + " e " + st.y + " q (" + st.z + ", " + st.w + ")"
                        + "; dump lod foot " + d0.x + " lod billow " + d0.y + " type " + d0.w + " foot (" + d2.x + ", " + d2.y + ", " + d2.z + ", " + d2.w + ") D "
                        + d3.x + " e " + d3.y + " dome q " + d3.z + " billow d " + d3.w + " share " + d4.x
                        + "; CPU c " + xs.CVol + " type " + field.LastType + " D " + field.LastX + " e " + field.LastTh + " q (" + field.LastQx + ", " + field.LastQy
                        + ") foot (" + field.LastFoot[0] + ", " + field.LastFoot[1] + ", " + field.LastFoot[2] + ", " + field.LastFoot[3] + ") dome q "
                        + field.LastDomeQ + " billow d " + field.LastDisp);
                }
            }
            double fineBias = fN > 0 ? Math.Abs(fMeanG - fMeanT) / fN : 0, fineMean = fN > 0 ? fSum / fN : 0, fineShare = fN > 0 ? fOver / (double)fN : 0;
            Sink.Info("fs7.parity.non_finite", nonFinite);
            Sink.Info("fs7.parity.coarse_mean_abs_dc", cN > 0 ? cSum / cN : 0);
            Sink.Info("fs7.parity.fine_abs_mean_bias", fineBias);
            Sink.Info("fs7.parity.fine_mean_abs_dc", fineMean);
            Sink.Info("fs7.parity.fine_share_over_0.02", fineShare);
            Sink.Info("fs7.parity.fine_unexplained", fUnexplained);
            Sink.Info("fs7.parity.fine_explained_at_gpu_q", fExplainedByQ);
            Sink.Info("fs7.parity.clear_balls_checked", clearChecked);
            Sink.Info("fs7.parity.clear_violations", clearViolations);
            Sink.Info("fs7.parity.report_only.coarse_max_abs_dc", cMax);
            // the dome N's stages at the GPU's own q: a flag of its own (it locates a parity miss; it does not stop the run). Bars written
            // before the run: the footprint read's g within StageFootBar (the 8-bit filter emulation's step on a unit-variance field), the
            // clamped D and the share within the fine parity tolerance 0.02
            Sink.Info("fs7.stage_dump.foot_g_max_abs_diff", dHeap);
            Sink.Info("fs7.stage_dump.dome_d_clamped_max_abs_diff", dCoarse);
            Sink.Info("fs7.stage_dump.share_max_abs_diff", dZp);
            Sink.Flag("fs7.stage_dump.bar_pass", dHeap <= StageFootBar && dCoarse <= 0.02 && dZp <= 0.02);
            // more than 1 % of the fine points needing the GPU-q explanation keeps the gate a hard stop
            ok = nonFinite == 0 && (cN == 0 || cSum / cN <= 2e-3) && fineBias <= 0.01 && fineMean <= 0.01 && fineShare <= 0.05 && fUnexplained == 0 &&
                 (fN == 0 || fExplainedByQ <= 0.01 * fN) &&
                 clearViolations == 0;
            ParityGrazing(pts);   // reported with its own flag; not gating the views (a miss there names the two-tap read, not the march)
            field.SetFilterEmulation(0, true);
        }

        // FS6 (4): the hardware filter's weight precision the parity twin emulates (WaveletNoiseTile.Quantise, rounded): 8 bits as in FS1
        // phase 2 option A (ExploreEightBitFilterTwinAgainstFloatTwin); the A4500's exact weight precision and rounding are not sourced
        private const int ParityFilterBits = 8;
        // the stage dump's footprint-read bar (g units)
        private const double StageFootBar = 0.02;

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
                // FS6 (4): the twin with the hardware's filter weights (set by Parity around this call)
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
            Sink.Info("fs7.parity.grazing.points_with_taps", taps);
            Sink.Info("fs7.parity.grazing.non_finite", nonFinite);
            Sink.Info("fs7.parity.grazing.abs_mean_bias", bias);
            Sink.Info("fs7.parity.grazing.mean_abs_dc", mean);
            Sink.Info("fs7.parity.grazing.share_over_0.02", share);
            bool pass = nonFinite == 0 && bias <= 0.01 && mean <= 0.01 && share <= 0.05;
            Sink.Flag("fs7.parity.grazing.pass", pass);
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
            SetLight(true, FieldSlicePoses.SunElevationDeg);
            cs.SetVector("_FsMeasure", Vector4.zero);
            cs.SetVector("_MarchMeasure", Vector4.zero);
            SetInterleave(1, 0);
            comp.SetTexture("_CloudColour", cloud);
            RecordInputs();
            // FS6 (7): the light volume's windows for this view, every slice filled
            LayLight(key, cam);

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
            viewBase = cl0;
            Composite();
            float[] st = Read(stats), sb = Read(steps), fin = Read(colour);
            double capShareCovered = Stats(key, st, cl0, sb, fin);
            WritePng(fin, key + "-single.png");
            double grainSingle = Grain(fin);
            Sink.Info(key + ".grain.single", grainSingle);
            // FS6 (9): the two-signed grain metric on the single frame (covered = the frame's cloud alpha >= CoveredAlpha)
            double g2HpSingle = 0, g2RatioSingle = 0;
            if (GrainViews.Contains(name))
            {
                var covSingle = new bool[W * H];
                for (int i = 0; i < W * H; i++) covSingle[i] = cl0[4 * i + 3] >= CoveredAlpha;
                Grain2(key + ".grain2.single", fin, covSingle, out g2HpSingle, out g2RatioSingle);
            }
            // FS4 (3): the split of the floor / segment-end / clear-skip steps (_FsMeasure.z = 1)
            cs.SetVector("_FsMeasure", new Vector4(0f, 0f, 1f, 0f));
            if (Strips()) StepSplitLog(key, Read(stats), Read(steps));
            cs.SetVector("_FsMeasure", Vector4.zero);

            // reference N_max 2048 (values only) and its bar
            if (ReferenceViews.Contains(name) && !key.Contains(".wv.") && !key.Contains(".knob."))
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
                    double grainMean = Grain(mean);
                    Sink.Info(key + ".grain.mean16", grainMean);
                    if (GrainViews.Contains(name) && !key.Contains(".knob."))
                        Sink.Flag(key + ".bar.grain_pass", grainSingle < GrainBar && grainMean < GrainBar);
                    // FS6 (9): the two-signed grain metric on mean16 (covered = mean16 cloud alpha >= CoveredAlpha); its bar only at the
                    // nadir views (Grain2BarViews), the other far views logged
                    if (GrainViews.Contains(name))
                    {
                        var covMean = new bool[W * H];
                        for (int i = 0; i < W * H; i++) covMean[i] = sA[i] / done >= CoveredAlpha;
                        double g2HpMean, g2RatioMean;
                        Grain2(key + ".grain2.mean16", mean, covMean, out g2HpMean, out g2RatioMean);
                        if (Grain2BarViews.Contains(name) && !key.Contains(".knob.") && !key.Contains(".wv."))
                            Sink.Flag(key + ".bar.grain2_pass", g2RatioSingle <= Grain2RatioSingleBar && g2RatioMean <= Grain2RatioMeanBar &&
                                g2HpSingle <= Grain2HpSingleBar && g2HpMean <= Grain2HpMeanBar);
                    }
                    // FS5 (5) FAR CONTRAST (FS4-CHECK 3: the far field read as a soft blur): the share of the covered pixels (mean16 cloud
                    // alpha >= CoveredAlpha) with 0.1 < alpha < 0.9, per far view (GrainViews), logged only (no bar)
                    if (GrainViews.Contains(name))
                    {
                        int covered = 0, mid = 0;
                        for (int i = 0; i < W * H; i++)
                        {
                            double a = sA[i] / done;
                            if (!(a >= CoveredAlpha)) continue;
                            covered++;
                            if (a > 0.1 && a < 0.9) mid++;
                        }
                        Sink.Info(key + ".far_contrast.covered_share", covered / (double)(W * H));
                        Sink.Info(key + ".far_contrast.share_alpha_0.1_to_0.9", covered > 0 ? mid / (double)covered : 0.0);
                    }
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
            if (TemporalViews.Contains(name) && !key.Contains(".wv.") && !key.Contains(".knob.") && meanAlpha != null)
            {
                IEnumerator gt = GhostTests(key, name, cam, region, lv, meanAlpha);
                while (gt.MoveNext()) yield return gt.Current;
            }

            // cover at orbit_nadir (FS3 (5); FS3-PLAUSIBILITY C4), with the static recon's mean alpha per region
            if ((name == "orbit_nadir" || name == "deck_nadir") && !key.Contains(".wv.") && meanAlpha != null)
                Cover(key + ".cover", cam, meanAlpha, staticRecon);

            // timed cells
            if (!WeatherGpuTimer.Available) yield break;
            foreach (string cell in cells)
            {
                Lever(cell, true);
                IEnumerator tc = TimedCell(key, name, cell);
                while (tc.MoveNext()) yield return tc.Current;
                Lever(cell, false);
            }
            SetClear(true);
            SetLight(true, FieldSlicePoses.SunElevationDeg);
            cs.SetVector("_FsMeasure", Vector4.zero);
            cs.SetVector("_MarchMeasure", Vector4.zero);
        }

        // One timed cell: 30 + 300 frames, per pass ms (merged distance, march, accumulate, depth write, composite + MV).
        // LEVER CELLS (full rate, timed, with the image change against the base single frame; measurement switches, restored after the cell):
        //   lever_req0  no re-query (_MarchLimits.z = 0)
        //   lever_light the J reuse distance FieldLight.ReuseM -> 16 m
        private static readonly HashSet<string> Levers = new HashSet<string> { "lever_req0", "lever_light" };
        private float[] viewBase;
        private float savedRequeries;

        private void Lever(string cell, bool on)
        {
            switch (cell)
            {
                case "lever_req0":
                    if (on)
                    {
                        savedRequeries = current.Limits[2];
                        current.Limits[2] = 0f;
                    }
                    else current.Limits[2] = savedRequeries;
                    break;
                case "lever_light":
                    cs.SetVector("_FsLightReuse", new Vector4(on ? 16f : FieldLight.ReuseM, 0f, 0f, 0f));
                    break;
            }
        }

        private IEnumerator TimedCell(string key, string name, string cell)
        {
            SetClear(true);
            SetLight(cell != "flat_light", cell == "base_noon" ? 90.0 : FieldSlicePoses.SunElevationDeg);
            cs.SetVector("_FsMeasure", new Vector4(0f, cell == "empty" ? 1f : 0f, 0f, 0f));
            bool recon = cell == "recon_9";
            string ck = key + "." + cell;
            // the cells that change the sun or empty the field re-lay the light volume for their own state; the next cell re-lays it for its
            // own (it must not read a noon or empty volume)
            bool relay = cell == "base_noon" || cell == "empty";
            if (relay || lightDirty) RelayLight(ck);
            lightDirty = relay;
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
            // FS4 (3) / (4) lever cells: the image change against the view's base single frame (the quality price of the lever)
            if (Levers.Contains(cell) && viewBase != null)
            {
                double md, so;
                float[] lever = Read(cloud);
                AlphaDiff(ck + ".vs_base", viewBase, lever, out md, out so);
            }
            Sink.Info(ck + ".drain_before_timed_s", Drain());
            // two recorded frames for the reconstruction's ping-pong (history A -> accum B, then B -> A), alternated per frame
            var cmds = new CommandBuffer[2];
            for (int b = 0; b < 2; b++)
            {
                cmds[b] = new CommandBuffer { name = "fs7timed " + b };
                Record(cmds[b], recon, b == 0 ? accumA : accumB, b == 0 ? distA : distB, b == 0 ? accumB : accumA, b == 0 ? distB : distA);
            }
            var seg = new float[8];
            // parts[6] the light volume's fill (marker 107), inside the total
            var parts = new List<double>[7];
            for (int i = 0; i < 7; i++) parts[i] = new List<double>();
            bool fill = lightLay != null;
            if (recon) cs.SetVector("_FsTemporal", new Vector4(NewWeight, 1f, 0f, 0f));
            CommandBuffer attached = null;
            for (int i = 0; i < Warm + 3 * Timed && parts[5].Count < Timed; i++)
            {
                SetSlice(i % SpatioTemporalBlueNoise.DefaultSlices);
                if (recon) SetInterleave(Cell, SlotOrder[i % (Cell * Cell)]);
                if (fill) SetLightFill(i);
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
                if (fill && seg[6] < 0f) continue;
                float fillMs = fill ? seg[6] : 0f;
                parts[0].Add(seg[1]);
                parts[1].Add(seg[5]);
                parts[2].Add(seg[2]);
                parts[3].Add(seg[3]);
                parts[4].Add(seg[4]);
                parts[5].Add(seg[1] + seg[5] + seg[2] + seg[3] + seg[4] + fillMs);
                parts[6].Add(fillMs);
            }
            if (attached != null) Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, attached);
            foreach (CommandBuffer c in cmds) c.Release();
            SetInterleave(1, 0);
            comp.SetTexture("_CloudColour", cloud);
            comp.SetTexture("_CloudStats", stats);
            SetSlice(0);
            string[] names = { "merged_distance", "march", "accumulate", "depth_write", "composite_mv", "total", "light_fill" };
            for (int i = 0; i < 7; i++)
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
            IEnumerator pr = Prime(cam);
            while (pr.MoveNext()) yield return pr.Current;
            for (int i = 0; i < 54; i++)
            {
                SetSlice((PrimeFrames + i) % SpatioTemporalBlueNoise.DefaultSlices);
                SetInterleave(Cell, SlotOrder[(PrimeFrames + i) % 9]);
                if (!Strips()) break;
                AccumulateStep(true, NewWeight, false);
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
            floorSigma = fs;
            LogReject(key + ".ghost.static_floor");
            double bias = SignedBias(floorAcc, meanAlpha);
            Sink.Info(key + ".ghost.static_floor.signed_mean_d_alpha_covered", bias);
            Sink.Flag(key + ".bar.recon_bias_pass", Math.Abs(bias) <= ReconBiasBar);
            ComposeAccum(key + "-recon_static99.png");

            // (b) moving (primed at the start pose), then the decomposition against a fresh mean16 at the final pose
            IEnumerator mv = Moving(key + ".ghost.moving", name, cam, region, lv, false, false, floorP99, floorShare, key + "-recon_moving54.png");
            while (mv.MoveNext()) yield return mv.Current;

            // (b1) orbit_nadir's orbital translation moves the clouds about 0.35 px / frame, below the motion ramp's start MotionPx: there the
            // moving run tests the static weight only. moving_fast repeats it at OrbitFastFactor x the orbital speed (above the ramp).
            if (name == "orbit_nadir")
            {
                IEnumerator mf = Moving(key + ".ghost.moving_fast", "orbit_fast", cam, region, lv, false, false, floorP99, floorShare, key + "-recon_moving54_fast.png");
                while (mf.MoveNext()) yield return mf.Current;
            }

            // (b2) the adaptive 2 x 2 march while moving (cell 2 instead of 3) at orbit_nadir and flight_3km
            if (name == "orbit_nadir" || name == "flight_3km")
            {
                movingCell = 2;
                IEnumerator m3 = Moving(key + ".ghost.moving_cell2", name, cam, region, lv, false, false, floorP99, floorShare, key + "-recon_moving54_cell2.png");
                while (m3.MoveNext()) yield return m3.Current;
                movingCell = Cell;
            }

            // (b3) R2: the wind-only cell at low_above (static camera, the band winds x WindTimeLapse, the cloud shift per band)
            if (name == "low_above")
            {
                IEnumerator wd = Moving(key + ".ghost.wind_only", "wind", cam, region, lv, false, false, floorP99, floorShare, key + "-recon_wind54.png");
                while (wd.MoveNext()) yield return wd.Current;
            }

            // (c) the point-sampled integer control (flight_3km only: a yaw about the camera's own up by exactly one pixel angle per frame;
            // judged in the centre window where the shift is within 0.05 px of 1, FS3-PLAUSIBILITY C2)
            if (name == "flight_3km")
            {
                IEnumerator ctl = Moving(key + ".ghost.control_point_int", "yaw_one_px", cam, region, lv, true, true, floorP99, floorShare,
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
                AccumulateStep(i > 0, NewWeight, false);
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
        // Primed with 45 static frames at the start pose; centre = judge only the centre window (the integer control); motion "wind" = a
        // static camera with the band winds sped up WindTimeLapse x.
        private IEnumerator Moving(string key, string motion, MarchCamera cam, OccupiedRegion region, float lv, bool pointHistory,
            bool centre, double floorP99, double floorShare, string png)
        {
            const double dt = 1.0 / 60.0;
            IEnumerator pr = Prime(cam);
            while (pr.MoveNext()) yield return pr.Current;
            bool wind = motion == "wind";
            MarchCamera prev = cam;
            MarchConstants kPrev = current;
            double rejectSum = 0;
            for (int i = 0; i < 54; i++)
            {
                if (wind)
                {
                    SetTime((float)(i * dt * WindTimeLapse));
                    SetCloudShift(i > 0 ? dt * WindTimeLapse : 0.0);
                    // FS6 (7): the light volume follows the moving clouds at the product's round-robin rate
                    LightFillStep();
                }
                MarchCamera ci = wind ? cam : MovingPose(motion, cam, i * dt, i);
                MarchConstants ki = MarchConstants.Build(ci, DisplayH, place, region, settings, lv, i % SpatioTemporalBlueNoise.DefaultSlices);
                current = ki;
                currentCam = ci;
                Upload(ki, ci, kPrev, ci.Position - prev.Position);
                RecordInputs();
                if (movingCell == 2) SetInterleave(2, SlotOrder2[i % 4]);
                else SetInterleave(Cell, SlotOrder[(PrimeFrames + i) % 9]);
                if (!Strips()) break;
                AccumulateStep(true, NewWeight, pointHistory);
                if (i >= 45) rejectSum += Mean(Read(reject), 0);
                prev = ci;
                kPrev = ki;
                if ((i & 7) == 7) yield return Frames(1);
            }
            SetInterleave(1, 0);
            Sink.Info(key + ".reject_share_last9", rejectSum / 9.0);
            float[] moved = AlphaOf(Read(accumB));
            ComposeAccum(png);
            // C2: the centre window of the integer control (+-200 px)
            int[] win = centre ? new[] { W / 2 - 200, H / 2 - 200, W / 2 + 200, H / 2 + 200 } : null;
            // fresh mean16 at the final pose; slice 0's cloud and stats give the screen motion at the cloud distance
            var fresh = new float[W * H];
            int got = 0;
            int dir = 1;
            Upload(current, currentCam, current, Double3Zero());
            RecordInputs();
            for (int s = 0; s < MeanSlices; s++)
            {
                SetSlice(s);
                if (!Strips()) break;
                float[] c = Read(cloud);
                for (int i = 0; i < W * H; i++) fresh[i] += c[4 * i + 3] / MeanSlices;
                if (s == 0)
                    dir = CloudScreenMotion(key, currentCam, wind ? cam : MovingPose(motion, cam, 52 * dt, 52), wind ? dt * WindTimeLapse : 0.0,
                        Read(stats), c);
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
                // FS4 (5) REBASED BARS (FS3-CHECK 6; written before the run): the blur EXCESS over the static floor in quadrature <= 0.5 px;
                // ghosts judged by the ASYMMETRY trailing - leading <= GhostAsymBar of the judged area (the total share reported). The FS3
                // forms are logged beside them as info.
                double excess = Math.Sqrt(Math.Max(0.0, sigma * sigma - floorSigma * floorSigma));
                Sink.Info(key + ".blur_excess_px", excess);
                Sink.Info(key + ".fs3_bar.blur_pass", sigma <= BlurBar ? 1 : 0);
                Sink.Info(key + ".fs3_bar.ghost_pixels_pass",
                    ghost <= GhostPixelBar && (trailing < AsymFloor || trailing <= GhostAsym * Math.Max(leading, 1e-5)) ? 1 : 0);
                Sink.Flag(key + ".bar.blur_excess_pass", excess <= BlurExcessBar);
                Sink.Flag(key + ".bar.residual_pass", residualOk);
                Sink.Flag(key + ".bar.ghost_asymmetry_pass", trailing - leading <= GhostAsymBar);
            }
            if (wind)
            {
                SetTime(0f);
                SetCloudShift(0.0);
                // FS6 (7): the volume back at time 0 (all slices)
                for (int s = 0; s < FieldLightVolume.GridNz / FieldLightVolume.SlicesPerFrame; s++) LightFillStep();
            }
            BackToPose(cam, region, lv);
        }

        // 45 static recon frames at the view's pose from a cold history.
        private IEnumerator Prime(MarchCamera cam)
        {
            Upload(current, cam, current, Double3Zero());
            RecordInputs();
            for (int i = 0; i < PrimeFrames; i++)
            {
                SetSlice(i % SpatioTemporalBlueNoise.DefaultSlices);
                SetInterleave(Cell, SlotOrder[i % 9]);
                if (!Strips()) break;
                AccumulateStep(i > 0, NewWeight, false);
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
            cs.SetVector("_FsCloudShiftSc", new Vector4((float)scS.X, (float)scS.Y, (float)scS.Z, 0f));
        }

        // FS6 (3) (FS5-CHECK 3d: FS5 measured the motion at a point 20 km ahead, ~5 x the cloud motion at orbit_nadir): the content's screen
        // motion per frame AT THE CLOUD DISTANCE, the same quantity that drives the Accumulate weight ramp. Per cloudy pixel of the final pose
        // c1 (every 2nd pixel per axis; alpha >= CoveredAlpha, finite d_c = _MarchStats.x), its cloud point c1.Position + ray x d_c is
        // projected into the previous pose c0; with windDtS > 0 (wind-only cell, c0 = c1) the point is first moved back by its band's shift
        // over windDtS (the band with the larger map cover at the point, as Accumulate). Logged: the alpha-weighted mean signed x / y and
        // mean length (px / frame), and the share of cloudy pixels at or above MotionPx (where the ramp starts). Returns the sign of the mean
        // x motion (the trailing side of the ghost-pixel split).
        private int CloudScreenMotion(string key, MarchCamera c1, MarchCamera c0, double windDtS, float[] st, float[] cl)
        {
            double sw = 0, sx = 0, sy = 0, sl = 0;
            int n = 0, over = 0;
            var m4 = new float[4];
            Double3 cuS = Double3Zero(), scS = Double3Zero();
            if (windDtS > 0.0)
            {
                FieldType sc = field.Types[1];
                cuS = CuShiftPerFrame(windDtS);
                scS = place.East * (sc.WindEastMs * windDtS) + place.North * (sc.WindNorthMs * windDtS);
            }
            for (int py = 0; py < H; py += 2)
                for (int px = 0; px < W; px += 2)
                {
                    int i = py * W + px;
                    float a = cl[4 * i + 3], dc = st[4 * i];
                    if (!(a >= CoveredAlpha) || !(dc > 0f) || !(dc < 1e29f)) continue;
                    Double3 p = c1.Position + c1.Ray(px + 0.5, py + 0.5) * dc;
                    if (windDtS > 0.0)
                    {
                        double x, y, z;
                        place.Chart(p, out x, out y, out z);
                        field.Map.Sample((float)x, (float)y, m4);
                        p = p - (m4[1] > m4[0] ? scS : cuS);
                    }
                    double qx, qy;
                    if (!c0.Project(p - c0.Position, out qx, out qy)) continue;
                    double dx = px + 0.5 - qx, dy = py + 0.5 - qy, len = Math.Sqrt(dx * dx + dy * dy);
                    sw += a;
                    sx += a * dx;
                    sy += a * dy;
                    sl += a * len;
                    n++;
                    if (len >= MotionPx) over++;
                }
            double mx = sw > 0 ? sx / sw : 0.0;
            Sink.Info(key + ".screen_motion.cloud_pixels", n);
            Sink.Info(key + ".screen_motion_px_per_frame", mx);
            Sink.Info(key + ".screen_motion.mean_y_px_per_frame", sw > 0 ? sy / sw : 0.0);
            Sink.Info(key + ".screen_motion.mean_length_px_per_frame", sw > 0 ? sl / sw : 0.0);
            Sink.Info(key + ".screen_motion.share_at_or_above_ramp_start", n > 0 ? over / (double)n : 0.0);
            return mx >= 0 ? 1 : -1;
        }

        // FS4 (5): the share of pixels whose distance rejection fired in the last Accumulate.
        private void LogReject(string key)
        {
            Sink.Info(key + ".reject_share_last", Mean(Read(reject), 0));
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

        // flight_3km a yaw of 30 deg/s; low_above a lateral pass at 100 m/s; orbit_nadir the orbital translation, orbit_fast OrbitFastFactor x
        // that; yaw_one_px exactly one pixel angle per frame at the screen centre (the integer control).
        private const double OrbitFastFactor = 4.0;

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
            return cam.At(cam.Position + east * (S0MarchPoses.OrbitSpeedMs * (name == "orbit_fast" ? OrbitFastFactor : 1.0) * t));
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

        // FS5 (3) (FS4-CHECK 2d: on the 0.25 px grid the 0.5 px excess bar could pass only at exactly sigma 0.5): the 0.25 px grid, then a
        // 0.05 px grid within +-0.25 px of its minimum; sigma* is the parabola vertex through the fine minimum and its two neighbours
        // (clamped to them), the residual is taken at the fine minimum.
        private static void BlurFit(float[] a, float[] f, int[] win, out double sigma, out double p99, out double share)
        {
            double best = double.MaxValue, bestS = 0;
            float[] bestConv = f;
            var fits = new SortedDictionary<double, double>();
            // (out parameters cannot be captured by a lambda: the best sigma is kept in bestS)
            Func<double, float[]> eval = s =>
            {
                float[] g = s > 1e-9 ? BlurX(f, s) : f;
                double sum = 0;
                for (int i = 0; i < W * H; i++)
                    if (InWin(win, i)) sum += Math.Abs(a[i] - g[i]);
                fits[Math.Round(s, 3)] = sum;
                if (sum < best)
                {
                    best = sum;
                    bestS = s;
                    bestConv = g;
                }
                return g;
            };
            for (int k = 0; k <= 16; k++) eval(0.25 * k);
            double coarse = bestS;
            for (int k = -4; k <= 4; k++)
            {
                double s = Math.Round(coarse + 0.05 * k, 3);
                if (s < 0 || s > 4.0001 || fits.ContainsKey(s)) continue;
                eval(s);
            }
            double sFine = bestS;
            sigma = sFine;
            double sl = Math.Round(sFine - 0.05, 3), sr = Math.Round(sFine + 0.05, 3);
            double fl, fr, fc = fits[Math.Round(sFine, 3)];
            if (fits.TryGetValue(sl, out fl) && fits.TryGetValue(sr, out fr))
            {
                double den = fl - 2 * fc + fr;
                if (den > 0) sigma = Math.Max(sl, Math.Min(sr, sFine + 0.05 * 0.5 * (fl - fr) / den));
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
                Debug.Log("WEATHERPLAYER fs7 " + k + " alpha histogram (10 bins 0..1): " + hb);
                Sink.Info(k + ".share_alpha_0.1_to_0.9", mid / (double)nPx[r]);
                pass &= Math.Abs(a - rf) <= CoverBar;
                // every region, cu_high included: the threshold calibration (DensityFieldSlice.CalibrateThreshold) targets every map cover
                pass &= Math.Abs(rf - tg) <= CoverBar;
                if (recon != null)
                {
                    double rc = sumRec[r] / nPx[r];
                    Sink.Info(k + ".recon_mean_alpha", rc);
                    Sink.Info(k + ".d_recon_vs_gpu", rc - a);
                    recPass &= Math.Abs(rc - a) <= ReconBiasBar;
                }
            }
            if (key.Contains(".knob.")) Sink.Info(key + ".cover_pass_info", pass ? 1 : 0);
            else Sink.Flag(key + ".bar.cover_pass", pass);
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
        private void AccumulateStep(bool historyValid, float weight, bool pointHistory)
        {
            cs.SetVector("_FsTemporal", new Vector4(weight, historyValid ? 1f : 0f, pointHistory ? 1f : 0f, 0f));
            BindAccumulate(cs, accumB, distB, accumA, distA);
            cs.Dispatch(kAccum, (W + 7) / 8, (H + 7) / 8, 1);
            RenderTexture t = accumA;
            accumA = accumB;
            accumB = t;
            t = distA;
            distA = distB;
            distB = t;
        }

        private void BindAccumulate(FieldShaders c, RenderTexture hist, RenderTexture histDist, RenderTexture acc, RenderTexture accDist)
        {
            c.SetTexture(kAccum, "_MarchColour", cloud);
            c.SetTexture(kAccum, "_MarchStats", stats);
            c.SetTexture(kAccum, "_MarchDistance", merged);
            c.SetTexture(kAccum, "_FsHistory", hist);
            c.SetTexture(kAccum, "_FsHistDist", histDist);
            c.SetTexture(kAccum, "_FsAccum", acc);
            c.SetTexture(kAccum, "_FsAccumDist", accDist);
            c.SetTexture(kAccum, "_FsRejectOut", reject);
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
            var cmd = new CommandBuffer { name = "fs7inputs" };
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
            var cmd = new CommandBuffer { name = "fs7composite" };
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
        // FS6 (7): in the volume light mode the light volume's fill (FieldLightVolume.SlicesPerFrame slices) between 102 and the march,
        // marker 107 after it.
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
            // this frame's round-robin slices of the light volume (_FsLvFill set per frame by SetLightFill), its own marker
            if (lightLay != null)
            {
                cmd.DispatchCompute(cs.Of(kFill), cs.Index(kFill), FieldLightVolume.GridN / 8, FieldLightVolume.GridN / 8, FieldLightVolume.SlicesPerFrame);
                WeatherGpuTimer.Mark(cmd, LightFillMarker);
            }
            // the march kernel's own compute (the knob compute for a knob kernel), which holds the same uniforms (FieldShaders)
            ComputeShader csM = cs.Of(kMarch), csA = cs.Of(kAccum);
            int iM = cs.Index(kMarch), iA = cs.Index(kAccum);
            cmd.SetComputeVectorParam(csM, "_FsStrip", Vector4.zero);
            if (recon) cmd.DispatchCompute(csM, iM, (W / Cell + 7) / 8, (H / Cell + 7) / 8, 1);
            else cmd.DispatchCompute(csM, iM, (W + 7) / 8, (H + 7) / 8, 1);
            WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.MarchEnd);
            if (recon)
            {
                cmd.SetComputeTextureParam(csA, iA, "_MarchColour", cloud);
                cmd.SetComputeTextureParam(csA, iA, "_MarchStats", stats);
                cmd.SetComputeTextureParam(csA, iA, "_MarchDistance", merged);
                cmd.SetComputeTextureParam(csA, iA, "_FsHistory", hist);
                cmd.SetComputeTextureParam(csA, iA, "_FsHistDist", histDist);
                cmd.SetComputeTextureParam(csA, iA, "_FsAccum", acc);
                cmd.SetComputeTextureParam(csA, iA, "_FsAccumDist", accDist);
                cmd.SetComputeTextureParam(csA, iA, "_FsRejectOut", reject);
                cmd.DispatchCompute(csA, iA, (W + 7) / 8, (H + 7) / 8, 1);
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

        // PILOT (FS4 (8); FS3-CHECK 2: the FS3 pilot took the WORST 8-row strip x 135 and over-predicted 6-40 x, being noise-dominated by
        // per-dispatch / readback latency). Now a MEASUREMENT of the whole frame in strips: a warm empty dispatch, the overhead = the median of
        // 5 empty dispatches + readbacks (rows below the frame), then the frame in MaxRows-row strips (each with a readback, any strip >
        // StripAbortS stops it: the TDR guard); predicted = sum of (strip time - overhead). raw = the plain sum. The margin to TimedMaxS logged.
        private double Pilot(string key, out double raw)
        {
            SetInterleave(1, 0);
            DispatchRows(H, 8);
            AsyncGPUReadback.Request(stats, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
            var over = new List<double>();
            for (int i = 0; i < 5; i++)
            {
                var w0 = System.Diagnostics.Stopwatch.StartNew();
                DispatchRows(H, 8);
                AsyncGPUReadback.Request(stats, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
                over.Add(w0.Elapsed.TotalSeconds);
            }
            over.Sort();
            double overhead = over[2];
            int horizon = 0;
            foreach (double r in new[] { place.RadiusM + current.ShellTopM, place.RadiusM + current.ShellBottomM, place.RadiusM })
                horizon += GrazingRows(r).Count;
            double sum = 0, corrected = 0;
            for (int y0 = 0; y0 < H; y0 += MaxRows)
            {
                int cnt = Math.Min(MaxRows, H - y0);
                var w = System.Diagnostics.Stopwatch.StartNew();
                DispatchRows(y0, cnt);
                AsyncGPUReadback.Request(stats, 0, 0, 1, y0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
                double s = w.Elapsed.TotalSeconds;
                sum += s;
                corrected += Math.Max(0.0, s - overhead);
                if (s > StripAbortS)
                {
                    // a strip over the abort limit: the frame is reported as over the skip limit
                    sum = Math.Max(sum, 2.0 * PilotSkipS);
                    corrected = Math.Max(corrected, 2.0 * PilotSkipS);
                    break;
                }
            }
            cs.SetVector("_FsStrip", Vector4.zero);
            raw = sum;
            Sink.Info(key + ".pilot_horizon_rows", horizon);
            Sink.Info(key + ".pilot_overhead_s", overhead);
            Sink.Info(key + ".pilot_predicted_frame_s_raw", raw);
            Sink.Info(key + ".pilot_predicted_frame_s", corrected);
            Sink.Info(key + ".pilot_margin_to_timed_max", TimedMaxS / Math.Max(corrected, 1e-6));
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
            colour = Rt(RenderTextureFormat.ARGBHalf, false, "fs7target (Gamma ARGBHalf)");
            depth00 = new RenderTexture(W, H, 32, RenderTextureFormat.Depth) { name = "fs7camera 00 depth" };
            depth00.Create();
            depthScaled = new RenderTexture(W, H, 32, RenderTextureFormat.Depth) { name = "fs7scaled depth" };
            depthScaled.Create();
            merged = Rt(RenderTextureFormat.RFloat, false, "fs7merged distance R32F");
            cloud = Rt(RenderTextureFormat.ARGBHalf, true, "fs7march colour");
            stats = Rt(RenderTextureFormat.ARGBFloat, true, "fs7march stats");
            steps = Rt(RenderTextureFormat.ARGBFloat, true, "fs7march step bounds");
            mv = Rt(RenderTextureFormat.RGHalf, false, "fs7motion vectors");
            mask = Rt(RenderTextureFormat.R8, false, "fs7mask");
            bgCopy = Rt(RenderTextureFormat.ARGBHalf, false, "fs7background copy");
            accumA = Rt(RenderTextureFormat.ARGBHalf, true, "fs7accumulation A");
            accumB = Rt(RenderTextureFormat.ARGBHalf, true, "fs7accumulation B");
            distA = Rt(RenderTextureFormat.RFloat, true, "fs7accumulated distance A");
            distB = Rt(RenderTextureFormat.RFloat, true, "fs7accumulated distance B");
            reject = Rt(RenderTextureFormat.RFloat, true, "fs7reject flags");
            foreach (RenderTexture r in new[] { colour, depth00, depthScaled, merged, cloud, stats, steps, mv, mask, bgCopy, accumA, accumB, distA, distB, reject })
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
            // the march kernels (FROZEN FS7: the product dome N's March only)
            foreach (int km in MarchKernels)
            {
                cs.SetTexture(km, "_MarchDistance", merged);
                cs.SetTexture(km, "_MarchColour", cloud);
                cs.SetTexture(km, "_MarchStats", stats);
                cs.SetTexture(km, "_MarchSteps", steps);
            }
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

        // FS4 (3): the split of the uncounted steps (floor, segment end) and the steps lengthened by a clear skip, as shares of all steps.
        private void StepSplitLog(string key, float[] st, float[] s2)
        {
            double fl = 0, end = 0, skip = 0, nSteps = 0;
            for (int i = 0; i < W * H; i++)
            {
                float n = st[i * 4 + 1];
                if (!(n > 0f)) continue;
                fl += s2[i * 4];
                end += s2[i * 4 + 1];
                skip += s2[i * 4 + 2];
                nSteps += n;
            }
            string k = key + ".steps.split";
            Sink.Info(k + ".share_floor", nSteps > 0 ? fl / nSteps : 0.0);
            Sink.Info(k + ".share_segment_end", nSteps > 0 ? end / nSteps : 0.0);
            Sink.Info(k + ".share_clear_skip", nSteps > 0 ? skip / nSteps : 0.0);
        }

        // FS3-CHECK 3 GRAIN METRIC (FS4 (1)): the share of pixels whose display luminance is more than 40 / 255 above the mean of their 5 x 5
        // neighbourhood (deterministic 1-2 px grains; measured on the single frame and on mean16).
        private const double GrainBar = 0.01;
        private static readonly HashSet<string> GrainViews = new HashSet<string> { "orbit_nadir", "orbit_slant", "limb", "flight_20km", "deck_nadir" };

        private static double Grain(float[] rgba)
        {
            var l = new float[W * H];
            for (int i = 0; i < W * H; i++) l[i] = 0.2126f * rgba[4 * i] + 0.7152f * rgba[4 * i + 1] + 0.0722f * rgba[4 * i + 2];
            // 5 x 5 box mean by separable sums
            var hs = new float[W * H];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    float s = 0f;
                    int n = 0;
                    for (int d = -2; d <= 2; d++)
                    {
                        int xx = x + d;
                        if (xx < 0 || xx >= W) continue;
                        s += l[y * W + xx];
                        n++;
                    }
                    hs[y * W + x] = s / n;
                }
            int over = 0, all = 0;
            for (int y = 2; y < H - 2; y++)
                for (int x = 2; x < W - 2; x++)
                {
                    float s = 0f;
                    for (int d = -2; d <= 2; d++) s += hs[(y + d) * W + x];
                    all++;
                    if (l[y * W + x] - s / 5f > 40f / 255f) over++;
                }
            return all > 0 ? over / (double)all : 0;
        }

        // TWO-SIGNED GRAIN METRIC (the one-signed metric above misses orbit speckle, mostly dark pits and +-10-30 / 255 flecks).
        // L = the display luminance as above, clamped to [0, 1] (= the PNG values); box_k = the k x k mean (separable, edge
        // window renormalised); T_k = box_k applied twice. Over the covered pixels (cloud alpha >= CoveredAlpha) at least Grain2Margin px from
        // the frame edge:
        //   hp_rms        RMS of (L - box_5(L)) x 255 (the old metric's 5 x 5 mean, both signs, as energy)
        //   fine_rms      RMS of (L - T_3(L)) x 255          (periods ~2-6 px: 1-2 px features)
        //   coarse_rms    RMS of (T_5(L) - T_17(L)) x 255    (periods ~10-40 px: 8-16 px features)
        //   band_ratio    fine_rms^2 / coarse_rms^2 (band power ratio)
        // Offline calibration on the FS3 / FS4 / FS5 PNGs (orbit_nadir single / mean16): FS3 salt hp 25.9 / 25.7, ratio 1.14 / 1.12; FS4 soft
        // 3.3 / 2.9, 0.042 / 0.027; FS5 speckle 7.8 / 6.7, 0.102 / 0.064 (deck_nadir the same within 0.1 / 0.001).
        // BARS (written before the run; orbit_nadir and deck_nadir only): at the geometric mean of FS4 (no speckle seen) and FS5 (speckle
        // seen) per frame kind: band_ratio single <= 0.065, mean16 <= 0.042; hp_rms single <= 5.1, mean16 <= 4.4.
        // LIMITS OF THIS BAR: it is calibrated on pictures of OTHER fields (the FS4 / FS5 N, not the dome N), so its numbers carry those
        // fields' content; it bounds speckle only, and a picture also passes by having less fine content (blur or a smoother field).
        // Softness is read from coarse_rms and far_contrast (logged), and the pictures go to the owner; a pass is no look verdict.
        // orbit_slant / limb / flight_20km: logged without a bar (FS4 and FS5 do not separate there; flight_20km is dominated by resolved
        // small heaps, a content question that needs a real-cloud reference value).
        private const int Grain2Margin = 16;
        private const double Grain2RatioSingleBar = 0.065, Grain2RatioMeanBar = 0.042, Grain2HpSingleBar = 5.1, Grain2HpMeanBar = 4.4;
        private static readonly HashSet<string> Grain2BarViews = new HashSet<string> { "orbit_nadir", "deck_nadir" };

        private void Grain2(string key, float[] rgba, bool[] covered, out double hpRms, out double ratio)
        {
            var l = new float[W * H];
            for (int i = 0; i < W * H; i++)
            {
                float v = 0.2126f * rgba[4 * i] + 0.7152f * rgba[4 * i + 1] + 0.0722f * rgba[4 * i + 2];
                l[i] = float.IsNaN(v) ? 0f : Mathf.Clamp01(v);
            }
            float[] b5 = BoxMean(l, 5), t3 = BoxMean(BoxMean(l, 3), 3), t5 = BoxMean(b5, 5), t17 = BoxMean(BoxMean(l, 17), 17);
            double sHp = 0, sFine = 0, sCoarse = 0;
            int n = 0;
            for (int y = Grain2Margin; y < H - Grain2Margin; y++)
                for (int x = Grain2Margin; x < W - Grain2Margin; x++)
                {
                    int i = y * W + x;
                    if (!covered[i]) continue;
                    double hp = l[i] - b5[i], fine = l[i] - t3[i], coarse = t5[i] - t17[i];
                    sHp += hp * hp;
                    sFine += fine * fine;
                    sCoarse += coarse * coarse;
                    n++;
                }
            hpRms = n > 0 ? Math.Sqrt(sHp / n) * 255.0 : 0.0;
            double fineRms = n > 0 ? Math.Sqrt(sFine / n) * 255.0 : 0.0, coarseRms = n > 0 ? Math.Sqrt(sCoarse / n) * 255.0 : 0.0;
            ratio = sCoarse > 0 ? sFine / sCoarse : 0.0;
            Sink.Info(key + ".covered_pixels", n);
            Sink.Info(key + ".hp_rms", hpRms);
            Sink.Info(key + ".fine_rms", fineRms);
            Sink.Info(key + ".coarse_rms", coarseRms);
            Sink.Info(key + ".band_ratio", ratio);
        }

        // The k x k box mean (k odd) of a W x H image, separable running sums; at the edges the window is cut and renormalised.
        private static float[] BoxMean(float[] a, int k)
        {
            int r = k / 2;
            var t = new float[W * H];
            var o = new float[W * H];
            for (int y = 0; y < H; y++)
            {
                int row = y * W;
                double s = 0;
                for (int x = 0; x <= Math.Min(r, W - 1); x++) s += a[row + x];
                for (int x = 0; x < W; x++)
                {
                    t[row + x] = (float)(s / (Math.Min(W - 1, x + r) - Math.Max(0, x - r) + 1));
                    if (x + r + 1 < W) s += a[row + x + r + 1];
                    if (x - r >= 0) s -= a[row + x - r];
                }
            }
            for (int x = 0; x < W; x++)
            {
                double s = 0;
                for (int y = 0; y <= Math.Min(r, H - 1); y++) s += t[y * W + x];
                for (int y = 0; y < H; y++)
                {
                    o[y * W + x] = (float)(s / (Math.Min(H - 1, y + r) - Math.Max(0, y - r) + 1));
                    if (y + r + 1 < H) s += t[(y + r + 1) * W + x];
                    if (y - r >= 0) s -= t[(y - r) * W + x];
                }
            }
            return o;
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
            Debug.Log("WEATHERPLAYER fs7 picture (stub map, stand-in light): " + path);
        }

        private static byte B(float v)
        {
            return (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);
        }

        // FROZEN FS7: the field's ONE frozen compute asset (ReDefinitionFS7FieldMarch: March, Accumulate, Probe, StageDump, LightFill,
        // LightProbe) behind the product scene's FieldShaders interface (the form-knob asset of the product is not frozen). A kernel handle is
        // asset x AssetStride + the kernel's index in that asset (the asset is named explicitly in FindKernel). Unity keeps uniforms per
        // ComputeShader, so every uniform is set on ALL assets; textures, buffers and dispatches go to the kernel's own asset.
        private sealed class FieldShaders
        {
            internal const int Product = 0;
            private const int AssetStride = 1000;
            private readonly ComputeShader[] assets;

            private FieldShaders(ComputeShader[] assets)
            {
                this.assets = assets;
            }

            // The assets by resource name (frozen: the one product asset); null if one does not load.
            internal static FieldShaders Load(params string[] names)
            {
                var a = new ComputeShader[names.Length];
                for (int i = 0; i < names.Length; i++)
                {
                    a[i] = Resources.Load<ComputeShader>(names[i]);
                    if (a[i] == null) return null;
                }
                return new FieldShaders(a);
            }

            internal int FindKernel(int asset, string name)
            {
                return asset * AssetStride + assets[asset].FindKernel(name);
            }

            internal ComputeShader Of(int kernel)
            {
                return assets[kernel / AssetStride];
            }

            internal int Index(int kernel)
            {
                return kernel % AssetStride;
            }

            internal void SetVector(string name, Vector4 v)
            {
                foreach (ComputeShader c in assets) c.SetVector(name, v);
            }

            internal void SetVectorArray(string name, Vector4[] v)
            {
                foreach (ComputeShader c in assets) c.SetVectorArray(name, v);
            }

            internal void SetInt(string name, int v)
            {
                foreach (ComputeShader c in assets) c.SetInt(name, v);
            }

            internal void SetTexture(int kernel, string name, Texture t)
            {
                Of(kernel).SetTexture(Index(kernel), name, t);
            }

            internal void SetBuffer(int kernel, string name, ComputeBuffer b)
            {
                Of(kernel).SetBuffer(Index(kernel), name, b);
            }

            internal void Dispatch(int kernel, int x, int y, int z)
            {
                Of(kernel).Dispatch(Index(kernel), x, y, z);
            }
        }
    }
}
