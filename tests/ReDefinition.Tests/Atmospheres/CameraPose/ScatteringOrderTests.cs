using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.CameraPose;

namespace ReDefinition.Tests.Atmospheres.CameraPose
{
    // The order of a cloud pass against Scatterer's screen-space scattering at the pass's camera event (ScatteringOrder.MoveBehindScattering), and the
    // greatest scene depth that counts (SceneDepthMaxM).
    // The lists are the buffer names of K-T2d start 51 (T09d env cameraBuffers) with the buffers the installed Scatterer adds per frame
    // (ScatteringCommandBuffer: "Scatterer screen-space scattering CommandBuffer", "Scatterer 1/4 res screen-space scattering CommandBuffer").
    // The move itself needs the game.
    [TestClass]
    public class ScatteringOrderTests
    {
        private const string Pass = "a cloud pass";

        private static List<string> Start51(string scattering)
        {
            var names = new List<string> { "ReDefinition moon glow", "a depth copy", Pass, "a later pass" };
            if (scattering != null) names.Add(scattering);
            return names;
        }

        [TestMethod]
        public void ThePassMovesWhereScatterersScatteringStandsBehindIt()
        {
            Assert.IsTrue(ScatteringOrder.MoveBehindScattering(true, Start51("Scatterer screen-space scattering CommandBuffer"), Pass));
            Assert.IsTrue(ScatteringOrder.MoveBehindScattering(true, Start51("Scatterer 1/4 res screen-space scattering CommandBuffer"), Pass));
        }

        [TestMethod]
        public void WithoutAScatteringBufferTheOrderStaysAsItIs()
        {
            Assert.IsFalse(ScatteringOrder.MoveBehindScattering(true, Start51(null), Pass), "no Scatterer: the default order");
            Assert.IsFalse(ScatteringOrder.MoveBehindScattering(true, new List<string>(), Pass));
            Assert.IsFalse(ScatteringOrder.MoveBehindScattering(true, null, Pass));
        }

        [TestMethod]
        public void AfterTheMoveThePassIsBehindTheScatteringAndNothingMoves()
        {
            var moved = new List<string> { "ReDefinition moon glow", "a later pass", "Scatterer screen-space scattering CommandBuffer", "a depth copy", Pass };
            Assert.IsFalse(ScatteringOrder.MoveBehindScattering(true, moved, Pass));
        }

        [TestMethod]
        public void TheSwitchOffKeepsTheOldOrder()
        {
            Assert.IsFalse(ScatteringOrder.MoveBehindScattering(false, Start51("Scatterer screen-space scattering CommandBuffer"), Pass));
        }

        [TestMethod]
        public void AProfilerMarkerAtTheEventKeepsThePassInsideItsBracket()
        {
            List<string> names = Start51("Scatterer screen-space scattering CommandBuffer");
            names.Add("Camera 00: until the end of BeforeForwardAlpha");
            Assert.IsFalse(ScatteringOrder.MoveBehindScattering(true, names, Pass));
        }

        [TestMethod]
        public void AListWithoutThePassMovesNothing()
        {
            var names = new List<string> { "ReDefinition moon glow", "Scatterer screen-space scattering CommandBuffer" };
            Assert.IsFalse(ScatteringOrder.MoveBehindScattering(true, names, Pass));
        }

        // Every buffer name Scatterer 0.0838's DLL carries (read from the installed Scatterer.dll), and the two the plan moves behind.
        private static readonly string[] ScattererBuffers =
        {
            "Scatterer raymarched godrays CommandBuffer", "Scatterer DepthToDistanceCommandBuffer", "Scatterer ScreenspaceShadowMaskCopy CommandBuffer",
            "Scatterer ShadowRemoveFade CommandBuffer", "Scatterer ScreenspaceShadowMaskmodulate CommandBuffer", "Scatterer ShadowMapRetrieve CommandBuffer",
            "Scatterer caustics shadowMask modulate CommandBuffer", "Scatterer caustics renderer CommandBuffer", "Scatterer legacy godrays CommandBuffer",
            "Scatterer shadowMap copy CommandBuffer", "Scatterer shadowMap cascade copy CommandBuffer", "Scatterer ocean Geometry CommandBuffer",
            "Scatterer ocean Shading CommandBuffer", "Scatterer screen copy CommandBuffer", "Scatterer scaled deferred depth copy CommandBuffer",
            "Scatterer scaled deferred depth cleanup CommandBuffer",
        };

