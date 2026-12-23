using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // S0 P07: what goes into atmospheres.shaders (unity/Assets/ReDefinitionAtmospheres/Editor/AtmospheresBundleBuilder.cs: every *.shader
    // of the Shaders folder and the compute shaders of its ComputeShaders list, read from the builder's source) carries no code of the
    // withdrawn site path (DECISIONS D-FIELD-1): no bundled source reaches CloudSites.cginc through its includes, and no included file
    // names a CloudSites identifier outside comments. The field's shaders are in it and have .meta files (Unity imports them).
    [TestClass]
    public class AtmospheresBundleContentTests
    {
        private static string RepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "ReDefinition.sln"))) dir = Path.GetDirectoryName(dir);
            Assert.IsNotNull(dir, "repository root");
            return dir;
        }

        private static string Shaders { get { return Path.Combine(RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders"); } }

        // The builder's ComputeShaders list (the string literals between "ComputeShaders =" and the closing "};").
        private static List<string> BundledCompute()
        {
            string src = File.ReadAllText(Path.Combine(RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Editor", "AtmospheresBundleBuilder.cs"));
            Match m = Regex.Match(src, @"ComputeShaders\s*=\s*\{(?<body>[^}]*)\}");
            Assert.IsTrue(m.Success, "the builder's ComputeShaders list");
            var list = new List<string>();
            foreach (Match s in Regex.Matches(m.Groups["body"].Value, "\"([^\"]+)\""))
                list.Add(s.Groups[1].Value);
            return list;
        }

        private static List<string> Bundled()
        {
            var all = new List<string>(Directory.GetFiles(Shaders, "*.shader", SearchOption.TopDirectoryOnly));
            foreach (string c in BundledCompute()) all.Add(Path.Combine(Shaders, c));
            return all;
        }

        // The include closure of a source (beside it, then the Include folder; Unity's own includes are not in the project).
        private static void Closure(string path, HashSet<string> files)
        {
            if (!files.Add(Path.GetFileName(path))) return;
            Assert.IsTrue(File.Exists(path), "missing source " + path);
            foreach (string line in File.ReadAllLines(path))
            {
                Match m = Regex.Match(line, "^\\s*#include\\s+\"([^\"]+)\"");
                if (!m.Success) continue;
                string inc = m.Groups[1].Value;
                string next = Path.Combine(Path.GetDirectoryName(path), inc);
                if (!File.Exists(next)) next = Path.Combine(RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Include", Path.GetFileName(inc));
                if (File.Exists(next)) Closure(next, files);
                else if (string.Equals(Path.GetFileName(inc), "CloudSites.cginc", StringComparison.OrdinalIgnoreCase)) files.Add("CloudSites.cginc");
            }
        }

        private static string WithoutComments(string text)
        {
            text = Regex.Replace(text, @"/\*.*?\*/", "", RegexOptions.Singleline);
            return Regex.Replace(text, @"//[^\n]*", "");
        }

        [TestMethod]
        public void NoBundledShaderReachesTheSitePath()
        {
            List<string> bundled = Bundled();
            Assert.IsTrue(bundled.Count > 10, "the bundle's shaders");
            foreach (string src in bundled)
            {
                var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Closure(src, files);
                Assert.IsFalse(files.Contains("CloudSites.cginc"), Path.GetFileName(src) + " includes CloudSites.cginc (withdrawn site path)");
                foreach (string f in files)
                {
                    string p = Path.Combine(Shaders, f);
                    if (!File.Exists(p)) p = Path.Combine(RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Include", f);
                    string code = WithoutComments(File.ReadAllText(p));
                    Assert.IsFalse(Regex.IsMatch(code, @"\bCloudSites\w*"), f + " (included by " + Path.GetFileName(src) + ") names a CloudSites identifier");
                    Assert.IsFalse(Regex.IsMatch(code, @"\b_Site(Entries|Heads)\b"), f + " binds the site lists");
                }
            }
        }

        [TestMethod]
        public void TheFieldsShadersAreBundledAndImported()
        {
            CollectionAssert.Contains(BundledCompute(), "ReDefinitionAtmospheresFieldMarch.compute");
            CollectionAssert.DoesNotContain(BundledCompute(), "ReDefinitionAtmospheresMarch.compute", "P05's march includes the site path");
            CollectionAssert.DoesNotContain(BundledCompute(), "ReDefinitionAtmospheresSiteLists.compute");
            Assert.IsTrue(File.Exists(Path.Combine(Shaders, "ReDefinitionAtmospheresComposite.shader")), "the composite is a *.shader of the folder");
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Closure(Path.Combine(Shaders, "ReDefinitionAtmospheresFieldMarch.compute"), files);
            Closure(Path.Combine(Shaders, "ReDefinitionAtmospheresComposite.shader"), files);
            foreach (string f in new[] { "CloudDensityField.cginc", "CloudFieldDome.cginc", "CloudFieldLight.cginc", "CloudMarchCore.cginc", "CloudMarchLoop.cginc",
                         "CloudMarchLoopBody.cginc", "FieldQueryProcedural.cginc", "CoverageMarch.cginc", "OverlapRule.cginc", "ReDefinitionAtmospheresFieldMarchBody.cginc" })
                Assert.IsTrue(files.Contains(f), f + " is in the bundled field's closure");
            foreach (string f in files)
                Assert.IsTrue(File.Exists(Path.Combine(Shaders, f + ".meta")), f + " has a .meta (Unity imports it with a fixed GUID)");
            Assert.IsTrue(File.Exists(Path.Combine(Shaders, "ReDefinitionAtmospheresComposite.shader.meta")));
            Assert.IsTrue(File.Exists(Path.Combine(Shaders, "ReDefinitionAtmospheresFieldMarch.compute.meta")));
        }

        // S0 P10: the M2 unit kernels are bundled (the game's S0Probe loads them by name), stand alone (no include) and have a .meta.
        [TestMethod]
        public void TheUnitKernelsAreBundled()
        {
            CollectionAssert.Contains(BundledCompute(), "G0UnitCost.compute");
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Closure(Path.Combine(Shaders, "G0UnitCost.compute"), files);
            Assert.AreEqual(1, files.Count, "no include");
            Assert.IsTrue(File.Exists(Path.Combine(Shaders, "G0UnitCost.compute.meta")));
        }
    }
}
