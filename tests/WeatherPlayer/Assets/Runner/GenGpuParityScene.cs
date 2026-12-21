using System.Collections;
using System.Reflection;

namespace ReDefinition.WeatherPlayer
{
    // GEN-1 GPU parity in ONE player start: the generator's skeleton terms (Belts, front clip, catalogue) have a CPU double twin and
    // two HLSL copies, SkelRegime (I1Regime.cginc, the regime pass) and SkelEval (RdfSkeleton.cginc, the gridded RDF). This runs
    // 1. p20b-i1-parity (the regime pass against RegimeTexel over the same snapshot; G4; forced replays), then
    // 2. rdf-grid-gates (the gridded RDF keyframe against its CPU double twin over the GPU's own rasters; split; purity; P20a totals).
    // Each child writes its own table (p20b-i1-parity.txt, rdf-grid-gates.txt) and rows into the same sink. Arguments are the children's
    // own (-i1*, -rg*, -terrainDir). -mode scene -scene gen-gpu-parity [-rgSkipTiming 1] ...
    [WeatherScene("gen-gpu-parity")]
    public sealed class GenGpuParityScene : WeatherSceneBase
    {
        private IEnumerator Child(WeatherSceneBase child)
        {
            const BindingFlags f = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(WeatherSceneBase).GetField("Output", f).SetValue(child, Output);
            typeof(WeatherSceneBase).GetField("Sink", f).SetValue(child, Sink);
            return child.Run();
        }

        public override IEnumerator Run()
        {
            var regime = Child(new P20bI1ParityScene());
            while (regime.MoveNext()) yield return regime.Current;
            var rdf = Child(new RdfGridGatesScene());
            while (rdf.MoveNext()) yield return rdf.Current;
        }
    }
}
