using System;
using System.IO;

namespace UiPreview
{
    internal static class LoaderAdapterCheck
    {
        internal static int Run(string projectDirectory)
        {
            string root = Directory.GetParent(projectDirectory).FullName;
            string info = File.ReadAllText(Path.Combine(projectDirectory, "info.json"));
            string coreProject = File.ReadAllText(Path.Combine(projectDirectory, "SpectreReplay.csproj"));
            string main = File.ReadAllText(Path.Combine(projectDirectory, "Main.cs")).Replace("\r\n", "\n");
            string patchHub = File.ReadAllText(Path.Combine(projectDirectory, "Patch", "Shared", "SpectrePatchHub.cs")).Replace("\r\n", "\n");
            string effectPatches = File.ReadAllText(Path.Combine(projectDirectory, "Features", "EffectRemover", "Patch_EffectRemover.cs")).Replace("\r\n", "\n");
            string modernWindow = File.ReadAllText(Path.Combine(projectDirectory, "Ui", "ModernSettingsWindow.cs"));
            string ummProject = File.ReadAllText(Path.Combine(root, "SpectreReplay.Loader.UMM", "SpectreReplay.Loader.UMM.csproj"));
            string ummEntry = File.ReadAllText(Path.Combine(root, "SpectreReplay.Loader.UMM", "UmmEntry.cs"));
            string melonProject = File.ReadAllText(Path.Combine(root, "SpectreReplay.Loader.Melon", "SpectreReplay.Loader.Melon.csproj"));
            string melonEntry = File.ReadAllText(Path.Combine(root, "SpectreReplay.Loader.Melon", "MelonEntry.cs"));
            string buildWorkflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "build.yml"));
            string deployScript = File.ReadAllText(Path.Combine(root, "tools", "deploy.ps1"));

            int failures = 0;
            Check(info.Contains("\"AssemblyName\": \"SpectreReplay.Loader.UMM.dll\"", StringComparison.Ordinal)
                && info.Contains("SpectreReplay.Loader.UMM.UmmEntry.Load", StringComparison.Ordinal),
                "LDR01 UMM manifest points to its separate loader entry", ref failures);

            Check(coreProject.Contains("<TargetFramework>netstandard2.1</TargetFramework>", StringComparison.Ordinal)
                && coreProject.Contains("<DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>", StringComparison.Ordinal)
                && coreProject.Contains("Reference Include=\"netstandard\"", StringComparison.Ordinal)
                && !coreProject.Contains("Reference Include=\"UnityModManager\"", StringComparison.Ordinal)
                && !main.Contains("UnityModManagerNet", StringComparison.Ordinal),
                "LDR02 shared core targets the game's netstandard2.1 API without UMM references", ref failures);

            Check(ummProject.Contains("ProjectReference Include=\"..\\SpectreReplay\\SpectreReplay.csproj\"", StringComparison.Ordinal)
                && ummProject.Contains("<TargetFramework>netstandard2.1</TargetFramework>", StringComparison.Ordinal)
                && ummProject.Contains("UnityModManager.dll", StringComparison.Ordinal)
                && ummEntry.Contains("Main.Initialize(new UmmHost(entry))", StringComparison.Ordinal)
                && ummEntry.Contains("entry.OnToggle", StringComparison.Ordinal)
                && ummEntry.Contains("callbacks.Toggle(enabled)", StringComparison.Ordinal),
                "LDR03 UMM adapter forwards lifecycle and references the shared core", ref failures);

            Check(melonProject.Contains("ProjectReference Include=\"..\\SpectreReplay\\SpectreReplay.csproj\"", StringComparison.Ordinal)
                && melonProject.Contains("<TargetFramework>netstandard2.1</TargetFramework>", StringComparison.Ordinal)
                && melonProject.Contains("MelonLoader.dll", StringComparison.Ordinal)
                && melonProject.Contains("UnityEngine.CoreModule.dll", StringComparison.Ordinal)
                && melonEntry.Contains("[assembly: MelonInfo", StringComparison.Ordinal)
                && melonEntry.Contains("Main.Initialize(host)", StringComparison.Ordinal)
                && melonEntry.Contains("Main.ShutdownForMelonUnload()", StringComparison.Ordinal)
                && melonEntry.Contains("MelonMod.RegisteredMelons", StringComparison.Ordinal),
                "LDR04 MelonLoader adapter provides discovery, metadata, lifecycle and mod list", ref failures);

