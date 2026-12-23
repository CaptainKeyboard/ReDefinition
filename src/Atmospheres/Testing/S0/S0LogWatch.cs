using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // WHAT THE LOG OF A START SAYS, COUNTED WHILE IT RUNS (start k20n): the failures no number of a cell shows - a module that failed, an exception of
    // ours, a shader that is not in the bundle or does not compile - and the order of the weather host's first lines. Engine-free: S0Probe
    // feeds it from Unity's log (any thread).
    internal sealed class S0LogWatch
    {
        // the weather host's lines of a clean first start, in their order
        internal static readonly string[] WeatherOrder =
        {
            "weather host: systems' mean", "weather host: generator I1 starting (", "weather host: generator I1 started (",
            "weather host: generator I1 first I1 keyframe ready",
        };

        private readonly object gate = new object();
        private readonly List<string> first = new List<string>();
        private readonly int[] seenAt = new int[WeatherOrder.Length];
        private int lines;

        internal int ModuleFailures { get; private set; }
        internal int OurExceptions { get; private set; }
        internal int ShaderFailures { get; private set; }
        internal int WeatherFailures { get; private set; }
        internal int GameResetLines { get; private set; }

        internal S0LogWatch()
        {
            for (int i = 0; i < seenAt.Length; i++) seenAt[i] = -1;
        }

        // exception: Unity's log type is an exception or an assertion; stack: its stack, "" without one
        internal void Add(string line, string stack, bool exception)
        {
            if (line == null) return;
            lock (gate)
            {
                lines++;
                if (exception)
                {
                    if (Ours(stack)) Count(line, () => OurExceptions++);
                    return;
                }
                if (line.IndexOf("Atmospheres: ", StringComparison.Ordinal) < 0) return;
                // a module the registry counts, and a part that caught its own exception and went off (AtmospheresLog.Failed: "... failed and are
                // switched off for this session", "... failed and is dropped")
                if ((line.IndexOf("module ", StringComparison.Ordinal) >= 0
                     && (line.IndexOf(" failed in ", StringComparison.Ordinal) >= 0 || line.IndexOf(" could not be made ", StringComparison.Ordinal) >= 0))
                    || line.IndexOf(" failed and ", StringComparison.Ordinal) >= 0 || line.IndexOf("switched off for this session", StringComparison.Ordinal) >= 0)
                    Count(line, () => ModuleFailures++);
                if (line.IndexOf("the bundle has no ", StringComparison.Ordinal) >= 0
                    || line.IndexOf("does not compile or run on this graphics device", StringComparison.Ordinal) >= 0)
                    Count(line, () => ShaderFailures++);
                int host = line.IndexOf("weather host: ", StringComparison.Ordinal);
                if (host < 0) return;
                if (line.IndexOf("game-state reset", host, StringComparison.Ordinal) >= 0) GameResetLines++;
                if (line.IndexOf(" failed to start: ", host, StringComparison.Ordinal) >= 0 || line.IndexOf(" stopped: ", host, StringComparison.Ordinal) >= 0
                    || line.IndexOf(" not started: ", host, StringComparison.Ordinal) >= 0 || line.IndexOf("FAILED", host, StringComparison.Ordinal) >= 0
                    || line.IndexOf("second try", host, StringComparison.Ordinal) >= 0 || line.IndexOf("reader detached", host, StringComparison.Ordinal) >= 0)
                    Count(line, () => WeatherFailures++);
                for (int i = 0; i < WeatherOrder.Length; i++)
                    if (seenAt[i] < 0 && line.IndexOf(WeatherOrder[i], host, StringComparison.Ordinal) >= 0) seenAt[i] = lines;
            }
        }

        // Whose code threw: the first frame of the stack that is not the engine's. A frame of ours further down only called it (the game's own handler
        // of a scene change throws while the probe loads the flight: SpaceCenterCamera2.OnSceneSwitch, k20l 20261222-122422, k20n 20261223-205029).
        private static readonly string[] Engine = { "UnityEngine.", "System.", "(wrapper " };

        private static bool Ours(string stack)
        {
            if (stack == null) return false;
            foreach (string raw in stack.Split('\n'))
            {
                string frame = raw.Trim();
                if (frame.StartsWith("at ", StringComparison.Ordinal)) frame = frame.Substring(3);
                if (frame.Length == 0 || Array.Exists(Engine, e => frame.StartsWith(e, StringComparison.Ordinal))) continue;
                return frame.StartsWith("ReDefinition", StringComparison.Ordinal);
            }
            return false;
        }

        private void Count(string line, Action count)
        {
            count();
            if (first.Count < 5) first.Add(line.Length > 200 ? line.Substring(0, 200) : line);
        }

        // every line of WeatherOrder was seen, each after the one before it
        internal bool WeatherInOrder
        {
            get
            {
                lock (gate)
                {
                    for (int i = 0; i < seenAt.Length; i++)
                        if (seenAt[i] < 0 || (i > 0 && seenAt[i] <= seenAt[i - 1])) return false;
                    return true;
                }
            }
        }

        // the first counted lines, for a text row
        internal string First
        {
            get { lock (gate) return first.Count == 0 ? "none" : string.Join(" | ", first.ToArray()); }
        }
    }
}
