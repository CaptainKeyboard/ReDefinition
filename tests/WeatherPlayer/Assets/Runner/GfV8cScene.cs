using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CameraPose;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using VerticalMap = ReDefinition.Atmospheres.DensityField.Terrain.FieldVerticalMap;

namespace ReDefinition.WeatherPlayer
{
    // GF-V8c THE V8 POSE ON THE GPU AGAINST ITS CPU TWIN (DECISIONS D-GF-44 open point: k20b V8 inner realised .400 against the twin's
    // ~.42 for the same weather, a .028 gap the CPU alone could not explain). The game host's renderer and frame core (FieldHostRenderer,
    // FieldHostFrame, shell-wide bound with the lift as S0FieldHost) draw the product field at 5 000 km nadir, 60 deg FOV, 1920 x 1080; the
    // field reads a CPU-built weather chain uploaded bit for bit (FieldChainRead.FromFunction, FieldChainBinding.Upload) and, per case, a
    // CPU terrain chain with its lift max chain (FieldTerrainChain.FromFunction + BakeLift, UploadTerrain). The CPU twin (FieldRayMarch.Pixel)
    // marches the same frame's camera and constants on the same chain. Cases (uniform Cu .415, deck .014; the generator's base rule
    // RegimeDiagnosis step 4: Cu base 600 m ocean / 1100 m land, Sc 600 / 1000 m Earth-eq, / s_v, over h_eff):
    //   flat      no base offsets, no terrain chain (the earlier twin's input)
    //   ocean     the generator's ocean bases as per-texel offsets (Cu +38 m, deck -26 m) on a flat terrain chain (terrain on: the offsets
    //             are read)
    //   land      h_eff 0 .. 1 000 m per texel, the land bases above it (Cu h_eff + 181 m, deck h_eff + 89 m), Delta 0
    //   relief    land with Delta = h_real - h_eff +-300 m per texel (rock cuts, the band)
    // Rows per case: v8c.<case>.{gpu_realised_inner (the accumulation over the inner ring, FieldHostFrame.DiscInnerShare, as S0Probe's
    // planet.inner.realised), gpu_lattice_inner (the march's own samples before the reconstruction), twin_inner, drawable_inner,
    // gpu_minus_twin, lattice_minus_twin, realised_minus_lattice, twin_over_drawable, gpu_over_twin, lift_max_m, twin_queries_per_ray}.
    // twin_inner is the field's own expected opacity (1 - the coverage march's expected transmittance, FieldRayMarch.Pixel), not the cover:
    // twin_over_drawable is the share of the drawable cover the field itself makes opaque. No bar (a cause measurement).
    // V8 A/B (joint1 k20b V8 inner .079, .local/work/precheck/v8c-ab-player.md): -v8cCu / -v8cDeck take one cover or a comma list paired
    // by index (a single value pairs with every entry of the other list; default .415 / .014); -v8cVariants c3,c4,c4_v1b runs each cover
    // under the lattice / V1b switches as S0Probe's coarse_cell3 and gf-motion set them (c3 = cell 3 with the box clamp, c4 = cell 4
    // without V1b, c4_v1b = the product). With either argument given the rows are v8c.<case>.cu<Cu*1000>_dk<Deck*1000>[.<variant>].*;
    // without them the rows, covers and switches are as before. The product switches are restored at the end of the scene.
    // D-GF-92 THE MARCH'S CORRECTNESS BAR (the in-game twin is gone): v8c.<tag>.lattice_minus_twin_abs <= LatticeTwinBar per case and
    // variant (the march's lattice against its CPU twin on the same frozen chain). Two GENERATOR cases beside the analytic ones: the game's
    // generator (GeneratorI1Host, natural weather, the field-chain-parity scene's body and seed) runs to the bracket of -v8cGenUt
    // (+ -v8cGenAlpha of a keyframe step); the chain is the bake's CPU twin over its packed keyframes (FieldChainRead.FromBake, the CPU side
    // of FieldChainGpu's bake, field-chain-parity's fc.bake bars), uploaded bit for bit for the GPU and read by the twin: real Cu / deck
    // structure and base offsets. gen: no terrain (as flat); gen_terrain: the home raster's terrain chain (FieldTerrainChain.FromRasters, the
    // host's call) with the lift pass's CPU twin at the scene's H_b. Covers do not apply (one pass per variant, tag gen / gen_terrain).
    // -mode scene -scene gf-v8c -atmoBundle <atmospheres.shaders> [-tablesDir <folder>] [-terrainDir <folder>] [-v8cCases a,b] [-v8cTwin n]
    // [-v8cCu a,b] [-v8cDeck a,b] [-v8cVariants c3,c4,c4_v1b] [-v8cGenUt u] [-v8cGenAlpha a]. KSP is not involved.
    [WeatherScene("gf-v8c")]
    public sealed class GfV8cScene : WeatherSceneBase
    {
        private const int W = 1920, H = 1080;
        private const double AltM = 5000000.0, FovDeg = 60.0, DiscShare = 0.98;
        private const int SettleFrames = 96, SampleFrames = 18;
        private const float CuDefault = 0.415f, DeckDefault = 0.014f;
        // D-GF-92: the march's lattice against its CPU twin per case and variant (gf-v8c da4e9e54: within .0011 on the flat cases)
        private const double LatticeTwinBar = 0.01;
        // the generator cases' body (field-chain-parity's)
        private const double KerbinYear = 9203544.6;
        private const ulong GenSeed = 0x5EEDUL;

