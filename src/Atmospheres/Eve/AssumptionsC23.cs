using ReDefinition.Core;

namespace ReDefinition.Atmospheres
{
    // What the cloud-map painter takes for granted about EVE Redux's volumetric clouds (Atmosphere.dll 3.2.2.0; the source tree release-5
    // has ray placement the installed DLL lacks, so everything is looked up in the installed DLL). Every member EveLayerAccess reaches by
    // name is named here; the methods the painter's behaviour rests on are fingerprinted, so that an EVE update that changes them makes the
    // entry Changed and, with WhenChanged.Fallback, leaves the clouds as EVE has them (the painter does not run).
    //
    // What each rests on:
    //   - CloudsManager.GetObjectList lists the CloudsObject layers (it is declared in the generic base GenericEVEManager, so the lookup
    //     of EveLayerAccess finds it through the hierarchy and this entry cannot name it); CloudsManager.onApply fires after every apply.
    //   - TextureWrapper.textureValue is the Texture2D EVE's CPU readers sample (SampleCoverage -> GetPixelBilinear) and ApplyTexture sets
    //     on the material; the mirror is put there.
    //   - CloudsRaymarchedVolume.SetShadowCasterTextureParams(rt, true) binds a caster's coverage render texture on a dependent layer.
    //   - CloudsPQS.mainPeriod and offset are the layer's drift: rotation = fract(ut x mainPeriod) x 360 + offset.
    //   - The shader property names CloudCoverage, CloudType, alphaMask1/2, useAlphaMask1/2 and the keywords ALPHAMAP_1/2, MAP_TYPE_1,
    //     CLOUD_SHADOW_CASTER_OFF are the contract with EVE's closed shaders (CloudsPainter.SetTextureProperties uses the same).
    [AtmospheresAssumptions]
    internal static class AssumptionsC23
    {
        internal const string Id = "atmo-c23-eve-painter";

        private const string Manager = "Atmosphere.CloudsManager";
        private const string Layer = "Atmosphere.CloudsObject";
        private const string Volume = "Atmosphere.CloudsRaymarchedVolume";
        private const string Pqs = "Atmosphere.CloudsPQS";
        private const string Clouds2D = "Atmosphere.Clouds2D";
        private const string CloudType = "Atmosphere.CloudType";
        private const string Wrapper = "Utils.TextureWrapper";
        private const string Particle = "Atmosphere.ParticleField";
        private const string Droplets = "Atmosphere.Droplets";
        private const string Sound = "Atmosphere.AmbientSound";
        internal const string GroundId = "atmo-c23-eve-ground";

        public static readonly ForeignAssumption EvePainter =
            new ForeignAssumption(Id, "EVE", "the cloud maps the weather field paints into EVE's volumetric layers")
                .Type(Manager).Type(Layer).Type(Volume).Type(Pqs).Type(Clouds2D).Type(CloudType).Type(Wrapper)
                .Field(Manager, "onApply")
                .Calls(Layer, "get_Name").Calls(Layer, "get_Body").Calls(Layer, "get_LayerRaymarchedVolume").Calls(Layer, "get_Layer2D")
                .Field(Layer, "cloudsPQS")
                .Calls(Pqs, "get_TimeSettings")
                .Field(Pqs, "mainPeriod").Field(Pqs, "offset", "UnityEngine.Vector3")
                .Calls(Volume, "get_CoverageMap").Calls(Volume, "get_CloudTypeMap")
                .Calls(Volume, "get_RaymarchedCloudMaterial").Calls(Volume, "get_ReflectionProbeRaymarchedCloudMaterial")
                .Calls(Volume, "get_CloudTypes").Calls(Volume, "get_InnerSphereRadius").Calls(Volume, "get_OuterSphereRadius")
                .Calls(Volume, "get_CloudRotationMatrix").Calls(Volume, "get_ReceiveShadowsFromLayer")
                .Calls(Volume, "ApplyShaderParams")
                .Method(Volume, "SetShadowCasterTextureParams")
                .Method(Volume, "SampleCoverage")
                .Field(CloudType, "typeName", "System.String")
                .Calls(Clouds2D, "get_ScreenSpaceShadowMaterial").Calls(Clouds2D, "get_CloudRenderingMaterial")
                .Field(Wrapper, "textureValue", "UnityEngine.Texture2D").Field(Wrapper, "textureInitialized", "System.Boolean")
                .Tested("a46ebcaed810") // EVE 3.2.2: SetShadowCasterTextureParams and SampleCoverage
                .OnChange(WhenChanged.Fallback, "the clouds stay as EVE's own config draws them; the field's maps do not reach EVE");

