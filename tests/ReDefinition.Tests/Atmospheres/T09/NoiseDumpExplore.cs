using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.T09
{
    // A measurement run for the concept (AKTUELLER-PLAN B6, PRUEFPROTOKOLL 684): the existing noise volumes (the shape volume with its equalised mip chain, the detail
    // volume) as raw bytes, so that their spectrum and their erosion of a generated cloud's rim can be compared offline with the generator's own noise. It runs only
    // when NOISEDUMP_OUT names a directory. Nothing here is product code.
    [TestClass]
    public class NoiseDumpExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void DumpTheNoiseVolumes()
        {
            string folder = Environment.GetEnvironmentVariable("NOISEDUMP_OUT");
            if (string.IsNullOrEmpty(folder)) Assert.Inconclusive("A measurement run: it runs only when NOISEDUMP_OUT is set.");
            Directory.CreateDirectory(folder);
            const int n = 128;
            byte[] shape = NoiseVolumes.Shape(n, 1u);
            File.WriteAllBytes(Path.Combine(folder, "shape_" + n + ".u8"), shape);
            byte[][] mips = NoiseVolumes.ShapeMips(shape, n);
            for (int m = 0; m < mips.Length && (n >> (m + 1)) >= 8; m++) File.WriteAllBytes(Path.Combine(folder, "shape_mip" + (m + 1) + "_" + (n >> (m + 1)) + ".u8"), mips[m]);
            File.WriteAllBytes(Path.Combine(folder, "detail_64.u8"), NoiseVolumes.Detail(64, 2u));
        }
    }
}