        [TestMethod]
        public void OnlyTheTwoScreenSpaceScatteringBuffersOfTheInstalledScattererMoveThePass()
        {
            foreach (string other in ScattererBuffers)
                Assert.IsFalse(ScatteringOrder.MoveBehindScattering(true, Start51(other), Pass), "moved behind " + other);
        }

        [TestMethod]
        public void ANearMissNameMovesNothing()
        {
            // An unknown or renamed buffer is not guessed at: the order stays as it is.
            foreach (string near in new[]
            {
                "Scatterer screenspace scattering CommandBuffer", "Scatterer Screen-Space Scattering CommandBuffer", "Scatterer screen space scattering CommandBuffer",
                "Scatterer screen-space scatter CommandBuffer", "Scatterer screen-space", "", "screen-space-scattering",
            })
                Assert.IsFalse(ScatteringOrder.MoveBehindScattering(true, Start51(near), Pass), "moved behind '" + near + "'");
        }

        [TestMethod]
        public void AnUnknownPassNameMovesNothing()
        {
            var names = Start51("Scatterer screen-space scattering CommandBuffer");
            Assert.IsFalse(ScatteringOrder.MoveBehindScattering(true, names, "a cloud pass renamed"));
            Assert.IsFalse(ScatteringOrder.MoveBehindScattering(true, names, null));
            Assert.IsFalse(ScatteringOrder.MoveBehindScattering(true, names, ""));
            Assert.IsFalse(ScatteringOrder.MoveBehindScattering(true, new List<string> { null, Pass, null }, Pass));
        }

        [TestMethod]
        public void TheMarkIsInTheBufferNamesOfTheInstalledScatterer()
        {
            string root = System.Environment.GetEnvironmentVariable("KspRoot") ?? @"C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program";
            string dll = System.IO.Path.Combine(root, "GameData", "Scatterer", "Scatterer.dll");
            if (!System.IO.File.Exists(dll)) Assert.Inconclusive("Scatterer is not installed at " + dll);
            // The names are UTF-16 literals of the assembly; decoding at both byte alignments finds them wherever they stand.
            byte[] bytes = System.IO.File.ReadAllBytes(dll);
            string text = System.Text.Encoding.Unicode.GetString(bytes);
            string text1 = System.Text.Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1);
            foreach (string name in new[] { "Scatterer screen-space scattering CommandBuffer", "Scatterer 1/4 res screen-space scattering CommandBuffer" })
                Assert.IsTrue(text.Contains(name) || text1.Contains(name), "the installed Scatterer.dll no longer carries the buffer name '" + name + "'");
            foreach (string name in ScattererBuffers)
                Assert.IsTrue(text.Contains(name) || text1.Contains(name), "the list of Scatterer buffers in this test is stale: '" + name + "' is not in the installed Scatterer.dll");
        }

        [TestMethod]
        public void TheSceneDepthCountsOnlyNearVesselsWhileTheGroundIsOff()
        {
            Assert.AreEqual(0f, ScatteringOrder.SceneDepthMaxM(true, 2500f), "the ground is drawn: every depth counts");
            Assert.AreEqual(5000f, ScatteringOrder.SceneDepthMaxM(false, 2500f), "the ground is off: twice the largest unload range");
            Assert.AreEqual(0f, ScatteringOrder.SceneDepthMaxM(false, 0f), "no range known: no limit");
        }
    }
}
