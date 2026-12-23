using System;
using System.Reflection;
using ReDefinition.Core;

namespace ReDefinition.Atmospheres
{
    // Whether the main mod's GPU profiler runs (-redefinitionGpuProfile). It sits in another assembly of the mod (ReDefinition), so it is reached by name; false where it is missing.
    internal static class GpuProfilerLink
    {
        internal const string ProfilerType = "ReDefinition.Probe.GpuProfiler", OnProperty = "On";

        private static Func<bool> on;
        private static bool resolved;

        internal static bool ProfilerOn
        {
            get
            {
                if (!resolved) Resolve();
                return on != null && on();
            }
        }

        private static void Resolve()
        {
            Type t = TypeLookup.Find(ProfilerType);
            if (t == null) return;
            resolved = true;
            try
            {
                PropertyInfo p = t.GetProperty(OnProperty, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                MethodInfo g = p == null ? null : p.GetGetMethod(true);
                if (g != null) on = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), g);
            }
            catch (Exception e)
            {
                AtmospheresLog.Failed("gpu-profiler-link", "the GPU profiler cannot be read", e);
                on = null;
            }
        }
    }
}
