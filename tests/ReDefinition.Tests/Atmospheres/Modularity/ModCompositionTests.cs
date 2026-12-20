using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.Modularity
{
    // MOD G3: THE COMPOSITION ANALOGUE, THE CONDENSABLE RECORD, THE PARTICLE CLASS BYTE AND THE REFUSAL GUARD.
    [TestClass]
    public class ModCompositionTests
    {
        internal static GeneratorFacts FactsOf(string name)
        {
            StockBody s = StockBodies.Get(name);
            return new GeneratorFacts
            {
                RadiusM = s.RadiusM, SiderealDayS = s.SiderealDayS, SurfacePressureKpa = s.SurfaceKpa, HasSolidSurface = s.Solid, HasOcean = s.Ocean,
                Surface = s.Surface,
            };
        }

        // P1-v3 2.8's stock table: Kerbin Earth/Earth; Laythe Earth/Earth; Eve Venus/Earth; Duna Mars/Mars; Jool Jupiter/Jupiter
        [TestMethod]
        public void TheStockBodiesResolveToThePlansReferences()
        {
            var want = new Dictionary<string, KeyValuePair<CompositionAnalogue, DynamicsReference>>
            {
                { "Kerbin", new KeyValuePair<CompositionAnalogue, DynamicsReference>(CompositionAnalogue.Earth, DynamicsReference.Earth) },
                { "Laythe", new KeyValuePair<CompositionAnalogue, DynamicsReference>(CompositionAnalogue.Earth, DynamicsReference.Earth) },
                { "Eve", new KeyValuePair<CompositionAnalogue, DynamicsReference>(CompositionAnalogue.Venus, DynamicsReference.Earth) },
                { "Duna", new KeyValuePair<CompositionAnalogue, DynamicsReference>(CompositionAnalogue.Mars, DynamicsReference.Mars) },
                { "Jool", new KeyValuePair<CompositionAnalogue, DynamicsReference>(CompositionAnalogue.Jupiter, DynamicsReference.Jupiter) },
            };
            foreach (var kv in want)
            {
                BodyWeather w = BodyWeather.Resolve(FactsOf(kv.Key));
                Console.WriteLine(kv.Key + ": composition " + w.Analogue + ", dynamics " + w.Dynamics + ", surface " + w.Surface + ", condensable "
                                  + w.Condensable.Species + " (class " + w.Condensable.Class + "), status: " + w.StatusRow);
                Assert.AreEqual(kv.Value.Key, w.Analogue, kv.Key + " composition");
                Assert.AreEqual(kv.Value.Value, w.Dynamics, kv.Key + " dynamics");
                bool runs = kv.Key == "Kerbin" || kv.Key == "Laythe";
                Assert.AreEqual(runs, w.Refusal == null, kv.Key + " refusal");
                Assert.AreEqual(runs, w.Column != null, kv.Key + " column only when it runs");
            }
        }

        // T-MOD-EVE (audit 5.3): Eve resolves to the Venus composition (H2SO4); the guard refuses it by name with a status row, no skeleton
        // record for the RDF / regime can be made, so no water cloud, no Bourgouin rain or snow is ever written for it
        [TestMethod]
        public void EveIsRefusedAndGetsNoWaterClouds()
        {
            BodyWeather w = BodyWeather.Resolve(FactsOf("Eve"));
            Console.WriteLine("Eve: " + w.StatusRow);
            Assert.AreEqual(CompositionAnalogue.Venus, w.Analogue);
            Assert.AreEqual(CondensableSpecies.SulfuricAcid, w.Condensable.Species);
            Assert.AreEqual(ParticleClass.SulfuricAcid, w.Condensable.Class);
            Assert.IsFalse(w.Condensable.HasValues, "the H2SO4 numbers come with F10");
            StringAssert.StartsWith(w.StatusRow, "refused: ");
            StringAssert.Contains(w.Refusal, "SulfuricAcid");
            StringAssert.Contains(w.Refusal, "F10");
            Assert.IsNull(w.Column, "no column for a refused body");
            StockBody s = StockBodies.Get("Eve");
            ScaleSheet sheet = ScaleSheet.ForHomeBody(s.RadiusM, s.SiderealDayS, s.Solid, s.Ocean, s.SurfaceKpa, ScaleSheet.ProductVariant);
            Assert.AreEqual(DynamicsReference.Earth, sheet.Reference, "Eve has Earth dynamics (it would pass the dynamics guard alone)");
            try
            {
                new SkeletonBody(sheet, s.RadiusM, 0.0, s.YearS, 0x5EEDUL, null, true, w);
                Assert.Fail("a refused body must not get a generator record");
            }
            catch (NotSupportedException e)
            {
                StringAssert.Contains(e.Message, "refuses");
            }
            // the skeleton alone (no weather record) still runs (it holds no water physics), but the RDF and the regime refuse it
            var bare = new SkeletonBody(sheet, s.RadiusM, 0.0, s.YearS, 0x5EEDUL);
            try
            {
                GeneratorColumn c = bare.Column;
                Assert.Fail("the RDF / regime column must be refused without a record: " + c);
            }
            catch (InvalidOperationException) { }
        }

        // T-MOD-NOSURFACE (audit 5.4; G5's D10 fix): a body without a surface (Jool's facts) has the surface model None and passes the D10
        // gate without a raster (P2-v4 C9 "a missing I10 is valid"), whether or not a raster build was tried; a body with a surface still waits
        // for its raster and fails on a failed build. The generator then refuses Jool by name (Jupiter dynamics, WP13), not by a hang.
        [TestMethod]
        public void ANoSurfaceBodyIsAcceptedByTheD10Gate()
        {
            BodyWeather jool = BodyWeather.Resolve(FactsOf("Jool"));
            Assert.AreEqual(SurfaceModel.None, jool.Surface);
            Assert.AreEqual(TerrainGateState.GoWithoutSurface, TerrainGate.Decide(jool.Surface, false, false), "no raster, no wait");
            Assert.AreEqual(TerrainGateState.GoWithoutSurface, TerrainGate.Decide(jool.Surface, false, true), "a failed PQS query is no failure");
            StringAssert.Contains(jool.StatusRow, "Jupiter dynamics reference");
            Assert.AreEqual(SurfaceModel.OceanAndLand, BodyWeather.Resolve(FactsOf("Kerbin")).Surface);
            Assert.AreEqual(SurfaceModel.LandOnly, BodyWeather.Resolve(FactsOf("Duna")).Surface);
            Assert.AreEqual(TerrainGateState.Wait, TerrainGate.Decide(SurfaceModel.OceanAndLand, false, false));
            Assert.AreEqual(TerrainGateState.GoWithRaster, TerrainGate.Decide(SurfaceModel.LandOnly, true, false));
            Assert.AreEqual(TerrainGateState.Fail, TerrainGate.Decide(SurfaceModel.OceanAndLand, false, true));
            // the game host asks the gate (no raster wait of its own left)
            string host = File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "src", "Atmospheres", "DensityField", "HostGame", "S0FieldHost.cs"));
            StringAssert.Contains(host, "TerrainGate.Decide(SurfaceModels.For(home.hasSolidSurface, home.ocean)");
        }

        // D-MOD-2 2: THE SLOT-RING GUARD. A body whose GPU keyframe needs more snapshot slots than the ring holds is refused by the game host
        // with a status row (no silent cut). Before G6 Laythe (s_t 1.63) needed 1 128 of 512 and was refused "until G6"; with G6's lattice in
        // reference-equivalent time (0a3ed0cd, GPF-1 item 1 part 1) every body's window spans the same pack steps: Kerbin 510, Laythe 498,
        // both fit (D-GF-39 found this test still asserting the pre-G6 refusal). The guard stays for a body whose need would exceed the ring.
        [TestMethod]
        public void TheSlotRingGuardPassesKerbinAndLaytheAfterG6()
        {
            BodyWeather k = BodyWeather.Resolve(FactsOf("Kerbin")), l = BodyWeather.Resolve(FactsOf("Laythe"));
            Console.WriteLine("Kerbin: slot need " + RdfSchedule.SlotNeed(k.Sheet.St) + ", " + k.StatusRow);
            Console.WriteLine("Laythe: slot need " + RdfSchedule.SlotNeed(l.Sheet.St) + ", " + l.StatusRow);
            foreach (BodyWeather w in new[] { k, l })
            {
                Assert.IsNull(w.Refusal, "the physics has its tables");
                Assert.IsNull(w.GpuRefusal, "the keyframe fits the ring after G6");
                Assert.AreEqual("ok", w.StatusRow);
                Assert.IsTrue(RdfSchedule.FitsSlotRing(w.Sheet.St));
                Assert.IsTrue(RdfSchedule.SlotNeed(w.Sheet.St) >= 480 && RdfSchedule.SlotNeed(w.Sheet.St) < RdfPackLayout.SlotCount, "G6: ~498 on every body");
            }
            // the host asks for both refusals before it starts the GPU generator
            string host = File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "src", "Atmospheres", "DensityField", "HostGame", "S0FieldHost.cs"));
            // D-GF-41: asked in PrepareGenerator (the generator's CPU part on a pool thread)
            StringAssert.Contains(host, "p.Weather.Refusal != null || p.Weather.GpuRefusal != null");
        }

        // the water path reads the same numbers as before, now from the record (Bolton 1980; textbook air and latent heat)
        [TestMethod]
        public void TheWaterRecordHoldsTheFormerConstants()
        {
            Condensable k = Condensable.Water;
            Assert.AreEqual(6.112, k.MagnusAHpa);
            Assert.AreEqual(17.67, k.MagnusB);
            Assert.AreEqual(243.5, k.MagnusCK);
            Assert.AreEqual(0.622, k.Epsilon);
            Assert.AreEqual(273.15, k.T0K);
            Assert.AreEqual(2.5e6, k.LatentHeatJKg);
            Assert.AreEqual(461.5, k.GasConstantJKgK);
            Assert.AreEqual(6.112, k.E0Hpa);
            Assert.AreEqual(ParticleClass.Water, k.Class);
            CompositionTable e = CompositionTable.Earth;
            Assert.AreEqual(9.81, e.G);
            Assert.AreEqual(1004.0, e.Cp);
            Assert.AreEqual(287.0, e.Rd);
            Assert.AreEqual(0.2857, e.Kappa);
            Assert.IsNull(e.Refusal);
            // the record is self-consistent: the Clausius-Clapeyron curve of its constant L / R_v through (T0, e0) and its Magnus fit agree
            // within 7 % over -40..40 C (measured 0.93-1.00: the constant-L form is the coarser one; Bolton 1980 states 0.1 % for the fit
            // against Wexler over -35..35 C) [CLAUDE bar: consistency, not accuracy]
            for (double t = 233.15; t <= 313.15; t += 5.0)
            {
                double cc = k.E0Hpa * Math.Exp(k.LatentHeatJKg / k.GasConstantJKgK * (1.0 / k.T0K - 1.0 / t));
                Assert.AreEqual(1.0, k.SaturationHpa(t) / cc, 0.07, "Magnus vs Clausius-Clapeyron at " + t + " K");
            }
            Assert.AreEqual(8.314462618 / k.MolarMassKgMol, k.GasConstantJKgK, 0.5, "R_v = R* / M");
        }

        [TestMethod]
        public void TheParticleClassRidesInTheFirstPadByte()
        {
            Assert.AreEqual(118, I1Layout.RecordBytes, "the record is unchanged");
            Assert.AreEqual(120, I1Layout.StrideBytes, "the stride is unchanged");
            Assert.AreEqual(I1Layout.RecordBytes, I1Layout.ParticleClassOffset);
            var r = new I1Record { ParticleClass = (byte)ParticleClass.SulfuricAcid };
            var bytes = new byte[I1Layout.StrideBytes];
            I1Layout.Pack(r, bytes, 0);
            Assert.AreEqual((byte)ParticleClass.SulfuricAcid, bytes[I1Layout.ParticleClassOffset]);
            Assert.AreEqual(0, bytes[I1Layout.StrideBytes - 1], "the last pad byte stays 0");
            Assert.AreEqual((byte)ParticleClass.SulfuricAcid, I1Layout.Unpack(bytes, 0).ParticleClass);
            // a water body's records keep 0 there (their keyframes' bits unchanged)
            Assert.AreEqual(0, (int)ParticleClass.Water);
        }

        // the GPU composition table (_RdfComp) carries the record's values in the order RdfTraceCommon.cginc's COMP_* macros read them
        [TestMethod]
        public void TheShaderReadsTheCompositionTableInItsOrder()
        {
            string text = File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", "RdfTraceCommon.cginc"));
            var map = new Dictionary<string, string>();
            foreach (Match m in Regex.Matches(text, @"#define\s+COMP_(\w+)\s+_RdfComp\[(\d)\]\.([xyzw])\s*$", RegexOptions.Multiline))
                map[m.Groups[1].Value] = m.Groups[2].Value + m.Groups[3].Value;
            var want = new Dictionary<string, string>
            {
                { "MagnusA", "0x" }, { "MagnusB", "0y" }, { "MagnusC", "0z" }, { "Epsilon", "0w" }, { "Lv", "1x" }, { "Rv", "1y" }, { "Cp", "1z" },
                { "Rd", "1w" }, { "G", "2x" }, { "Kappa", "2y" }, { "T0", "2z" }, { "Class", "2w" },
                // P21C-A2 F2: the ice branch of the one mixed-phase saturation reference
                { "IceB", "3x" }, { "IceC", "3y" }, { "IceK", "3z" }, { "MixTopK", "3w" },
            };
            foreach (var kv in want) Assert.AreEqual(kv.Value, map[kv.Key], "COMP_" + kv.Key);
            // no numeric thermodynamic define is left in the generator's shaders
            foreach (string f in new[] { "RdfTraceCommon.cginc", "I1Regime.cginc" })
            {
                string s = File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", f));
                foreach (string name in new[] { "RDF_BoltonA", "RDF_BoltonB", "RDF_BoltonC", "RDF_Epsilon" })
                    Assert.IsFalse(s.Contains(name), f + " still names " + name);
                foreach (string name in new[] { "G", "Cp", "Rd", "Rv", "Lv", "Kappa" })
                    Assert.IsFalse(Regex.IsMatch(s, @"#define\s+REG_" + name + @"\s+[0-9]"), f + ": REG_" + name + " is a numeric define");
            }
        }
    }
}
