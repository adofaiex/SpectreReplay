using SpectreReplay.PatchShared;

namespace SpectreReplay.Features.Compat;

internal static class Patch_DecorationPlaceholders
{
    [SpectrePatch(typeof(scnGame), "Play", PatchType.Postfix, Feature = FeatureKeys.DecorationPlaceholders)]
    internal static void Postfix(bool __result)
    {
        if (!__result || !(ADOBase.isLevelEditor || ADOBase.isScnGame)) return;

        // Standalone Play and death restarts bypass scnEditor.Play's placeholder hide.
        // Hide after Play (including the editor's final reset); real/error sprites stay intact.
        scrDecorationManager.instance.ShowEmptyDecorations(false);
    }
}