        private sealed class Cover
        {
            internal float Cu, Deck;
            internal string Tag;
        }

        private sealed class Variant
        {
            internal string Name;
            internal bool Sparse, V1b;
        }

        private static float[] ArgFloats(string name, float dflt)
        {
            string s = WeatherPass.Argument(name);
            if (string.IsNullOrEmpty(s)) return new[] { dflt };
            var list = new List<float>();
            foreach (string part in s.Split(','))
            {
                float v;
                if (float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) list.Add(v);
            }
            return list.Count > 0 ? list.ToArray() : new[] { dflt };
        }

        // the covers: -v8cCu / -v8cDeck paired by index; null tag when neither argument is given (the rows keep their old names)
        private static List<Cover> Covers()
        {
            bool given = WeatherPass.Argument("-v8cCu") != null || WeatherPass.Argument("-v8cDeck") != null;
            float[] cu = ArgFloats("-v8cCu", CuDefault), dk = ArgFloats("-v8cDeck", DeckDefault);
            int n = Math.Max(cu.Length, dk.Length);
            var list = new List<Cover>();
            for (int i = 0; i < n; i++)
            {
                float c = cu[Math.Min(i, cu.Length - 1)], d = dk[Math.Min(i, dk.Length - 1)];
                list.Add(new Cover { Cu = c, Deck = d, Tag = given ? "cu" + Math.Round(c * 1000.0).ToString("000", CultureInfo.InvariantCulture)
                    + "_dk" + Math.Round(d * 1000.0).ToString("000", CultureInfo.InvariantCulture) : null });
            }
            return list;
        }

        // the lattice / V1b variants (S0Probe.Batch coarse_cell3; GfMotionScene c3 / c4 / c4_v1b); a null name leaves the switches untouched
        private static List<Variant> Variants()
        {
            string s = WeatherPass.Argument("-v8cVariants");
            var list = new List<Variant>();
            if (string.IsNullOrEmpty(s))
            {
                list.Add(new Variant { Name = null });
                return list;
            }
            foreach (string v in s.Split(','))
            {
                if (v == "c3") list.Add(new Variant { Name = v, Sparse = false, V1b = false });
                else if (v == "c4") list.Add(new Variant { Name = v, Sparse = true, V1b = false });
                else if (v == "c4_v1b") list.Add(new Variant { Name = v, Sparse = true, V1b = true });
                else Debug.Log("WEATHERPLAYER gf-v8c: unknown variant " + v + " (c3, c4, c4_v1b)");
            }
            return list;
        }

        // the product's switches (D-GF-80: cell 4 + V1b)
        private static void ResetSwitches()
        {
            FieldHostFrame.FullRays = false;
            FieldHostFrame.SparseRays = FieldHostFrame.SparseRaysDefault;
            FieldHostRenderer.ReconVarianceClip = FieldHostRenderer.ReconVarianceClipDefault;
        }

        private static string Fs(double v, string f = "0.0000")
        {
            return double.IsNaN(v) ? "-" : v.ToString(f, CultureInfo.InvariantCulture);
        }

        private static double ArgD(string name, double dflt)
        {
            double v;
            string s = WeatherPass.Argument(name);
            return s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : dflt;
        }

