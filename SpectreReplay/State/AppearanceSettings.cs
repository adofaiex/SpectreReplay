using System;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SpectreReplay;

internal enum AppearanceColor { Backdrop, Panel, Row, Text, Description, Accent, Selection, Button, Input }

internal static class AppearanceSettings
{
    internal const int MinimumPercent = 60;
    internal static int WidthPercent = 100, HeightPercent = 100;
    internal static bool SidebarGroups = true;
    internal static bool Windowed;
    // 旧设置窗的玻璃底、正文底、卡片、文字、银白强调色及灰色控件，按 AppearanceColor 排列。
    private static readonly uint[] Defaults = { 0x1415198F, 0x090A0C85, 0x16171BFF,
        0xF2F5FAFF, 0xA3A8B8FF, 0xEDF2FAFF, 0x333640FF, 0x21242BFF, 0x22252DFF };
    private static readonly uint[][] LegacyPalettes = {
        new uint[] { 0x090F1356, 0x0F171D2E, 0x0E1C226C, 0xF4F6F6FF, 0xBFC7CDFF, 0x79E0CDFF, 0x2E6C65C4, 0x23373CA8, 0x363D458F },
        new uint[] { 0x090F1356, 0x0F171D2E, 0x0E1C226C, 0xF4F6F6FF, 0xBFC7CDFF, 0x8EB8E8FF, 0x315477C4, 0x26394FA8, 0x363D458F }
    };
    private static readonly uint[] Palette = (uint[])Defaults.Clone();
    internal static int Revision { get; private set; }
    internal static uint Get(AppearanceColor role) => Palette[(int)role];

    internal static void Set(AppearanceColor role, uint rgba)
    {
        if (Get(role) == rgba) return;
        Palette[(int)role] = rgba;
        Revision++;
    }

    internal static void ResetPalette()
    {
        Array.Copy(Defaults, Palette, Palette.Length);
        Revision++;
    }

    internal static string Hex(uint rgba) => "#" + rgba.ToString("X8", CultureInfo.InvariantCulture);

    internal static bool TryColor(string text, out uint rgba)
    {
        rgba = 0;
        string digits = text?.Trim();
        if (digits == null) return false;
        if (digits.StartsWith("#", StringComparison.Ordinal)) digits = digits.Substring(1);
        if (digits.Length == 6) digits += "FF";
        return digits.Length == 8 && uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out rgba);
    }

    internal static JObject Export()
    {
        var json = new JObject { ["PaletteVersion"] = 1, ["WidthPercent"] = WidthPercent, ["HeightPercent"] = HeightPercent, ["SidebarGroups"] = SidebarGroups };
        json["Windowed"] = Windowed;
        for (int i = 0; i < Palette.Length; i++) json[((AppearanceColor)i).ToString()] = Hex(Palette[i]);
        return json;
    }

    private static int ReadPercent(JObject section, string key, int current)
    {
        if (section[key] is not JToken token) return current;
        if (token.Type != JTokenType.Integer || !int.TryParse(token.ToString(), out int value)) throw new JsonException(key);
        return Math.Max(MinimumPercent, Math.Min(100, value));
    }

    internal static bool Read(JToken token, bool apply)
    {
        if (token == null) return false;
        if (token is not JObject section) throw new JsonException("Appearance");
        int width = ReadPercent(section, "WidthPercent", WidthPercent);
        int height = ReadPercent(section, "HeightPercent", HeightPercent);
        if (section["SidebarGroups"] is JToken layout && layout.Type != JTokenType.Boolean)
            throw new JsonException("Appearance.SidebarGroups");
        if (section["Windowed"] is JToken windowed && windowed.Type != JTokenType.Boolean)
            throw new JsonException("Appearance.Windowed");
        var colors = (uint[])Palette.Clone();
        bool completeLegacyPalette = section["PaletteVersion"] == null;
        for (int i = 0; i < colors.Length; i++)
        {
            string key = ((AppearanceColor)i).ToString();
            if (section[key] is not JToken color) completeLegacyPalette = false;
            else if (color.Type != JTokenType.String || !TryColor((string)color, out colors[i]))
                throw new JsonException("Appearance." + key);
        }
        if (!apply) return false;
        bool migrated = completeLegacyPalette && LegacyPalettes.Any(previous => previous.SequenceEqual(colors));
        if (migrated)
            colors = Defaults;
        WidthPercent = width;
        HeightPercent = height;
        SidebarGroups = section.Value<bool?>("SidebarGroups") ?? SidebarGroups;
        Windowed = section.Value<bool?>("Windowed") ?? Windowed;
        for (int i = 0; i < colors.Length; i++) Set((AppearanceColor)i, colors[i]);
        return migrated;
    }
}
