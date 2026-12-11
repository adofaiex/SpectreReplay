using SpectreReplay.Ui;
using UnityEngine;

namespace SpectreReplay.Pages;

internal static partial class Pages
{
    private static AppearanceColor _editedColor = AppearanceColor.Accent;
    private static readonly string[] ColorLabels = { "appearance.backdrop", "appearance.panel", "appearance.row",
        "appearance.text", "appearance.description", "appearance.accent", "appearance.selection", "appearance.button", "appearance.input" };

    internal static void DrawAppearance()
    {
        Gui.Section("appearance.layout", Gui.SettingsAccent, () =>
        {
            OnGui.Row("appearance.windowed", AppearanceSettings.Windowed,
                value => { AppearanceSettings.Windowed = value; Commit(); });
            OnGui.Row("appearance.sidebargroups", AppearanceSettings.SidebarGroups,
                value => { AppearanceSettings.SidebarGroups = value; Commit(); });
            OnGui.RowSlider("appearance.width", AppearanceSettings.WidthPercent, AppearanceSettings.MinimumPercent, 100,
                n => Mathf.RoundToInt(n) + " %", n => { AppearanceSettings.WidthPercent = Mathf.RoundToInt(n); Commit(); },
                !AppearanceSettings.Windowed);
            OnGui.RowSlider("appearance.height", AppearanceSettings.HeightPercent, AppearanceSettings.MinimumPercent, 100,
                n => Mathf.RoundToInt(n) + " %", n => { AppearanceSettings.HeightPercent = Mathf.RoundToInt(n); Commit(); },
                !AppearanceSettings.Windowed);
            OnGui.Button("appearance.resetlayout", () =>
            {
                OnGui.CommitText();
                AppearanceSettings.WidthPercent = AppearanceSettings.HeightPercent = 100;
                Commit();
            }, false, !AppearanceSettings.Windowed);
        });
        Gui.Section("appearance.palette", Gui.SettingsAccent, DrawPalette);
        Gui.Section("appearance.language", Gui.SettingsAccent, DrawLanguage);
    }

    private static void DrawLanguage()
    {
        int current = Loc.SelectedLanguageIndex();
        OnGui.RowDropdown("appearance.language.select", Loc.LanguageOptionLabels(), current, i =>
        {
            string code = i > 0 && i < Loc.LanguageCodes.Length ? Loc.LanguageCodes[i] : "";
            Loc.OverrideLanguage = code;
            Settings.CurrLanguage = string.IsNullOrEmpty(code)
                ? LocalizationManager.GetLangCode(RDString.language)
                : "lang:" + code;
            Loc.RefreshLanguage();
            LocalizationManager.GetLanguages();
            Commit();
        });
        OnGui.Button("appearance.language.reset", () =>
        {
            Loc.OverrideLanguage = "";
            Settings.CurrLanguage = LocalizationManager.GetLangCode(RDString.language);
            Loc.RefreshLanguage();
            LocalizationManager.GetLanguages();
            Commit();
        }, false, current != 0);
    }

    private static void DrawPalette()
    {
        string[] labels = System.Array.ConvertAll(ColorLabels, Loc.T);
        OnGui.RowDropdown("appearance.element", labels, (int)_editedColor, i =>
        {
            OnGui.CommitText();
            _editedColor = (AppearanceColor)i;
        });
        var role = _editedColor;
        Rect sample = GUILayoutUtility.GetRect(1f, 20f, GUILayout.ExpandWidth(true));
        Gui.FillRounded(sample, Gui.Theme(role), Gui.ControlRadius);
        OnGui.RowTextField("appearance.hex", AppearanceSettings.Hex(AppearanceSettings.Get(role)), text =>
        {
            if (!AppearanceSettings.TryColor(text, out uint color)) { Status.Warn("appearance.invalid"); return; }
            AppearanceSettings.Set(role, color);
            Commit();
        });
        DrawChannel(role, "appearance.red", 24);
        DrawChannel(role, "appearance.green", 16);
        DrawChannel(role, "appearance.blue", 8);
        DrawChannel(role, "appearance.alpha", 0);
        OnGui.Button("appearance.resetpalette", () =>
        {
            OnGui.CommitText();
            AppearanceSettings.ResetPalette();
            Commit();
        }, false);
    }

    private static void DrawChannel(AppearanceColor role, string label, int shift)
    {
        int component = (byte)(AppearanceSettings.Get(role) >> shift);
        OnGui.RowSlider(label, component, 0, 255, n => Mathf.RoundToInt(n).ToString(), n =>
        {
            uint color = (AppearanceSettings.Get(role) & ~(255u << shift)) | ((uint)Mathf.RoundToInt(n) << shift);
            AppearanceSettings.Set(role, color);
            Commit();
        });
    }
}