            string effectRemover = File.ReadAllText(Path.Combine(projectDirectory, "Features", "EffectRemover", "EffectRemover.cs"));
            int deinitStart = melonEntry.IndexOf("public override void OnDeinitializeMelon()", StringComparison.Ordinal);
            int deinitEnd = melonEntry.IndexOf("private void TryEnable()", deinitStart < 0 ? 0 : deinitStart, StringComparison.Ordinal);
            string deinitialization = deinitStart >= 0 && deinitEnd > deinitStart
                ? melonEntry.Substring(deinitStart, deinitEnd - deinitStart)
                : string.Empty;
            int forcedShutdownStart = main.IndexOf("public static bool ShutdownForMelonUnload()", StringComparison.Ordinal);
            int forcedShutdownEnd = main.IndexOf("public static void Log(", forcedShutdownStart < 0 ? 0 : forcedShutdownStart, StringComparison.Ordinal);
            string forcedShutdown = forcedShutdownStart >= 0 && forcedShutdownEnd > forcedShutdownStart
                ? main.Substring(forcedShutdownStart, forcedShutdownEnd - forcedShutdownStart)
                : string.Empty;
            int forcedPrepareStart = effectRemover.IndexOf("internal static void PrepareForForcedUnload()", StringComparison.Ordinal);
            int forcedPrepareEnd = effectRemover.IndexOf("internal static void ResumeAfterEnable()", forcedPrepareStart < 0 ? 0 : forcedPrepareStart, StringComparison.Ordinal);
            string forcedPrepare = forcedPrepareStart >= 0 && forcedPrepareEnd > forcedPrepareStart
                ? effectRemover.Substring(forcedPrepareStart, forcedPrepareEnd - forcedPrepareStart)
                : string.Empty;
            Check(deinitialization.Contains("Main.ShutdownForMelonUnload()", StringComparison.Ordinal)
                && deinitialization.Contains("initialized = false;", StringComparison.Ordinal)
                && forcedShutdown.Contains("Teardown(forceForLoaderUnload: true)", StringComparison.Ordinal)
                && forcedShutdown.Contains("PrepareForForcedUnload()", StringComparison.Ordinal)
                && forcedShutdown.Contains("initialized = false;", StringComparison.Ordinal)
                && forcedShutdown.Contains("Loader = null;", StringComparison.Ordinal)
                && forcedShutdown.Contains("IsEnabled = false;", StringComparison.Ordinal)
                && forcedShutdown.Contains("SetData(ActiveLoaderKey, null)", StringComparison.Ordinal)
                && forcedPrepare.Contains("ModDisabled = true;", StringComparison.Ordinal)
                && forcedPrepare.Contains("DisabledEffectSaveGuard.Install();", StringComparison.Ordinal),
                "LDR09 MelonLoader unregister keeps an independent save guard and releases shared loader state", ref failures);

            int teardownStart = main.IndexOf("private static bool Teardown(", StringComparison.Ordinal);
            int teardownEnd = main.IndexOf("private static bool RetainEffectRemoverSaveProtectionForMelonUnload()", teardownStart < 0 ? 0 : teardownStart, StringComparison.Ordinal);
            string teardown = teardownStart >= 0 && teardownEnd > teardownStart
                ? main.Substring(teardownStart, teardownEnd - teardownStart)
                : string.Empty;
            int handoffStart = teardown.IndexOf("if (!Features.EffectRemover.EffectRemover.TryPrepareForDisable())", StringComparison.Ordinal);
            int handoffEnd = teardown.IndexOf("Features.VideoRender.RenderControl.Uninstall();", handoffStart < 0 ? 0 : handoffStart, StringComparison.Ordinal);
            string forcedHandoff = handoffStart >= 0 && handoffEnd > handoffStart
                ? teardown.Substring(handoffStart, handoffEnd - handoffStart)
                : string.Empty;
            int retainStart = teardownEnd;
            int retainEnd = main.IndexOf("private static bool OnToggle(", retainStart < 0 ? 0 : retainStart, StringComparison.Ordinal);
            string retainProtection = retainStart >= 0 && retainEnd > retainStart
                ? main.Substring(retainStart, retainEnd - retainStart)
                : string.Empty;
            Check(teardown.Contains("preserveCoreSavePatches = true;", StringComparison.Ordinal)
                && teardown.Contains("saveProtectionReady = RetainEffectRemoverSaveProtectionForMelonUnload();", StringComparison.Ordinal)
                && teardown.Contains("if (!preserveCoreSavePatches)\n                SpectrePatchHub.UnpatchAll();", StringComparison.Ordinal)
                && forcedShutdown.Contains("saveProtectionReady = RetainEffectRemoverSaveProtectionForMelonUnload();", StringComparison.Ordinal)
                && retainProtection.Contains("UnpatchAllExcept(", StringComparison.Ordinal)
                && retainProtection.Contains("Patch_LevelDataCopySafety", StringComparison.Ordinal)
                && retainProtection.Contains("Patch_EffectDataSafety", StringComparison.Ordinal)
                && retainProtection.Contains("IsApplied(typeof(Features.EffectRemover.Patch_LevelDataCopySafety))", StringComparison.Ordinal)
                && retainProtection.Contains("IsApplied(typeof(Features.EffectRemover.Patch_EffectDataSafety))", StringComparison.Ordinal)
                && patchHub.Contains("public static void UnpatchAllExcept(params Type[] preservedPatchClasses)", StringComparison.Ordinal)
                && patchHub.Contains("preserved.Contains(spec.PatchMethod.DeclaringType)", StringComparison.Ordinal)
                && effectPatches.Contains("class Patch_LevelDataCopySafety", StringComparison.Ordinal)
                && effectPatches.Contains("class Patch_EffectDataSafety", StringComparison.Ordinal)
                && effectPatches.Contains("Safety.Copy(__instance, __result)", StringComparison.Ordinal)
                && effectPatches.Contains("OnFileWritePrefix(path)", StringComparison.Ordinal)
                && effectRemover.Contains("private static bool Enabled => !ModDisabled && Settings.EffectRemoverOn;", StringComparison.Ordinal),
                "LDR10 MelonLoader guard-install failure retains existing save and history protection", ref failures);