        // a per-texel hash in [-1, 1) of a unit L0-frame direction (cells of ~1/2000 rad, finer than a chain texel: white per texel)
        private static double Noise(double x, double y, double z, double seed)
        {
            double q = Math.Sin(Math.Floor(x * 2000.0) * 12.9898 + Math.Floor(y * 2000.0) * 78.233 + Math.Floor(z * 2000.0) * 37.719 + seed) * 43758.5453;
            return 2.0 * (q - Math.Floor(q)) - 1.0;
        }

        private sealed class Case
        {
            internal string Name;
            internal bool Terrain;
            // D-GF-92: the generator's chain (and with Terrain the home raster's terrain chain) instead of the analytic covers
            internal bool Gen;
            internal Func<double, double, double, double> HEff, Relief, CuOffset, DeckOffset;
        }

        public override IEnumerator Run()
        {
            var table = new List<string>();
            string bundle = WeatherPass.Argument("-atmoBundle");
            Sink.Flag("v8c.bundle_given", !string.IsNullOrEmpty(bundle) && File.Exists(bundle));
            if (string.IsNullOrEmpty(bundle) || !File.Exists(bundle)) yield break;
            AtmosphereShaders.Reset(bundle);
            string error;
            FieldHostRenderer renderer = FieldHostRenderer.Create(out error);
            Sink.Flag("v8c.renderer_created", renderer != null);
            if (renderer == null)
            {
                Debug.Log("WEATHERPLAYER gf-v8c: " + error);
                yield break;
            }
            var target = new RenderTexture(W, H, 24, RenderTextureFormat.DefaultHDR) { name = "gf-v8c target" };
            target.Create();
            Cam.targetTexture = target;
            Cam.clearFlags = CameraClearFlags.SolidColor;
            Cam.backgroundColor = new Color(0.2f, 0.3f, 0.45f, 1f);
            Cam.cullingMask = 0;
            Cam.fieldOfView = (float)FovDeg;
            Cam.farClipPlane = 1e7f;

            ScaleSheet sheet = ScaleSheet.ForHomeBody(S0FieldQueryCostScene.HomeRadiusM, S0FieldQueryCostScene.HomeSiderealDayS, true, true,
                S0FieldQueryCostScene.HomeSurfacePressureKpa, ScaleSheet.ProductVariant);
            var surface = new SurfaceTemperatureProfile(S0FieldQueryCostScene.HomeSurfaceK);
            StubI1 stub = StubI1.Paint(sheet, surface.ColumnAt(StubPlace.LatitudeDeg));
            string tables = WeatherPass.Argument("-tablesDir") ?? Path.Combine(Output, "field-tables");
            string note;
            float[] ceiling;
            DensityFieldSlice field = FieldTables.BuildProduct(stub, WeatherDefinitionPart.Compute(sheet, surface, 0UL), tables, out ceiling, out note);
            SpatioTemporalBlueNoise noise = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
            PlaceFrame place = FieldHostFrame.PlaceOn(StubPlace.HomeRadiusM);
            renderer.Bind(field, place, noise, ceiling);
            float lv = CoverUnion.DecorrelationLengthM(sheet);
            var core = new FieldHostFrame(place, FieldHostFrame.RegionOf(field, place, 0f), FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium), lv);
            float b0 = field.Types[0].BaseM, b1 = field.Types[1].BaseM;
            float hb = VerticalMap.StubBlendDepthM(field.Types, 0f, sheet.Sv);
            double sv = sheet.Sv;
            table.Add("gf-v8c: tables " + note + "; Cu " + Fs(b0, "0.0") + " .. " + Fs(field.Types[0].TopM, "0.0") + " m, deck " + Fs(b1, "0.0") + " .. "
                      + Fs(field.Types[1].TopM, "0.0") + " m, s_v " + Fs(sv, "0.00") + ", H_b " + Fs(hb, "0.0") + " m, N_max " + core.Settings.NMax);

