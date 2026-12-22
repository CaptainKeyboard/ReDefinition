using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Tests.Atmospheres.BodyParameters
{
    // JOINT2-CHECK F1: the systems' mean store's key covers the code's own numbers the mean reads (SystemMeanStore.MixCode), so a changed
    // number cannot read an old mean: the key is the same for the same inputs, and changes when a dynamics reference table value (a public
    // scalar, a private array element) or an input changes; the sourced wind rows (ClimateWindSource.Rows) are among the hashed statics.
    [TestClass]
    public class SystemMeanStoreTests
    {
        private static ScaleSheet Sheet()
        {
            return ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242,
                ScaleSheet.ProductVariant);
        }

        private static ulong KeyOf(DynamicsReferenceTable table = null, ulong seed = 7UL)
        {
            return SystemMeanStore.Key(Sheet(), 600000.0, 0.0, 9203544.6, seed, null, true, null, table);
        }

        // a copy of the Earth table with one field changed (readonly fields are set through reflection on the copy only)
        private static DynamicsReferenceTable Changed(string field, Func<object, object> change)
        {
            MethodInfo clone =
                typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic);
            var copy = (DynamicsReferenceTable)clone.Invoke(DynamicsReferenceTable.Earth, null);
            FieldInfo fi = typeof(DynamicsReferenceTable).GetField(field,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(fi, field);
            fi.SetValue(copy, change(fi.GetValue(copy)));
            return copy;
        }

        [TestMethod]
        public void TheKeyCoversTheCodesNumbersAndChangesWithAnyOfThem()
        {
            ulong k = KeyOf();
            Assert.AreEqual(k, KeyOf(), "the same inputs, the same key");
            Assert.AreEqual(k, KeyOf(DynamicsReferenceTable.Earth), "the body's own table is the default");
            Assert.AreNotEqual(k, KeyOf(seed: 8UL), "an input changes the key");
            Assert.AreNotEqual(k, KeyOf(Changed("JetLatDeg", v => (double)v + 1.0)), "a table scalar changes the key");
            Assert.AreNotEqual(k, KeyOf(Changed("TradeSteerE", v => (double)v * 1.01)),
                "the steering trade wind changes the key");
            // a private array of the table (the cyclones' level tilts): a copy with one element changed
            Assert.AreNotEqual(k, KeyOf(Changed("cycloneTilt", v =>
            {
                var a = (double[])((double[])v).Clone();
                a[0] += 0.01;
                return a;
            })), "a private table array changes the key");
            // the sourced wind rows and the skeleton's constants are hashed by value
            var names = new List<string>();
            SystemMeanStore.MixCode(0UL, DynamicsReferenceTable.Earth, names.Add);
            Assert.IsTrue(names.Contains(typeof(ClimateWindSource).FullName + ".Rows"),
                "ClimateWindSource.Rows in the key");
            Assert.IsTrue(names.Contains(typeof(DynamicsReferenceTable).FullName + ".StormSteerLevel"),
                "the table's constants in the key");
            Console.WriteLine("hashed statics of the skeleton namespace: " + names.Count);
        }

        [TestMethod]
        public void ASavedMeanIsReadBackBitForBitAndOnlyUnderItsKey()
        {
            string dir = Path.Combine(Path.GetTempPath(), "redef-system-mean-" + Guid.NewGuid().ToString("N"));
            try
            {
                string note;
                Assert.IsNull(SystemMeanStore.TryLoad(dir, 5UL, out note), "nothing stored yet");
                var values = new double[SystemMean.PackLength];
                for (int i = 0; i < values.Length; i++) values[i] = Math.Sin(i + 1.0) * 7.3;
                SystemMeanStore.Save(dir, 5UL, SystemMean.FromPack(values));
                SystemMean back = SystemMeanStore.TryLoad(dir, 5UL, out note);
                Assert.AreEqual("hit", note);
                CollectionAssert.AreEqual(values, back.Pack(), "the stored values, bit for bit");
                Assert.IsNull(SystemMeanStore.TryLoad(dir, 6UL, out note), "another key reads nothing");
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }
    }
}