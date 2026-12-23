// The numbers and the step of the vertical overlap rule (exponential-random), CPU twin src/Atmospheres/WeatherState/OverlapRule.cs
// (FoldAlpha, TinyLengthM, OverlapAlpha). The weather's total cover (I1Shared.cginc I1TotalCover) uses them; the dome field's march library
// (CoverageMarch.cginc) takes them from here.

#ifndef REDEFINITION_OVERLAP_RULE_INCLUDED
#define REDEFINITION_OVERLAP_RULE_INCLUDED

// Fold the current segment when the overlap parameter falls below this.
#define OVERLAP_FOLD_ALPHA 0.05
// Lower bound of a length used as a divisor (m).
#define OVERLAP_TINY_LENGTH 1e-6

// Exponential-random overlap (Hogan and Illingworth 2000): alpha = exp(-dz / L_v - dx_perp / L_h(phi)).
float OverlapAlpha(float dz, float lv, float dxPerp, float lh)
{
    return exp(-abs(dz) / max(lv, OVERLAP_TINY_LENGTH) - abs(dxPerp) / max(lh, OVERLAP_TINY_LENGTH));
}

#endif
