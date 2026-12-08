using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD CHECK B4.4b (AKTUELLER-PLAN H): the coarse light networks in C# (CoarseLightNet) against coarse_export.py: the held-out pictures'
    // levels made with the networks (sum of the coarse twin's own contribution x exp(the network)) over the fine level. Runs when COARSE_OUT
    // names the folder with the pictures, the networks and coarse_levels.txt.
    [TestClass]
    public class CoarseLightNetExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void TheNetworksGiveThePythonLevels()
        {
            string dir = Environment.GetEnvironmentVariable("COARSE_OUT");
            if (string.IsNullOrEmpty(dir)) Assert.Inconclusive("A measurement run: it runs only when COARSE_OUT is set.");
            CoarseLightNet mid = CoarseLightNet.Load(Path.Combine(dir, "coarse_mid.bin")), far = CoarseLightNet.Load(Path.Combine(dir, "coarse_far.bin"));
            double worst = 0; int count = 0;
            foreach (string line in File.ReadAllLines(Path.Combine(dir, "coarse_levels.txt")))
            {
                string[] p = line.Split(' ');
                double want = double.Parse(p[1], CultureInfo.InvariantCulture);
                CoarseLightNet net = p[0].EndsWith("_c2560") ? far : mid;
                using (var r = new BinaryReader(File.OpenRead(Path.Combine(dir, p[0] + ".bin"))))
                {
                    int n = r.ReadInt32(), k = r.ReadInt32();
                    var x = new float[n * k]; for (int i = 0; i < x.Length; i++) x[i] = r.ReadSingle();
                    var skip = new float[n]; for (int i = 0; i < n; i++) skip[i] = r.ReadSingle();
                    var ct = new float[n]; for (int i = 0; i < n; i++) ct[i] = r.ReadSingle();
                    var cs = new float[n]; for (int i = 0; i < n; i++) cs[i] = r.ReadSingle();
                    double made = 0, fine = 0; var h1 = new double[net.Hidden]; var h2 = new double[net.Hidden];
                    for (int i = 0; i < n; i++) { made += cs[i] * Math.Exp(net.LogFactor(x, i * k, h1, h2)); fine += ct[i]; }
                    worst = Math.Max(worst, Math.Abs(made / fine / want - 1)); count++;
                }
            }
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0} held-out pictures: largest relative difference to the Python levels {1:G3}", count, worst));
            Assert.IsTrue(worst < 1e-4);
        }
    }
}
