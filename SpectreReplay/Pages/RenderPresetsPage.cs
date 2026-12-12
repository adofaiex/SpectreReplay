using System;
using System.IO;
using Newtonsoft.Json.Linq;
using SpectreReplay.Features.VideoRender;
using SpectreReplay.Ui;
using UnityEngine;

namespace SpectreReplay.Pages;

internal static partial class Pages
{
    private static RenderPresets _renderPresets;
    private static string _renderPresetsPath, _renderPresetName = "", _renderPresetError = "";
    private static string[] _renderPresetNames = Array.Empty<string>();
    private static int _renderPresetSelected;
    private static JObject _renderPresetPreview, _renderPresetOverwrite;
    private static bool _renderPresetDelete;

    private static void PresetAction(Action action)
    {
        try { action(); _renderPresetError = ""; }
        catch (Exception ex) { _renderPresetError = Loc.F("render.presets.error", ex.Message); }
    }

    private static void ReloadRenderPresets()
    {
        _renderPresets.Reload();
        _renderPresetNames = _renderPresets.Names;
        _renderPresetSelected = Math.Max(0, Math.Min(_renderPresetSelected, _renderPresetNames.Length - 1));
        SelectRenderPreset();
    }

    private static void SelectRenderPreset()
    {
        _renderPresetDelete = false;
        _renderPresetOverwrite = null;
        _renderPresetPreview = _renderPresetNames.Length == 0 ? null : _renderPresets.Get(_renderPresetNames[_renderPresetSelected]);
    }

    private static void DrawRenderPresets()
    {
        string path = Path.Combine(Main.Loader.Path, "RenderPresets.json");
        if (_renderPresets == null || _renderPresetsPath != path)
        {
            _renderPresetsPath = path;
            _renderPresets = new RenderPresets(path);
            _renderPresetNames = Array.Empty<string>();
            _renderPresetPreview = _renderPresetOverwrite = null;
            PresetAction(ReloadRenderPresets);
        }
        Gui.Section("render.presets.title", Gui.Accent, () => {
            OnGui.Note("render.presets.note");
            OnGui.Button("render.presets.reload", () => PresetAction(ReloadRenderPresets), false);
            if (_renderPresetNames.Length > 0)
            {
                OnGui.RowDropdown("render.presets.select", _renderPresetNames, _renderPresetSelected,
                    i => { _renderPresetSelected = i; PresetAction(SelectRenderPreset); });
                if (_renderPresetPreview != null)
                {
                    string[] changed = RenderPresets.Differences(_renderPresetPreview);
                    GUILayout.Label(Loc.F("render.presets.changes", changed.Length), Gui.NoteStyle);
                    JObject current = RenderPresets.Capture(validate: false);
                    foreach (string key in changed)
                        GUILayout.Label(Loc.T(key) + ": " + current[key] + " → " + _renderPresetPreview[key], Gui.NoteStyle);
                    OnGui.Button("render.presets.apply", () => PresetAction(() => {
                        RenderPresets.Apply(_renderPresetPreview);
                        Commit();
                    }), true, changed.Length > 0);
                }
                OnGui.Button(_renderPresetDelete ? "render.presets.delete.confirm" : "render.presets.delete", () => {
                    if (!_renderPresetDelete) { _renderPresetDelete = true; return; }
                    PresetAction(() => { _renderPresets.Delete(_renderPresetNames[_renderPresetSelected]); ReloadRenderPresets(); });
                }, false);
            }
            OnGui.RowTextField("render.presets.name", _renderPresetName, value => {
                _renderPresetName = value;
                _renderPresetOverwrite = null;
            });
            OnGui.Button(_renderPresetOverwrite == null ? "render.presets.save" : "render.presets.overwrite", () => PresetAction(() => {
                if (_renderPresets.Contains(_renderPresetName) && _renderPresetOverwrite == null)
                {
                    _renderPresetOverwrite = RenderPresets.Capture();
                    return;
                }
                _renderPresets.Save(_renderPresetName, _renderPresetOverwrite ?? RenderPresets.Capture(), _renderPresetOverwrite != null);
                ReloadRenderPresets();
            }), true);
            if (_renderPresetError.Length > 0) GUILayout.Label(_renderPresetError, Gui.NoteStyle);
        });
    }
}
