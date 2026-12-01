using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // CLOUD FIELD: the living field's two textures (CloudField.Living, WOLKEN-KONZEPT F4) and the uniforms as shader globals, read by the layer pass and the cloud
    // shadow pass alike. The textures are built once, on the first frame the field is on, on the main thread (four 1024 x 1024 FFTs and blurs; the game run's
    // log gives the time).
    internal static class CloudFieldGpu
    {
        private static readonly int IdField = Shader.PropertyToID("_CloudField"), IdField2 = Shader.PropertyToID("_CloudField2"), IdNow = Shader.PropertyToID("_CloudFieldNow"),
            IdP = Shader.PropertyToID("_FieldP"),
            IdC = Shader.PropertyToID("_FieldC"), IdV = Shader.PropertyToID("_FieldV"), IdW = Shader.PropertyToID("_FieldW"), IdO = Shader.PropertyToID("_FieldO"),
            IdL = Shader.PropertyToID("_FieldL"), IdWG = Shader.PropertyToID("_FieldWG"), IdC2 = Shader.PropertyToID("_FieldC2"),
            IdFlow = Shader.PropertyToID("_CloudFlow"), IdFlowP = Shader.PropertyToID("_CloudFlowP"),
            IdWind = Shader.PropertyToID("_CloudWind"), IdPhase0 = Shader.PropertyToID("_CloudPhase0"), IdPhase1 = Shader.PropertyToID("_CloudPhase1"),
            IdHA = Shader.PropertyToID("_FieldHA"), IdHL = Shader.PropertyToID("_FieldHL");
        // Item 3.1 (the I1 port): the height law's table a(f, k_c, m_c) (HeightLaw.BuildTable3) and the field's rms gradient at its finest level (1/m at
        // the native scale; the shader's k_c = it x the class's scale x aspect x the type's height / 2)
        private static float[] heightTable;
        private static float gradRmsPerM, corrLengthM;
        // N3: the flow texture of the last map round (CloudFlow; its data for the CPU twins: CloudFlow.Current). N2: the band winds' texture (CloudFlow.CurrentWind).
        private static Texture2D flowTexture, windTexture;

        // Uploads a map round's flow (CloudFlow.Build's data) and band winds (CloudFlow.BuildWind's; null: none yet); called on the main thread.
        internal static void SetFlow(float[] data, float[] wind = null)
        {
            if (data == null || data.Length != CloudFlow.Width * CloudFlow.Height * 4) return;
            Upload(ref flowTexture, data, "cloud flow");
            CloudFlow.Current = (float[])data.Clone();
            if (wind == null || wind.Length != data.Length) return;
            Upload(ref windTexture, wind, "cloud wind");
            CloudFlow.CurrentWind = (float[])wind.Clone();
        }

        private static void Upload(ref Texture2D t, float[] data, string name)
        {
            if (t == null)
            {
                t = new Texture2D(CloudFlow.Width, CloudFlow.Height, TextureFormat.RGBAHalf, false, true)
                {
                    name = name, filterMode = FilterMode.Bilinear, wrapModeU = TextureWrapMode.Repeat, wrapModeV = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave
                };
            }
            var half = new ushort[data.Length];
            for (int i = 0; i < data.Length; i++) half[i] = Mathf.FloatToHalf(data[i]);
            t.SetPixelData(half, 0);
            t.Apply(false, false);
        }
        // The field's offsets of the layers' drifts (CloudFieldDrift, WOLKEN-KONZEPT F3): index layer x FormSlots + slot.
        private static readonly Vector4[] offsets = new Vector4[CloudFieldDrift.MaxLayers * CloudField.FormSlots];
        private static bool fullSaid;
        private static Texture2D texture, texture2;
        // The two blended at the life clock, once a frame (the layer shader's pass 9; PRUEFPROTOKOLL 446): every field read reads this one texture. Its mips are made
        // after the blit (a mip of the blend is the blend of the mips: the mean is linear).
        private static RenderTexture now;
        private static int nowFrame = -1;
        private static Material ownBlend;
        private static CloudField.Living living;
        private static bool built;
        // The rank field's spread inside a texel of each mip level (CloudField.MipSpread of Phi(G); the shader's _FieldV) and G's residual variance there
        // (the shader's _FieldW: a level's mean of G is turned into the mean of the rank, Phi(m / sqrt(1 + w))).
        private static float[] spread, residual, residualGrad;
        private static readonly Vector4[] classes = new Vector4[CloudField.FormSlots], classes2 = new Vector4[CloudField.FormSlots];

        // The living field on the CPU at the life clock (the twins' lookup); its arrays null until built.
        internal static CloudField.Living Field { get { return living.At(CloudFieldDrift.LifeSeconds); } }

        internal static bool Built { get { return built; } }

        // Whether the last Apply carried the field by the band winds (WOLKEN-KONZEPT N2): the motion vectors then take the wind at the place (LayerRenderer.BindMotion).
        internal static bool Carrying { get; private set; }

        // The blend of the two fields at the life clock into the texture every field read takes (once a frame; the globals _CloudField, _CloudField2 and _FieldL set before).
        private static void Blend(Material blend, int pass)
        {
            if (nowFrame == Time.frameCount && now != null && now.IsCreated()) return;
            if (blend == null)
            {
                if (ownBlend == null)
                {
                    Shader shader = Shader.Find(LayerRenderer.ShaderName);
                    if (shader == null) return;
                    ownBlend = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                }
                blend = ownBlend;
            }
            if (blend.passCount <= pass) return;
            if (now == null)
            {
                now = new RenderTexture(CloudField.Size, CloudField.Size, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                {
                    name = "cloud field now", useMipMap = true, autoGenerateMips = true, filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Repeat,
                    hideFlags = HideFlags.HideAndDontSave
                };
                now.Create();
            }
            Graphics.Blit(null, now, blend, pass);
            nowFrame = Time.frameCount;
            Shader.SetGlobalTexture(IdNow, now);
        }

        private static Texture2D Make(float[] data, string name)
        {
            // With mip levels: the shaders read the field at the march's spacing (FieldCloud), so a far sample takes the field's mean over its spacing instead of one texel.
            // 16-bit floats (PRUEFPROTOKOLL 437: every sample of a cloud with a form and every light tap through it reads both fields; 32-bit texels were twice the data):
            // G of unit variance to about 0.002 at |G| 2, its rank to about 0.001; the gradients per km and the coarse channel alike. The CPU twin keeps the 32-bit values.
            var t = new Texture2D(CloudField.Size, CloudField.Size, TextureFormat.RGBAHalf, true, true)
            {
                name = name, filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Repeat
            };
            var half = new ushort[data.Length];
            for (int i = 0; i < data.Length; i++) half[i] = Mathf.FloatToHalf(data[i]);
            t.SetPixelData(half, 0);
            t.Apply(true, true);
            return t;
        }

        // Writes the globals for this frame; builds the textures when there are none. blend, pass: the layer material and its pass that blend the two fields at the
        // life clock (null: a material of the layer shader of its own, for a caller that draws the shadow alone).
        internal static void Apply(Material blend = null, int pass = LayerRenderer.PassFieldBlend)
        {
            if (texture == null)
            {
                living = CloudField.Living.Build();
                texture = Make(living.F1, "cloud field 1");
                texture2 = Make(living.F2, "cloud field 2");
                spread = CloudField.MipSpread(CloudField.RankOf(living.F1, CloudField.Size), CloudField.Size, 0);
                float[] g = CloudField.MipSpread(living.F1, CloudField.Size, 0);
                float[] gx = CloudField.MipSpread(living.F1, CloudField.Size, 1), gy = CloudField.MipSpread(living.F1, CloudField.Size, 2);
                residual = new float[g.Length];
                residualGrad = new float[g.Length];
                for (int i = 0; i < g.Length; i++)
                {
                    residual[i] = g[i] * g[i] / 3f;   // the spread a is sqrt(3 v): v = a^2 / 3
                    // the gradient's variance inside a texel of the level: the box's own loss and the level's
                    residualGrad[i] = (float)living.BoxLoss + (gx[i] * gx[i] + gy[i] * gy[i]) / 3f;
                }
                heightTable = HeightLaw.Shared;
                gradRmsPerM = (float)CloudField.GradRmsPerM(living);
                corrLengthM = (float)CloudField.CorrelationLengthM(living);
                built = true;
            }
            double a = CloudLookTuning.FieldWindDeg * System.Math.PI / 180.0;
            // x on, yz the street direction, w the smallest feature the field draws in m (a pixel footprint between an eighth and a quarter of it hands over to the field's
            // filtered share: FieldCloud's far view).
            Shader.SetGlobalVector(IdP, new Vector4(texture != null ? 1f : 0f, (float)System.Math.Cos(a), (float)System.Math.Sin(a), 1500f));
            if (flowTexture != null) Shader.SetGlobalTexture(IdFlow, flowTexture);
            CloudFlow.BorderShare = CloudLookTuning.FlowBorder;
            // z (N2): the field is carried by the band winds (two phases, _CloudPhase0 and 1: age s, weight, offset in anchor cells east and north)
            if (windTexture != null) Shader.SetGlobalTexture(IdWind, windTexture);
            bool carry = windTexture != null && CloudLookTuning.CarryOn;
            Carrying = carry;
            Shader.SetGlobalVector(IdFlowP, new Vector4(flowTexture != null && CloudLookTuning.FlowOn ? 1f : 0f, (float)CloudFlow.BorderShare, carry ? 1f : 0f, 0f));
            CloudFlow.ForceFade = CloudLookTuning.CarryFadeForced;
            CloudFlow.Phases ph = CloudFlow.PhasesAt(CloudFieldDrift.LifeSeconds);
            Shader.SetGlobalVector(IdPhase0, new Vector4((float)ph.Tau0, (float)ph.W0, (float)ph.Ox0, (float)ph.Oy0));
            Shader.SetGlobalVector(IdPhase1, new Vector4((float)ph.Tau1, (float)ph.W1, (float)ph.Ox1, (float)ph.Oy1));
            if (texture != null)
            {
                Shader.SetGlobalTexture(IdField, texture);
                Shader.SetGlobalTexture(IdField2, texture2);
                // The life clock's phase (WOLKEN-KONZEPT F4): the field is cos x field 1 + sin x field 2.
                double c, s;
                CloudField.LifePhase(CloudFieldDrift.LifeSeconds, out c, out s);
                Shader.SetGlobalVector(IdL, new Vector4((float)c, (float)s, (float)living.BoxLossG, 0f));
                Blend(blend, pass);
                for (int i = 0; i < classes.Length; i++)
                {
                    float[] f = CloudField.Form(i);   // the form slots (the classes and the types' own numbers)
                    classes[i] = new Vector4(f[0], f[1], f[2], f[3]);
                    // the sheet or the cells (WOLKEN-KONZEPT F5), the band whose flow orients the stretch (N3)
                    classes2[i] = new Vector4(CloudField.IsSheet(f) ? 1f : 0f, CloudField.BandOf(f), 0f, 0f);
                }
                Shader.SetGlobalVectorArray(IdC, classes);
                Shader.SetGlobalVectorArray(IdC2, classes2);
                double wc = System.Math.Cos(a), ws = System.Math.Sin(a);
                for (int l = 0; l < CloudFieldDrift.MaxLayers; l++)
                {
                    double dE, dN;
                    CloudFieldDrift.Of(l, out dE, out dN);
                    for (int i = 0; i < CloudField.FormSlots; i++)
                    {
                        double ox, oy;
                        float[] form = CloudField.Form(i);
                        CloudFieldDrift.FieldOffset(dE, dN, form, wc, ws, out ox, out oy);
                        // zw: the drift in m wrapped to the anchors' period (N3's anchored read)
                        offsets[l * CloudField.FormSlots + i] = new Vector4((float)ox, (float)oy, (float)CloudFlow.WrapDrift(dE, form[2]), (float)CloudFlow.WrapDrift(dN, form[2]));
                    }
                }
                Shader.SetGlobalVectorArray(IdO, offsets);
                if (CloudField.FormsFull && !fullSaid)
                {
                    fullSaid = true;
                    AtmospheresLog.Say("cloud field: more than " + (CloudField.FormSlots - 1) + " distinct cloud forms; the types beyond that draw their class's own form numbers");
                }
                if (spread != null) Shader.SetGlobalFloatArray(IdV, spread);
                if (residual != null) Shader.SetGlobalFloatArray(IdW, residual);
                if (residualGrad != null) Shader.SetGlobalFloatArray(IdWG, residualGrad);
                if (heightTable != null)
                {
                    Shader.SetGlobalFloatArray(IdHA, heightTable);
                    Shader.SetGlobalVector(IdHL, new Vector4(gradRmsPerM, (float)HeightLaw.ZMin, (float)HeightLaw.ZMax, corrLengthM));
                }
            }
        }
    }
}
