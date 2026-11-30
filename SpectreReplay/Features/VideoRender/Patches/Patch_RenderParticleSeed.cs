using ADOFAI;

namespace SpectreReplay.Features.VideoRender;

internal static class Patch_RenderParticleSeed
{
    [SpectrePatch(typeof(scrParticleDecoration), "ResetParticle", PatchType.Postfix)]
    internal static void Postfix(scrParticleDecoration __instance, LevelEvent ev, bool restart)
    {
        if (__instance != null && ev != null && !__instance.isPreview)
            RenderRandomScope.Active?.Apply(__instance.particleSystem, ev.floor, ev.GetInt("randomSeed"), restart);
    }
}
