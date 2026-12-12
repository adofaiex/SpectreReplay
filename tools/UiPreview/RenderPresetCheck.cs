using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Newtonsoft.Json.Linq;
using SpectreReplay;
using SpectreReplay.Features.VideoRender;

namespace UiPreview;

internal static class RenderPresetCheck
{
    internal static int Run()
    {
        int failures = 0;
        void Check(bool ok, string label) { Console.WriteLine("    " + (ok ? "✓ " : "✗ ") + label); if (!ok) failures++; }
        bool Reject(Action action) { try { action(); return false; } catch { return true; } }
        var fields = typeof(Settings).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var saved = fields.ToDictionary(f => f, f => f.GetValue(null));
        string root = Path.Combine(Path.GetTempPath(), "SR_Presets_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Settings.RenderWidth = 1920; Settings.RenderHeight = 1080; Settings.RenderFps = 60;
            Settings.RenderSimulationFps = 120; Settings.RenderFixedSeed = true; Settings.RenderSeed = -42;
            Settings.RenderCaptureMode = 1; Settings.RenderGainDb = -6; Settings.RenderOutputProfile = 1;
            Settings.RenderOverlayExcludeTypes = new List<string> { "fixture.Overlay" };
            Settings.RenderOutputDir = "do-not-change";
            JObject snapshot = RenderPresets.Capture();
            string path = Path.Combine(root, "RenderPresets.json");
            var library = new RenderPresets(path);
            library.Save("../not-a-path", snapshot, false);
            var reloaded = new RenderPresets(path); reloaded.Reload();
            Check(reloaded.Names.SequenceEqual(new[] { "../not-a-path" }) && Directory.GetFiles(root).Length == 1
                && JToken.DeepEquals(snapshot, reloaded.Get("../not-a-path")),
                "RP01 full whitelist round-trips; path-like names remain data in a single fixed file");
            snapshot["render.audio.gain"] = 12;
            JObject copy = reloaded.Get("../not-a-path"); copy["render.audio.gain"] = 8;
            Check((int)reloaded.Get("../not-a-path")["render.audio.gain"] == -6,
                "RP02 capture, storage and returned preview do not share mutable JSON");
            Check(Reject(() => reloaded.Save("../not-a-path", snapshot, false))
                && Reject(() => reloaded.Save("bad\nname", snapshot, false)),
                "RP03 overwrite requires explicit confirmation and invalid names are rejected");
            var frozen = new RenderEncodingSettings();
            Settings.RenderGainDb = 0; Settings.RenderWidth = 640;
            var patch = reloaded.Get("../not-a-path");
            Check(RenderPresets.Differences(patch).OrderBy(x => x).SequenceEqual(new[] { "render.audio.gain", "render.width" }),
                "RP04 preview identifies exact changed fields before applying");
            RenderPresets.Apply(patch);
            Settings.RenderOverlayExcludeTypes.Add("new.Overlay");
            Check(Settings.RenderWidth == 1920 && Settings.RenderGainDb == -6 && Settings.RenderOutputDir == "do-not-change"
                && frozen.GainDb == -6 && frozen.Width == 1920 && frozen.OverlayExcludeTypes.Count == 1,
                "RP05 application changes future settings, not output paths or existing frozen jobs");
            RenderPresets.Apply(new JObject { ["render.audio.gain"] = 2 });
            Check(Settings.RenderWidth == 1920 && Settings.RenderGainDb == 2,
                "RP06 missing fields retain current values for incremental compatibility");
            Check(Reject(() => RenderPresets.Apply(new JObject { ["render.audio.gain"] = 7, ["render.width"] = 1 }))
                && Settings.RenderGainDb == 2
                && Reject(() => RenderPresets.Apply(new JObject { ["RenderOutputDir"] = "injected" }))
                && Reject(() => RenderPresets.Apply(new JObject { ["render.tail"] = double.NaN }))
                && Reject(() => RenderPresets.Apply(new JObject { ["render.simulation.fps"] = 1 })),
                "RP07 validation is all-or-nothing and rejects paths, non-finite and out-of-domain values");
            reloaded.Save("../not-a-path", snapshot, true);
            reloaded.Reload();
            Check((int)reloaded.Get("../not-a-path")["render.audio.gain"] == 12,
                "RP08 explicit overwrite durably replaces the selected preset");
            RenderPresets.Apply(snapshot);
            Settings.RenderOverlayExcludeTypes = new List<string> { new string('x', 257) };
            JObject invalidCurrent = RenderPresets.Capture(validate: false);
            string[] differences = null;
            Check(!Reject(() => differences = RenderPresets.Differences(snapshot))
                && differences.SequenceEqual(new[] { "render.overlay_exclude" })
                && ((string)invalidCurrent["render.overlay_exclude"][0]).Length == 257,
                "RP12 invalid current overlay remains readable for a valid saved preset difference preview");
            string beforeInvalidSave = File.ReadAllText(path);
            invalidCurrent["render.audio.gain"] = 5;
            Check(Reject(() => RenderPresets.Capture())
                && Reject(() => reloaded.Save("invalid", invalidCurrent, false))
                && Reject(() => RenderPresets.Apply(invalidCurrent))
                && Settings.RenderGainDb == 12 && Settings.RenderOverlayExcludeTypes[0].Length == 257
                && !reloaded.Contains("invalid") && File.ReadAllText(path) == beforeInvalidSave,
                "RP13 preview bypass does not weaken default capture, durable save or all-or-nothing apply validation");
            RenderPresets.Apply(snapshot);
            Settings.RenderOverlayExcludeTypes = new List<string> { new string('x', 256) };
            Check(!Reject(() => RenderPresets.Apply(RenderPresets.Capture()))
                && Settings.RenderOverlayExcludeTypes[0].Length == 256,
                "RP14 overlay type names at the production 256-character boundary remain valid");
            RenderPresets.Apply(snapshot);
            File.WriteAllText(path, "{\"Version\":99,\"Presets\":[]}");
            Check(Reject(reloaded.Reload) && reloaded.Names.Length == 1
                && Reject(() => reloaded.Save("new", snapshot, false)) && File.ReadAllText(path).Contains("99"),
                "RP09 unknown/corrupt files preserve usable memory and cannot be overwritten after reload failure");
            File.WriteAllText(path, "{\"Version\":1,\"Presets\":[],\"Version\":1}");
            Check(Reject(reloaded.Reload), "RP10 duplicate JSON properties are rejected");
            File.Delete(path); reloaded.Reload();
            reloaded.Save("one", snapshot, false); reloaded.Delete("one"); reloaded.Reload();
            Check(reloaded.Names.Length == 0, "RP11 deletion persists through a fresh reload");
        }
        finally
        {
            foreach (var item in saved) item.Key.SetValue(null, item.Value);
            Directory.Delete(root, true);
        }
        failures += RunPageFixture();
        return failures;
    }

