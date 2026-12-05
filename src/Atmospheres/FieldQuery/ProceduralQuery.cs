using System;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Atmospheres.FieldQuery
{
    // The motion state the query reads per frame (Advect() is P16's; until then the host passes constants): the texture's two phases
    // (displacement D_p in metres, a tile shift that decorrelates the phases, weight w_p; variance-preserving blend, P3-v4 2.6) and the two
    // I1 keyframes' displacements with the weight of B (advection-aware interpolation, P10 O3).
    internal struct FieldMotion
    {
        internal float DAx, DAy, DAz, ShiftAx, ShiftAy, ShiftAz, WA;
        internal float DBx, DBy, DBz, ShiftBx, ShiftBy, ShiftBz, WB;
        internal float KeyAx, KeyAy, KeyBx, KeyBy, KeyW;

        // A static field: phase A only (weight 1), phase B shifted with weight 0, keyframe A only.
        internal static FieldMotion Static
        {
            get { return new FieldMotion { WA = 1f, WB = 0f, ShiftBx = 0.37f, ShiftBy = 0.61f, ShiftBz = 0.23f, KeyW = 0f }; }
        }
    }

    // One genus of a query result.
    internal struct GenusPart
    {
        internal int Genus;
        internal GenusKind Kind;
        internal float Kappa;
        internal float CObj;   // sheet: 1 where the (clipped) vertical box meets the layer, else 0 (D3-P05; the fraction is in KIn); sites: 1
        internal float CTex;   // knee table c: cover of the texture's excursion set in the footprint
        internal float KIn;    // in-cloud extinction kappa ER / c_tex
        internal float R;      // relative variance ER2 c_tex / ER^2 - 1
        internal float LPar;   // sheet: depth along the ray, capped; sites: from the site query
    }

    internal struct QueryResult
    {
        internal int Count;
        internal GenusPart P0, P1;
        internal int Fetches;
    }

    // THE PER-SAMPLE QUERY OF VARIANT (i), CPU twin of unity/Assets/ReDefinitionAtmospheres/Shaders/FieldQueryProcedural.cginc (same
    // arithmetic, the textures emulated with the GPU's sampling rules; hardware filter weights are 8-bit fixed point on the GPU, so twin and
    // GPU agree to that rounding, not bit for bit). P3-v4 2.1 (L-a: Props A3, A4), 3 (variant (i), 9 fetches), 5 (I2 subset Step() reads).
    //
    // Per sample p (local metres, z above sea level), footprint w_f, step Delta, unit ray direction v:
    //   1 partition load -> the genus pair;  per genus: I1 A + I1 B (bilinear, at p minus each keyframe's displacement, mixed by KeyW) and
    //   the type map (threshold t);  once: the coarse and fine tiles in both phases at the footprint lods (w = max(w_f, Delta / 4), P4-v4
    //   R12 (2)), blended per channel (w_A n_A + w_B n_B) / sqrt(w_A^2 + w_B^2);  per genus: N_box = sum a_o n_o, the residual spread
    //   sigma^2 = sum a_o^2 (V_o(0) - V_o(lod)), and one knee fetch at (mu = (N_box - t) / w_e, s = sigma / w_e) -> (c, ER, ER2).
    // A genus whose interpolated amount is 0 and whose type threshold gives no cover still costs its fetches (no data-dependent skip of
    // fetches: the count is fixed per listed genus).
    internal sealed class ProceduralQuery
    {
        private readonly FieldMaps maps;
        private readonly TextureOctaves octaves;
        private readonly GenusTexture[] genera;
        private readonly KneeTable knee;
        private readonly float[] t4 = new float[4], u4 = new float[4];

        // DECISIONS D3-P05 (S0 P05 fix round 1): the vertical filter of a sheet is min(w_f, shell / ShellVerticalCells) wide (P3-v4's
        // ">= 4 vertical cells across the shell"; lateral footprint growth beyond that only removes horizontal detail), clipped at the
        // ground / shell bottom (GroundM) and renormalised. The host sets both (ProceduralField.ForStub: the stub's shell, h_eff); the
        // defaults keep the unfiltered width and no ground.
        internal const int ShellVerticalCells = 4;
        internal float VerticalFilterMaxM = float.PositiveInfinity;
        internal float GroundM = float.NegativeInfinity;

        internal ProceduralQuery(FieldMaps maps, TextureOctaves octaves, GenusTexture[] genera, KneeTable knee)
        {
            this.maps = maps;
            this.octaves = octaves;
            this.genera = genera;
            this.knee = knee;
        }

        internal QueryResult Sample(float px, float py, float pz, float wF, float delta, float vx, float vy, float vz, FieldMotion m)
        {
            var r = new QueryResult();
            int id0, id1;
            maps.PartitionAt(px, py, out id0, out id1);
            r.Fetches++;
            if (id0 == FieldMaps.NoGenus)
                return r;

            // texture: 2 tiles x 2 phases at the footprint lods
            float w = Math.Max(wF, 0.25f * delta);
            float lodC, lodF;
            octaves.Lods(w, out lodC, out lodF);
            var nC = new float[4];
            var nF = new float[4];
            Phases(octaves.Coarse, octaves.CoarsePeriodM, px, py, pz, lodC, m, nC);
            Phases(octaves.Fine, octaves.FinePeriodM, px, py, pz, lodF, m, nF);
            r.Fetches += 4;

            r.P0 = Genus(id0, px, py, pz, wF, vz, m, nC, nF, lodC, lodF, ref r.Fetches);
            r.Count = 1;
            if (id1 != FieldMaps.NoGenus)
            {
                r.P1 = Genus(id1, px, py, pz, wF, vz, m, nC, nF, lodC, lodF, ref r.Fetches);
                r.Count = 2;
            }
            return r;
        }

        private void Phases(WaveletNoiseTile tile, float periodM, float px, float py, float pz, float lod, FieldMotion m, float[] n)
        {
            tile.Sample((px - m.DAx) / periodM + m.ShiftAx, (py - m.DAy) / periodM + m.ShiftAy, (pz - m.DAz) / periodM + m.ShiftAz, lod, t4);
            tile.Sample((px - m.DBx) / periodM + m.ShiftBx, (py - m.DBy) / periodM + m.ShiftBy, (pz - m.DBz) / periodM + m.ShiftBz, lod, u4);
            float norm = 1f / (float)Math.Sqrt(Math.Max(m.WA * m.WA + m.WB * m.WB, 1e-12f));
            for (int c = 0; c < 4; c++)
            {
                // the level mean's byte rounding removed from both phases (WaveletNoiseTile.MeanOffset)
                float off = tile.MeanOffsetAt(c, lod);
                float a = t4[c] * tile.Scale[c] + tile.Bias[c] - off;
                float b = u4[c] * tile.Scale[c] + tile.Bias[c] - off;
                n[c] = (m.WA * a + m.WB * b) * norm;
            }
        }

        private GenusPart Genus(int id, float px, float py, float pz, float wF, float vz, FieldMotion m, float[] nC, float[] nF, float lodC,
            float lodF, ref int fetches)
        {
            GenusTexture gt = genera[id];
            var a = new float[4];
            var b = new float[4];
            var ty = new float[4];
            maps.Bilinear(maps.KeyA[id], px - m.KeyAx, py - m.KeyAy, a);
            maps.Bilinear(maps.KeyB[id], px - m.KeyBx, py - m.KeyBy, b);
            maps.Bilinear(maps.Type[id], px, py, ty);
            fetches += 3;
            float baseM = a[1] + m.KeyW * (b[1] - a[1]);
            float topM = a[2] + m.KeyW * (b[2] - a[2]);
            float kappa = a[3] + m.KeyW * (b[3] - a[3]);

            float nBox = 0f;
            for (int c = 0; c < 4; c++)
                nBox += gt.Amplitudes[c] * nC[c] + gt.Amplitudes[c + 4] * nF[c];
            float sigma = (float)Math.Sqrt(octaves.ResidualVariance(gt.Amplitudes, lodC, lodF));
            float mu = (nBox - ty[0]) / gt.KneeWidth;
            float s = sigma / gt.KneeWidth;
            float c0, er, er2;
            knee.Lookup(mu, s, out c0, out er, out er2);
            fetches++;

            var g = new GenusPart { Genus = id, Kind = gt.Kind, Kappa = kappa, CTex = c0 };
            g.KIn = c0 > 1e-6f ? kappa * er / c0 : kappa;
            g.R = c0 > 1e-6f && er > 1e-6f ? Math.Max(0f, er2 * c0 / (er * er) - 1f) : 0f;
            if (gt.Kind == GenusKind.Sheet)
            {
                // D3-P05: the vertical box DILUTES EXTINCTION (k x fraction); cover is the texture's c where the box meets the layer.
                float fv = VerticalFraction(pz, baseM, topM, Math.Min(wF, VerticalFilterMaxM), GroundM);
                g.CObj = fv > 0f ? 1f : 0f;
                g.KIn *= fv;
                g.LPar = Math.Min((topM - baseM) / Math.Max(Math.Abs(vz), 1e-3f), gt.LParCapM);
            }
            else
            {
                g.CObj = 1f;
                g.LPar = 0f;
            }
            return g;
        }

        // Box fraction of [z - w/2, z + w/2] inside [base, top] (ScDeck.VerticalFraction / CloudDeckVerticalFraction); with a ground (D3-P05)
        // the box is clipped at it and the fraction renormalised to the clipped length (FieldQueryVerticalFraction).
        internal static float VerticalFraction(float z, float baseM, float topM, float wF, float groundM = float.NegativeInfinity)
        {
            if (!(wF > 1e-6f))
                return z >= baseM && z < topM ? 1f : 0f;
            float bl = Math.Max(z - 0.5f * wF, groundM);
            float bh = z + 0.5f * wF;
            if (!(bh > bl))
                return 0f;
            float lo = Math.Max(bl, baseM);
            float hi = Math.Min(bh, topM);
            return hi > lo ? (hi - lo) / (bh - bl) : 0f;
        }

        // The I2 sample (P02's CoverageSample) of a result, with the site query's c_vol and L_par for a Sites genus (P04c's SiteLists /
        // CloudSitesListSample): per genus c_g = c_obj c_tex, the genera summed (R8): c = 1 - prod(1 - c_g) (random overlap), mean density
        // c k = sum c_g k_g, in-cloud second moment sum c_g k_g^2 (1 + r_g) / c -> r; L_par cover-weighted.
        internal static CoverageSample Combine(QueryResult q, float siteCVol, float siteLPar)
        {
            float clear = 1f, mean = 0f, second = 0f, lSum = 0f, cSum = 0f;
            for (int i = 0; i < q.Count; i++)
            {
                GenusPart p = i == 0 ? q.P0 : q.P1;
                float cObj = p.Kind == GenusKind.Sites ? siteCVol : p.CObj;
                float lPar = p.Kind == GenusKind.Sites ? siteLPar : p.LPar;
                float c = cObj * p.CTex;
                if (!(c > 0f))
                    continue;
                clear *= 1f - c;
                mean += c * p.KIn;
                second += c * p.KIn * p.KIn * (1f + p.R);
                lSum += c * lPar;
                cSum += c;
            }
            float cv = 1f - clear;
            var x = new CoverageSample { Omega0 = Sites.CloudMaterial.LiquidOmega0 };
            if (cv > 0f && mean > 0f)
            {
                x.CVol = cv;
                x.K = mean / cv;
                x.R = Math.Max(0f, second * cv / (mean * mean) - 1f);
                x.LPar = lSum / cSum;
            }
            return x;
        }
    }
}
