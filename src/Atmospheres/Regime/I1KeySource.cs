using UnityEngine;

namespace ReDefinition.Atmospheres.Regime
{
    // THE FIELD'S I1 BRACKET SOURCES (GF-BUGS-1 item 1; D-P21-3 "under time warp the clouds MUST move smoothly"): the full classes'
    // keyframes (GeneratorI1Host, R0..R3) and the warp tier's strided states (WarpTierHost, W) hold their I1 in the same I1Layout records on
    // a cube grid (L0Cube.N for the full classes, WarpTierGrid.DefaultN for the tier; the chain bakes either face size), so the field's weather chain (S0FieldHost.RunChain) reads either one the same way: a set of
    // buffers, each Ready at a UT or not, and the reader's bracket. A buffer is read only while it stays Ready at the same UT.
    internal interface II1KeySource
    {
        // the buffers the source holds (Ready or not)
        int KeyBuffers { get; }
        // buffer k holds a COMPLETE I1 (never a partial one)
        bool KeyReady(int buffer);
        // the UT of buffer k's I1 (NaN: none)
        double KeyUtOf(int buffer);
        ComputeBuffer I1(int buffer);
    }
}