            double cuOcean = 600.0 / sv - b0, deckOcean = 600.0 / sv - b1, cuLand = 1100.0 / sv - b0, deckLand = 1000.0 / sv - b1;
            Func<double, double, double, double> hEffLand = (x, y, z) => 500.0 + 500.0 * Noise(x, y, z, 1.0);
            var all = new[]
            {
                new Case { Name = "flat", Terrain = false, CuOffset = (x, y, z) => 0.0, DeckOffset = (x, y, z) => 0.0 },
                new Case { Name = "ocean", Terrain = true, HEff = (x, y, z) => 0.0, Relief = (x, y, z) => 0.0, CuOffset = (x, y, z) => cuOcean, DeckOffset = (x, y, z) => deckOcean },
                new Case { Name = "land", Terrain = true, HEff = hEffLand, Relief = (x, y, z) => 0.0, CuOffset = (x, y, z) => hEffLand(x, y, z) + cuLand,
                    DeckOffset = (x, y, z) => hEffLand(x, y, z) + deckLand },
                new Case { Name = "relief", Terrain = true, HEff = hEffLand, Relief = (x, y, z) => 300.0 * Noise(x, y, z, 7.0),
                    CuOffset = (x, y, z) => hEffLand(x, y, z) + cuLand, DeckOffset = (x, y, z) => hEffLand(x, y, z) + deckLand },
                new Case { Name = "gen", Gen = true, Terrain = false },
                new Case { Name = "gen_terrain", Gen = true, Terrain = true },
            };
            string casesArg = WeatherPass.Argument("-v8cCases");
            var wanted = new HashSet<string>(string.IsNullOrEmpty(casesArg) ? new[] { "flat", "ocean", "land", "relief" } : casesArg.Split(','));
            // D-GF-92: the generator's chain once, before the cases (its bracket at -v8cGenUt; the bake's CPU twin over the packed keyframes)
            FieldChainRead genW = null;
            TerrainRaster genRaster = null;
            if (wanted.Contains("gen") || wanted.Contains("gen_terrain"))
            {
                ComputeShader rdfCs = Resources.Load<ComputeShader>(RdfGridGpu.ComputeName), regCs = Resources.Load<ComputeShader>(RegimeI1Gpu.ComputeName);
                Sink.Flag("v8c.gen.compute_loaded", rdfCs != null && regCs != null);
                genRaster = P20SceneCommon.Raster(sheet);
                Sink.Info("v8c.gen.raster_loaded", genRaster != null ? 1 : 0);
                if (rdfCs != null && regCs != null)
                {
                    var gbody = new SkeletonBody(sheet, S0FieldQueryCostScene.HomeRadiusM, 0.0, KerbinYear, GenSeed, genRaster, true, P20SceneCommon.HomeWeather(sheet));
                    WeatherLattice wl = gbody.Lattice;
                    double u0 = ArgD("-v8cGenUt", 12445200.0), al = Math.Max(0.0, Math.Min(0.999, ArgD("-v8cGenAlpha", 0.37)));
                    double gut = Math.Floor(u0 / wl.KeyframeSeconds) * wl.KeyframeSeconds + al * wl.KeyframeSeconds;
                    Sink.Info("v8c.gen.weather_ut", gut);
                    using (var gen = new GeneratorI1Host(rdfCs, regCs, gbody, lv))
                    {
                        var tr = new TimeRecord { WeatherUt = gut, RateClass = RateClass.R0, PrefetchClass = RateClass.R0 };
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        int ka = -1, kb = -1;
                        double alpha = 0.0;
                        while (sw.Elapsed.TotalMinutes < 30.0 && !gen.TryBracket(gut, out ka, out kb, out alpha))
                        {
                            gen.Frame(tr);
                            yield return null;
                        }
                        bool bracket = gen.TryBracket(gut, out ka, out kb, out alpha);
                        Sink.Flag("v8c.gen.bracket", bracket);
                        Sink.Info("v8c.gen.s_to_bracket", sw.Elapsed.TotalSeconds);
                        if (bracket)
                        {
                            var packA = new uint[4 * L0Cube.Count];
                            var packB = new uint[4 * L0Cube.Count];
                            gen.Regime.Packed(ka).GetData(packA);
                            gen.Regime.Packed(kb).GetData(packB);
                            double dk = gen.KeyUtOf(kb) - gen.KeyUtOf(ka);
                            var bake = System.Diagnostics.Stopwatch.StartNew();
                            genW = FieldChainRead.FromBake(new FieldChainBake.Fields(packA, L0Cube.N), new FieldChainBake.Fields(packB, L0Cube.N), alpha,
                                alpha * dk, (1.0 - alpha) * dk, gbody.RadiusM, L0Cube.N);
                            genW.SetFrame(place, b0, b1);
                            Sink.Info("v8c.gen.cpu_bake_s", bake.Elapsed.TotalSeconds);
                        }
                    }
                }
                Sink.Flag("v8c.gen.chain", genW != null);
            }
            int twinRays = (int)Math.Max(50, ArgD("-v8cTwin", 1500));
            double r = place.RadiusM;
            double rPx = DiscPx(r, AltM), rInner = FieldHostFrame.DiscInnerShare * rPx;
            var owned = new List<UnityEngine.Object>();
            double ut = 100.0;
            List<Cover> covers = Covers();
            List<Variant> variants = Variants();
            bool switched = false;
            float liftMax = 0f;
            for (int ci = 0; ci < all.Length; ci++)
            for (int cvi = 0; cvi < covers.Count; cvi++)
            for (int vi = 0; vi < variants.Count; vi++)
            {
                Case cs = all[ci];
                Cover cv = covers[cvi];
                if (!wanted.Contains(cs.Name)) continue;
                // D-GF-92: the generator cases carry their own covers (one pass per variant) and need the generator's chain (and the raster)
                if (cs.Gen && (cvi > 0 || genW == null || cs.Terrain && genRaster == null)) continue;
                Case c0 = cs;
                float cu = cv.Cu, dk = cv.Deck;
                Variant vr = variants[vi];
                // the chain (and the terrain chain) once per case and cover; the variants draw the same frozen chain
                if (vi == 0)
                {
                    FieldChainRead w = cs.Gen ? genW : FieldChainRead.FromFunction(L0Cube.N, (x, y, z, c, h) =>
                    {
                        c[0] = cu;
                        c[1] = dk;
                        h[0] = c[0] * (b0 + c0.CuOffset(x, y, z));
                        h[1] = c[1] * (b1 + c0.DeckOffset(x, y, z));
                    });
                    w.SetFrame(place, b0, b1);
                    w.Ground = null;
                    Texture2DArray[] chainTex = FieldChainBinding.Upload(w);
                    owned.AddRange(chainTex);
                    renderer.SetChain(chainTex[0], chainTex[1], w.N);
                    liftMax = 0f;
                    if (cs.Terrain)
                    {
                        field.Vertical = VerticalMap.Identity(field.Map, field.GroundM, hb);
                        FieldTerrainChain g = cs.Gen ? FieldTerrainChain.FromRasters(w.N, genRaster.Heights, genRaster.HEff, genRaster.Ocean)
                            : FieldTerrainChain.FromFunction(w.N, (x, y, z, o) =>
                            {
                                o[0] = (float)c0.HEff(x, y, z);
                                o[1] = (float)c0.Relief(x, y, z);
                                return true;
                            }, "gf-v8c " + cs.Name);
                        g.BakeLift(w, FieldTerrainChain.Params(field.Types, hb, hb));
                        w.Ground = g;
                        liftMax = g.LiftMaxM;
                        Texture2DArray[] tt = FieldChainBinding.UploadTerrain(g);
                        owned.AddRange(tt);
                        renderer.SetTerrainChain(tt[0], tt[1], g.LiftMaxM, hb);
                    }
                    else
                    {
                        field.Vertical = null;
                        renderer.SetTerrainChain(null, null, 0f, 0f);
                    }
                    field.SetWeather(w);
                }
                if (vr.Name != null)
                {
                    FieldHostFrame.FullRays = false;
                    FieldHostFrame.SparseRays = vr.Sparse;
                    FieldHostRenderer.ReconVarianceClip = vr.V1b;
                    switched = true;
                }
                string tag = cs.Name + (cv.Tag != null && !cs.Gen ? "." + cv.Tag : "") + (vr.Name != null ? "." + vr.Name : "");
                core.Reset();
                core.WideBound = true;
                core.WideLiftM = liftMax;
                Double3 pos = place.Up * (r + AltM);
                var pose = new MarchCamera(pos, place.Up * -1.0, place.North, FovDeg, W, H);
                double gpuRe = 0.0, gpuLat = 0.0;
                int nRe = 0, nLat = 0;
                HostFrame last = null;
                int frames = FieldHostRenderer.LayFrames + SettleFrames + SampleFrames;
                for (int i = 0; i < frames; i++)
                {
                    HostFrame f = core.Step(World(pose, place, ut));
                    renderer.SetTime(ut);
                    renderer.Frame(Cam, f, true, true);
                    yield return Frames(1);
                    last = f;
                    if (i < frames - SampleFrames) continue;
                    double a = RingMean(Read(renderer.AccumulatedColour), renderer.AccumulatedColour.width, renderer.AccumulatedColour.height, 1, 0, rInner);
                    double l = RingMean(Read(renderer.MarchColourLattice), renderer.MarchColourLattice.width, renderer.MarchColourLattice.height, f.Cell, f.Slot, rInner);
                    if (!double.IsNaN(a))
                    {
                        gpuRe += a;
                        nRe++;
                    }
                    if (!double.IsNaN(l))
                    {
                        gpuLat += l;
                        nLat++;
                    }
                }
                WritePng(Read(target), "gf-v8c-" + tag + ".png");
                // the twin on the last frame's camera and constants (the shell-wide bound with the lift, as drawn)
                MarchConstants k = last.Constants;
                field.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                var rng = new System.Random(23);
                var counts = new FieldRayMarch.Counts();
                var rule = new FieldRayMarch.Rule();
                double twin = 0.0, drawable = 0.0;
                double mid = 0.5 * (Math.Min(b0, b1) + Math.Max(field.Types[0].TopM, field.Types[1].TopM)) + r;
                for (int i = 0; i < twinRays; i++)
                {
                    double rho = rInner * Math.Sqrt(rng.NextDouble()), phi = 2.0 * Math.PI * rng.NextDouble();
                    float px = (float)(0.5 * W + rho * Math.Cos(phi) - 0.5), py = (float)(0.5 * H + rho * Math.Sin(phi) - 0.5);
                    twin += FieldRayMarch.Pixel(field, last.Camera, place, k, px, py, (float)rng.NextDouble(), rule, counts);
                    drawable += 1.0 - (1.0 - cu) * (1.0 - dk);
                }
                field.ClearFootSlope = 0f;
                // the generator cases' covers vary per texel: no uniform drawable (NaN)
                double tw = twin / twinRays, dr = cs.Gen ? double.NaN : drawable / twinRays, re = nRe > 0 ? gpuRe / nRe : double.NaN,
                    la = nLat > 0 ? gpuLat / nLat : double.NaN;
                string p = "v8c." + tag + ".";
                // D-GF-92: the march's correctness bar (the lattice against its CPU twin on the same frozen chain)
                Sink.AtMost(p + "lattice_minus_twin_abs", Math.Abs(la - tw), LatticeTwinBar);
                Sink.Info(p + "gpu_realised_inner", re);
                Sink.Info(p + "gpu_lattice_inner", la);
                Sink.Info(p + "twin_inner", tw);
                Sink.Info(p + "drawable_inner", dr);
                Sink.Info(p + "gpu_minus_twin", re - tw);
                Sink.Info(p + "lattice_minus_twin", la - tw);
                Sink.Info(p + "realised_minus_lattice", re - la);
                Sink.Info(p + "twin_over_drawable", dr > 0.0 ? tw / dr : double.NaN);
                Sink.Info(p + "gpu_over_twin", tw > 0.0 ? re / tw : double.NaN);
                Sink.Info(p + "lift_max_m", liftMax);
                Sink.Info(p + "twin_queries_per_ray", counts.Samples / (double)twinRays);
                Sink.Info(p + "twin_cap_hits", counts.CapHits);
                Sink.Info(p + "shell_top_m", k.ShellR[0] - k.ShellR[2]);
                Sink.Info(p + "shell_bottom_m", k.ShellR[1] - k.ShellR[2]);
                string line = "v8c " + tag + (cs.Gen ? " (generator chain)" : " (Cu " + Fs(cu, "0.000") + ", deck " + Fs(dk, "0.000") + ")") + ": GPU realised " + Fs(re) + " lattice " + Fs(la)
                              + " (realised - lattice " + Fs(re - la) + ") | twin " + Fs(tw) + " (" + twinRays + " rays, queries/ray "
                              + Fs(counts.Samples / (double)twinRays, "0.0") + ", cap hits " + counts.CapHits + ") | drawable " + Fs(dr) + " | GPU - twin " + Fs(re - tw)
                              + " lattice - twin " + Fs(la - tw) + " | lift max " + Fs(liftMax, "0.0") + " m, shell " + Fs(k.ShellR[1] - k.ShellR[2], "0.0") + " .. "
                              + Fs(k.ShellR[0] - k.ShellR[2], "0.0") + " m, bound r - R " + Fs(k.Bounds[3] - k.ShellR[2], "0.0") + " m";
                table.Add(line);
                Debug.Log("WEATHERPLAYER gf-v8c " + line);
            }
            if (switched) ResetSwitches();
            field.SetWeather(null);
            field.Vertical = null;
            Directory.CreateDirectory(Output);
            File.AppendAllText(Path.Combine(Output, "gf-v8c.txt"), string.Join(Environment.NewLine, table.ToArray()) + Environment.NewLine);
            renderer.Dispose();
            foreach (UnityEngine.Object o in owned) UnityEngine.Object.Destroy(o);
            Cam.targetTexture = null;
            target.Release();
            AtmosphereShaders.Reset();
            Sink.Flag("v8c.completed", true);
        }

