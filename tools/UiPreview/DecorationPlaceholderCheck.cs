using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

// Execute the product patch and the game's real placeholder-hiding method.
// Renderer state and reset calls are simulated; this does not run Unity or Harmony.
internal static class DecorationPlaceholderCheck
{
    internal static int Run()
    {
        Console.WriteLine("  ── Playback decoration placeholders ──");
        try
        {
            string gameSource = Path.Combine(SrcUtil.GameLibsRoot(), "source", "Assembly-CSharp",
                "scrDecorationManager.cs");
            var method = CSharpSyntaxTree.ParseText(File.ReadAllText(gameSource)).GetRoot()
                .DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == "ShowEmptyDecorations");
            return RenderRepairCheck.RunFixtureWithReferences("DecorationPlaceholders",
                new[] { typeof(Newtonsoft.Json.Linq.JObject).Assembly.Location },
                SrcUtil.Source(Driver.ProjectDir, "Patch/Shared/SpectrePatch.cs"),
                SrcUtil.Source(Driver.ProjectDir, "Patch/Shared/FeatureKeys.cs"),
                SrcUtil.Source(Driver.ProjectDir, "Features/Compat/Patches/Patch_DecorationPlaceholders.cs"),
                "using ADOFAI; public class scrDecorationManager { "
                    + "public static scrDecorationManager instance; "
                    + "public readonly System.Collections.Generic.List<scrDecoration> allDecorations = new(); "
                    + "public Sprite defaultSprite; " + method + " }",
                ToggleSource(), Fixture);
        }
        catch (Exception ex)
        {
            Console.WriteLine("    ✗ DecorationPlaceholders fixture failed: " + ex.Message);
            return 1;
        }
    }

    // Compile the real setting, registration, UI callback, commit path and JSON mapping.
    // Only rendering, file writes and Harmony mounting are simulated.
    private static string ToggleSource()
    {
        const string setting = "FixEditorDecorationPlaceholders";
        Microsoft.CodeAnalysis.SyntaxNode Root(string path)
            => CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir, path)).GetRoot();
        var settings = Root("State/Settings.cs");
        var field = settings.DescendantNodes().OfType<FieldDeclarationSyntax>()
            .Single(f => f.Declaration.Variables.Any(v => v.Identifier.ValueText == setting));
        var saveCurrent = settings.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "CommitSafe");
        var pending = settings.DescendantNodes().OfType<FieldDeclarationSyntax>()
            .Single(f => f.Declaration.Variables.Any(v => v.Identifier.ValueText == "ConfigSavePending"));
        var config = Root("State/ConfigManager.cs");
        var property = config.DescendantNodes().OfType<PropertyDeclarationSyntax>()
            .Single(p => p.Identifier.ValueText == setting);
        var save = config.DescendantNodes().OfType<AssignmentExpressionSyntax>()
            .Single(a => a.Left.ToString() == setting);
        var load = config.DescendantNodes().OfType<ExpressionStatementSyntax>()
            .Single(s => s.Expression is AssignmentExpressionSyntax a
                && a.Left.ToString() == "Settings." + setting);
        var register = Root("Main.cs").DescendantNodes().OfType<ExpressionStatementSyntax>()
            .Single(s => s.Expression is InvocationExpressionSyntax i
                && i.Expression.ToString() == "SpectrePatchHub.SetFeatureToggle"
                && i.ArgumentList.Arguments[0].ToString() == "FeatureKeys.DecorationPlaceholders");
        var section = Root("Pages/AboutPage.cs").DescendantNodes().OfType<ExpressionStatementSyntax>()
            .Single(s => s.Expression is InvocationExpressionSyntax i
                && i.Expression.ToString() == "Gui.Section"
                && i.ArgumentList.Arguments[0].ToString() == "\"compat.title\"");
        var pages = Root("Pages/Pages.cs");
        var commit = pages.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "Commit");
        var saveNow = pages.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "SaveNow");
        return $$"""
using System;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEngine;
namespace SpectreReplay
{
    public static class Settings
    {
        {{field}}
        {{pending}}
        {{saveCurrent}}
        public static bool ReplayOn, EffectRemoverOn;
        public static void check(string path) { }
    }
    internal static class ToggleRegistration { internal static void Register() { {{register}} } }
    public sealed class LoaderStub { public string Path = "fixture"; }
    public static class Main { public static LoaderStub Loader = new(); }
    public static class ConfigManager
    {
        private sealed class SetsData { {{property}} }
        public static JObject Saved = new();
        public static bool SaveConfigs(string path) { Saved = JObject.FromObject(new SetsData { {{save}} }); return true; }
        public static void Load(JObject sets) { {{load}} }
    }
}
namespace SpectreReplay.Pages
{
    internal static class Pages
    {
        private static bool _pendingCommit;
        private static void SaveSoundChanges() { }
        internal static void DrawCompat() { {{section}} }
        {{commit}}
        {{saveNow}}
    }
}
""";
    }

    private const string Fixture = """
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using SpectreReplay;
using SpectreReplay.Features.Compat;
using SpectreReplay.PatchShared;

namespace ADOFAI { public enum LevelEventType { AddDecoration, AddText } }
public enum DecorationType { Image, Text, Particle }
public sealed class Sprite { }
public sealed class SpriteRenderer { public Sprite sprite; }
public sealed class LevelEvent { public ADOFAI.LevelEventType eventType; }
public class scrDecoration
{
    public LevelEvent sourceLevelEvent = new() { eventType = ADOFAI.LevelEventType.AddDecoration };
    public DecorationType decType = DecorationType.Image;
}
public sealed class scrVisualDecoration : scrDecoration
{
    public readonly SpriteRenderer spriteRenderer = new();
}
public class scnGame { public bool Play(int seqID = 0, bool remakeFloors = true) => true; }
public static class ADOBase { public static bool isLevelEditor, isScnGame; }
namespace UnityEngine
{
    public static class Input { public static bool GetMouseButton(int button) => false; }
    public static class Debug { public static void LogWarning(string message) => throw new Exception(message); }
}
namespace SpectreReplay
{
    internal static class SpectrePatchHub
    {
        internal static Func<bool> Predicate;
        internal static bool Mounted;
        internal static void SetFeatureToggle(string key, Func<bool> value)
        {
            if (key != FeatureKeys.DecorationPlaceholders) throw new Exception("Wrong feature key");
            Predicate = value;
        }
        internal static void Refresh() => Mounted = Predicate();
    }
}
namespace SpectreReplay.Pages
{
    internal static class Gui
    {
        internal static int Accent;
        internal static void Section(string key, int color, Action content) => content();
    }
    internal static class OnGui
    {
        internal static Action<bool> Changed;
        internal static void Row(string key, bool value, Action<bool> change) => Changed = change;
        internal static void Note(string key) { }
    }
}

public static class RenderRepairFixture_DecorationPlaceholders
{
    private static void Check(List<string> results, bool ok, string label)
        => results.Add((ok ? "✓ " : "✗ ") + label);

    public static string[] Run()
    {
        var results = new List<string>();
        var tree = new Sprite();
        var real = new Sprite();
        var error = new Sprite();
        var manager = new scrDecorationManager { defaultSprite = tree };
        scrDecorationManager.instance = manager;
        var empty = new scrVisualDecoration();
        var image = new scrVisualDecoration();
        var missing = new scrVisualDecoration();
        var text = new scrDecoration { decType = DecorationType.Text };
        manager.allDecorations.AddRange(new scrDecoration[] { empty, image, missing, text });

        void ResetDecorations()
        {
            empty.spriteRenderer.sprite = tree;
            image.spriteRenderer.sprite = real;
            missing.spriteRenderer.sprite = error;
        }

        ADOBase.isLevelEditor = true;
        ResetDecorations();
        Patch_DecorationPlaceholders.Postfix(true);
        Check(results, empty.spriteRenderer.sprite == null,
            "DPH01 first successful editor Play hides the default tree");

        // Death restart resets once in ResetScene, then again in Play/FinishCustomLevelLoading.
        // Hide only after both resets; hiding at the first reset would be overwritten.
        ResetDecorations();
        ResetDecorations();
        Patch_DecorationPlaceholders.Postfix(true);
        Check(results, empty.spriteRenderer.sprite == null,
            "DPH02 death restart hides the placeholder after the final reset");
        Check(results, image.spriteRenderer.sprite == real && missing.spriteRenderer.sprite == error,
            "DPH03 real images and the missing-image error sprite are unchanged");

        // Rejected playback must leave the rebuilt editing placeholder visible.
        ResetDecorations();
        Patch_DecorationPlaceholders.Postfix(false);
        Check(results, empty.spriteRenderer.sprite == tree,
            "DPH04 rejected editor Play does not hide editing placeholders");

        ADOBase.isLevelEditor = false;
        ResetDecorations();
        Patch_DecorationPlaceholders.Postfix(true);
        Check(results, empty.spriteRenderer.sprite == tree,
            "DPH05 Play outside editor and scnGame leaves decorations unchanged");

        var patch = typeof(Patch_DecorationPlaceholders).GetMethod("Postfix",
            BindingFlags.NonPublic | BindingFlags.Static);
        var attributes = patch.GetCustomAttributes<SpectrePatchAttribute>();
        var target = typeof(scnGame).GetMethod("Play");
        Check(results, attributes.Count() == 1 && attributes.Single().ClassType == typeof(scnGame)
            && attributes.Single().MethodName == "Play" && attributes.Single().PatchType == PatchType.Postfix
            && attributes.Single().Feature == FeatureKeys.DecorationPlaceholders && target.ReturnType == typeof(bool),
            "DPH06 feature-gated scnGame.Play postfix targets the final playback entry");

        Check(results, Settings.FixEditorDecorationPlaceholders,
            "DPH07 the compatibility fix defaults to enabled");
        ToggleRegistration.Register();
        Settings.ReplayOn = Settings.EffectRemoverOn = false;
        SpectrePatchHub.Refresh();
        Check(results, SpectrePatchHub.Mounted,
            "DPH08 the real feature predicate is independent of replay and effect removal");

        ADOBase.isLevelEditor = true;
        SpectreReplay.Pages.Pages.DrawCompat();
        SpectreReplay.Pages.OnGui.Changed(false);
        ResetDecorations();
        if (SpectrePatchHub.Mounted) Patch_DecorationPlaceholders.Postfix(true);
        Check(results, !Settings.FixEditorDecorationPlaceholders && !SpectrePatchHub.Mounted
            && empty.spriteRenderer.sprite == tree
            && ConfigManager.Saved.Value<bool?>("FixEditorDecorationPlaceholders") == false,
            "DPH09 the real UI callback saves off and refreshes mounting before the next restart");

        SpectreReplay.Pages.Pages.DrawCompat();
        SpectreReplay.Pages.OnGui.Changed(true);
        ResetDecorations();
        if (SpectrePatchHub.Mounted) Patch_DecorationPlaceholders.Postfix(true);
        Check(results, Settings.FixEditorDecorationPlaceholders && SpectrePatchHub.Mounted
            && empty.spriteRenderer.sprite == null
            && ConfigManager.Saved.Value<bool?>("FixEditorDecorationPlaceholders") == true,
            "DPH10 turning the switch back on saves and restores the next-play fix");

        bool roundTrip = true;
        foreach (bool value in new[] { false, true })
        {
            Settings.FixEditorDecorationPlaceholders = value;
            ConfigManager.SaveConfigs("fixture");
            var saved = JObject.Parse(ConfigManager.Saved.ToString());
            Settings.FixEditorDecorationPlaceholders = !value;
            ConfigManager.Load(saved);
            roundTrip &= Settings.FixEditorDecorationPlaceholders == value;
        }
        Check(results, roundTrip, "DPH11 the real config mapping round-trips both switch values");

        bool missingKey = true;
        foreach (bool current in new[] { true, false })
        {
            Settings.FixEditorDecorationPlaceholders = current;
            ConfigManager.Load(JObject.Parse("{}"));
            missingKey &= Settings.FixEditorDecorationPlaceholders == current;
        }
        Check(results, missingKey, "DPH12 old config files without the key preserve the current default");
        ADOBase.isLevelEditor = false;
        ADOBase.isScnGame = true;
        Settings.FixEditorDecorationPlaceholders = true;
        SpectrePatchHub.Refresh();
        ResetDecorations();
        if (SpectrePatchHub.Mounted) Patch_DecorationPlaceholders.Postfix(true);
        Check(results, empty.spriteRenderer.sprite == null
            && image.spriteRenderer.sprite == real && missing.spriteRenderer.sprite == error,
            "DPH13 standalone scnGame first Play hides only default trees");

        // Native ResetCustomLevel calls ResetScene before Play; unlike the editor,
        // non-editor FinishCustomLevelLoading does not reset decorations again.
        ResetDecorations();
        if (SpectrePatchHub.Mounted) Patch_DecorationPlaceholders.Postfix(true);
        Check(results, empty.spriteRenderer.sprite == null
            && image.spriteRenderer.sprite == real && missing.spriteRenderer.sprite == error,
            "DPH14 standalone death restart hides only the rebuilt default trees");

        ResetDecorations();
        if (SpectrePatchHub.Mounted) Patch_DecorationPlaceholders.Postfix(false);
        Check(results, empty.spriteRenderer.sprite == tree,
            "DPH15 rejected standalone Play leaves decorations unchanged");

        SpectreReplay.Pages.Pages.DrawCompat();
        SpectreReplay.Pages.OnGui.Changed(false);
        ResetDecorations();
        if (SpectrePatchHub.Mounted) Patch_DecorationPlaceholders.Postfix(true);
        Check(results, !SpectrePatchHub.Mounted && empty.spriteRenderer.sprite == tree
            && ConfigManager.Saved.Value<bool>("FixEditorDecorationPlaceholders") == false,
            "DPH16 the same saved switch disables standalone restart hiding");

        return results.ToArray();
    }
}
""";
}