    private static int RunPageFixture()
    {
        string presets = File.ReadAllText(Path.Combine(Driver.ProjectDir, "Features/VideoRender/Pipeline/RenderPresets.cs"));
        string page = File.ReadAllText(Path.Combine(Driver.ProjectDir, "Pages/RenderPresetsPage.cs"));
        string atomic = File.ReadAllText(Path.Combine(Driver.ProjectDir, "State/AtomicFile.cs"));
        // Only the host's settings storage and GUI are seams; compile both complete production classes.
        string settings = string.Join("\n", CSharpSyntaxTree.ParseText(presets).GetRoot().DescendantNodes()
            .OfType<MemberAccessExpressionSyntax>().Where(m => m.Expression.ToString() == "Settings")
            .Select(m => m.Name.Identifier.ValueText).Distinct().Select(name => {
                Type type = typeof(Settings).GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FieldType;
                string alias = type == typeof(int) ? "int" : type == typeof(bool) ? "bool"
                    : type == typeof(float) ? "float" : type == typeof(List<string>) ? "System.Collections.Generic.List<string>"
                    : throw new InvalidOperationException("Unsupported preset setting seam: " + name);
                return "public static " + alias + " " + name + ";";
            }));
        return RenderRepairCheck.RunFixtureWithReferences("PresetPreview", new[] { typeof(JObject).Assembly.Location },
            presets, page, atomic, "namespace SpectreReplay { internal static class Settings { " + settings + " } }", PageFixture);
    }

