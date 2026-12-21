using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // LOAD PATH (k20l 220647: lp.ksc 77 frames > 20 ms, 22 of them with a garbage collection, gc_frame_ms_max 127.6): the managed bytes the
    // pre-warm's workers allocate per call (AppDomain monitoring, .NET Framework; the game's Mono allocates the same arrays): a generator
    // snapshot (Skeleton.At + RdfSnapshotWorker.Build into a pooled pack, 227 in the KSC's first 8 s), a key cell list (the generator's
    // cell worker, WarpTierBuilder CellsOnly + its cell pack, one per keyframe) and a warp tier state (WarpTierBuilder.Build).
    [TestClass]
    public class LoadPathAllocExplore
    {
        private static long Allocated()
        {
            GC.Collect();
            return AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
        }

        private static string Mb(double b) { return (b / 1048576.0).ToString("0.000", CultureInfo.InvariantCulture); }

        [TestMethod, TestCategory("Explore")]
        public void TheWorkersBytesPerCall()
        {
            AppDomain.MonitoringIsEnabled = true;
            Skel s0 = P19RdfTests.Kerbin();
            var sk = new Skel(s0.Body);
            double ut = P19RdfTests.KeyUts(1, 31)[0];
            long li = (long)Math.Round(ut / s0.Body.Lattice.PackSeconds);
            var pack = new RdfPackedSnapshot();
            // warm (JIT, memos)
            RdfSnapshotWorker.Build(sk, li - 50, pack);
            const int n = 40;
            long a0 = Allocated();
            for (int i = 0; i < n; i++) RdfSnapshotWorker.Build(sk, li + i, pack);
            long snap = (Allocated() - a0) / n;
            long a1 = Allocated();
            for (int i = 0; i < n; i++) sk.At((li + 1000 + i) * s0.Body.Lattice.PackSeconds);
            long at = (Allocated() - a1) / n;

            var cells = new WarpTierBuilder(new Skel(s0.Body), L0Cube.N) { CellsOnly = true };
            var cf = new WarpTierFrame();
            cells.Build(ut - 600.0, cf);
            const int k = 8;
            long a2 = Allocated();
            for (int i = 0; i < k; i++) cells.Build(ut + 600.0 * i, cf);
            long cellList = (Allocated() - a2) / k;

            var tier = new WarpTierBuilder(new Skel(s0.Body), WarpTierGrid.DefaultN);
            var tf = new WarpTierFrame();
            tier.Build(ut - 600.0, tf);
            long a3 = Allocated();
            for (int i = 0; i < k; i++) tier.Build(ut + 600.0 * i, tf);
            long tierState = (Allocated() - a3) / k;

            Console.WriteLine("generator snapshot (Build into a pooled pack): " + Mb(snap) + " MB per snapshot, of it Skeleton.At " + Mb(at) + " MB");
            Console.WriteLine("  x 227 snapshots in the KSC's first ~8 s: " + Mb(227.0 * snap) + " MB, " + Mb(227.0 * snap / 8.0) + " MB/s");
            Console.WriteLine("key cell list (CellsOnly build): " + Mb(cellList) + " MB per keyframe");
            Console.WriteLine("warp tier state (Build, grid 256): " + Mb(tierState) + " MB per state");
        }

        // k20l 222945 vs k20lb 222655: the field build allocates ~2.75 GB in its 20 s of main menu and ~0.95 GB in the Space Center above the
        // baseline, while the managed heap stays ~1.6 GB (temporaries). The build's parts: bytes allocated, bytes still held after, seconds
        [TestMethod, TestCategory("Explore")]
        public void TheFieldBuildsBytesByPart()
        {
            AppDomain.MonitoringIsEnabled = true;
            ReDefinition.Atmospheres.DensityField.Host.FieldBuildInputs inputs = S0Series.S0TablesKeyTests.Game(
                ReDefinition.Atmospheres.DensityField.Host.FieldBuildInputs.Values(SurfaceTemperatureFill.FromSamples(S0Series.S0TablesWarmUp.FromDump())));
            ScaleSheet sheet = inputs.Sheet();
            ReDefinition.Atmospheres.Sites.StubI1 stub = inputs.Stub(sheet);
            Part("BillowVolume.Bake (default 128^3)", () => ReDefinition.Atmospheres.DensityField.BillowVolume.Bake());
            Part("FieldWeatherMap.Build (stub map)", () => ReDefinition.Atmospheres.DensityField.Stub.FieldWeatherMap.Build(
                ReDefinition.Atmospheres.DensityField.Stub.FieldWeatherMap.DefaultSize, ReDefinition.Atmospheres.DensityField.Stub.FieldWeatherMap.DefaultTexelM, true, true));
            Part("DensityFieldSlice.Build (product, uncalibrated: map + heap + billow + footprint + rows)",
                () => ReDefinition.Atmospheres.DensityField.DensityFieldSlice.Build(stub, calibrateCover: false));
            int n = ReDefinition.Atmospheres.DensityField.FootprintField.DefaultSize;
            double[] gauss = null;
            Part("FootprintField.Gaussian (one band, 2048^2, with its FFT)", () => gauss = ReDefinition.Atmospheres.DensityField.FootprintField.Gaussian(n,
                ReDefinition.Atmospheres.DensityField.FootprintField.Slope, 20.0, 200.0, 7u, 0.0));
            Part("FootprintField.NormalScores (2048^2)", () => ReDefinition.Atmospheres.DensityField.FootprintField.NormalScores(gauss));
            double wf = stub.Sheet.SingleCellWidthM(1.0);
            Part("FootprintField.Bake (the product's: SizeDome, size channel)", () => ReDefinition.Atmospheres.DensityField.FootprintField.Bake(wf,
                n, ReDefinition.Atmospheres.DensityField.FootprintField.Seed, stub.Sheet.OrganisedLengthM(1.0), 1.0, double.NaN, double.NaN, true));
            Part("SpatioTemporalBlueNoise.Generate (default)", () => ReDefinition.Atmospheres.CloudRender.SpatioTemporalBlueNoise.Generate(
                ReDefinition.Atmospheres.CloudRender.SpatioTemporalBlueNoise.DefaultSize, ReDefinition.Atmospheres.CloudRender.SpatioTemporalBlueNoise.DefaultSlices,
                ReDefinition.Atmospheres.CloudRender.SpatioTemporalBlueNoise.DefaultSigmaS, ReDefinition.Atmospheres.CloudRender.SpatioTemporalBlueNoise.DefaultSigmaT, 1));
        }

        private static void Part(string name, Func<object> f)
        {
            long a0 = Allocated();
            long held0 = GC.GetTotalMemory(true);
            var w = System.Diagnostics.Stopwatch.StartNew();
            object o = f();
            double s = w.Elapsed.TotalSeconds;
            long a1 = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
            long held1 = GC.GetTotalMemory(true);
            GC.KeepAlive(o);
            Console.WriteLine(name + ": allocated " + Mb(a1 - a0) + " MB, held " + Mb(held1 - held0) + " MB, " + s.ToString("0.0", CultureInfo.InvariantCulture) + " s");
        }
    }
}