            Check(forcedHandoff.Contains("if (forceForLoaderUnload)", StringComparison.Ordinal)
                && forcedHandoff.Contains("PrepareForForcedUnload();", StringComparison.Ordinal)
                && forcedHandoff.Contains("preserveCoreSavePatches = true;", StringComparison.Ordinal)
                && forcedHandoff.Contains("saveProtectionReady = RetainEffectRemoverSaveProtectionForMelonUnload();", StringComparison.Ordinal)
                && forcedHandoff.Contains("return false;", StringComparison.Ordinal),
                "LDR11 failed save-protection handoff has a forced-loader path and retains core patches when the emergency guard fails", ref failures);

            Check(!modernWindow.Contains("UnityModManagerNet", StringComparison.Ordinal)
                && modernWindow.Contains("Main.Loader", StringComparison.Ordinal)
                && modernWindow.Contains("HasNativeSettingsWindow", StringComparison.Ordinal)
                && ummEntry.Contains("HasNativeSettingsWindow => true", StringComparison.Ordinal)
                && melonEntry.Contains("HasNativeSettingsWindow => false", StringComparison.Ordinal),
                "LDR05 shared settings window delegates host-window handoff through the loader contract", ref failures);

            Check(buildWorkflow.Contains("stage/MelonLoader | Out-Null", StringComparison.Ordinal)
                && buildWorkflow.Contains("Copy-Item $core stage/MelonLoader/", StringComparison.Ordinal)
                && buildWorkflow.Contains("Copy-Item $melon stage/MelonLoader/", StringComparison.Ordinal)
                && !buildWorkflow.Contains("stage/MelonLoader/SpectreReplay-melon", StringComparison.Ordinal)
                && deployScript.Contains("$assemblyDir = if ($Loader -eq 'UMM') { $modDir } else { $resolved.Root }", StringComparison.Ordinal)
                && deployScript.Contains("if ($otherAdapters.Count -gt 0)", StringComparison.Ordinal)
                && deployScript.Contains("(Join-Path $resolved.Root 'SpectreReplay.Loader.Melon.dll')", StringComparison.Ordinal)
                && deployScript.Contains("(Join-Path $gameRoot 'Mods\\SpectreReplay\\SpectreReplay.Loader.UMM.dll')", StringComparison.Ordinal)
                && melonEntry.Contains("Path.Combine(loaderDirectory, \"SpectreReplay\")", StringComparison.Ordinal),
                "LDR06 MelonLoader entry DLLs install at Mods root, both loaders share data, and deployment warns about another installed adapter", ref failures);

            Check(buildWorkflow.Contains("$core = 'build/SpectreReplay/bin/Release/SpectreReplay.dll'", StringComparison.Ordinal)
                && buildWorkflow.Contains("$umm = 'build/SpectreReplay.Loader.UMM/bin/Release/SpectreReplay.Loader.UMM.dll'", StringComparison.Ordinal)
                && buildWorkflow.Contains("$melon = 'build/SpectreReplay.Loader.Melon/bin/Release/SpectreReplay.Loader.Melon.dll'", StringComparison.Ordinal),
                "LDR07 release packaging follows the paths preserved by the build artifact", ref failures);

            Check(melonEntry.Contains("MigrateLegacyDataDirectory(loaderDirectory, dataDirectory)", StringComparison.Ordinal)
                && melonEntry.Contains("File.Move(fullSource, destination)", StringComparison.Ordinal)
                && melonEntry.Contains("IsLegacyLoaderBinary(relativePath)", StringComparison.Ordinal),
                "LDR08 legacy Melon data is moved without overwriting existing files or moving old loader binaries", ref failures);

            return failures;
        }

        private static void Check(bool passed, string label, ref int failures)
        {
            Console.WriteLine("    " + (passed ? "✓ " : "✗ ") + label);
            if (!passed) failures++;
        }
    }
}
