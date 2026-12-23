namespace ReDefinition.Atmospheres
{
    // Which parts of the cloud-map module run for a body, pure (CONTRACT section 5, brief C23 items 2 and 7).
    //   eveMode: EVE renders the maps (cloudSource Eve or Both, and EVE is installed and its members are there).
    //   ownMode: nobody else shows the maps, so the own shell does (cloudSource Ours, and Eve or Both without EVE).
    // None runs nothing. A body that EVE has no 2D layer for gets the shell in every mode but None.
    internal static class CloudModeModel
    {
        internal static void Decide(CloudSourceKind source, bool eveAvailable, out bool eveMode, out bool ownMode)
        {
            eveMode = (source == CloudSourceKind.Eve || source == CloudSourceKind.Both) && eveAvailable;
            ownMode = source != CloudSourceKind.None && !eveMode;
        }

        // The source that is in force: where EVE cannot render (EveRenderCompat.Blocked) Eve and Both fall back to Ours, so that the
        // own clouds and the own precipitation carry the weather and nothing is bound to EVE's layers.
        internal static CloudSourceKind Effective(CloudSourceKind source, bool eveBlocked)
        {
            if (eveBlocked && (source == CloudSourceKind.Eve || source == CloudSourceKind.Both)) return CloudSourceKind.ReDefinition;
            return source;
        }

        // Whether the own shell stands in for the orbit and map picture: for Eve and Both where none of the body's layers carries a 2D layer
        // EVE draws the picture with. Never for None, nor for ReDefinition, whose clouds the field draws from orbit too (S0FieldHost).
        internal static bool ShellWanted(CloudSourceKind source, bool eveCarriesPicture)
        {
            return (source == CloudSourceKind.Eve || source == CloudSourceKind.Both) && !eveCarriesPicture;
        }
    }
}
