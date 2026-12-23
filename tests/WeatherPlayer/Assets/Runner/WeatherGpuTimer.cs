using System;
using System.Runtime.InteropServices;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // The GPU time of a scene's passes and of the praecipitatio, by the proxy's timestamp queries (src/Probe/GpuProfiler.cs asks the same
    // exports): a marker issued into the render stream ends a query, and the proxy hands back the frame's markers in order with
    // the milliseconds from the Present before to each. SlabStart, SlabMarched and SlabComposited are the three marks every scene uses for
    // the start, the march and the end of its pass.
    internal static class WeatherGpuTimer
    {
        internal const int SlabStart = 101, SlabMarched = 102, SlabComposited = 103, PraecipitatioStart = 104, PraecipitatioEnd = 105;
        // S0 FS3: one more marker between the march and the accumulate pass (segment index 5)
        internal const int MarchEnd = 106;
        private const string Proxy = ReDefinition.Proxy.ProxyDll.Name;
        private static IntPtr markerFunc;
        private static bool failed;
        private static readonly int[] ids = new int[256];
        private static readonly float[] ms = new float[256];
        private static int lastFrame = -1;

        [DllImport(Proxy, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr KspProfGetMarkerFunc();

        [DllImport(Proxy, CallingConvention = CallingConvention.Cdecl)]
        private static extern void KspProfSetEnabled(int enabled);

        [DllImport(Proxy, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern void KspProfSetLabel(int id, string label);

        [DllImport(Proxy, CallingConvention = CallingConvention.Cdecl)]
        private static extern int KspProfRead([Out] int[] ids, [Out] float[] ms, int capacity, out int frameNumber);

        // Whether the proxy answers.
        internal static bool Available { get { return markerFunc != IntPtr.Zero; } }

        // Turns the proxy's queries on; false where its exports are not there.
        internal static bool Start()
        {
            if (failed) return false;
            try
            {
                markerFunc = KspProfGetMarkerFunc();
                KspProfSetEnabled(1);
                KspProfSetLabel(SlabStart, "slab start");
                KspProfSetLabel(SlabMarched, "slab march");
                KspProfSetLabel(SlabComposited, "slab composite");
                KspProfSetLabel(PraecipitatioStart, "praecipitatio start");
                KspProfSetLabel(PraecipitatioEnd, "praecipitatio");
                return markerFunc != IntPtr.Zero;
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                failed = true;
                return false;
            }
        }

        internal static void Mark(CommandBuffer buffer, int id)
        {
            if (markerFunc != IntPtr.Zero) buffer.IssuePluginEvent(markerFunc, id);
        }

        // The last complete frame's segments: the frame's GPU ms in total, and the ms up to each of our markers from the one
        // before it, in `into` by marker id (index 0..255 only for ids 101..105). False where there is no new frame.
        internal static bool Read(float[] segments, out float total, out int frame)
        {
            total = 0f;
            frame = 0;
            if (markerFunc == IntPtr.Zero) return false;
            int count = KspProfRead(ids, ms, ids.Length, out frame);
            if (frame == lastFrame || count < 2) return false;
            lastFrame = frame;
            total = ms[count - 1];
            for (int i = 0; i < segments.Length; i++) segments[i] = -1f;
            for (int i = 1; i < count; i++)
            {
                int slot = ids[i] - SlabStart;
                if (slot >= 0 && slot < segments.Length) segments[slot] = ms[i] - ms[i - 1];
            }
            return true;
        }
    }
}
