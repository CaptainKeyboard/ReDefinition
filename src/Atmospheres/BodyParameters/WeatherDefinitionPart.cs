using System;
using System.Text;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // F1's part of P10's DefinitionHash (P1-v3 section 5, INTERFACE CHANGE 3; C12 name weatherDefinitionPart): a 64-bit hash of the
    // weather-affecting body parameters this package owns. In: the scale sheet (s_h, s_v, s_t, s_tc, width rule, dynamics reference),
    // the reference-table version, the anchoring rule, the deck-level rule, the game's surface temperatures per latitude that anchor the
    // column, and the terrain raster's hash (0 until the raster package supplies it). Out (look-only per IC3): extinctionScale, colours.
    // The seed is not part of it (P10 stores the seed beside the DefinitionHash). FNV-1a 64 over a tagged, fixed-order byte stream; doubles
    // by their IEEE bits, so the value is the same on every machine.
    internal static class WeatherDefinitionPart
    {
        // Bumped when the stream's layout or the meaning of a field changes.
        internal const int LayoutVersion = 1;

        private const ulong FnvOffset = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        internal static ulong Compute(ScaleSheet sheet, SurfaceTemperatureProfile surface, ulong terrainRasterHash)
        {
            if (sheet == null)
                throw new ArgumentNullException("sheet");
            if (surface == null)
                throw new ArgumentNullException("surface");
            ulong h = FnvOffset;
            h = Add(h, "layout", LayoutVersion);
            h = Add(h, "s_h", sheet.Sh);
            h = Add(h, "s_v", sheet.Sv);
            h = Add(h, "s_t", sheet.St);
            h = Add(h, "s_tc", sheet.Stc);
            h = Add(h, "widthRule", (int)sheet.Width);
            h = Add(h, "dynamicsReference", (int)sheet.Reference);
            h = Add(h, "referenceTable", AfglColumns.TableVersion);
            h = Add(h, "anchoring", ReferenceColumn.AnchoringRule);
            h = Add(h, "deckLevel", ScaleSheet.DeckRule);
            h = Add(h, "surfaceCount", surface.Count);
            for (int i = 0; i < surface.Count; i++)
                h = Add(h, "ts", surface.ValueAt(i));
            h = Add(h, "terrainRaster", terrainRasterHash);
            return h;
        }

        private static ulong Add(ulong h, string tag, string value)
        {
            h = Tag(h, tag);
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            h = Bytes(h, (ulong)bytes.Length, 4);
            foreach (byte b in bytes)
                h = Byte(h, b);
            return h;
        }

        private static ulong Add(ulong h, string tag, double value)
        {
            // +0 and -0 are one value; NaN never reaches here (ScaleSheet and SurfaceTemperatureProfile reject it).
            if (value == 0.0)
                value = 0.0;
            return Bytes(Tag(h, tag), (ulong)BitConverter.DoubleToInt64Bits(value), 8);
        }

        private static ulong Add(ulong h, string tag, int value)
        {
            return Bytes(Tag(h, tag), (uint)value, 4);
        }

        private static ulong Add(ulong h, string tag, ulong value)
        {
            return Bytes(Tag(h, tag), value, 8);
        }

        private static ulong Tag(ulong h, string tag)
        {
            foreach (char c in tag)
                h = Byte(h, (byte)c);
            return Byte(h, 0);
        }

        // Little-endian, independent of the platform's byte order.
        private static ulong Bytes(ulong h, ulong value, int count)
        {
            for (int i = 0; i < count; i++)
                h = Byte(h, (byte)(value >> (8 * i)));
            return h;
        }

        private static ulong Byte(ulong h, byte b)
        {
            return (h ^ b) * FnvPrime;
        }
    }
}
