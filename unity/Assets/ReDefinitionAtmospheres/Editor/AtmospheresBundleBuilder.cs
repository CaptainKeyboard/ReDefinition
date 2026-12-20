using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.EditorTools
{
    // Builds the shaders of ReDefinition Atmospheres into an AssetBundle of their own, atmospheres.shaders, and puts it into the Atmospheres folder
    // of the game. The atmospheres work without the rest of ReDefinition, so their bundle is not the main one (BundleBuilder). It holds every
    // *.shader of the folder and the compute shaders named in ComputeShaders (S0 P07: the density field's march, light fill and
    // reconstruction; the game reads them with AtmosphereShaders.GetCompute).
    //
    // Before the build every bundled source's include closure is read: a bundle that would carry the withdrawn site path (CloudSites.cginc,
    // DECISIONS D-FIELD-1) is refused. The unit test AtmospheresBundleContentTests repeats the check on the same lists.
    //
    // The same Unity version applies as for BundleBuilder: KSP 1.12.5 is Unity 2019.4.18f1, and the player rejects a bundle from
    // another version without a word.
    //
    // The KSP folder is -kspRoot, else the KspRoot environment variable, else the Steam location. The option -output writes the bundle to
    // that file instead of into the game's GameData.
    //
    //   * In the editor: menu "ReDefinition / Build Atmospheres AssetBundle"
    //   * Headless:      Unity.exe -batchmode -quit -projectPath <unity>
    //                      -executeMethod ReDefinition.EditorTools.AtmospheresBundleBuilder.BuildFromCommandLine
    //                      [-kspRoot "<path to KSP>"] [-output "<bundle file>"]
    public static class AtmospheresBundleBuilder
    {
        // The bundle's file name, which the mod's StormShaders loads; the shader sources; the Steam install.
        public const string BundleName = "atmospheres.shaders";
        private const string ShaderFolder = "Assets/ReDefinitionAtmospheres/Shaders";
        private const string DefaultKspRoot =
            @"C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program";

        // BUNDLED COMPUTE SHADERS (file names in ShaderFolder). The test AtmospheresBundleContentTests reads this list from this file.
        // ReDefinitionAtmospheresMarch.compute (P05's site-path march) and ReDefinitionAtmospheresSiteLists.compute are NOT bundled.
        // G0UnitCost.compute (S0 P10): the M2 unit-cost kernels, run by the test DLL's S0Probe in the main menu (cell menu.m2_kernels) and by
        // the weather player's p10-units; no product code reads it.
        public static readonly string[] ComputeShaders =
        {
            "ReDefinitionAtmospheresFieldMarch.compute",
            "G0UnitCost.compute",
            // S0 P20b: the generator's I1 on the game path (S0FieldHost, only while its switch is on)
            "ReDefinitionAtmospheresRdfGrid.compute",
            "ReDefinitionAtmospheresRegime.compute",
            // GPF-1: the weather chain's bake (FieldChainGpu, S0FieldHost.RunChain)
            "ReDefinitionAtmospheresFieldChain.compute",
        };

        // The include that no bundled shader may reach (the withdrawn site path, DECISIONS D-FIELD-1).
        public const string ForbiddenInclude = "CloudSites.cginc";

        [MenuItem("ReDefinition/Build Atmospheres AssetBundle")]
        public static void BuildFromMenu()
        {
            string kspRoot = EditorPrefs.GetString("ReDefinition.KspRoot", DefaultKspRoot);
            string message;
            bool ok = Build(kspRoot, null, out message);
            EditorUtility.DisplayDialog("ReDefinition Atmospheres", ok ? message : "Failed:\n\n" + message, ok ? "Good" : "Damn");
        }

        // Entry point for batch mode; the process exit code tells a script whether it worked.
        public static void BuildFromCommandLine()
        {
            string kspRoot = ArgumentValue("-kspRoot") ?? Environment.GetEnvironmentVariable("KspRoot") ?? DefaultKspRoot;
            string message;
            bool ok = Build(kspRoot, ArgumentValue("-output"), out message);
            if (ok)
            {
                Debug.Log("ReDefinition Atmospheres: " + message);
                EditorApplication.Exit(0);
            }
            else
            {
                Debug.LogError("ReDefinition Atmospheres: " + message);
                EditorApplication.Exit(1);
            }
        }

        // output: the bundle file to write; null for the Atmospheres folder of kspRoot's GameData.
        public static bool Build(string kspRoot, string output, out string message)
        {
            var shaders = new List<string>();
            foreach (string path in Directory.GetFiles(ShaderFolder, "*.shader", SearchOption.TopDirectoryOnly))
                shaders.Add(path.Replace('\\', '/'));
            if (shaders.Count == 0)
            {
                message = "There is not a single shader in " + ShaderFolder + ".";
                return false;
            }
            int shaderCount = shaders.Count;
            foreach (string name in ComputeShaders)
            {
                string path = ShaderFolder + "/" + name;
                if (!File.Exists(path))
                {
                    message = "The bundled compute shader " + path + " does not exist.";
                    return false;
                }
                shaders.Add(path);
            }
            foreach (string path in shaders)
            {
                string chain = ForbiddenChain(path, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                if (chain != null)
                {
                    message = "Refused: " + chain + " (" + ForbiddenInclude + " is the withdrawn site path, DECISIONS D-FIELD-1).";
                    return false;
                }
            }

            string stagingDir = Path.Combine("Temp", "ReDefinitionAtmospheresBundle");
            Directory.CreateDirectory(stagingDir);

            var build = new AssetBundleBuild { assetBundleName = BundleName, assetNames = shaders.ToArray() };

            EnsureGraphicsApis();

            AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(
                stagingDir,
                new[] { build },
                BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.ForceRebuildAssetBundle,
                BuildTarget.StandaloneWindows64);
            if (manifest == null)
            {
                message = "Unity produced no bundle. The shader errors are further up in the log.";
                return false;
            }

            string built = Path.Combine(stagingDir, BundleName);
            if (!File.Exists(built))
            {
                message = "Expected file missing: " + built;
                return false;
            }

            string target;
            if (output != null)
                target = Path.GetFullPath(output);
            else
            {
                if (!Directory.Exists(Path.Combine(kspRoot, "GameData")))
                {
                    message = "No GameData at '" + kspRoot + "'. Pass -kspRoot or -output.";
                    return false;
                }
                target = Path.Combine(Path.Combine(kspRoot, Path.Combine("GameData",
                    Path.Combine("ReDefinition", Path.Combine("Atmospheres", "Shaders")))), BundleName);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(built, target, true);
            long kb = new FileInfo(target).Length / 1024;
            message = shaderCount + " shaders and " + (shaders.Count - shaderCount) + " compute shaders bundled (" + kb + " KB):\n" + target;
            return true;
        }

        // The include chain from a source to ForbiddenInclude ("a.shader -> b.cginc -> CloudSites.cginc"), or null. Includes are looked up
        // beside the source and in the Include folder; Unity's own (UnityCG.cginc and the like) are not in the project and are skipped.
        private static string ForbiddenChain(string path, HashSet<string> seen)
        {
            string name = Path.GetFileName(path);
            if (string.Equals(name, ForbiddenInclude, StringComparison.OrdinalIgnoreCase)) return name;
            if (!seen.Add(name) || !File.Exists(path)) return null;
            foreach (string line in File.ReadAllLines(path))
            {
                string t = line.Trim();
                if (!t.StartsWith("#include")) continue;
                int a = t.IndexOf('"'), b = a >= 0 ? t.IndexOf('"', a + 1) : -1;
                if (b <= a) continue;
                string inc = t.Substring(a + 1, b - a - 1);
                string next = Path.Combine(Path.GetDirectoryName(path), inc).Replace('\\', '/');
                if (!File.Exists(next)) next = "Assets/ReDefinitionAtmospheres/Include/" + Path.GetFileName(inc);
                if (!File.Exists(next) && !string.Equals(Path.GetFileName(inc), ForbiddenInclude, StringComparison.OrdinalIgnoreCase)) continue;
                string sub = ForbiddenChain(next, seen);
                if (sub != null) return name + " -> " + sub;
            }
            return null;
        }

        // The bundle carries the kernels of Direct3D 11 and Direct3D 12, as the main bundle does: the game may run on either.
        private static void EnsureGraphicsApis()
        {
            GraphicsDeviceType[] wanted = { GraphicsDeviceType.Direct3D11, GraphicsDeviceType.Direct3D12 };
            GraphicsDeviceType[] current = PlayerSettings.GetGraphicsAPIs(BuildTarget.StandaloneWindows64);
            if (current != null && current.Length == wanted.Length)
            {
                bool same = true;
                for (int i = 0; i < wanted.Length; i++)
                    if (current[i] != wanted[i]) { same = false; break; }
                if (same) return;
            }
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, wanted);
        }

        private static string ArgumentValue(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }
    }
}
