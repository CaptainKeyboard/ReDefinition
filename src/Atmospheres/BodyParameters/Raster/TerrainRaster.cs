using System;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // ONE BODY'S GRID-L0 TERRAIN RASTER (P1-v3 2.4 / I10, D10, D9-WP2 P-3; S0-PLAN P11). Engine-free (the player links it): the raw heights
    // the game's PQS gave at the L0Cube texel centres (m above the body's sea level / PQS radius, float32), and what is derived from them
    // after the last texel (pure, any thread): the water mask, the land share, the body's land hypsometry and P1's h_eff.
    // h_eff (P1-v3 2.4, owned by P1): for a land texel q = the area-weighted fraction of the body's land with height <= the texel's height,
    // h_eff = Q_dynref(q) / s_v (ReferenceHypsometry); a sea texel (an ocean body, height <= 0) has h_eff 0 and the water mask set. Land
    // = height > 0 on a body with an ocean (G-SV 2: "as Earth z > 0"). A body without an ocean or with a reference that has no table gets no
    // h_eff (HEffNote says why; D10 gate stays closed for its weather).
    // h_eff is the ground's body height for the weather (A3 rule 3: the ground temperature is the column's at h_eff x s_v); it feeds P01's
    // BodyColumn through its hEffM arguments (BodyColumn.LevelM(levelK, hEffM), GroundTemperatureK(hEffM)).
    internal sealed class TerrainRaster
    {
        // Bumped when the h_eff rule (land population, tie rule, sea handling) changes; enters the content hash.
        internal const int HEffRuleVersion = 1;

        private const ulong FnvOffset = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        internal readonly string BodyName;
        internal readonly bool Ocean;
        // L0Cube.Count heights, L0Cube index order.
        internal readonly float[] Heights;

        // After Derive: per texel h_eff (m, body) and the water mask (1 = sea); null before or when h_eff is not available.
        internal float[] HEff { get; private set; }
        internal byte[] Water { get; private set; }
        // Why h_eff is missing ("" when present).
        internal string HEffNote { get; private set; }
        internal double Sv { get; private set; }
        // Area share of land (height > 0 on an ocean body, every texel otherwise); NaN before Derive.
        internal double LandShare { get; private set; } = double.NaN;
        // The land heights sorted with their cumulative area fraction (Q_body), kept for BodyQuantile.
        private float[] landSorted;
        private double[] landCdf;

        internal TerrainRaster(string bodyName, bool ocean, float[] heights)
        {
            if (heights == null || heights.Length != L0Cube.Count)
                throw new ArgumentException("a raster has " + L0Cube.Count + " heights", "heights");
            BodyName = bodyName ?? "";
            Ocean = ocean;
            Heights = heights;
            HEffNote = "not derived";
        }

        // FNV-1a 64 of the layout, the heights' bits, the ocean flag, the hypsometry table and the h_eff rule: the "raster hash" of D10 that
        // enters WeatherDefinitionPart (and through it the field tables' key, D-TABLES-1). The body name is not in it (the cache key has it).
        internal ulong ContentHash()
        {
            ulong h = FnvOffset;
            h = Bytes(h, L0Cube.LayoutVersion, 4);
            h = Bytes(h, L0Cube.N, 4);
            h = Bytes(h, (uint)(Ocean ? 1 : 0), 1);
            h = Bytes(h, ReferenceHypsometry.TableVersion, 4);
            h = Bytes(h, HEffRuleVersion, 4);
            // the heights' bytes in the machine's order (little-endian on every machine the game and the player run on)
            var bytes = new byte[Heights.Length * 4];
            Buffer.BlockCopy(Heights, 0, bytes, 0, bytes.Length);
            foreach (byte b in bytes)
                h = (h ^ b) * FnvPrime;
            return h;
        }

        // The derived products for a scale sheet (s_v and the dynamics reference). Pure; safe on a worker thread.
        internal void Derive(ScaleSheet sheet)
        {
            if (sheet == null)
                throw new ArgumentNullException("sheet");
            double[] faceW = L0Cube.FaceSolidAngles();
            int faceCells = L0Cube.N * L0Cube.N;
            var water = new byte[L0Cube.Count];
            int landCount = 0;
            double landW = 0.0, allW = 0.0;
            for (int i = 0; i < L0Cube.Count; i++)
            {
                double w = faceW[i % faceCells];
                allW += w;
                if (Ocean && !(Heights[i] > 0f))
                {
                    water[i] = 1;
                    continue;
                }
                landCount++;
                landW += w;
            }
            LandShare = landW / allW;
            Water = water;
            Sv = sheet.Sv;

            var keys = new float[landCount];
            var idx = new int[landCount];
            int n = 0;
            for (int i = 0; i < L0Cube.Count; i++)
            {
                if (water[i] != 0) continue;
                keys[n] = Heights[i];
                idx[n++] = i;
            }
            Array.Sort(keys, idx);
            // cumulative fraction; texels of one height share the fraction after their whole group (Q(q): "height <= h")
            var cdf = new double[landCount];
            double cum = 0.0;
            int g = 0;
            while (g < landCount)
            {
                int e = g;
                while (e < landCount && keys[e] == keys[g])
                {
                    cum += faceW[idx[e] % faceCells];
                    e++;
                }
                double q = cum / landW;
                for (int k = g; k < e; k++) cdf[k] = q;
                g = e;
            }
            landSorted = keys;
            landCdf = cdf;

            if (!Ocean)
            {
                HEff = null;
                HEffNote = "no h_eff: the body has no sea level (the land population of a body without an ocean is open, WP3A-CHECK F1)";
                return;
            }
            if (!ReferenceHypsometry.Has(sheet.Reference))
            {
                HEff = null;
                HEffNote = "no h_eff: no land hypsometry for the dynamics reference " + sheet.Reference;
                return;
            }
            var heff = new float[L0Cube.Count];
            for (int k = 0; k < landCount; k++)
                heff[idx[k]] = (float)(ReferenceHypsometry.Quantile(sheet.Reference, cdf[k]) / sheet.Sv);
            HEff = heff;
            HEffNote = "";
        }

        // Q_body(q): the land height at an area fraction q (the first sorted land height whose cumulative fraction reaches q); NaN before
        // Derive or without land.
        internal double BodyQuantile(double q)
        {
            if (landSorted == null || landSorted.Length == 0) return double.NaN;
            for (int k = 0; k < landCdf.Length; k++)
                if (landCdf[k] >= q) return landSorted[k];
            return landSorted[landSorted.Length - 1];
        }

        // The raw height and h_eff (m) of the texel that holds a latitude and longitude (nearest texel; L0 is 3.7 km on the home body).
        internal double HeightAt(double latDeg, double lonDeg)
        {
            return Heights[L0Cube.TexelAt(latDeg, lonDeg)];
        }

        internal double HEffAt(double latDeg, double lonDeg)
        {
            if (HEff == null)
                throw new InvalidOperationException("no h_eff for " + BodyName + ": " + HEffNote);
            return HEff[L0Cube.TexelAt(latDeg, lonDeg)];
        }

        // P01's column over this raster's ground at a place: the ground temperature (K) at h_eff (A3 rule 3).
        internal double GroundTemperatureK(BodyColumn column, double latDeg, double lonDeg)
        {
            return column.GroundTemperatureK(HEffAt(latDeg, lonDeg));
        }

        private static ulong Bytes(ulong h, ulong value, int count)
        {
            for (int i = 0; i < count; i++)
                h = (h ^ (byte)(value >> (8 * i))) * FnvPrime;
            return h;
        }
    }
}
