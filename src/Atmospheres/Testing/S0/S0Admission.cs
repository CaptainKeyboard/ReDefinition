using System;
using System.Collections.Generic;
using System.IO;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Atmospheres
{
    // The answer for one cell: whether it runs, the label its rows, captures and sidecars carry, and why a verdict cell was refused.
    internal struct S0Admit
    {
        internal bool Runs;
        internal string Label;
        internal string Refusal;
    }

    // THE STUB RULE (S0-PLAN P08, ADDED 12-04 from P03-CHECK R6: "every capture and view whose field is P03's stub carries the 'stub' label
    // from StubPlace.ViewDataLine, and every acceptance / T0 / T1 / M2 path calls WeatherTexel RequireGenerator (or rejects the label)").
    //   - A RECORD runs on any weather; over the painted stub its label is StubPlace.ViewDataLine.
    //   - An ACCEPTANCE, T0, T1 or M2 cell calls WeatherTexel.RequireGenerator with the weather the host draws: a painted stub (or an unknown
    //     source, fail-closed) is refused; the cell does not run and its row says why.
    internal static class S0Admission
    {
        internal const string GeneratorLabel = "generator weather (I1 from the generator)";

        internal static S0Admit Admit(S0Purpose purpose, WeatherStateSource source)
        {
            string label = source == WeatherStateSource.Generator ? GeneratorLabel : source == WeatherStateSource.PaintedStub ? StubPlace.ViewDataLine
                : "weather source unknown (fail-closed)";
            if (purpose == S0Purpose.Record) return new S0Admit { Runs = true, Label = label };
            try
            {
                new WeatherTexel(source).RequireGenerator(Use(purpose));
                return new S0Admit { Runs = true, Label = label };
            }
            catch (InvalidOperationException e)
            {
                return new S0Admit { Runs = false, Label = label, Refusal = e.Message };
            }
        }

        internal static string Use(S0Purpose purpose)
        {
            switch (purpose)
            {
                case S0Purpose.Acceptance: return "an acceptance cell";
                case S0Purpose.T0: return "a T0 verdict";
                case S0Purpose.T1: return "a T1 verdict";
                case S0Purpose.M2: return "an M2 picture";
                default: return "a record";
            }
        }
    }

    // THE CAPTURES' CAP (S0-PLAN 3, C rule 20: "captures capped at 10 GB"): the oldest files of the start's capture folder go first until the
    // folder holds at most the cap. Returns the files removed.
    internal static class S0Captures
    {
        internal const long CapBytes = 10L * 1024 * 1024 * 1024;

        internal static List<string> Prune(string folder, long capBytes)
        {
            var removed = new List<string>();
            if (!Directory.Exists(folder)) return removed;
            var files = new List<FileInfo>();
            long total = 0;
            foreach (string path in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
            {
                var fi = new FileInfo(path);
                files.Add(fi);
                total += fi.Length;
            }
            files.Sort((a, b) =>
            {
                int c = a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc);
                return c != 0 ? c : string.CompareOrdinal(a.FullName, b.FullName);
            });
            foreach (FileInfo fi in files)
            {
                if (total <= capBytes) break;
                long len = fi.Length;
                fi.Delete();
                total -= len;
                removed.Add(fi.FullName);
            }
            return removed;
        }
    }
}
