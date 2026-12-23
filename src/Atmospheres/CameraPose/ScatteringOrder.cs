using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.CameraPose
{
    // The order of a cloud pass against Scatterer's screen-space scattering, and the greatest scene depth that may end a cloud ray.
    //
    // Scatterer's screen-space scattering sits at the camera event BeforeForwardAlpha and is put on the camera anew every frame
    // while the camera culls, so it runs after a buffer that stays on the camera. It copies the screen and writes every pixel that has a scene depth
    // back with the air of the path to that depth: a cloud in front of the sea takes the aerial perspective of the sea behind it, a cloud in front of the sky none
    // (K-T2d start 51, above views: the cloud's colour steps at the sea horizon's row). Both of its buffers carry ScatteringBufferMark in their name
    // ("Scatterer screen-space scattering CommandBuffer", "Scatterer 1/4 res screen-space scattering CommandBuffer").
    internal static class ScatteringOrder
    {
        internal const string ScatteringBufferMark = "screen-space scattering";
        // The GPU profiler's end marker of a camera event (GpuProfiler.LayOutCamera): a buffer moved behind it is outside the profiler's bracket,
        // and the profiler records that re-adding buffers around its markers darkens the frame, so the pass stays where it is while a marker stands.
        internal const string ProfilerMarkerMark = ": until the end of ";

        // Whether the pass's buffers are moved to the end of the event's list before the camera renders: the switch is on,
        // a scattering buffer stands behind the pass and no profiler marker stands at the event. names: the event's buffers in their order.
        internal static bool MoveBehindScattering(bool switchOn, IList<string> names, string passName)
        {
            if (!switchOn || names == null) return false;
            int pass = -1;
            bool behind = false;
            for (int i = 0; i < names.Count; i++)
            {
                string name = names[i] ?? "";
                if (name.IndexOf(ProfilerMarkerMark, StringComparison.Ordinal) >= 0) return false;
                if (name == passName) { pass = i; behind = false; }
                else if (pass >= 0 && name.IndexOf(ScatteringBufferMark, StringComparison.Ordinal) >= 0) behind = true;
            }
            return pass >= 0 && behind;
        }

        // The greatest scene depth in m that limits the clouds (0: none; master plan 46.4, PRUEFPROTOKOLL 349). While the body's ground
        // is drawn, every depth counts. While it is not (the planet is the scaled one, which is not in the camera's depth), only vessels are local, and KSP draws none
        // beyond the range at which it unloads them: twice the largest unload range of the active vessel's situations (the margin for a vessel on its way out).
        internal const float LocalDepthMargin = 2f;

        internal static float SceneDepthMaxM(bool groundActive, float largestUnloadRangeM)
        {
            if (groundActive || !(largestUnloadRangeM > 0f)) return 0f;
            return largestUnloadRangeM * LocalDepthMargin;
        }
    }
}
