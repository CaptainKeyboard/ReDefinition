using System;
using ReDefinition.Atmospheres;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // The numbers of the weather cell the player draws: the same size and place as the storm cell of the game's stored frames
    // (a forced cell of radius 6 km, base 600 m above the ground), the light and the wind. One object so that the runner's sweeps
    // can change a field and draw again.
    internal sealed class CellSettings
    {
        // The cell: radius and base above the ground, m.
        public float Radius = 6000f, BaseM = 600f;
        // The light: towards the sun, the sun's colour and its share.
        public Vector3 TowardsSun = new Vector3(0.3f, 0.6f, 0.74f).normalized;
        public Color SunColour = new Color(1.00f, 0.96f, 0.88f, 1f);
        public float SunShare = 0.3f;
        // The wind: a direction in degrees, the pattern's speed and the vertical shear as PraecipitatioMath has them.
        public float WindYaw = 20f, WindSpeed = 9f, Shear = 0.25f;

        // Sets a field by its name (the command line's -set name=value), false for a name that is not one.
        public bool Set(string name, float value)
        {
            switch (name)
            {
                case "radius": Radius = value; return true;
                case "base": BaseM = value; return true;
                case "sun": SunShare = value; return true;
                default: return false;
            }
        }
    }

    // The storm praecipitatio, drawn into the player's camera as the mod draws it (a bounding cylinder with the praecipitatio shader). It reads the
    // camera's depth; its GPU time goes through the proxy's timestamp queries (WeatherGpuTimer).
    internal sealed class WeatherRainShaft : MonoBehaviour
    {
        private static readonly int IdCell = Shader.PropertyToID("_Cell"), IdUp = Shader.PropertyToID("_Up"),
            IdRight = Shader.PropertyToID("_Right"), IdWind = Shader.PropertyToID("_Wind"),
            IdLook = Shader.PropertyToID("_Look"), IdSun = Shader.PropertyToID("_Sun"), IdSunColour = Shader.PropertyToID("_SunColour"),
            IdAmbient = Shader.PropertyToID("_AmbientColour"), IdNoise = Shader.PropertyToID("_Noise"),
            IdHeights = Shader.PropertyToID("_Heights");

        // Whether the praecipitatio is drawn, the settings, and the frame's number.
        internal bool PraecipitatioOn = true;
        internal CellSettings Cell = new CellSettings();
        internal int Frame;
        // The praecipitatio's rays are marched at most this far while the camera is inside the cell, m, and its step count.
        internal float PraecipitatioSteps = 28f;

        private Camera cam;
        private Material praecipitatioMaterial;
        private Texture3D noise;
        private CommandBuffer markBeforePraecipitatio, markAfterPraecipitatio;
        private GameObject praecipitatioObject;
        private Transform praecipitatioTransform;

        // Why the praecipitatio cannot be drawn, or null.
        internal string Problem;

        internal void Init(Camera camera)
        {
            cam = camera;
            Shader praecipitatioShader = Shader.Find("ReDefinition/AtmospheresStormVolume");
            if (praecipitatioShader == null)
            {
                Problem = "shader missing: praecipitatio";
                return;
            }
            int size = PraecipitatioMath.NoiseSize;
            byte[] voxels = StormNoise.Volume(size, PraecipitatioMath.NoisePeriod, PraecipitatioMath.NoiseOctaves, PraecipitatioMath.NoiseSeed);
            noise = new Texture3D(size, size, size, TextureFormat.RGBA32, true)
            {
                name = "weather player noise",
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear
            };
            var colours = new Color32[voxels.Length];
            for (int i = 0; i < voxels.Length; i++) colours[i] = new Color32(voxels[i], voxels[i], voxels[i], 255);
            noise.SetPixels32(colours);
            noise.Apply(true, true);

            praecipitatioMaterial = new Material(praecipitatioShader) { hideFlags = HideFlags.HideAndDontSave };
            praecipitatioMaterial.SetTexture(IdNoise, noise);
            praecipitatioMaterial.EnableKeyword("STORM_DEPTH");

            praecipitatioObject = new GameObject("weather player praecipitatio");
            praecipitatioObject.AddComponent<MeshFilter>().sharedMesh = CylinderMesh();
            var renderer = praecipitatioObject.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = praecipitatioMaterial;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            praecipitatioTransform = praecipitatioObject.transform;

            markBeforePraecipitatio = new CommandBuffer { name = "weather praecipitatio start" };
            markAfterPraecipitatio = new CommandBuffer { name = "weather praecipitatio end" };
            WeatherGpuTimer.Mark(markBeforePraecipitatio, WeatherGpuTimer.PraecipitatioStart);
            WeatherGpuTimer.Mark(markAfterPraecipitatio, WeatherGpuTimer.PraecipitatioEnd);
            cam.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, markBeforePraecipitatio);
            cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, markAfterPraecipitatio);
        }

        // The bounding cylinder of the praecipitatio, radius 1 and height 1 from y 0, as PraecipitatioPass builds it.
        private static Mesh CylinderMesh()
        {
            float[] v = PraecipitatioMath.CylinderVertices(PraecipitatioMath.Segments);
            var vertices = new Vector3[v.Length / 3];
            for (int i = 0; i < vertices.Length; i++) vertices[i] = new Vector3(v[i * 3], v[i * 3 + 1], v[i * 3 + 2]);
            var mesh = new Mesh { name = "weather player cylinder" };
            mesh.vertices = vertices;
            mesh.triangles = PraecipitatioMath.CylinderTriangles(PraecipitatioMath.Segments);
            mesh.bounds = new Bounds(new Vector3(0f, 0.5f, 0f), new Vector3(2f, 1f, 2f));
            return mesh;
        }

        // The praecipitatio's frame and the wind offsets of the frame; written before the camera culls. The frame's time is its number
        // over 60, so that a run repeats.
        internal void Prepare()
        {
            if (praecipitatioMaterial == null) return;
            CellSettings c = Cell;
            float time = Frame / 60f;
            double yaw = c.WindYaw * Math.PI / 180.0;
            float dx = (float)Math.Cos(yaw), dz = (float)Math.Sin(yaw);
            float offsetX = PraecipitatioMath.Wrap(dx * c.WindSpeed * time, PraecipitatioMath.CloudTileM);
            float offsetZ = PraecipitatioMath.Wrap(dz * c.WindSpeed * time, PraecipitatioMath.CloudTileM);
            float fall = PraecipitatioMath.Wrap(PraecipitatioMath.FallSpeed * time, PraecipitatioMath.StreakTileM);

            Transform t = cam.transform;
            Material m = praecipitatioMaterial;
            m.SetVector(IdCell, new Vector4(0f, 0f, 0f, c.Radius));
            m.SetVector(IdUp, new Vector4(0f, 1f, 0f, 0f));
            m.SetVector(IdRight, new Vector4(1f, 0f, 0f, 0f));
            m.SetVector(IdSun, new Vector4(c.TowardsSun.x, c.TowardsSun.y, c.TowardsSun.z, c.SunShare));
            m.SetVector(IdSunColour, c.SunColour);

            float below = 150f;
            praecipitatioTransform.position = new Vector3(0f, -below, 0f);
            praecipitatioTransform.localScale = new Vector3(c.Radius * PraecipitatioMath.Widening, c.BaseM + PraecipitatioMath.SnowOnlyHeadroomM + below,
                                                      c.Radius * PraecipitatioMath.Widening);
            m.SetVector(IdHeights, new Vector4(c.BaseM, c.BaseM + PraecipitatioMath.SnowOnlyHeadroomM, below, 0.6f));
            m.SetVector(IdWind, new Vector4(offsetX, offsetZ, dx * (float)PraecipitatioMath.Shear, fall));
            float longest = 60000f + c.Radius * 2f;
            Vector3 p = t.position;
            if (Mathf.Sqrt(p.x * p.x + p.z * p.z) < c.Radius) longest = Mathf.Min(longest, Mathf.Max(4f * 60f, 1.5f * c.BaseM));
            m.SetVector(IdLook, new Vector4(1f, PraecipitatioSteps, dz * (float)PraecipitatioMath.Shear, longest));
            m.SetVector(IdAmbient, new Color(0.72f, 0.76f, 0.82f, 1f));
            praecipitatioObject.SetActive(PraecipitatioOn);
        }
    }
}
