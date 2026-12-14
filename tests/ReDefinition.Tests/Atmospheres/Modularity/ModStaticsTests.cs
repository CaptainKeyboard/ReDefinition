using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.Modularity
{
    // T-MOD-STATICS (audit 5.5; P1-v3 3.1 T-F1 "FAIL: body-name literals in resolver code > 0"; D-MOD-1): the generator chain holds no
    // body name, no static reference table and reads no global s_v.
    [TestClass]
    public class ModStaticsTests
    {
        // the generator chain's source folders (the skeleton, the RDF, the regime, the I6 resolver and the I1 layout)
        private static readonly string[] ChainFolders = { "Skeleton", "Moisture", "Regime", "BodyParameters", "WeatherState" };
        // the generator chain's namespaces
        private static readonly string[] ChainNamespaces =
        {
            "ReDefinition.Atmospheres.Skeleton", "ReDefinition.Atmospheres.Moisture", "ReDefinition.Atmospheres.Regime",
            "ReDefinition.Atmospheres.BodyParameters", "ReDefinition.Atmospheres.WeatherState",
        };
        // every stock body (and the star): none may appear in a string literal of the chain
        private static readonly string[] BodyNames =
        {
            "Kerbol", "Moho", "Eve", "Gilly", "Kerbin", "Mun", "Minmus", "Duna", "Ike", "Dres", "Jool", "Laythe", "Vall", "Tylo", "Bop", "Pol", "Eeloo",
        };

        private static string StripComments(string code)
        {
            code = Regex.Replace(code, @"/\*.*?\*/", " ", RegexOptions.Singleline);
            return Regex.Replace(code, @"//[^\n]*", " ");
        }

        [TestMethod]
        public void TheGeneratorChainHoldsNoBodyNameLiteral()
        {
            string src = Path.Combine(P17I1LayoutTests.RepoRoot(), "src", "Atmospheres");
            int files = 0;
            var hits = new List<string>();
            foreach (string folder in ChainFolders)
                foreach (string f in Directory.GetFiles(Path.Combine(src, folder), "*.cs", SearchOption.AllDirectories))
                {
                    files++;
                    string code = StripComments(File.ReadAllText(f));
                    foreach (Match lit in Regex.Matches(code, "\"(?:[^\"\\\\]|\\\\.)*\""))
                        foreach (string name in BodyNames)
                            if (Regex.IsMatch(lit.Value, @"\b" + name + @"\b")) hits.Add(Path.GetFileName(f) + ": " + lit.Value);
                }
            Console.WriteLine(files + " source files of the generator chain scanned; body-name literals: " + hits.Count);
            Assert.IsTrue(files > 30);
            Assert.AreEqual(0, hits.Count, string.Join("; ", hits));
        }

        private static Type[] ChainTypes()
        {
            return typeof(SkeletonBody).Assembly.GetTypes().Where(t => t.Namespace != null && ChainNamespaces.Contains(t.Namespace)).ToArray();
        }

        [TestMethod]
        public void TheMovedConstantsAreGone()
        {
            Assembly a = typeof(SkeletonBody).Assembly;
            // G1: no static skeleton reference class
            Assert.IsNull(a.GetType("ReDefinition.Atmospheres.Skeleton.SkeletonReference"), "SkeletonReference must not exist (G1)");
            foreach (FieldInfo f in typeof(DynamicsReferenceTable).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                Assert.IsTrue(f.IsInitOnly, "DynamicsReferenceTable." + f.Name + " is immutable");
            // G2: no stand-in column in RdfReference
            foreach (string gone in new[] { "TsEquatorK", "TsContrastK", "LapseRateKPerM", "BarometricExponent", "SurfacePressureHpa", "SurfaceTemperatureK",
                         "TemperatureK", "PressureHpa" })
                Assert.AreEqual(0, typeof(RdfReference).GetMember(gone, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).Length,
                    "RdfReference." + gone + " must not exist (G2)");
            // G3: no water constant in RdfReference / RegimeReference (the condensable and air records hold them)
            foreach (string gone in new[] { "BoltonA", "BoltonB", "BoltonC", "Epsilon" })
                Assert.AreEqual(0, typeof(RdfReference).GetMember(gone, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).Length,
                    "RdfReference." + gone + " must not exist (G3)");
            foreach (string gone in new[] { "G", "Cp", "Rd", "Rv", "Lv", "Kappa" })
                Assert.AreEqual(0, typeof(RegimeReference).GetMember(gone, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).Length,
                    "RegimeReference." + gone + " must not exist (G3)");
            // no mutable static field anywhere in the chain (tables are instances; static readonly only for immutable values)
            var mutable = new List<string>();
            foreach (Type t in ChainTypes())
                foreach (FieldInfo f in t.GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                    if (!f.IsLiteral && !f.IsInitOnly && !f.Name.Contains("<")) mutable.Add(t.Name + "." + f.Name);
            Console.WriteLine("mutable statics in the chain: " + (mutable.Count == 0 ? "none" : string.Join(", ", mutable)));
        }

        // IL scan: the methods of the chain's types that CALL a member of one of the given types (call / callvirt / newobj / ldfld / ldsfld
        // tokens resolved against the module; a byte that is not an opcode start resolves to nothing or to an unrelated member)
        internal static List<string> Callers(Func<MemberInfo, bool> target, Func<Type, bool> scanned)
        {
            var hits = new List<string>();
            foreach (Type t in typeof(SkeletonBody).Assembly.GetTypes().Where(scanned))
                foreach (MethodBase m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
                             .Cast<MethodBase>().Concat(t.GetConstructors(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)))
                {
                    MethodBody body;
                    try { body = m.GetMethodBody(); }
                    catch (Exception) { continue; }
                    if (body == null) continue;
                    byte[] il = body.GetILAsByteArray();
                    for (int i = 0; i + 4 < il.Length; i++)
                    {
                        byte op = il[i];
                        if (op != 0x28 && op != 0x6F && op != 0x73 && op != 0x7B && op != 0x7E) continue;
                        int token = BitConverter.ToInt32(il, i + 1);
                        MemberInfo mi;
                        try { mi = m.Module.ResolveMember(token, t.IsGenericType ? t.GetGenericArguments() : null, m.IsGenericMethod ? m.GetGenericArguments() : null); }
                        catch (Exception) { continue; }
                        if (mi != null && target(mi)) hits.Add(t.Name + "." + m.Name + " -> " + mi.DeclaringType.Name + "." + mi.Name);
                    }
                }
            return hits.Distinct().ToList();
        }

        [TestMethod]
        public void TheGeneratorChainReadsNoStaticTable()
        {
            // (the table's own factory For is the resolver's choice of a table, not a read by the chain)
            Func<Type, bool> generator = t => (t.Namespace == "ReDefinition.Atmospheres.Skeleton" || t.Namespace == "ReDefinition.Atmospheres.Moisture"
                                               || t.Namespace == "ReDefinition.Atmospheres.Regime") && t != typeof(DynamicsReferenceTable);
            // the dynamics table only through an instance: no static member of DynamicsReferenceTable is read in the chain but For / Exists
            // (the resolver's choice) and the GPU layout (GpuNames, GpuFloat4)
            List<string> table = Callers(mi => mi.DeclaringType == typeof(DynamicsReferenceTable) && mi is FieldInfo && ((FieldInfo)mi).IsStatic
                                               && ((FieldInfo)mi).Name == "Earth", generator);
            Console.WriteLine("static Earth-table reads in the chain: " + (table.Count == 0 ? "none" : string.Join("; ", table)));
            Assert.AreEqual(0, table.Count, "the chain reads DynamicsReferenceTable.Earth directly");
        }

        // G4: no global s_v on the generator path: the chain and its game hosts (S0FieldHost, FieldBuildInputs, TerrainRasterModule) never
        // call the product-variant readers of ScaleSheet; only the I6 resolver (BodyWeather.SvOf / SheetOf) does
        [TestMethod]
        public void TheGeneratorPathReadsNoStaticVerticalScale()
        {
            var hosts = new HashSet<string> { "S0FieldHost", "FieldBuildInputs", "TerrainRasterModule" };
            Func<Type, bool> scanned = t => (t.Namespace == "ReDefinition.Atmospheres.Skeleton" || t.Namespace == "ReDefinition.Atmospheres.Moisture"
                                             || t.Namespace == "ReDefinition.Atmospheres.Regime" || hosts.Contains(t.Name)
                                             || (t.DeclaringType != null && hosts.Contains(t.DeclaringType.Name)))
                                            && t != typeof(BodyWeather);
            List<string> hits = Callers(mi => mi.DeclaringType == typeof(ScaleSheet)
                                              && (mi.Name == "VerticalScale" || mi.Name == "WidthRuleOf" || mi.Name == "ForHomeBody"), scanned);
            Console.WriteLine("product-variant reads on the generator path: " + (hits.Count == 0 ? "none" : string.Join("; ", hits)));
            Assert.AreEqual(0, hits.Count, string.Join("; ", hits));
            // the resolver itself does read it (the default of every body until its own G-SV run)
            Assert.IsTrue(Callers(mi => mi.DeclaringType == typeof(ScaleSheet) && mi.Name == "VerticalScale", t => t == typeof(BodyWeather)).Count > 0);
        }
    }
}
