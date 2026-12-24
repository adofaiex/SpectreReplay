using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SpectreReplay.Features.VideoRender;
using SpectreReplay.Loader.Melon;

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
            Check(melonEntry.Contains("enabled state unknown (registered=", StringComparison.Ordinal)
                && !melonEntry.Contains(" : Enabled", StringComparison.Ordinal),
                "LDR32 Melon Registered 标记不再冒充真实启用状态", ref failures);

            string melonAsmInfo = File.ReadAllText(
                Path.Combine(root, "SpectreReplay.Loader.Melon", "AssemblyInfo.cs")).Replace("\r\n", "\n");
            string melonInfoVersion = System.Text.RegularExpressions.Regex.Match(
                melonEntry, "MelonInfo\\([^\\r\\n]*, \"([0-9]+\\.[0-9]+\\.[0-9]+)\"").Groups[1].Value;
            string melonAsmVersion = System.Text.RegularExpressions.Regex.Match(
                melonAsmInfo, "AssemblyInformationalVersion\\(\"([0-9]+\\.[0-9]+\\.[0-9]+)\"\\)").Groups[1].Value;
            var hostType = CSharpSyntaxTree.ParseText(melonEntry).GetRoot().DescendantNodes()
                .OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == "MelonHost");
            var versionProp = hostType.Members.OfType<PropertyDeclarationSyntax>()
                .Single(p => p.Identifier.ValueText == "CurrentVersion");
            string versionCode = (versionProp.ExpressionBody?.Expression.ToString() ?? "")
                + string.Concat(hostType.Members.OfType<MethodDeclarationSyntax>()
                    .Where(m => m.Identifier.ValueText == "CurrentVersionValue")
                    .Select(m => m.Body?.ToString() ?? ""))
                + string.Concat(hostType.Members.OfType<FieldDeclarationSyntax>()
                    .Select(f => f.ToString()));
            bool derivesFromMelonInfo = versionCode.Contains("MelonInfoAttribute", StringComparison.Ordinal)
                && versionCode.Contains("info.Version", StringComparison.Ordinal)
                && !versionCode.Contains("new Version(\"", StringComparison.Ordinal);
            Check(!string.IsNullOrEmpty(melonInfoVersion) && melonInfoVersion == melonAsmVersion && derivesFromMelonInfo,
                $"LDR33 MelonHost.CurrentVersion 与 MelonInfo / AssemblyInfo 同源一致（MelonInfo={melonInfoVersion}，AssemblyInfo={melonAsmVersion}）",
                ref failures);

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
                && forcedShutdown.Contains("return Teardown(force: true);", StringComparison.Ordinal)
                && forcedShutdown.Contains("initialized = false;", StringComparison.Ordinal)
                && forcedShutdown.Contains("Loader = null;", StringComparison.Ordinal)
                && forcedShutdown.Contains("IsEnabled = false;", StringComparison.Ordinal)
                && forcedShutdown.Contains("SetData(ActiveLoaderKey, null)", StringComparison.Ordinal)
                && forcedPrepare.Contains("ModDisabled = true;", StringComparison.Ordinal)
                && forcedPrepare.Contains("DisabledEffectSaveGuard.Install();", StringComparison.Ordinal),
                "LDR09 MelonLoader unregister keeps an independent save guard and releases shared loader state", ref failures);

            int teardownStart = main.IndexOf("private static bool Teardown(", StringComparison.Ordinal);
            int teardownEnd = main.IndexOf("private static bool RetainEffectRemoverSaveProtection()", teardownStart < 0 ? 0 : teardownStart, StringComparison.Ordinal);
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
            Check(teardown.Contains("if (!retainedSavePatches)\n                try { SpectrePatchHub.UnpatchAll();", StringComparison.Ordinal)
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

            Check(forcedHandoff.Contains("if (!force)", StringComparison.Ordinal)
                && forcedHandoff.Contains("PrepareForForcedUnload();", StringComparison.Ordinal)
                && forcedHandoff.Contains("retainedSavePatches = true;", StringComparison.Ordinal)
                && forcedHandoff.Contains("saveProtectionReady = RetainEffectRemoverSaveProtection();", StringComparison.Ordinal)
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

            int migrationCall = main.IndexOf("legacy.MigrateLegacyDataDirectory();", StringComparison.Ordinal);
            int ownership = main.IndexOf("SetData(ActiveLoaderKey, loader.LoaderName)", StringComparison.Ordinal);
            Check(ownership >= 0 && migrationCall > ownership
                && migrationCall < main.IndexOf("CloudReplay.CaptureStartupConfigState(", StringComparison.Ordinal)
                && main.Contains("new LegacyDataPaths(legacy.LegacyDataDirectory, host.Path)", StringComparison.Ordinal)
                && melonEntry.Contains("LegacyDataMigration.Move(legacyRoot, path, LogWarning)", StringComparison.Ordinal),
                "LDR08 legacy data migrates only after loader ownership is accepted and before configuration load", ref failures);

            // Creating a real directory symlink can require elevated permissions on Windows.
            string migration = File.ReadAllText(Path.Combine(root, "SpectreReplay.Loader.Melon", "LegacyDataMigration.cs"));
            int reparseCheck = migration.IndexOf("if ((attributes & FileAttributes.ReparsePoint) != 0)", StringComparison.Ordinal);
            int reparseEnd = reparseCheck >= 0
                ? migration.IndexOf("bool directory", reparseCheck, StringComparison.Ordinal) : -1;
            string reparseHandling = reparseEnd > reparseCheck
                ? migration.Substring(reparseCheck, reparseEnd - reparseCheck) : string.Empty;
            Check(migration.Contains("if (IsLinkedDirectory(legacyRoot) || IsLinkedDirectory(dataRoot))", StringComparison.Ordinal)
                && migration.Contains("(File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0", StringComparison.Ordinal)
                && reparseHandling.Contains("complete = false;", StringComparison.Ordinal)
                && migration.Contains("for (int i = moved.Count - 1; i >= 0; i--)", StringComparison.Ordinal)
                && migration.Contains("complete = false;", StringComparison.Ordinal)
                && melonEntry.Contains("if (!moved && Directory.Exists(legacyRoot)) path = legacyRoot;", StringComparison.Ordinal)
                && melonEntry.Contains("LegacyDataDirectory = moved ? legacyRoot : null;", StringComparison.Ordinal)
                && main.Contains("!string.IsNullOrEmpty(legacy.LegacyDataDirectory)", StringComparison.Ordinal),
                "LDR26 rejected or partial migration rolls moved files back and keeps the old data root active", ref failures);

            failures += CheckLegacyMigration();

            var melonType = CSharpSyntaxTree.ParseText(melonEntry).GetRoot().DescendantNodes()
                .OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == "SpectreReplayMelon");
            // An in-memory assembly has no location. Only substitute the assembly path.
            string entry = melonType.ToString().Replace("typeof(SpectreReplayMelon).Assembly.Location",
                "Path.Combine(Path.GetTempPath(), \"loader.dll\")", StringComparison.Ordinal);
            failures += RenderRepairCheck.RunFixture("MelonEntry", MelonFixture.Replace("__ENTRY__", entry, StringComparison.Ordinal));

            return failures;
        }

        private static void Check(bool passed, string label, ref int failures)
        {
            Console.WriteLine("    " + (passed ? "✓ " : "✗ ") + label);
            if (!passed) failures++;
        }

        private static int CheckLegacyMigration()
        {
            int failures = 0;
            var temp = Directory.CreateTempSubdirectory("spectre-loader-");
            var previous = SpectreReplay.Main.LegacyPaths;
            try
            {
                string oldRoot = Path.Combine(temp.FullName, "SpectreReplay-melon");
                string newRoot = Path.Combine(temp.FullName, "SpectreReplay");
                string oldJob = Path.Combine(oldRoot, "RenderTemp", "job_moved");
                string newJob = Path.Combine(newRoot, "RenderTemp", "job_moved");
                string oldConflict = Path.Combine(oldRoot, "RenderTemp", "job_conflict");
                string newConflict = Path.Combine(newRoot, "RenderTemp", "job_conflict");
                Directory.CreateDirectory(oldJob);
                Directory.CreateDirectory(oldConflict);
                Directory.CreateDirectory(newConflict);
                File.WriteAllText(Path.Combine(oldRoot, "Configs.json"), "old");
                File.WriteAllText(Path.Combine(newRoot, "Configs.json"), "current");
                File.WriteAllText(Path.Combine(oldRoot, "SpectreReplay.Loader.Melon.dll"), "loader");
                File.WriteAllText(Path.Combine(oldRoot, "take.srm"), "take");
                File.WriteAllText(Path.Combine(oldConflict, "audio.wav"), "other audio");
                File.WriteAllText(Path.Combine(newConflict, "temp_video.mp4"), "current video");
                string video = Path.Combine(oldJob, "temp_video.mp4"), audio = Path.Combine(oldJob, "audio.wav");
                File.WriteAllText(video, "video");
                File.WriteAllText(audio, "audio");
                RenderRecovery.Save(oldJob, video, audio, Path.Combine(oldRoot, "renders", "take.mp4"), 0.125, false);
                RenderRecovery.MarkComplete(oldJob);

                LegacyDataMigration.Move(oldRoot, newRoot, _ => { });
                LegacyDataMigration.Move(oldRoot, newRoot, _ => { });
                SpectreReplay.Main.LegacyPaths = new SpectreReplay.LegacyDataPaths(oldRoot, newRoot);
                bool passed = File.Exists(Path.Combine(oldRoot, "SpectreReplay.Loader.Melon.dll"))
                    && !File.Exists(Path.Combine(newRoot, "SpectreReplay.Loader.Melon.dll"))
                    && File.ReadAllText(Path.Combine(newRoot, "Configs.json")) == "current"
                    && File.ReadAllText(Path.Combine(oldRoot, "Configs.json")) == "old"
                    && !File.Exists(Path.Combine(oldRoot, "take.srm")) && File.ReadAllText(Path.Combine(newRoot, "take.srm")) == "take"
                    && !Directory.Exists(oldJob);
                Check(passed, "LDR19 repeated migration preserves loader binaries and both copies of conflicting files", ref failures);
                Check(File.Exists(Path.Combine(oldConflict, "audio.wav")) && !File.Exists(Path.Combine(newConflict, "audio.wav"))
                    && File.ReadAllText(Path.Combine(newConflict, "temp_video.mp4")) == "current video",
                    "LDR20 conflicting render workspaces are never merged", ref failures);

                string marker = Path.Combine(newJob, RenderRecovery.Marker);
                string original = File.ReadAllText(marker);
                var loaded = RenderRecovery.Load(marker);
                Check(loaded.Video == Path.Combine(newJob, "temp_video.mp4") && loaded.Audio == Path.Combine(newJob, "audio.wav")
                    && loaded.Output == Path.Combine(newRoot, "renders", "take.mp4") && loaded.AudioOffset == 0.125
                    && File.ReadAllText(marker) == original,
                    "LDR21 recovery resolves the moved tracks and output without rewriting the marker", ref failures);

                Directory.CreateDirectory(oldJob);
                File.WriteAllText(audio, "different audio");
                bool rejected = false;
                try { RenderRecovery.Load(marker); } catch (InvalidDataException) { rejected = true; }
                Check(rejected, "LDR22 recovery refuses a track present in both locations", ref failures);
            }
            catch (Exception ex) { Check(false, "LDR19-22 legacy migration behavior: " + ex.Message, ref failures); }
            finally
            {
                SpectreReplay.Main.LegacyPaths = previous;
                temp.Delete(true);
            }
            return failures;
        }

        private const string MelonFixture = """
using System;
using System.Collections.Generic;
using System.IO;
using MelonLoader;
using SpectreReplay.Loader.Melon;
namespace UnityEngine { public static class Time { public static float realtimeSinceStartup = 10f; } }
namespace UnityEngine.SceneManagement
{
    public static class SceneManager { public static Scene GetActiveScene() => new Scene(); }
    public struct Scene { public bool isLoaded => true; }
}
namespace MelonLoader
{
    public abstract class MelonMod
    {
        public abstract void OnInitializeMelon();
        public abstract void OnSceneWasInitialized(int buildIndex, string sceneName);
        public abstract void OnUpdate();
        public abstract void OnDeinitializeMelon();
    }
    public static class MelonLogger
    {
        public static int Errors;
        public static void Error(string text) { Errors++; }
        public static void Warning(string text) { }
    }
    public static class MelonPreferences
    {
        public static readonly MelonPreferences_Category Category = new();
        public static MelonPreferences_Category CreateCategory(string id, string display) => Category;
        public static void Save() { }
    }
    public sealed class MelonPreferences_Entry<T> { public T Value; }
    public sealed class MelonPreferences_Category
    {
        private readonly Dictionary<string, object> entries = new();
        public MelonPreferences_Entry<T> GetEntry<T>(string id) => entries.TryGetValue(id, out var value) ? (MelonPreferences_Entry<T>)value : null;
        public MelonPreferences_Entry<T> CreateEntry<T>(string id, T value, string display)
        {
            if (entries.ContainsKey(id)) throw new InvalidOperationException("duplicate entry");
            var entry = new MelonPreferences_Entry<T> { Value = value };
            entries.Add(id, entry);
            return entry;
        }
    }
}
namespace SpectreReplay.Loader.Melon
{
    internal sealed class MelonHost { internal MelonHost(string directory) { } }
    internal static class Main
    {
        internal static bool IsEnabled, CleanupPending, FailDisable;
        internal static int CleanupRetries, DisableAttempts;
        internal static int Starts, Stops;
        internal static bool Initialize(MelonHost host) { Starts++; return true; }
        internal static bool SetEnabled(bool value)
        {
            if (!value) DisableAttempts++;
            if (!value && FailDisable) { CleanupPending = true; return false; }
            IsEnabled = value;
            return true;
        }
        internal static bool RetryPendingCleanup()
        {
            CleanupRetries++;
            if (FailDisable) return false;
            IsEnabled = CleanupPending = false;
            return true;
        }
        internal static bool ShutdownForMelonUnload() { Stops++; IsEnabled = false; return true; }
    }
    __ENTRY__
}
public static class RenderRepairFixture_MelonEntry
{
    public static string[] Run()
    {
        var first = new SpectreReplayMelon();
        first.OnInitializeMelon();
        first.OnUpdate();
        bool waited = !Main.IsEnabled;
        first.OnSceneWasInitialized(0, "scnGame");
        var original = MelonPreferences.Category.GetEntry<bool>("Enabled");
        bool started = Main.IsEnabled && original.Value;
        original.Value = false;
        first.OnUpdate();
        first.OnDeinitializeMelon();
        var second = new SpectreReplayMelon();
        second.OnInitializeMelon();
        second.OnUpdate();
        bool reused = started && Main.Starts == 2 && Main.Stops == 1 && MelonLogger.Errors == 0
            && ReferenceEquals(original, MelonPreferences.Category.GetEntry<bool>("Enabled"))
            && !original.Value && !Main.IsEnabled;
        original.Value = true;
        second.OnUpdate();
        bool resumed = Main.IsEnabled;
        second.OnDeinitializeMelon();
        second.OnInitializeMelon();
        second.OnUpdate();
        bool registered = waited && resumed && Main.IsEnabled && Main.Starts == 3 && Main.Stops == 2;
        int previousDisableAttempts = Main.DisableAttempts;
        Main.FailDisable = true;
        original.Value = false;
        second.OnUpdate();
        second.OnUpdate();
        bool pending = !original.Value && Main.CleanupPending
            && Main.DisableAttempts == previousDisableAttempts + 1 && Main.CleanupRetries == 0;
        UnityEngine.Time.realtimeSinceStartup = 15f;
        second.OnUpdate();
        pending &= Main.CleanupPending && Main.DisableAttempts == previousDisableAttempts + 1 && Main.CleanupRetries == 1;
        Main.FailDisable = false;
        second.OnUpdate();
        UnityEngine.Time.realtimeSinceStartup = 19f;
        second.OnUpdate();
        pending &= Main.CleanupRetries == 1 && Main.CleanupPending
            && Main.DisableAttempts == previousDisableAttempts + 1;
        UnityEngine.Time.realtimeSinceStartup = 20f;
        second.OnUpdate();
        pending &= Main.CleanupRetries == 2 && !Main.CleanupPending;
        return new[] {
            (reused ? "✓ " : "✗ ") + "LDR23 Melon re-registration reuses the disabled preference without duplicate creation",
            (registered ? "✓ " : "✗ ")
                + "LDR24 initial enable waits for the scene, re-registration resumes in an already loaded scene",
            (pending && Main.CleanupRetries == 2 && !Main.CleanupPending && !Main.IsEnabled && !original.Value ? "✓ " : "✗ ")
                + "LDR29 a partial disable retries on a timer and keeps the user's disabled preference"
        };
    }
}
""";
    }
}
