using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.CELLS
{
    // Master plan 47.U stage 1: the CPU twin of the shader's FieldCloud (CloudField.Cloud), so that the CPU readers of the clouds' place (the cloud shadow's field: the sun's dimming)
    // stand a cloud where the picture draws it. The shader side is judged by the weather player's scene cloud-shadow -shadownoise 3 (the series u1-field).
    [TestClass]
    public class CloudFieldCloudTests
    {
        private const int Size = 256;
        private const double Rm = 604000.0, Coverage = 0.35, Edge = 0.15, Amount = 1.0, TypeHeightM = 1200.0, Bulge = 0.5, Band = 10.0, Fine = 1.0;
        private static readonly CloudField.Living FieldData = CloudField.Living.Build(Size);
        private static readonly float[] Mediocris = CloudField.Classes[CloudField.ClassOf("mediocris")];

        // The map value whose cover share (CloudCells.Share) is f, by bisection (the share rises with the map value).
        private static double CovOf(double f)
        {
            double lo = 0.0, hi = 2.0;
            for (int i = 0; i < 60; i++)
            {
                double mid = 0.5 * (lo + hi);
                if (CloudCells.Share(mid, Coverage, Edge, Amount) < f) lo = mid; else hi = mid;
            }
            return 0.5 * (lo + hi);
        }

        private static int At(double cov, double u, double v, double h, out CloudCells.CellRead read)
        {
            return At(FieldData, cov, u, v, h, out read);
        }

        private static int At(CloudField.Living field, double cov, double u, double v, double h, out CloudCells.CellRead read)
        {
            // The two steps of the readers: the field's read, then the body's reach at the point's height in the body (no outline curve: the height over the body's top).
            if (CloudField.Cloud(field, Mediocris, 1.0, 0.0, cov, Coverage, Edge, Amount, u, v, Rm, TypeHeightM, out read) == 0) return 0;
            return CloudField.Body(ref read, h / read.Top, TypeHeightM, Bulge, Band, Fine);
        }

        // THE CLOUDS LIVE (WOLKEN-KONZEPT F4): at every time of the life clock the share of the places inside a footprint is the map's (the field stays Gaussian of
        // unit variance), a short time moves the clouds a little (no pop), and a quarter of the period later other clouds stand there.
        [TestMethod]
        public void TheLivingFieldKeepsTheMapsShareAtEveryTimeAndItsCloudsChangeSmoothly()
        {
            double cov = CovOf(0.5);
            foreach (double t in new[] { 0.0, 777.0, 0.25 * CloudField.LifePeriodS, 3333.0 })
            {
                CloudField.Living field = FieldData.At(t);
                var rng = new Random(13);
                int inside = 0, n = 20000;
                for (int i = 0; i < n; i++)
                {
                    CloudCells.CellRead read;
                    int c = At(field, cov, rng.NextDouble(), 0.5 + (rng.NextDouble() - 0.5) * 0.1, 0.0, out read);
                    if (c > 0 && read.XBest / CloudCells.EdgeX < 1.0) inside++;
                }
                Assert.AreEqual(0.5, inside / (double)n, 0.03, "share at t " + t);
            }
            // A place's footprint coordinate over 30 s moves little; over a quarter period the cloudy places are nearly a new set (the correlation cos(pi / 2) = 0).
            var r2 = new Random(17);
            int same = 0, cloudy0 = 0, m = 4000;
            var steps = new System.Collections.Generic.List<double>();
            for (int i = 0; i < m; i++)
            {
                double u = r2.NextDouble(), v = 0.5 + (r2.NextDouble() - 0.5) * 0.1;
                CloudCells.CellRead a, b, q;
                int ca = At(FieldData.At(0.0), cov, u, v, 0.0, out a);
                At(FieldData.At(1.0), cov, u, v, 0.0, out b);
                int cq = At(FieldData.At(0.25 * CloudField.LifePeriodS), cov, u, v, 0.0, out q);
                double xa = a.XBest / CloudCells.EdgeX, xb = b.XBest / CloudCells.EdgeX;
                // (XBest below 0 is Body's marker "outside the body's reach", where the density is 0 on both sides: no place in a cloud to compare)
                if (a.XBest >= 0.0 && b.XBest >= 0.0 && xa < 1.5 && xb < 1.5) steps.Add(Math.Abs(xa - xb));
                bool in0 = ca > 0 && xa < 1.0, inQ = cq > 0 && q.XBest / CloudCells.EdgeX < 1.0;
                if (in0) { cloudy0++; if (inQ) same++; }
            }
            steps.Sort();
            double p99 = steps[(int)(0.99 * (steps.Count - 1))], mean = 0.0;
            foreach (double d in steps) mean += d;
            mean /= steps.Count;
            Assert.IsTrue(p99 < 0.02 && mean < 0.002 && steps[steps.Count - 1] < 0.1, "1 s moves a place's place in its cloud by " + mean + " on the mean, " + p99 + " at the 99th percentile, " + steps[steps.Count - 1]
                                                       + " at most (of the body's half width)");
            Assert.IsTrue(same / (double)cloudy0 < 0.7, "a quarter period later other clouds: " + same + " of " + cloudy0 + " still inside");
        }

        // WOLKEN-KONZEPT F5: the six sheet classes are sheets, the cumulus family's classes are cells, and a type's own numbers keep its class's kind.
        [TestMethod]
        public void TheSheetClassesAreSheetsAndTheCumulusFamilysAreCells()
        {
            foreach (string s in new[] { "stratus", "nimbostratus", "fog", "cirrus", "cirrostratus", "anvil" })
                Assert.IsTrue(CloudField.IsSheet(CloudField.Classes[CloudField.ClassOf(s)]), s);
            foreach (string c in new[] { "none", "humilis", "mediocris", "congestus", "altocumulus", "stratocumulus", "calvus", "incus" })
                Assert.IsFalse(CloudField.IsSheet(CloudField.Classes[CloudField.ClassOf(c)]), c);
            Assert.IsTrue(CloudField.IsSheet(CloudField.Form(CloudField.SlotOf("stratus", 5.5f, -1f, -1f, -1f))), "own numbers keep the sheet");
            // the anvil reads the field where the incus towers do (the same scale and stretch: the same offsets), so it stands around them
            float[] anvil = CloudField.Classes[CloudField.ClassOf("anvil")], tower = CloudField.Classes[CloudField.ClassOf("incus")];
            Assert.AreEqual(tower[2], anvil[2]);
            Assert.AreEqual(tower[3], anvil[3]);
        }

        // WOLKEN-KONZEPT F5: a sheet at a partial map is patches of the full sheet with gaps, not an even thin veil: the places inside a patch are the map's share, the map path
        // inside reads the full map on most of a patch's area (the rest is the rim's ramp from the threshold), the top is the type's (no growth with the surplus), and a merged
        // sheet has no domes (deep inside: the middle).
        [TestMethod]
        public void ASheetAtAPartialMapIsFullPatchesWithGapsAndFlatTopped()
        {
            float[] stratus = CloudField.Classes[CloudField.ClassOf("stratus")];
            // the low stratiform rain layer's numbers (Clouds-Kerbin.cfg): coverage 0.5, edge 0.2, noise amount 0.3
            const double heightM = 840.0, cvS = 0.5, edS = 0.2, amS = 0.3;
            double cRim = 1.0 - cvS - 0.5 * edS - 0.5 * amS;
            var fullShare = new System.Collections.Generic.List<double>();
            foreach (double f in new[] { 0.3, 0.6, 0.9 })
            {
                double lo = 0.0, hi = 2.0;
                for (int k = 0; k < 60; k++) { double mid = 0.5 * (lo + hi); if (CloudCells.Share(mid, cvS, edS, amS) < f) lo = mid; else hi = mid; }
                double cov = 0.5 * (lo + hi);
                var rng = new Random(29);
                int n = 20000, inside = 0, full = 0;
                for (int i = 0; i < n; i++)
                {
                    CloudCells.CellRead read;
                    if (CloudField.Cloud(FieldData, stratus, 1.0, 0.0, cov, cvS, edS, amS, rng.NextDouble(), 0.5 + (rng.NextDouble() - 0.5) * 0.1, Rm, heightM, out read) == 0) continue;
                    Assert.AreEqual(1.0, read.Top, 1e-12, "a sheet's top is its type's");
                    if (read.XBest / CloudCells.EdgeX >= 1.0) continue;
                    inside++;
                    // the map path's share at the raised map value: 1 where every noise value passes
                    if (CloudCells.Share(CloudField.SheetCov(read, cRim, Math.Max(cov, 1.0)), cvS, edS, amS) >= 0.999) full++;
                }
                Assert.AreEqual(f, inside / (double)n, 0.04, "the patches' share, map share " + f);
                fullShare.Add(full / (double)inside);
            }
            // the rest of a patch is its fraying rim (two thirds of the 0.34 km ramp: above the map value 0.75 every noise value passes), the larger share in the smaller
            // fragments of a low cover (with a 1 km ramp, 11-29 10:0x: 0.40 / 0.55 / 0.71)
            string text = "full shares " + string.Join(" / ", fullShare);
            Assert.IsTrue(fullShare[0] > 0.6 && fullShare[1] > 0.7 && fullShare[2] > 0.8, text);
            Assert.IsTrue(fullShare[0] < fullShare[1] && fullShare[1] < fullShare[2], "the larger the cover, the larger the patches: " + text);
            // merged (a share past the heap's threshold): no domes; a place deep inside its region is the sheet's middle, whatever the turrets
            var r = new Random(31);
            double covM = CovOf(0.9);
            int deep = 0, middle = 0;
            for (int i = 0; i < 20000; i++)
            {
                CloudCells.CellRead read;
                double u = r.NextDouble(), v = 0.5 + (r.NextDouble() - 0.5) * 0.1;
                if (CloudField.Cloud(FieldData, stratus, 1.0, 0.0, covM, Coverage, Edge, Amount, u, v, Rm, heightM, out read) == 0) continue;
                CloudCells.CellRead cells;
                float[] asCells = (float[])stratus.Clone();
                asCells[4] = 0f;
                CloudField.Cloud(FieldData, asCells, 1.0, 0.0, covM, Coverage, Edge, Amount, u, v, Rm, heightM, out cells);
                // the same place's region depth: where the cells' read would be its middle too, without the domes' lift of the place across the body
                if (read.XBest <= 1e-9) { deep++; if (cells.XBest > 1e-9) middle++; }
            }
            Assert.IsTrue(deep > 300, "places deep inside the merged sheet (at least its rC, 5 km, from the outline): " + deep);
            Assert.IsTrue(middle > 0, "the cells' heap would put domes and saddles where the sheet is flat: " + middle + " of " + deep);
        }

        // Master plan 47.U stage 2: the four form numbers are keys of the type.
        [TestMethod]
        public void ATypeWithoutNumbersOfItsOwnHasItsClassesSlotAndOwnNumbersGetASlotOfTheirOwn()
        {
            int mediocris = CloudField.ClassOf("mediocris");
            Assert.AreEqual(mediocris, CloudField.SlotOf("mediocris", -1f, -1f, -1f, -1f));
            Assert.AreEqual(0, CloudField.SlotOf("none", -1f, -1f, -1f, -1f));
            int own = CloudField.SlotOf("mediocris", 1.7f, -1f, -1f, -1f);
            Assert.IsTrue(own >= CloudField.Classes.Length, "a slot after the classes'");
            Assert.AreEqual(own, CloudField.SlotOf("mediocris", 1.7f, -1f, -1f, -1f), "the same numbers, the same slot");
            float[] numbers = CloudField.Form(own), cls = CloudField.Classes[mediocris];
            Assert.AreEqual(1.7f, numbers[0]);
            Assert.AreEqual(cls[1], numbers[1]);
            Assert.AreEqual(cls[2], numbers[2]);
            Assert.AreEqual(cls[3], numbers[3]);
            // A type with no class and numbers of its own has a form (the none class's numbers where it sets none).
            int bare = CloudField.SlotOf("none", 3f, 0.1f, -1f, -1f);
            Assert.IsTrue(bare > 0);
            Assert.AreEqual(1f, CloudField.Form(bare)[2]);
        }

        [TestMethod]
        public void ANumberOfZeroIsNotATypesOwn()
        {
            // An aspect, a scale or a stretch of 0 would divide by zero in the lookup: the class's own stands. A top gain of 0 is a number (no lift of the top).
            Assert.AreEqual(CloudField.ClassOf("humilis"), CloudField.SlotOf("humilis", 0f, -1f, 0f, 0f));
            int flat = CloudField.SlotOf("humilis", -1f, 0f, -1f, -1f);
            Assert.IsTrue(flat >= CloudField.Classes.Length);
            Assert.AreEqual(0f, CloudField.Form(flat)[1]);
        }

        // Master plan 47.U stage 3: the outline of a type with a form, in the type table as the shaders read it.
        [TestMethod]
        public void TheTypeTableCarriesTheNearerTypesFormAndItsOutline()
        {
            CloudTypeDef dome = CloudTypeDef.Slab("dome", 0.1f, 0.9f), deck = CloudTypeDef.Slab("deck", 0.1f, 0.9f), bare = CloudTypeDef.Slab("bare", 0.1f, 0.9f);
            dome.Form = CloudField.ClassOf("mediocris");
            deck.Form = CloudField.ClassOf("stratocumulus");
            // The whole footprint up to 0.8 of the height, closed at the top.
            deck.Outline = new Curve(new[] { 0f, 0.8f, 1f }, new[] { 1f, 1f, 0f });
            // An outline without a form draws nothing: the type keeps its lift.
            bare.Outline = new Curve(new[] { 0f, 1f }, new[] { 1f, 1f });
            var table = new LayerTypeTable(new CloudLayerDef("l", 1, 1000f, 3000f, new[] { dome, deck, bare }, 0.001f));
            int near;
            CollectionAssert.AreEqual(CloudField.Classes[dome.Form], table.FormAtTypeValue(0.2, out near));
            Assert.AreEqual(0, near);
            CollectionAssert.AreEqual(CloudField.Classes[deck.Form], table.FormAtTypeValue(0.3, out near));
            Assert.AreEqual(1, near);
            Assert.IsNull(table.FormAtTypeValue(0.9, out near));
            Assert.AreEqual(2, near);
            // The shaders' info value: the slot, plus a half where the type has a form and an outline.
            Assert.AreEqual((float)dome.Form, table.FormInfoOfType(0));
            Assert.AreEqual(deck.Form + 0.5f, table.FormInfoOfType(1));
            Assert.AreEqual(0f, table.FormInfoOfType(2));
            // The point's height in the body. No outline curve: the height over the body's top itself, above the top too.
            Assert.AreEqual(0.4, table.FormHeight(0, 0.4), 1e-12);
            Assert.AreEqual(1.3, table.FormHeight(0, 1.3), 1e-12);
            // The deck: the whole footprint is the half ellipsoid's base (0) up to 0.8; at 0.9 the width is 0.5, the half ellipsoid's at sqrt(0.75); closed at the top (1), and
            // the height runs on above it.
            Assert.AreEqual(0.0, table.FormHeight(1, 0.5), 1e-6);
            Assert.AreEqual(Math.Sqrt(0.75), table.FormHeight(1, 0.9), 0.02);
            Assert.AreEqual(1.0, table.FormHeight(1, 1.0), 1e-6);
            Assert.AreEqual(1.25, table.FormHeight(1, 1.25), 1e-6);
            // The baked channel: the outline's equivalent height for the deck, the lift for the others.
            Assert.AreEqual(0.0, deck.BakedLiftAt(0.5), 1e-6);
            Assert.AreEqual(1.0, deck.BakedLiftAt(1.0), 1e-6);
            Assert.AreEqual(bare.LiftAt(0.5), bare.BakedLiftAt(0.5), 1e-12);
        }

        [TestMethod]
        public void TheShareOfPlacesInsideAFootprintIsTheMapsShare()
        {
            // The field is rank-uniform: a point lies in a cloud's footprint (the field below the share: a body's horizontal coordinate below 1) with the probability f.
            // Every share, the nearly closed layer too (master plan 47.U stage 2: no hand-over to the map's value above 0.8).
            foreach (double f in new[] { 0.2, 0.5, 0.7, 0.9, 0.97 })
            {
                double cov = CovOf(f);
                var rng = new Random(11);
                int inside = 0, n = 20000;
                for (int i = 0; i < n; i++)
                {
                    CloudCells.CellRead read;
                    // Places within 10 degrees of the equator, over a span far wider than the field's tile.
                    int c = At(cov, rng.NextDouble(), 0.5 + (rng.NextDouble() - 0.5) * 0.1, 0.0, out read);
                    if (c > 0 && read.XBest / CloudCells.EdgeX < 1.0) inside++;
                }
                Assert.AreEqual(f, inside / (double)n, 0.03, "share " + f);
            }
        }

        [TestMethod]
        public void ABodyIsReadInsideItsFootprintAndNothingHighAboveItsTop()
        {
            double cov = CovOf(0.5);
            var rng = new Random(5);
            int bodies = 0, above = 0;
            for (int i = 0; i < 2000; i++)
            {
                double u = rng.NextDouble(), v = 0.5 + (rng.NextDouble() - 0.5) * 0.1;
                CloudCells.CellRead read;
                if (At(cov, u, v, 0.0, out read) <= 0) continue;
                if (read.XBest / CloudCells.EdgeX > 0.5) continue;   // well inside the footprint
                bodies++;
                Assert.IsTrue(read.Body, "a body's read is a body");
                Assert.IsTrue(CloudCells.CellBody(read, 0.5, 0.0, 0.0, TypeHeightM, Bulge, Band, Fine) > 0.99, "the base inside the footprint is cloud");
                // Three times the type's height above the base no body reaches (its top is at most the type's height, the bulges' swing at most half the shorter semi-axis).
                CloudCells.CellRead r2;
                if (At(cov, u, v, 3.0, out r2) == 0) above++;
            }
            Assert.IsTrue(bodies > 100, "bodies found: " + bodies);
            Assert.AreEqual(bodies, above, "no body three type heights up");
        }

        [TestMethod]
        public void TheClosedLayerIsTheFieldAtAShareOfOneAndTheMapsSurplusMergesItsClouds()
        {
            // The share is 1 from the map value 1 - coverage + half the edge + half the noise's swing on. There every place is inside a footprint, but the field's highest
            // places lie right at an edge (a pit). A map above that value carries its surplus on: the distance to the edge grows by surplus / gradient, the same at every
            // place, so the pits close. A map with no share at all draws nothing, whatever the field holds.
            double full = 1.0 - Coverage + 0.5 * (Edge + Amount);
            var rng = new Random(3);
            int n = 4000, nearEdgeAtOne = 0, nearEdgeWithSurplus = 0;
            double sumAtOne = 0.0, sumWithSurplus = 0.0;
            for (int i = 0; i < n; i++)
            {
                double u = rng.NextDouble(), v = 0.5 + (rng.NextDouble() - 0.5) * 0.1;
                CloudCells.CellRead one, more, none;
                Assert.AreEqual(1, At(full, u, v, 0.0, out one), "a share of 1: a body everywhere");
                Assert.AreEqual(1, At(full + 0.3, u, v, 0.0, out more));
                Assert.AreEqual(0, At(1.0 - Coverage - 0.5 * (Edge + Amount) - 0.01, u, v, 0.0, out none), "no share: no cloud");
                Assert.IsFalse(none.Body);
                double xOne = one.XBest / CloudCells.EdgeX, xMore = more.XBest / CloudCells.EdgeX;   // 0 the body's middle, 1 its edge
                Assert.IsTrue(xOne <= 1.0 + 1e-9 && xMore <= xOne + 1e-9, "the surplus moves no place outward: " + xOne + " -> " + xMore);
                Assert.IsTrue(xMore <= Math.Sqrt(1.0 - CloudField.HeapSaddle * CloudField.HeapSaddle) + 1e-9, "a closed heap has no pit: every place is cloud up to the saddle: " + xMore);
                sumAtOne += xOne;
                sumWithSurplus += xMore;
                if (xOne > 0.8) nearEdgeAtOne++;
                if (xMore > 0.8) nearEdgeWithSurplus++;
            }
            // Since WOLKEN-KONZEPT F2 (2026-11-28) a closed layer is a heap: no place is a pit (every place is cloud at least up to the heap's saddle height),
            // and the heap keeps the domes of its clouds instead of closing to one plateau (until then the surplus pushed every place to the full height).
            double saddle = Math.Sqrt(1.0 - CloudField.HeapSaddle * CloudField.HeapSaddle);
            Assert.IsTrue(sumWithSurplus <= sumAtOne + 1e-9, "the surplus moves no place outward on the mean: " + sumAtOne / n + " -> " + sumWithSurplus / n);
            Assert.IsTrue(nearEdgeAtOne >= nearEdgeWithSurplus && saddle > 0.0, "the surplus brings no place nearer an edge: " + nearEdgeAtOne + " -> " + nearEdgeWithSurplus);
            Assert.IsTrue(sumWithSurplus / n > 0.1, "the heap keeps its domes and saddles, it is not one plateau: mean " + sumWithSurplus / n);
        }

        // The map coordinate of a place given in metres east and north of the map's origin on the layer's sphere.
        private static void Place(double xM, double yM, out double u, out double v)
        {
            double lat = yM / Rm;
            v = 0.5 - lat / Math.PI;
            u = xM / (2.0 * Math.PI * Rm * Math.Cos(lat));
        }

        private static CloudCells.CellRead ReadAt(float[] cls, double windDeg, double xM, double yM)
        {
            double u, v, a = windDeg * Math.PI / 180.0;
            Place(xM, yM, out u, out v);
            CloudCells.CellRead read;
            int cloud = CloudField.Cloud(FieldData, cls, Math.Cos(a), Math.Sin(a), CovOf(0.5), Coverage, Edge, Amount, u, v, Rm, TypeHeightM, out read);
            if (cloud != 0) cloud = CloudField.Body(ref read, 0.0, TypeHeightM, Bulge, 1e6, Fine);
            Assert.AreEqual(1, cloud, "with a band this wide every place is within a body's reach");
            return read;
        }

        [TestMethod]
        public void TheStreetDirectionTheStretchAndTheScaleMoveTheFieldsLookupAsTheShaderDoes()
        {
            float[] plain = { 1f, 0f, 1f, 1f }, streets = { 1f, 0f, 1f, 4f }, fine = { 1f, 0f, 2f, 1f };
            const double wind = 37.0;
            double c = Math.Cos(wind * Math.PI / 180.0), s = Math.Sin(wind * Math.PI / 180.0);
            var rng = new Random(9);
            int compared = 0;
            for (int i = 0; i < 300; i++)
            {
                double along = (rng.NextDouble() - 0.5) * 80000.0, across = (rng.NextDouble() - 0.5) * 30000.0 + 20000.0;
                double x = along * c - across * s, y = along * s + across * c;
                // Without a stretch the street direction changes nothing (the lookup is turned into the wind's frame and back).
                CloudCells.CellRead a = ReadAt(plain, wind, x, y), b = ReadAt(plain, 0.0, x, y);
                Assert.AreEqual(b.XBest, a.XBest, 1e-7, "no stretch, place " + i);
                Assert.AreEqual(b.Core, a.Core, 1e-9);
                // With a stretch the field is read at 1 / stretch of the distance ALONG the wind, the distance across unchanged.
                a = ReadAt(streets, wind, x, y);
                b = ReadAt(plain, 0.0, along / 4.0 * c - across * s, along / 4.0 * s + across * c);
                Assert.AreEqual(b.XBest, a.XBest, 1e-7, "stretch 4 along " + wind + " degrees, place " + i);
                Assert.AreEqual(b.Core, a.Core, 1e-9);
                // A class scale z reads the field z times as fine: the place p reads what the scale 1 reads at z p, and the distance to the footprint's edge is 1 / z of it.
                a = ReadAt(fine, 0.0, x, y);
                b = ReadAt(plain, 0.0, 2.0 * x, 2.0 * y);
                Assert.AreEqual(b.Core, a.Core, 1e-9, "scale 2, place " + i);
                double da = 1.0 - a.XBest / CloudCells.EdgeX, db = 1.0 - b.XBest / CloudCells.EdgeX;   // the distance over the body's horizontal semi-axis
                if (Math.Abs(db) < 0.9 && Math.Abs(da) < 0.45)
                {
                    Assert.AreEqual(db, 2.0 * da, 1e-7, "scale 2: the edge's distance, place " + i);
                    compared++;
                }
            }
            Assert.IsTrue(compared > 20, "places near a footprint's edge: " + compared);
        }

        [TestMethod]
        public void TheCoreStrengthFollowsTheMapsShareAndTheCoarseFieldWithTheClasssGain()
        {
            // The core strength (the body's height as a share of the type's): clamp(0.5 (cov + coverage - 1) + 0.35, 0.15, 0.5), times 1 + gain (1 - 2 b) with the coarse
            // channel b at the place (low in a cluster's core: taller there) and the class's top gain.
            float[] gained = { 1f, 0.3f, 1f, 1f };
            double cov = CovOf(0.5), flat = Math.Min(0.5, Math.Max(0.15, 0.5 * (cov + Coverage - 1.0) + 0.35));
            var rng = new Random(11);
            double lo = double.MaxValue, hi = double.MinValue;
            for (int i = 0; i < 300; i++)
            {
                double x = (rng.NextDouble() - 0.5) * 80000.0, y = (rng.NextDouble() - 0.5) * 30000.0;
                double fu, fg, coarse;
                CloudField.LifeAt(FieldData, x, y, 1.0, out fu, out fg, out coarse);
                double want = flat * (1.0 + gained[1] * (1.0 - 2.0 * coarse));
                Assert.AreEqual(want, ReadAt(gained, 0.0, x, y).Core, 1e-9, "place " + i);
                lo = Math.Min(lo, want);
                hi = Math.Max(hi, want);
            }
            Assert.IsTrue(hi - lo > 0.1 * flat, "the coarse field moves the core strength over the places: " + lo + " to " + hi);
        }
    }
}
