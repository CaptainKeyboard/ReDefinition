using System;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // E40 PP (the weather player reproduces what the game shows): the numbers the layer pass ran with, read back from its material and written as JSON, so that a replay
    // in the weather player can be compared with the game input by input (tools/weather_metrics/e40pp.py writes the player's own readout of the same pass and lists every
    // uniform that differs). The names are the uniforms the layer shader and its includes declare; LayerPassReadoutTests keeps the lists equal to the declarations.
    internal static class LayerPassReadout
    {
        internal static readonly string[] Floats = { "_PlanetR", "_LayerCount" };

        internal static readonly string[] Matrices = { "_WorldToMap" };

        internal static readonly string[] Vectors =
        {
            "_PlanetCenter", "_CamPos", "_CamForward", "_CamRight", "_CamUp", "_MapDim", "_Sun", "_SunColor", "_AmbientTop", "_AmbientBottom", "_MarchP", "_StepP", "_LimitP",
            "_PhaseP", "_PhaseD", "_PhaseI", "_OutP", "_OutW", "_SkipP", "_SpacingP", "_ReuseP", "_LeapP", "_CostP", "_DitherP", "_UndulatusP", "_SkyProbeP", "_ReconP", "_ReconD", "_MarchTex_TexelSize",
            "_NoiseP", "_NoiseQ", "_NoiseR", "_NoiseS", "_NoiseT", "_BulgeP", "_CumuliformP", "_BlendP", "_MapReachCov", "_MapReachType",
            "_LightP", "_LightR", "_LightS", "_LightT", "_SunAir", "_LightU", "_LightV", "_CellA", "_CellB", "_CacheA", "_CacheX", "_CacheY", "_CacheZ", "_CacheH", "_CacheSlice",
            "_FarA", "_FarB", "_FarC", "_FarE", "_FarD", "_CullA", "_CullB", "_CullD", "_CullT", "_EdgeP", "_FieldP", "_FieldL", "_FieldHL", "_CloudFlowP",
            "_CloudPhase0", "_CloudPhase1"
        };

        internal static readonly string[] Arrays =
        {
            "_LayerA", "_LayerB", "_LayerC", "_LayerD", "_LayerE", "_DitherM", "_TypeUndulatus", "_TypeTopRough", "_NoiseOffset", "_NoiseLayer", "_NoiseStretch", "_NoiseAxis", "_LightM", "_LightL",
            "_MoonDir", "_MoonCol", "_BoltPos", "_BoltCol", "_LayerH", "_LayerH2", "_CullL", "_StepV", "_FieldC", "_FieldC2", "_FieldO", "_CellE"
        };

        internal static readonly string[] Textures =
        {
            "_TypeProfile", "_TypeColumn", "_TypeInfo", "_CovMaps", "_TypeMaps", "_CovReach", "_SceneDepth", "_MarchTex", "_NoiseShape", "_NoiseDetail", "_NoiseCurl", "_NoiseFlow",
            "_LightCache", "_HeightMaps", "_CullTiles", "_CullMax0", "_CullMax1", "_EdgeMask", "_CloudField", "_CloudField2", "_CloudFieldNow", "_CloudFlow", "_CloudWind"
        };

        // The variants of the layer pass: the test switches (multi_compile_local, CloudDevVariant.Keyword): the readout says for each whether the material has it on.
        internal static readonly string[] Keywords = { "CLOUD_DEV" };

        // Where the numbers come from: a material in the game and in the player, a stand-in in the tests.
        internal interface ISource
        {
            float Float(string name);
            Vector4 Vector(string name);
            Vector4[] Array(string name);
            Matrix4x4 Matrix(string name);
            // "<width>x<height>[x<depth>]" of the texture bound, or null for none
            string Texture(string name);
            bool KeywordOn(string name);
            // Every keyword the material has on (null: not known)
            string[] KeywordsOn();
        }

        private sealed class MaterialSource : ISource
        {
            private readonly Material m;

            internal MaterialSource(Material material)
            {
                m = material;
            }

            // The shader reads a uniform from the material where the material holds it, else from the globals (Shader.SetGlobal*: the cloud field's _FieldP,
            // _FieldHL, the sun map's ...). The material's getters return 0 for a uniform set only globally, so until 12-01 every global read back as 0 with no
            // failure named (PRUEFPROTOKOLL 496: _FieldP and _FieldHL stood at 0 in every dump and looked like a field switched off). Now a material value of 0
            // (or none) is read again from the globals: a uniform set to exactly 0 on the material while a global holds another value reads the global's
            // (the material's getters cannot tell "set to 0" from "not set"; the pass sets none of its uniforms both ways).
            public float Float(string name) { float v = m.GetFloat(name); return v != 0f ? v : Shader.GetGlobalFloat(name); }
            public Vector4 Vector(string name) { Vector4 v = m.GetVector(name); return v != Vector4.zero ? v : Shader.GetGlobalVector(name); }
            public Vector4[] Array(string name)
            {
                Vector4[] v = null;
                // an array never set on the material throws in the engine: the global's then (a throw there is named in readFailures by the caller)
                try { v = m.GetVectorArray(name); }
                catch (System.Exception) { }
                return v ?? Shader.GetGlobalVectorArray(name);
            }
            public Matrix4x4 Matrix(string name) { Matrix4x4 v = m.GetMatrix(name); return v != Matrix4x4.zero ? v : Shader.GetGlobalMatrix(name); }
            public bool KeywordOn(string name)
            {
                return m.IsKeywordEnabled(name);
            }
            public string[] KeywordsOn() { return m.shaderKeywords; }

            public string Texture(string name)
            {
                Texture t = m.GetTexture(name) ?? Shader.GetGlobalTexture(name);
                if (t == null) return null;
                var t3 = t as Texture3D;
                var ta = t as Texture2DArray;
                return t.width + "x" + t.height + (t3 != null ? "x" + t3.depth : ta != null ? "x" + ta.depth : "");
            }
        }

        internal static string Uniforms(Material material)
        {
            return material == null ? "{}" : Uniforms(new MaterialSource(material));
        }

        // {"floats": {...}, "vectors": {...}, "arrays": {...}, "matrices": {...}, "textures": {...}, "keywords": {...}, "keywordsOn": [...], "readFailures": [...]}; a vector
        // array the material does not hold is null. A read that throws (a vector array never set on the material, where the engine throws instead of returning null) is null
        // too and named in readFailures with the exception's message, so a capture cannot fail on it.
        internal static string Uniforms(ISource s)
        {
            var failures = new System.Collections.Generic.List<string>();
            var b = new StringBuilder(16384);
            b.Append("{\"floats\": {");
            for (int i = 0; i < Floats.Length; i++)
            {
                if (i > 0) b.Append(", ");
                b.Append('"').Append(Floats[i]).Append("\": ").Append(Num(s.Float(Floats[i])));
            }
            b.Append("},\n \"vectors\": {");
            for (int i = 0; i < Vectors.Length; i++)
            {
                if (i > 0) b.Append(",\n  ");
                b.Append('"').Append(Vectors[i]).Append("\": ");
                Vec(b, s.Vector(Vectors[i]));
            }
            b.Append("},\n \"arrays\": {");
            for (int i = 0; i < Arrays.Length; i++)
            {
                if (i > 0) b.Append(",\n  ");
                b.Append('"').Append(Arrays[i]).Append("\": ");
                Vector4[] a;
                try
                {
                    a = s.Array(Arrays[i]);
                }
                catch (Exception e)
                {
                    a = null;
                    failures.Add(Arrays[i] + ": " + e.GetType().Name + ": " + e.Message);
                }
                if (a == null) { b.Append("null"); continue; }
                b.Append('[');
                for (int k = 0; k < a.Length; k++)
                {
                    if (k > 0) b.Append(", ");
                    Vec(b, a[k]);
                }
                b.Append(']');
            }
            b.Append("},\n \"matrices\": {");
            for (int i = 0; i < Matrices.Length; i++)
            {
                if (i > 0) b.Append(", ");
                Matrix4x4 m = s.Matrix(Matrices[i]);
                b.Append('"').Append(Matrices[i]).Append("\": [");
                for (int r = 0; r < 4; r++)
                {
                    if (r > 0) b.Append(", ");
                    Vec(b, m.GetRow(r));
                }
                b.Append(']');
            }
            b.Append("},\n \"textures\": {");
            for (int i = 0; i < Textures.Length; i++)
            {
                if (i > 0) b.Append(", ");
                string t = s.Texture(Textures[i]);
                b.Append('"').Append(Textures[i]).Append("\": ").Append(t == null ? "null" : "\"" + t + "\"");
            }
            b.Append("},\n \"keywords\": {");
            for (int i = 0; i < Keywords.Length; i++)
            {
                if (i > 0) b.Append(", ");
                string on;
                try
                {
                    on = s.KeywordOn(Keywords[i]) ? "true" : "false";
                }
                catch (Exception e)
                {
                    on = "null";
                    failures.Add(Keywords[i] + ": " + e.GetType().Name + ": " + e.Message);
                }
                b.Append('"').Append(Keywords[i]).Append("\": ").Append(on);
            }
            b.Append("},\n \"keywordsOn\": ");
            string[] all = null;
            try
            {
                all = s.KeywordsOn();
            }
            catch (Exception e)
            {
                failures.Add("shaderKeywords: " + e.GetType().Name + ": " + e.Message);
            }
            if (all == null) b.Append("null");
            else
            {
                b.Append('[');
                for (int i = 0; i < all.Length; i++) b.Append(i > 0 ? ", " : "").Append(Str(all[i]));
                b.Append(']');
            }
            b.Append(",\n \"readFailures\": [");
            for (int i = 0; i < failures.Count; i++) b.Append(i > 0 ? ", " : "").Append(Str(failures[i]));
            b.Append("]}");
            return b.ToString();
        }

        internal static void Vec(StringBuilder b, Vector4 v)
        {
            b.Append('[').Append(Num(v.x)).Append(", ").Append(Num(v.y)).Append(", ").Append(Num(v.z)).Append(", ").Append(Num(v.w)).Append(']');
        }

        // A float as JSON: round-trip digits; NaN and the infinities (not JSON) as null.
        internal static string Num(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "null";
            return v.ToString("R", CultureInfo.InvariantCulture);
        }

        internal static string Num(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return "null";
            return v.ToString("R", CultureInfo.InvariantCulture);
        }

        internal static string Str(string s)
        {
            if (s == null) return "null";
            var b = new StringBuilder(s.Length + 2);
            b.Append('"');
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') b.Append('\\').Append(c);
                else if (c < ' ') b.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else b.Append(c);
            }
            return b.Append('"').ToString();
        }
    }
}
