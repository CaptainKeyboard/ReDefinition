using System;
using System.Collections.Concurrent;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE GRIDDED RDF ON THE CPU (engine-free): the double reference (RdfTrace.Trace over RdfGridField) and the float twin of the GPU
    // (RdfGridTraceFloat) over ONE set of rasters, per node and level, and the grid-L0 values by the upsample (RdfGrid.Upsample /
    // UpsampleF). Node results are cached by (node, level) and computed on demand (Lazy): a node is a pure function of (node, level, key
    // UT, rasters), so the result does not depend on the order or the thread of the requests.
    internal sealed class RdfGridCpu
    {
        internal readonly RdfSchedule Schedule;
        internal readonly RdfGridField Field;
        internal readonly RdfGridTraceFloat Float;
        private readonly Skeleton.Skeleton sk;
        private readonly float[] arrival = RdfGrid.NodeArrivalTable();
        private readonly ConcurrentDictionary<int, Lazy<double>> dbl = new ConcurrentDictionary<int, Lazy<double>>();
        private readonly ConcurrentDictionary<int, Lazy<float>> flt = new ConcurrentDictionary<int, Lazy<float>>();

        internal RdfGridCpu(Skeleton.Skeleton skeleton, double keyUt, Func<long, RdfGridRaster> rasters)
        {
            sk = skeleton;
            Schedule = RdfSchedule.GridL0(skeleton.Body.St);
            Field = new RdfGridField(skeleton, Schedule, keyUt, rasters);
            Float = new RdfGridTraceFloat(skeleton.Body, RdfPack.Body(skeleton.Body), Schedule, keyUt, rasters);
        }

        // the node's arrival as the GPU reads it (double rounded to float); the double reference starts from the same values
        internal void Arrival(int node, out float lat, out float lon)
        {
            lat = arrival[2 * node];
            lon = arrival[2 * node + 1];
        }

        internal RdfResult TraceDouble(int node, int m)
        {
            float la, lo;
            Arrival(node, out la, out lo);
            return RdfTrace.Trace(Field, Schedule, sk.Body.Sv, sk.Body.St, sk.Body.RadiusM, la, lo, m);
        }

        internal double NodeDouble(int node, int m)
        {
            return dbl.GetOrAdd(m * RdfGrid.NodeCount + node, key => new Lazy<double>(() => TraceDouble(node, m).Rh)).Value;
        }

        internal float NodeFloat(int node, int m)
        {
            return flt.GetOrAdd(m * RdfGrid.NodeCount + node, key => new Lazy<float>(() =>
            {
                float la, lo;
                Arrival(node, out la, out lo);
                return Float.Trace(la, lo, m);
            })).Value;
        }

        // grid-L0 RH of level m at a texel
        internal double TexelDouble(int texel, int m) { return RdfGrid.Upsample(texel, b => NodeDouble(b, m)); }

        internal float TexelFloat(int texel, int m) { return RdfGrid.UpsampleF(texel, b => NodeFloat(b, m)); }

        internal int NodesTracedDouble { get { return dbl.Count; } }
    }

    // RASTERS BY INDEX, built once on demand (thread-safe; a raster is a pure function of its snapshot)
    internal sealed class RdfGridRasterCache
    {
        private readonly Skeleton.Skeleton sk;
        private readonly ConcurrentDictionary<long, Lazy<RdfGridRaster>> map = new ConcurrentDictionary<long, Lazy<RdfGridRaster>>();
        private readonly object gate = new object();

        internal RdfGridRasterCache(Skeleton.Skeleton skeleton) { sk = skeleton; }

        internal RdfGridRaster Get(long index)
        {
            return map.GetOrAdd(index, i => new Lazy<RdfGridRaster>(() =>
            {
                // the catalogue is built under one lock (Skeleton.At is not documented thread-safe); Sample on a built snapshot is
                Skeleton.SkeletonSnapshot snap;
                lock (gate) snap = sk.At(i * sk.Body.Lattice.KeyframeSeconds);
                return RdfGridRaster.Build(sk, snap, i);
            })).Value;
        }

        internal void Put(RdfGridRaster r) { map[r.Index] = new Lazy<RdfGridRaster>(() => r); }

        internal int Count { get { return map.Count; } }

        internal void Clear() { map.Clear(); }
    }
}