        // What EveRainLink and EveSnowLink reflect into and write: the particle fields, the droplets, the four per-type values and the
        // ambient sound of a layer. Members read from Atmosphere.dll 3.2.2.0; private ones are reached by name.
        //   - CloudsRaymarchedVolume.particleField / droplets / ambientSound are the layer's ground effects; ParticleField.currentCoverage
        //     is what EVE's Update computed from SampleCoverage, particleFieldConfig names the field ("rain" or "snow" in it).
        //   - CloudType.dropletsDensity, wetSurfacesIntensity, lightningFrequency and ambientVolume are what EVE reads per frame at the
        //     camera; they are written as original x factor and restored.
        //   - ParticleField.SetRendererEnabled(bool) switches the field's renderer; AmbientSound.audioSource is the looped sound.
        public static readonly ForeignAssumption EveGroundEffects =
            new ForeignAssumption(GroundId, "EVE", "EVE's rain and snow fields, droplets, wet surfaces, lightning and sound scaled by the field's type fractions")
                .Type(Volume).Type(CloudType).Type(Particle).Type(Droplets).Type(Sound)
                .Field(Volume, "particleField", Particle).Field(Volume, "droplets", Droplets).Field(Volume, "ambientSound", Sound)
                .Field(Particle, "particleFieldConfig", "System.String").Field(Particle, "currentCoverage", "System.Single")
                .Field(CloudType, "dropletsDensity", "System.Single").Field(CloudType, "wetSurfacesIntensity", "System.Single")
                .Field(CloudType, "lightningFrequency", "System.Single").Field(CloudType, "ambientVolume", "System.Single")
                .Field(Sound, "audioSource")
                .Method(Particle, "SetRendererEnabled", "System.Boolean")
                .Tested("e8681b4d55f7") // EVE 3.2.2: ParticleField.SetRendererEnabled
                .OnChange(WhenChanged.Fallback, "EVE's rain, snow, droplets, wet surfaces, lightning and sound stay as EVE's own config has them");
    }

    // What EveBodyYield takes for granted (a-items fix F1, R31): CloudsManager keeps one CelestialBodyCloudsHandler per body in the private
    // list celestialBodyCloudsHandlers and loads / unloads a body only through the handlers in that list (Update, one per frame);
    // CelestialBodyCloudsHandler.UnloadBody(List<CloudsObject>) removes and destroys every CloudsObject of the body and clears isLoaded;
    // CloudsManager.PostApplyConfigNodes sets the inter-cloud shadows and fires onApply after a load or unload. Atmosphere.dll 3.2.2.0,
    // source tree release-5 CloudsManager.cs.
    [AtmospheresAssumptions]
    internal static class AssumptionsEveYield
    {
        internal const string Id = "atmo-eve-yield";

        private const string Manager = "Atmosphere.CloudsManager";
        private const string Handler = "Atmosphere.CelestialBodyCloudsHandler";

        public static readonly ForeignAssumption EveYield =
            new ForeignAssumption(Id, "EVE", "EVE's own clouds of a body are not drawn while the field draws the body (cloudSource ReDefinition)")
                .Type(Manager).Type(Handler)
                .Field(Manager, "celestialBodyCloudsHandlers")
                .Calls(Manager, "PostApplyConfigNodes")
                .Calls(Handler, "get_CelestialBody")
                .Field(Handler, "isLoaded", "System.Boolean")
                // the behaviour the yield rests on (a-items R3): the unload, the manager's loop over its handler list, the handler's
                // distance load / unload
                .Method(Handler, "UnloadBody").Method(Manager, "Update").Method(Handler, "Update")
                .Tested("c40bc49ef37b") // EVE 3.2.2: the three read against source release-5 CloudsManager.cs; k20e 20261222-083553 in game
                .TestedVersions("3.2.2.0")
                .OnChange(WhenChanged.Fallback, "EVE's own clouds keep drawing beside the field (R31 broken on that install)");
    }
}
