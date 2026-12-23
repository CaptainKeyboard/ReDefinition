using System.Collections.Generic;
using ReDefinition.Atmospheres.TimeBase;
using UnityEngine;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // GF-BUGS-4 split check L1 THE BIND'S SESSION CACHE: the body-independent GPU textures of the field's bind (the march STBN, the footprint
    // field, its modulation texture, the billow volume) and the two light volumes (allocations only: every bind lays them anew) stay alive
    // across rebinds, one per slot, keyed by the data's fingerprint (StagedUpload.Fingerprint; the light volumes by their size). A rebind
    // whose bake gives the same key takes the texture as it is: no target, no pieces; only the body-dependent uploads (weather map, ceiling
    // cells, threshold table, terrain chain, generator tables) repeat. A slot whose key changed releases its texture at once (the game host
    // has one renderer: the old renderer was disposed before the new bind starts). The renderer lists the cached textures it uses (its GPU
    // rows count them) but never releases them; the host releases the cache when switched off, on a failure and at shutdown
    // (FieldHostRenderer.ReleaseSessionCache). Only the game host's renderer uses it (SessionCache); the player's scenes bind uncached.
    internal static class BindTextureCache
    {
        private sealed class Entry
        {
            internal long Key;
            internal Texture Tex;
        }

        private static readonly Dictionary<string, Entry> slots = new Dictionary<string, Entry>();

        // the slot's texture when its key matches and the texture still exists (a render texture: still created); else null, and a texture
        // under another key is released
        internal static Texture Get(string slot, long key)
        {
            Entry e;
            if (!slots.TryGetValue(slot, out e)) return null;
            var rt = e.Tex as RenderTexture;
            if (e.Tex != null && e.Key == key && (rt == null || rt.IsCreated()))
            {
                Hits++;
                return e.Tex;
            }
            Drop(slot, e);
            return null;
        }

        // the slot's texture from now on (a former one under it is released)
        internal static void Put(string slot, long key, Texture t)
        {
            Entry e;
            if (slots.TryGetValue(slot, out e) && !ReferenceEquals(e.Tex, t)) Drop(slot, e);
            t.hideFlags = HideFlags.HideAndDontSave;
            slots[slot] = new Entry { Key = key, Tex = t };
        }

        private static void Drop(string slot, Entry e)
        {
            if (e.Tex != null) Object.Destroy(e.Tex);
            slots.Remove(slot);
        }

        internal static void Clear()
        {
            foreach (Entry e in slots.Values)
                if (e.Tex != null) Object.Destroy(e.Tex);
            slots.Clear();
        }

        // rows (S0Probe vram.session_cache_*, split check rev 2 R3): the cached textures, their bytes (all levels), the hits since the
        // session started
        internal static int Count { get { return slots.Count; } }
        internal static int Hits { get; private set; }

        internal static long Bytes
        {
            get
            {
                long b = 0;
                foreach (Entry e in slots.Values) b += FieldHostRenderer.TextureBytes(e.Tex);
                return b;
            }
        }
    }
}