        // the disc's pixel radius (S0Probe.PlanetCover's rule, 0.98 of the radius off the limb)
        private static double DiscPx(double r, double h)
        {
            double ang = Math.Asin(Math.Min(1.0, r / (r + h)));
            return Math.Tan(ang) / Math.Tan(0.5 * FovDeg * Math.PI / 180.0) * 0.5 * H * DiscShare;
        }

        // The mean opacity over the inner ring of a target whose texel (i, j) stands for screen pixel (cell i + offset, cell j + offset)
        // (cell 1: the accumulation; the march lattice: its cell's middle pixel).
        private static double RingMean(float[] px, int w, int h, int cell, int slot, double rInner)
        {
            if (px == null) return double.NaN;
            double cx = 0.5 * W, cy = 0.5 * H, s = 0.0;
            int k = 0;
            double off = cell == 1 ? 0.5 : cell / 2 + 0.5;
            for (int j = 0; j < h; j++)
            {
                double dy = cell * j + off - cy;
                for (int i = 0; i < w; i++)
                {
                    double dx = cell * i + off - cx;
                    if (dx * dx + dy * dy > rInner * rInner) continue;
                    double a = px[4 * (j * w + i) + 3];
                    if (!(a >= 0.0)) a = 0.0;
                    s += Math.Min(a, 1.0);
                    k++;
                }
            }
            return k > 0 ? s / k : double.NaN;
        }

