using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Tests.Atmospheres.MoistureTests
{
    // D-GF-97 purity diagnosis (rdfgrid.purity.nodes_differ 24 on raster-slices 0ae21b89): the snapshot packs the raster kernel reads are
    // built by ONE skeleton on the worker in rdf-grid-gates' order (UT 12445200's window, its next raster, the windows of 10231800 and
    // 12362400, then 12445200's window again). Each pack must be bit-equal to its first build whatever was built in between, so a
    // rebuilt raster can only differ through the GPU path, not through its input.
    [TestClass]
    public class RdfPackHistoryTests
    {
        private static float[] Pack(Skeleton sk, long raster)
        {
            var p = new RdfPackedSnapshot();
            RdfSnapshotWorker.Build(sk, RdfGridHostCore.LatticeOfRaster(raster), p);
            return (float[])p.Data.Clone();
        }

        [TestMethod]
        public void ThePackIsPureOverTheGatesSceneHistory()
        {
            var s = new Skeleton(P19RdfTests.Kerbin().Body);
            const int per = 113;
            var first = new float[per][];
            for (int k = 0; k < per; k++) first[k] = Pack(s, 20742 - k);
            Pack(s, 20743);
            for (int k = 0; k < per; k++) Pack(s, 17053 - k);
            for (int k = 0; k < per; k++) Pack(s, 20604 - k);
            int rasters = 0, floats = 0;
            for (int k = 0; k < per; k++)
            {
                float[] again = Pack(s, 20742 - k);
                int d = 0;
                for (int i = 0; i < again.Length; i++)
                    if (BitConverter.ToInt32(BitConverter.GetBytes(again[i]), 0) != BitConverter.ToInt32(BitConverter.GetBytes(first[k][i]), 0)) d++;
                if (d == 0) continue;
                rasters++;
                floats += d;
                Console.WriteLine("raster " + (20742 - k) + ": " + d + " floats differ");
            }
            Assert.AreEqual(0, rasters, floats + " floats in " + rasters + " rasters");
        }
    }
}
