using System;
using System.Runtime.InteropServices;

namespace ReDefinition.Atmospheres
{
    // The process's memory for the G0 probe's memory rows (fix round 3): Windows' own counters through K32GetProcessMemoryInfo (kernel32, the
    // psapi call Windows 7 and later export from kernel32), since Mono's Process.PrivateMemorySize64 read 0 in the game (K-G0 rerun 12:22);
    // System.Diagnostics.Process (after Refresh) where the native call fails; and Unity's own counters.
    internal static class G0Memory
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCountersEx
        {
            public uint Cb;
            public uint PageFaultCount;
            public UIntPtr PeakWorkingSetSize;
            public UIntPtr WorkingSetSize;
            public UIntPtr QuotaPeakPagedPoolUsage;
            public UIntPtr QuotaPagedPoolUsage;
            public UIntPtr QuotaPeakNonPagedPoolUsage;
            public UIntPtr QuotaNonPagedPoolUsage;
            public UIntPtr PagefileUsage;
            public UIntPtr PeakPagefileUsage;
            public UIntPtr PrivateUsage;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool K32GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCountersEx counters, uint size);

        internal struct Reading
        {
            internal double WorkingSetMb, PrivateMb, UnityAllocatedMb, UnityReservedMb, MonoUsedMb, GraphicsDriverMb;
            internal string Method;
        }

        internal static Reading Read()
        {
            var r = new Reading { WorkingSetMb = double.NaN, PrivateMb = double.NaN, Method = "none" };
            try
            {
                ProcessMemoryCountersEx c;
                if (K32GetProcessMemoryInfo(GetCurrentProcess(), out c, (uint)Marshal.SizeOf(typeof(ProcessMemoryCountersEx))))
                {
                    r.WorkingSetMb = c.WorkingSetSize.ToUInt64() / 1048576.0;
                    r.PrivateMb = c.PrivateUsage.ToUInt64() / 1048576.0;
                    r.Method = "K32GetProcessMemoryInfo";
                }
            }
            catch (Exception)
            {
                // Not reachable in this runtime: the managed reading below.
            }
            if (r.Method == "none")
            {
                try
                {
                    using (System.Diagnostics.Process p = System.Diagnostics.Process.GetCurrentProcess())
                    {
                        p.Refresh();
                        r.WorkingSetMb = p.WorkingSet64 / 1048576.0;
                        r.PrivateMb = p.PrivateMemorySize64 / 1048576.0;
                        r.Method = "System.Diagnostics.Process";
                    }
                }
                catch (Exception)
                {
                    r.Method = "none";
                }
            }
            r.UnityAllocatedMb = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576.0;
            r.UnityReservedMb = UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576.0;
            r.MonoUsedMb = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() / 1048576.0;
            // [VERIFY] Unity documents this counter for development players; it reads 0 in KSP's release player (K-G0 rerun 12:22).
            r.GraphicsDriverMb = UnityEngine.Profiling.Profiler.GetAllocatedMemoryForGraphicsDriver() / 1048576.0;
            return r;
        }
    }
}
