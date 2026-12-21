using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Tests.Atmospheres.T10;

namespace ReDefinition.Tests.Atmospheres.T09
{
    // A measurement run for the concept VON-NULL (PRUEFPROTOKOLL 601): the extinction of the shipped cumulus layer's form types as a 3D block (the CPU twin of the cloud shadow:
    // the cloud field's read, the body on the bulge noise's rank, the type's profile), written as raw float32 (x, y, z) per metre, so that the existing form code stands on the
    // same yardstick as real 3D cloud fields. The twin leaves out the shader's fine bulges, the erosion and the top waves (LayerDensity.cs says so). It runs only when
    // FORMBLOCK_OUT names a directory.
    [TestClass]
    public class FormBlockExplore
    {
        private const int N = 256;
        private const double CellM = 40.0, R0 = 600000.0;

        private static double CovOf(CloudLayerDef layer, double f)
        {
            double lo = 0.0, hi = 2.0;
            for (int i = 0; i < 60; i++)
            {
                double mid = 0.5 * (lo + hi);
                if (CloudCells.Share(mid, layer.Coverage, layer.EffectiveEdgeSoftness, layer.EffectiveNoiseAmount) < f) lo = mid; else hi = mid;
            }
            return 0.5 * (lo + hi);
        }

        [TestMethod, TestCategory("Explore")]
        public void DumpTheFormTypesAsBlocks()
        {
            string folder = Environment.GetEnvironmentVariable("FORMBLOCK_OUT");
            if (string.IsNullOrEmpty(folder)) Assert.Inconclusive("A measurement run: it runs only when FORMBLOCK_OUT is set.");
            Directory.CreateDirectory(folder);
            CloudLayerDef layer = CloudLayerSchemaTests.ParseKerbin().Climate.Clouds.Layers.Single(l => l.Name == "Kerbin-cumulus").Build(1);
            var table = new LayerTypeTable(layer);
            double inner = layer.InnerAltitudeM, thick = layer.OuterAltitudeM - layer.InnerAltitudeM;
            double bx, by, bz;
            NoiseSeeds.BaseOffset(1u, 0, out bx, out by, out bz);
            var prm = new NoiseLayerParams
            {
                ScaleM = layer.EffectiveNoiseScaleM, Untile = true, Curl = true, OffsetX = bx, OffsetY = by, OffsetZ = bz, Seed = NoiseSeeds.LayerSeed(1u, 0), SphereScale = 1.0,
                ReferenceRadiusM = R0 + inner + 0.5 * thick
            };
            var noise = new CloudShadowShapeNoise();
            noise.Set(NoiseVolumeSet.Generate(NoiseSizes.ForLevel(1), 1u), new[] { prm }, null);
            noise.SetField(CloudField.Living.Build(1024), 0.0);
            int types = layer.Types.Count;
            var runs = new[] { new { Name = "stratocumulus", Type = 0, Top = 0.12 }, new { Name = "humilis", Type = 1, Top = 0.23 }, new { Name = "mediocris", Type = 2, Top = 0.50 } };
            foreach (var run in runs)
            {
                double typeValue = run.Type / (double)(types - 1);
                int nz = (int)Math.Ceiling(run.Top * thick / CellM);
                foreach (double cover in new[] { 0.15, 0.4, 0.9 })
                {
                    double cov = CovOf(layer, cover);
                    var data = new float[N * N * nz];
                    for (int i = 0; i < N; i++)
                    {
                        double lon = 0.3 + i * CellM / R0;
                        for (int j = 0; j < N; j++)
                        {
                            double lat = (j - N / 2) * CellM / R0;
                            double cx = Math.Cos(lat) * Math.Cos(lon), cy = Math.Cos(lat) * Math.Sin(lon), cz = Math.Sin(lat);
                            for (int k = 0; k < nz; k++)
                            {
                                double alt = inner + (k + 0.5) * CellM, r = R0 + alt, share = (alt - inner) / thick;
                                double s = noise.Share(0, layer, r * cx, r * cy, r * cz, cov, table, typeValue, share);
                                data[(i * N + j) * nz + k] = (float)LayerDensity.ExtinctionWithShare(layer, table, alt, cov, typeValue, s);
                            }
                        }
                    }
                    var bytes = new byte[data.Length * 4];
                    Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
                    File.WriteAllBytes(Path.Combine(folder, string.Format("{0}_{1:0.00}_{2}x{2}x{3}.f32", run.Name, cover, N, nz).Replace(',', '.')), bytes);
                }
            }
        }
    }
}
