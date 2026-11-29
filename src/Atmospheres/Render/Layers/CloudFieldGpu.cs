using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // CLOUD FIELD: the living field's two textures (CloudField.Living, WOLKEN-KONZEPT F4) and the uniforms as shader globals, read by the layer pass and the cloud
    // shadow pass alike. The textures are built once, on the first frame the field is on, on the main thread (four 1024 x 1024 FFTs and blurs; the game run's
    // log gives the time).
    internal static class CloudFieldGpu
    {
        private static readonly int IdField = Shader.PropertyToID("_CloudField"), IdField2 = Shader.PropertyToID("_CloudField2"), IdP = Shader.PropertyToID("_FieldP"),
            IdC = Shader.PropertyToID("_FieldC"), IdV = Shader.PropertyToID("_FieldV"), IdW = Shader.PropertyToID("_FieldW"), IdO = Shader.PropertyToID("_FieldO"),
            IdL = Shader.PropertyToID("_FieldL"), IdWG = Shader.PropertyToID("_FieldWG");
        // The field's offsets of the layers' drifts (CloudFieldDrift, WOLKEN-KONZEPT F3): index layer x FormSlots + slot.
        private static readonly Vector4[] offsets = new Vector4[CloudFieldDrift.MaxLayers * CloudField.FormSlots];
        private static bool fullSaid;
        private static Texture2D texture, texture2;
        private static CloudField.Living living;
        private static bool built;
        // The rank field's spread inside a texel of each mip level (CloudField.MipSpread of Phi(G); the shader's _FieldV) and G's residual variance there
        // (the shader's _FieldW: a level's mean of G is turned into the mean of the rank, Phi(m / sqrt(1 + w))).
        private static float[] spread, residual, residualGrad;
        private static readonly Vector4[] classes = new Vector4[CloudField.FormSlots];

        // The living field on the CPU at the life clock (the twins' lookup); its arrays null until built.
        internal static CloudField.Living Field { get { return living.At(CloudFieldDrift.LifeSeconds); } }

        internal static bool Built { get { return built; } }

        private static Texture2D Make(float[] data, string name)
        {
            // With mip levels: the shaders read the field at the march's spacing (FieldCloud), so a far sample takes the field's mean over its spacing instead of one texel.
            var t = new Texture2D(CloudField.Size, CloudField.Size, TextureFormat.RGBAFloat, true, true)
            {
                name = name, filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Repeat
            };
            t.SetPixelData(data, 0);
            t.Apply(true, true);
            return t;
        }

        // Writes the globals for this frame; builds the textures when there are none.
        internal static void Apply()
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
                built = true;
            }
            double a = CloudLookTuning.FieldWindDeg * System.Math.PI / 180.0;
            // x on, yz the street direction, w the smallest feature the field draws in m (a pixel footprint between an eighth and a quarter of it hands over to the field's
            // filtered share: FieldCloud's far view).
            Shader.SetGlobalVector(IdP, new Vector4(texture != null ? 1f : 0f, (float)System.Math.Cos(a), (float)System.Math.Sin(a), 1500f));
            if (texture != null)
            {
                Shader.SetGlobalTexture(IdField, texture);
                Shader.SetGlobalTexture(IdField2, texture2);
                // The life clock's phase (WOLKEN-KONZEPT F4): the field is cos x field 1 + sin x field 2.
                double c, s;
                CloudField.LifePhase(CloudFieldDrift.LifeSeconds, out c, out s);
                Shader.SetGlobalVector(IdL, new Vector4((float)c, (float)s, (float)living.BoxLossG, 0f));
                for (int i = 0; i < classes.Length; i++)
                {
                    float[] f = CloudField.Form(i);   // the form slots (the classes and the types' own numbers)
                    classes[i] = new Vector4(f[0], f[1], f[2], f[3]);
                }
                Shader.SetGlobalVectorArray(IdC, classes);
                double wc = System.Math.Cos(a), ws = System.Math.Sin(a);
                for (int l = 0; l < CloudFieldDrift.MaxLayers; l++)
                {
                    double dE, dN;
                    CloudFieldDrift.Of(l, out dE, out dN);
                    for (int i = 0; i < CloudField.FormSlots; i++)
                    {
                        double ox, oy;
                        CloudFieldDrift.FieldOffset(dE, dN, CloudField.Form(i), wc, ws, out ox, out oy);
                        offsets[l * CloudField.FormSlots + i] = new Vector4((float)ox, (float)oy, 0f, 0f);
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
            }
        }
    }
}