    private const string PageFixture = """
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using SpectreReplay.Features.VideoRender;
namespace SpectreReplay
{
    internal static class Main
    {
        internal sealed class LoaderStub { internal string Path; }
        internal static readonly LoaderStub Loader = new LoaderStub();
    }
}
namespace UnityEngine
{
    internal static class GUILayout
    {
        internal static readonly List<string> Labels = new List<string>();
        internal static void Label(string text, object style) => Labels.Add(text);
    }
}
namespace SpectreReplay.Ui
{
    internal static class Gui
    {
        internal static object Accent, NoteStyle;
        internal static void Section(string key, object color, Action draw) => draw();
    }
    internal static class Loc
    {
        internal static string T(string key) => key;
        internal static string F(string key, object value) => key + ": " + value;
    }
    internal static class OnGui
    {
        internal static string Click = "";
        internal static bool ApplyEnabled;
        internal static void Note(string key) { }
        internal static void RowDropdown(string key, string[] names, int selected, Action<int> change) { }
        internal static void RowTextField(string key, string value, Action<string> change) { }
        internal static void Button(string key, Action action, bool accent, bool enabled = true)
        {
            if (key == "render.presets.apply") ApplyEnabled = enabled;
            if (key == Click && enabled) action();
        }
    }
}
namespace SpectreReplay.Pages
{
    internal static partial class Pages
    {
        private static int commits;
        private static void Commit() => commits++;
        internal static string[] RunPresetPreviewFixture()
        {
            var results = new List<string>();
            void Check(bool ok, string label) => results.Add((ok ? "✓ " : "✗ ") + label);
            string root = Path.Combine(Path.GetTempPath(), "SR_PresetPage_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Main.Loader.Path = root;
                Settings.RenderWidth = 1920; Settings.RenderHeight = 1080; Settings.RenderFps = 60;
                Settings.RenderOverlayExcludeTypes = new List<string> { "saved.Overlay" };
                JObject saved = RenderPresets.Capture();
                string path = Path.Combine(root, "RenderPresets.json");
                new RenderPresets(path).Save("saved", saved, false);
                string original = File.ReadAllText(path);
                bool DrawPage()
                {
                    try { DrawRenderPresets(); return true; }
                    catch { return false; }
                }
                Settings.RenderOverlayExcludeTypes = new List<string> { new string('x', 257) };
                bool previewDraw = DrawPage();
                Check(previewDraw && _renderPresetError == "" && Ui.OnGui.ApplyEnabled
                    && UnityEngine.GUILayout.Labels.Any(text => text.StartsWith("render.overlay_exclude:", StringComparison.Ordinal)
                        && text.Contains(new string('x', 257), StringComparison.Ordinal) && text.Contains("saved.Overlay", StringComparison.Ordinal)),
                    "RP15 real preset page displays a valid saved overlay against an invalid current 257-character value");
                _renderPresetName = "invalid";
                Ui.OnGui.Click = "render.presets.save";
                bool saveDraw = DrawPage();
                Check(saveDraw && _renderPresetError.StartsWith("render.presets.error:", StringComparison.Ordinal)
                    && !_renderPresets.Contains("invalid") && File.ReadAllText(path) == original,
                    "RP16 real page save catches strict capture failure without corrupting the preset library");
                Ui.OnGui.Click = "render.presets.apply";
                bool applyDraw = DrawPage();
                Check(applyDraw && _renderPresetError == "" && commits == 1
                    && Settings.RenderOverlayExcludeTypes.SequenceEqual(new[] { "saved.Overlay" })
                    && JToken.DeepEquals(saved, RenderPresets.Capture()) && File.ReadAllText(path) == original,
                    "RP17 real page Apply repairs invalid current overlay settings using the valid saved preset");
            }
            finally { Directory.Delete(root, true); }
            return results.ToArray();
        }
    }
}
public static class RenderRepairFixture_PresetPreview
{
    public static string[] Run() => SpectreReplay.Pages.Pages.RunPresetPreviewFixture();
}
""";
}
