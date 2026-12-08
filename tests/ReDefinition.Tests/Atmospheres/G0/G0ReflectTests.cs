using System.Collections.Generic;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.G0
{
    // The read-only reflection of the G0 census (items 3 and 4): members found through the base types with their kind, access and staticness,
    // generic names, the declared members without compiler-generated ones. Stand-in types play Scatterer's and EVE's.
    // Harness: tests the game-run test harness, not the product.
    [TestClass, TestCategory("Harness")]
    public class G0ReflectTests
    {
        internal class FakeManagerBase<T>
        {
            protected static void Clean()
            {
            }

            public static List<T> GetObjectList()
            {
                return new List<T>();
            }

            internal static int LoadOrder = 3;
        }

        internal sealed class FakeCloudsManager : FakeManagerBase<string>
        {
            public int width = 1;

            public event System.Action onApply;

            public void Apply()
            {
                onApply?.Invoke();
            }

            private int Auto { get; set; }
        }

        [TestMethod]
        public void MembersAreFoundThroughTheBaseTypesWithTheirAccessAndStaticness()
        {
            List<G0MemberRow> clean = G0Reflect.Members(typeof(FakeCloudsManager), "Clean");
            Assert.AreEqual(1, clean.Count);
            Assert.AreEqual("Method", clean[0].Kind);
            Assert.AreEqual("protected", clean[0].Access);
            Assert.IsTrue(clean[0].Static);
            StringAssert.Contains(clean[0].Type, "FakeManagerBase<System.String>");

            List<G0MemberRow> order = G0Reflect.Members(typeof(FakeCloudsManager), "LoadOrder");
            Assert.AreEqual("Field", order[0].Kind);
            Assert.AreEqual("internal", order[0].Access);
            StringAssert.StartsWith(order[0].Signature, "System.Int32");

            List<G0MemberRow> width = G0Reflect.Members(typeof(FakeCloudsManager), "width");
            Assert.AreEqual("public", width[0].Access);
            Assert.IsFalse(width[0].Static);

            Assert.AreEqual(0, G0Reflect.Members(typeof(FakeCloudsManager), "UnloadEffectsForBody").Count);
        }

        [TestMethod]
        public void DeclaredMembersLeaveTheCompilerGeneratedOnesOut()
        {
            List<G0MemberRow> rows = G0Reflect.AllDeclared(typeof(FakeCloudsManager));
            Assert.IsTrue(rows.Exists(r => r.Member == "Apply"));
            Assert.IsTrue(rows.Exists(r => r.Member == "onApply" && r.Kind == "Event"));
            Assert.IsTrue(rows.Exists(r => r.Member == "Auto" && r.Kind == "Property" && r.Access == "private"));
            Assert.IsFalse(rows.Exists(r => r.Member.Contains("<")), "a backing field was listed");
        }

        [TestMethod]
        public void TypesAreFoundByFullShortAndGenericName()
        {
            Assembly here = typeof(G0ReflectTests).Assembly;
            Assert.AreEqual(1, G0Reflect.FindTypes(new[] { here }, "FakeCloudsManager").Count);
            Assert.AreEqual(1, G0Reflect.FindTypes(new[] { here }, "FakeManagerBase").Count);
            Assert.AreEqual(0, G0Reflect.FindTypes(new[] { here }, "NoSuchTypeAnywhere").Count);
            Assert.AreEqual("FakeManagerBase", G0Reflect.ShortName(typeof(FakeManagerBase<>)));
            Assert.AreEqual("System.Collections.Generic.List<System.Int32>", G0Reflect.TypeName(typeof(List<int>)));
            StringAssert.Contains(G0Reflect.BaseChain(typeof(FakeCloudsManager)), "FakeManagerBase<System.String>");
        }
    }
}