        // The game's world for a body-frame pose (P07HostScene.World: the body off the origin, turned and mirrored as KSP's).
        private HostPose World(MarchCamera cam, PlaceFrame place, double ut)
        {
            var b = new Double3(-123456.75, 34567.125, 712345.5);
            Double3 axis = new Double3(0.3, -0.8, 0.52).Normalized;
            Func<Double3, Double3> rot = v => S0MarchPoses.Rotate(new Double3(v.X, v.Y, -v.Z), axis, 1.234);
            float e, n, u;
            FieldSlicePoses.SunLocal(out e, out n, out u);
            Double3 sun = (place.East * e + place.North * n + place.Up * u) * 1.5e11;
            double rad = place.RadiusM;
            return new HostPose
            {
                CameraWorld = b + rot(cam.Position),
                ForwardWorld = rot(cam.Forward),
                UpWorld = rot(cam.Up),
                RightWorld = Double3.Cross(rot(cam.Up), rot(cam.Forward)),
                SunWorld = b + rot(sun),
                Body = BodyFrame.FromSurfacePoints(b, b + rot(new Double3(rad, 0, 0)), b + rot(new Double3(0, rad, 0)), b + rot(new Double3(0, 0, rad))),
                FovYDeg = Cam.fieldOfView,
                Width = Cam.pixelWidth,
                Height = Cam.pixelHeight,
                DisplayHeight = Cam.pixelHeight,
                RenderUt = ut,
            };
        }

        private static float[] Read(RenderTexture rt)
        {
            if (rt == null) return null;
            AsyncGPUReadbackRequest req = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBAFloat);
            req.WaitForCompletion();
            if (req.hasError) return null;
            NativeArray<float> data = req.GetData<float>();
            return data.ToArray();
        }

        private void WritePng(float[] rgba, string file)
        {
            if (rgba == null) return;
            var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
            var px = new Color32[W * H];
            for (int i = 0; i < W * H; i++)
                px[i] = new Color32((byte)(255f * Mathf.Clamp01(rgba[4 * i])), (byte)(255f * Mathf.Clamp01(rgba[4 * i + 1])), (byte)(255f * Mathf.Clamp01(rgba[4 * i + 2])), 255);
            tex.SetPixels32(px);
            tex.Apply();
            Directory.CreateDirectory(Output);
            File.WriteAllBytes(Path.Combine(Output, file), tex.EncodeToPNG());
            UnityEngine.Object.Destroy(tex);
        }
    }
}
