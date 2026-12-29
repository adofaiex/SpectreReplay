using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SpectreReplay.Features.Cloud;
using UnityEngine;

namespace SpectreReplay;

public static class ConfigManager
{
    internal static string configPath = "";

    // 显式 DTO，避免匿名类型反射序列化（脆弱且慢），并保持 JSON 键名不变以兼容旧配置
    private class ConfigData
    {
        public SetsData Sets { get; set; } = new SetsData();
        public IntsData Ints { get; set; } = new IntsData();
        public StringsData Strings { get; set; } = new StringsData();
        public StringListsData StringLists { get; set; } = new StringListsData();
        public JObject Appearance { get; set; }
    }


    private class SetsData
    {
        public bool ReplayOn { get; set; }
        public bool AutoSave { get; set; }
        public bool CompleteSave { get; set; }
        public bool DontSaveWhenAuto { get; set; }
        public bool DontSaveWhenMiss { get; set; }
        public bool LateSave { get; set; }
        public bool FailSave { get; set; }
        public bool Backup { get; set; }
        public bool CloudSyncOn { get; set; }
        public bool CloudRestoreOnLoad { get; set; }
        public bool ManualSave { get; set; }
        public bool CancelSave { get; set; }
        public bool KeybdSoundRecordActive { get; set; }
        public bool KeybdSoundCompact { get; set; }
        public bool KeyConvertEnabled { get; set; }
        public bool LimitKey { get; set; }
        public bool GetDataFromAsyncInput { get; set; }
        public bool MirrorInputToOS { get; set; }

        public bool EffectRemoverOn { get; set; }
        public bool EffectRemoverEnableSave { get; set; }
        public bool EffectRemoverFilters { get; set; }
        public bool EffectRemoverAdvancedFilters { get; set; }
        public bool EffectRemoverParticles { get; set; }
        public bool EffectRemoverDecorations { get; set; }
        public bool EffectRemoverBackgrounds { get; set; }
        public bool EffectRemoverCameras { get; set; }
        public bool EffectRemoverRepeatEvents { get; set; }
        public bool EffectRemoverFrameRate { get; set; }
        public bool EffectRemoverHitSounds { get; set; }
        public bool EffectRemoverCheckpoints { get; set; }
        public bool EffectRemoverInputEvents { get; set; }
        public bool EffectRemoverPlanetOrbit { get; set; }
        public bool EffectRemoverPlanetScale { get; set; }
        public bool EffectRemoverPlanetRadius { get; set; }
        public bool EffectRemoverTrackAnimations { get; set; }
        public bool EffectRemoverTrackPositions { get; set; }
        public bool EffectRemoverTrackMoves { get; set; }
        public bool EffectRemoverTrackColors { get; set; }
        public bool EffectRemoverHoldSounds { get; set; }
        public bool EffectRemoverHideIcons { get; set; }
        public bool EffectRemoverRemoveAllDecorations { get; set; }
        public bool EffectRemoverResetTrackOpacity { get; set; }
        public bool EffectRemoverResetTrackAnimation { get; set; }
        public bool EffectRemoverResetTrackColor { get; set; }
        public bool EffectRemoverSetCameraZoom { get; set; }

        public bool AlwaysShowMaxUsedKeys { get; set; }
        public bool CrossEraAccuracy { get; set; }
        public bool FixEditorDecorationPlaceholders { get; set; }
        public bool TimelineOn { get; set; }
        public float TimelinePosX { get; set; }
        public float TimelinePosY { get; set; }
        public float TimelineWidth { get; set; }
    }

    private class IntsData
    {
        public int selected_tab { get; set; }
        public int window_button { get; set; }
        public float window_x { get; set; }
        public float window_y { get; set; }
        public float window_w { get; set; }
        public float window_h { get; set; }
        public int save_button { get; set; }
        public int cancel_save_button { get; set; }
        public int KeybdSoundVolume { get; set; }
        public int KeySoundMode { get; set; }
        public int KeySoundStyle { get; set; }
        public int KeySoundVolume { get; set; }
        public int KeySoundOffsetMs { get; set; }
        public int KeySoundStrength { get; set; }
        public int KeySoundDynamics { get; set; }
        public int KeySoundRecoveryMs { get; set; }
        public int KeySoundRelease { get; set; }
        public int KeySoundInterval { get; set; }
        public int MicrophoneOffset { get; set; }
        public float EffectRemoverCameraZoomScale { get; set; }
        public int render_width { get; set; }
        public int render_height { get; set; }
        public int render_fps { get; set; }
        public int render_simulation_fps { get; set; }
        public bool render_fixed_seed { get; set; }
        public int render_seed { get; set; }
        public int render_encoder { get; set; }
        public int render_quality { get; set; }
        public int render_hardware { get; set; }
        public int render_video_codec { get; set; }
        public int render_rate_control { get; set; }
        public int render_crf { get; set; }
        public int render_cqp { get; set; }
        public int render_bitrate_mbps { get; set; }
        public int render_preset { get; set; }
        public int render_output_format { get; set; }
        public int render_output_profile { get; set; }
        public bool render_bga { get; set; }
        public int render_gain_db { get; set; }
        public bool render_control_enabled { get; set; }
        /// <summary>转换目标容器（与渲染格式解耦，见 Settings.ConvertTarget）。</summary>
        public int convert_target { get; set; }
        public int render_capture_mode { get; set; }
        public float render_tail { get; set; }
        public bool render_on { get; set; }
        public bool render_cursor_on { get; set; }
        public bool render_10bit { get; set; }
        public bool render_hdr10 { get; set; }
        public System.Collections.Generic.List<string> render_overlay_exclude_types { get; set; }
        public bool render_stop_on { get; set; }
        public int render_stop_key { get; set; }
        /// <summary>音画偏移毫秒（见 Settings.RenderAudioOffsetMs）。</summary>
        public int render_audio_offset_ms { get; set; }
        /// <summary>提示条停留秒数（见 Settings.NotificationSeconds）。</summary>
        public float notification_seconds { get; set; }
        public int notification_pos { get; set; }
    }

    private class StringsData
    {
        public string savepath { get; set; }
        public string inputedKey { get; set; }
        public string currlanguage { get; set; }
        public string microphone_device_name { get; set; }
        public string key_code_convert { get; set; }
        public string render_output_dir { get; set; }
    }

    private class StringListsData
    {
        public HashSet<string> allowed_keyboard_special_keys { get; set; }
        public HashSet<string> allowed_async_special_keys { get; set; }
    }

    /// <summary>
    /// 把全部设置落盘。<paramref name="filePath"/> 为空/无目录名时视为无事可做，返回 true。
    /// <para>
    /// 返回值供 SpectreAPI.SaveSettings 这类公开 API 告知外部 mod 结果；内部调用方
    /// （UM4 回调、退出钩子）忽略即可——它们无法向用户呈现失败。
    /// </para>
    /// </summary>
    private static List<string> ParseOverlayTypes(Newtonsoft.Json.Linq.JToken token)
    {
        if (!(token is Newtonsoft.Json.Linq.JArray arr))
            return new List<string>();
        var list = new List<string>();
        foreach (var item in arr)
        {
            string s = item?.ToString()?.Trim();
            if (!string.IsNullOrEmpty(s)) list.Add(s);
        }
        return list
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToList();
    }

    internal static bool SaveConfigs(string filePath)
    {
        // 路径为 null 时后续 Path.GetDirectoryName(null) 会抛 ArgumentNullException，
        // 而那一行在 try 之外 → 异常穿透到 UM4 回调。内部调用方传的都是 Path.Combine
        // 的结果（不会为 null），但 SaveSettings 是对外 API，这里显式兜住。
        if (string.IsNullOrEmpty(filePath))
        {
            Debug.LogWarning("[SpectreReplay] 配置保存被跳过：未指定配置路径");
            return false;
        }
        configPath = filePath;
        var data = new ConfigData
        {
            Sets = new SetsData
            {
                ReplayOn = Settings.ReplayOn,
                AutoSave = Settings.AutoSave,
                CompleteSave = Settings.CompleteSave,
                DontSaveWhenAuto = Settings.DontSaveWhenAuto,
                DontSaveWhenMiss = Settings.DontSaveWhenMiss,
                LateSave = Settings.LateSave,
                FailSave = Settings.FailSave,
                Backup = Settings.Backup,
                CloudSyncOn = Settings.CloudSyncOn,
                CloudRestoreOnLoad = Settings.CloudRestoreOnLoad,
                ManualSave = Settings.ManualSave,
                CancelSave = Settings.CancelSave,
                KeybdSoundRecordActive = Settings.KeybdSoundRecordActive,
                KeybdSoundCompact = Settings.KeybdSoundCompact,
                KeyConvertEnabled = Settings.KeyConvertEnabled,
                LimitKey = Settings.LimitKey,
                GetDataFromAsyncInput = Settings.GetDataFromAsyncInput,
                MirrorInputToOS = Settings.MirrorInputToOS,

                EffectRemoverOn = Settings.EffectRemoverOn,
                EffectRemoverEnableSave = Settings.EffectRemoverEnableSave,
                EffectRemoverFilters = Settings.EffectRemoverFilters,
                EffectRemoverAdvancedFilters = Settings.EffectRemoverAdvancedFilters,
                EffectRemoverParticles = Settings.EffectRemoverParticles,
                EffectRemoverDecorations = Settings.EffectRemoverDecorations,
                EffectRemoverBackgrounds = Settings.EffectRemoverBackgrounds,
                EffectRemoverCameras = Settings.EffectRemoverCameras,
                EffectRemoverRepeatEvents = Settings.EffectRemoverRepeatEvents,
                EffectRemoverFrameRate = Settings.EffectRemoverFrameRate,
                EffectRemoverHitSounds = Settings.EffectRemoverHitSounds,
                EffectRemoverCheckpoints = Settings.EffectRemoverCheckpoints,
                EffectRemoverInputEvents = Settings.EffectRemoverInputEvents,
                EffectRemoverPlanetOrbit = Settings.EffectRemoverPlanetOrbit,
                EffectRemoverPlanetScale = Settings.EffectRemoverPlanetScale,
                EffectRemoverPlanetRadius = Settings.EffectRemoverPlanetRadius,
                EffectRemoverTrackAnimations = Settings.EffectRemoverTrackAnimations,
                EffectRemoverTrackPositions = Settings.EffectRemoverTrackPositions,
                EffectRemoverTrackMoves = Settings.EffectRemoverTrackMoves,
                EffectRemoverTrackColors = Settings.EffectRemoverTrackColors,
                EffectRemoverHoldSounds = Settings.EffectRemoverHoldSounds,
                EffectRemoverHideIcons = Settings.EffectRemoverHideIcons,
                EffectRemoverRemoveAllDecorations = Settings.EffectRemoverRemoveAllDecorations,
                EffectRemoverResetTrackOpacity = Settings.EffectRemoverResetTrackOpacity,
                EffectRemoverResetTrackAnimation = Settings.EffectRemoverResetTrackAnimation,
                EffectRemoverResetTrackColor = Settings.EffectRemoverResetTrackColor,
                EffectRemoverSetCameraZoom = Settings.EffectRemoverSetCameraZoom,

                AlwaysShowMaxUsedKeys = Settings.AlwaysShowMaxUsedKeys,
                CrossEraAccuracy = Settings.CrossEraAccuracy,
                FixEditorDecorationPlaceholders = Settings.FixEditorDecorationPlaceholders,
                TimelineOn = Settings.TimelineOn,
                TimelinePosX = Settings.TimelinePosX,
                TimelinePosY = Settings.TimelinePosY,
                TimelineWidth = Settings.TimelineWidth,
            },
            Ints = new IntsData
            {
                selected_tab = 0,
                window_button = Settings.WindowButton,
                window_x = Settings.WindowX,
                window_y = Settings.WindowY,
                window_w = Settings.WindowWOverride,
                window_h = Settings.WindowHOverride,
                save_button = Settings.SaveButton,
                cancel_save_button = Settings.CancelSaveButton,
                KeybdSoundVolume = Settings.KeybdSoundVolume,
                KeySoundMode = Settings.KeySoundMode,
                KeySoundStyle = Settings.KeySoundStyle,
                KeySoundVolume = Settings.KeySoundVolume,
                KeySoundOffsetMs = Settings.KeySoundOffsetMs,
                KeySoundStrength = Settings.KeySoundStrength,
                KeySoundDynamics = Settings.KeySoundDynamics,
                KeySoundRecoveryMs = Settings.KeySoundRecoveryMs,
                KeySoundRelease = Settings.KeySoundRelease,
                KeySoundInterval = Settings.KeySoundInterval,
                MicrophoneOffset = Settings.MicrophoneOffset,
                EffectRemoverCameraZoomScale = Settings.EffectRemoverCameraZoomScale,
                render_width = Settings.RenderWidth,
                render_height = Settings.RenderHeight,
                render_fps = Settings.RenderFps,
                render_simulation_fps = Settings.RenderSimulationFps,
                render_fixed_seed = Settings.RenderFixedSeed,
                render_seed = Settings.RenderSeed,
                render_encoder = Settings.RenderEncoderMode,
                render_quality = Settings.RenderQualityMode,
                render_hardware = Settings.RenderHardware,
                render_video_codec = Settings.RenderVideoCodec,
                render_rate_control = Settings.RenderRateControl,
                render_crf = Settings.RenderCrf,
                render_cqp = Settings.RenderCqp,
                render_bitrate_mbps = Settings.RenderBitrateMbps,
                render_preset = Settings.RenderPreset,
                render_output_format = Settings.RenderOutputFormat,
                render_output_profile = Settings.RenderOutputProfile,
                render_bga = Settings.RenderBga,
                render_gain_db = Settings.RenderGainDb,
                render_control_enabled = Settings.RenderControlEnabled,
                convert_target = Settings.ConvertTarget,
                render_capture_mode = Settings.RenderCaptureMode,
                render_tail = Settings.RenderTailSeconds,
                render_on = Settings.RenderOn,
                render_cursor_on = Settings.RenderCursorOn,
                render_10bit = Settings.Render10Bit,
                render_hdr10 = Settings.RenderHdr10,
                render_overlay_exclude_types = Settings.RenderOverlayExcludeTypes,
                render_stop_on = Settings.RenderStopOn,
                render_stop_key = Settings.RenderStopKey,
                render_audio_offset_ms = Settings.RenderAudioOffsetMs,
                notification_seconds = Settings.NotificationSeconds,
                notification_pos = Settings.NotificationPos,
            },
            Strings = new StringsData
            {
                savepath = Settings.SavePath,
                inputedKey = Settings.InputedKey,
                currlanguage = Settings.CurrLanguage,
                microphone_device_name = Settings.MicrophoneDeviceName,
                key_code_convert = Settings.KeyCodeConvert,
                render_output_dir = Settings.RenderOutputDir
            },
            Appearance = AppearanceSettings.Export(),
            StringLists = new StringListsData
            {
                allowed_keyboard_special_keys = Settings.AllowedKeyboardSpecialKeys,
                allowed_async_special_keys = Settings.AllowedAsyncSpecialKeys
            }
        };
        // 从这里往下的全部工作（序列化、建目录、写盘）都在
        // try 保护内。SaveConfigs 的 4 个调用方都**没有**自己的 try —— UM4 的
        // OnHideGUI 回调、退出钩子、设置页保存按钮，而 UM4 不包异常。异常穿透的后果
        // 不只是"没存上"，还会**中断调用方后续的清理**：AudioRecorder.StopAllMicrophones()
        // 排在保存之后，一旦抛出，麦克风会一直开着。
        string contents;
        try
        {
            contents = JsonConvert.SerializeObject(data, Formatting.Indented);
        }
        catch (Exception ex)
        {
            Debug.Log("[SpectreReplay] 配置序列化失败（本次设置改动未落盘）: " + ex.GetType().Name + " " + ex.Message);
            return false;
        }
        string directoryName = Path.GetDirectoryName(filePath);
        if (string.IsNullOrEmpty(directoryName))
            return true;
        // 落盘失败必须就地兜住而不是往上抛：SaveConfigs 的 4 个调用方都**没有**自己的
        // try —— UM4 的 OnHideGUI 回调、退出钩子、设置页保存按钮。异常穿透的后果不只是
        // "没存上"，还会**中断调用方后续的清理**：AudioRecorder.StopAllMicrophones()
        // 排在保存之后，一旦抛出，麦克风会一直开着。
        try
        {
            if (!Directory.Exists(directoryName))
                Directory.CreateDirectory(directoryName);
            // 崩溃安全：先写 .tmp，再原子替换；旧文件落到 .bak。
            // 直接 File.WriteAllText 会在写入中途留下截断的 JSON。
            AtomicFile.WriteAllText(filePath, contents);
        }
        catch (Exception ex)
        {
            // 只记日志：抛出去对用户没有帮助（UI 已经关掉了），反而会打断清理链
            Debug.Log("[SpectreReplay] 配置保存失败（本次设置改动未落盘，重启后会丢失）: "
                + ex.GetType().Name + " " + ex.Message);
            return false;
        }

        // 落盘成功之后才做「配置上云」——顺序不能反：先云后本地的话，云端那份
        // 可能比本地新，而本地写盘失败时反倒显得「已经同步好了」。
        // 节流、去重、Steam 未就绪、非主线程转派全部在 CloudReplay 内部兜住，
        // 这里再包一层只是双保险：**云同步失败绝不能改成「本地保存失败」**，
        // 本地文件此刻已经确实写好了，那是唯一会让玩家丢数据的方向。
        try
        {
            CloudReplay.OnConfigSaved(filePath);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SpectreReplay] 配置云同步异常（不影响本地保存）: " + ex.Message);
        }
        return true;
    }

    // 验证与迁移严格分开：云端字节尚未落盘，不能试载 Settings 或借 configPath 触发迁移写盘。
    private static readonly Dictionary<string, Type> LegacyConfigTypes = new Dictionary<string, Type>
    {
        ["RecordingOn"] = typeof(bool), ["RenderOn"] = typeof(bool),
        ["AsyncInput"] = typeof(bool), ["AutoSave"] = typeof(bool),
        ["SaveKey"] = typeof(int), ["CancelSaveKey"] = typeof(int),
        ["Surface"] = typeof(int), ["Width"] = typeof(int), ["Height"] = typeof(int),
        ["Fps"] = typeof(int), ["Encoder"] = typeof(int), ["Quality"] = typeof(int),
        ["Container"] = typeof(int), ["TailSeconds"] = typeof(float), ["OutputDir"] = typeof(string),
        // 旧文件确实保存过这两个键；不迁移其语义，但仍检查已知字段的类型。
        ["Mode"] = typeof(int), ["DuplicateWhenLate"] = typeof(bool)
    };

    private static bool HasConfigSections(JObject json)
        => json["Sets"] != null || json["Ints"] != null || json["Strings"] != null
            || json["StringLists"] != null || json["Colors"] != null || json["Appearance"] != null;

    private static bool HasLegacyConfig(JObject json)
        => LegacyConfigTypes.Keys.Any(key => json[key] != null);

    private static JObject ParseConfigData(byte[] data)
    {
        if (data == null || data.Length == 0)
            throw new JsonException("config_empty");
        // 使用与文件读取相同的 BOM 检测，但对无 BOM 的损坏 UTF-8 不作替换字符容错。
        using var reader = new StreamReader(new MemoryStream(data), new System.Text.UTF8Encoding(false, true), true);
        var json = JsonConvert.DeserializeObject<JObject>(reader.ReadToEnd(), new JsonSerializerSettings
        {
            DateParseHandling = DateParseHandling.None,
            CheckAdditionalContent = true
        });
        return json ?? throw new JsonException("config_root_not_object");
    }

    private static void ValidateConfigValue(JToken value, Type type, string name)
    {
        // 旧序列化器允许引用字段为 null，读取侧也以 ?? 保留当前值；值类型的 null 不是有效值。
        if (value.Type == JTokenType.Null && !type.IsValueType)
            return;
        bool valid;
        if (type == typeof(bool))
            valid = value.Type == JTokenType.Boolean;
        else if (type == typeof(int) || type == typeof(float))
        {
            valid = value.Type == JTokenType.Integer || value.Type == JTokenType.Float;
            if (valid)
            {
                // 与实际 Value<T> 相同的转换，溢出/非有限值不能通过云恢复预检。
                if (type == typeof(int)) value.Value<int>();
                else
                {
                    float number = value.Value<float>();
                    valid = !float.IsNaN(number) && !float.IsInfinity(number);
                }
            }
        }
        else if (type == typeof(string))
            valid = value.Type == JTokenType.String;
        else
            valid = value is JArray array && array.All(item => item.Type == JTokenType.String);
        if (!valid)
            throw new JsonException(name + "_invalid_type_" + value.Type);
    }

    private static void ValidateConfigSection(JToken token, string name, Type schema)
    {
        if (token == null) return; // 缺区/缺键合法，保留本次会话的当前值。
        if (!(token is JObject section))
            throw new JsonException(name + "_section_not_object");
        if (schema == null) return; // 已停用的历史分区只校验对象形状。
        foreach (var property in section.Properties())
        {
            var type = schema.GetProperty(property.Name)?.PropertyType;
            // 已分区旧配置里迁错位置的开关，不在现在的序列化 DTO 里。
            if (name == "Sets" && property.Name == "RenderOn") type = typeof(bool);
            if (type != null) ValidateConfigValue(property.Value, type, name + "." + property.Name);
        }
    }

    private static void ValidateConfigObject(JObject json)
    {
        if (HasConfigSections(json))
        {
            ValidateConfigSection(json["Sets"], "Sets", typeof(SetsData));
            ValidateConfigSection(json["Ints"], "Ints", typeof(IntsData));
            ValidateConfigSection(json["Strings"], "Strings", typeof(StringsData));
            ValidateConfigSection(json["StringLists"], "StringLists", typeof(StringListsData));
            // Colors 是已停用的历史分区；保留其对象结构与未知键，不重新解释旧颜色数据。
            ValidateConfigSection(json["Colors"], "Colors", null);
            AppearanceSettings.Read(json["Appearance"], false);
            return;
        }
        if (!HasLegacyConfig(json))
            throw new JsonException("config_shape_unknown");
        foreach (var field in LegacyConfigTypes)
            if (json[field.Key] is JToken value)
                ValidateConfigValue(value, field.Value, field.Key);
    }

    internal static bool ValidateConfigData(byte[] data, out string error)
    {
        error = null;
        try
        {
            ValidateConfigObject(ParseConfigData(data));
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void MigrateLegacyConfig(JObject json)
    {
        // 已分区的文件不重跑旧映射，只补救曾被迁错分区的渲染开关。
        if (HasConfigSections(json))
        {
            // 早期迁移误把渲染开关留在 Sets；只补缺失的正确键，不能覆盖玩家后来保存的新值。
            if (json["Sets"] is JObject legacySets
                && legacySets["RenderOn"]?.Type == JTokenType.Boolean
                && (json["Ints"] == null || json["Ints"] is JObject)
                && json["Ints"]?["render_on"] == null)
            {
                var renderInts = json["Ints"] as JObject ?? new JObject();
                renderInts["render_on"] = legacySets["RenderOn"].DeepClone();
                json["Ints"] = renderInts;
            }
            return;
        }
        // 旧文件也可能只保留 OutputDir 等少数键，不能要求另一组旧键同时存在。
        bool legacy = HasLegacyConfig(json);
        if (!legacy)
            return;

        Debug.Log("[SpectreReplay] 检测到旧版（自研引擎）配置文件，正在迁移到新结构");

        var sets = new JObject();
        var ints = new JObject();
        var strs = new JObject();

        // ── 布尔开关 ──
        // ReplayOn ← RecordingOn（同一个总开关，旧名叫 RecordingOn）
        MigrateBool(json, sets, "RecordingOn", "ReplayOn", Settings.ReplayOn);
        MigrateBool(json, ints, "RenderOn", "render_on", Settings.RenderOn);
        MigrateBool(json, sets, "AsyncInput", "GetDataFromAsyncInput", Settings.GetDataFromAsyncInput);
        // AutoSave 新旧同名，只是从顶层搬进 Sets 分区
        MigrateBool(json, sets, "AutoSave", "AutoSave", Settings.AutoSave);
        // DuplicateWhenLate = 晚了也照录（自研引擎的容错），Spectre 侧无对应字段，
        // 旧语义"允许重复按键"在本版恒开，不需要映射——丢弃即可。

        // ── 整数 / 枚举 ──
        MigrateInt(json, ints, "SaveKey", "save_button", Settings.SaveButton);
        MigrateInt(json, ints, "CancelSaveKey", "cancel_save_button", Settings.CancelSaveButton);
        MigrateInt(json, ints, "Surface", "render_capture_mode", Settings.RenderCaptureMode);
        MigrateInt(json, ints, "Width", "render_width", Settings.RenderWidth);
        MigrateInt(json, ints, "Height", "render_height", Settings.RenderHeight);
        MigrateInt(json, ints, "Fps", "render_fps", Settings.RenderFps);
        MigrateInt(json, ints, "Encoder", "render_encoder", Settings.RenderEncoderMode);
        MigrateInt(json, ints, "Quality", "render_quality", Settings.RenderQualityMode);
        MigrateInt(json, ints, "Container", "render_output_format", Settings.RenderOutputFormat);
        // Mode 是自研引擎的"实时/离线"模式选择；新版只有离线一条路，无需映射。

        // ── 浮点 ──
        MigrateFloat(json, ints, "TailSeconds", "render_tail", Settings.RenderTailSeconds);

        // ── 字符串 ──
        // OutputDir：旧键名 OutputDir，新键名 render_output_dir（新旧不同名，是唯一
        // 一个字符串项）。旧文件里它是顶层字符串，不是分区内的值。
        var outDir = json["OutputDir"]?.Type == JTokenType.String
            ? json["OutputDir"].Value<string>() : null;
        if (!string.IsNullOrEmpty(outDir))
            strs["render_output_dir"] = outDir;

        json["Sets"] = sets;
        json["Ints"] = ints;
        json["Strings"] = strs;
        // 旧键留着不删：它在新结构里不被读取，删掉反而让"回退到旧版"不可能。
        // 新结构的 ?? 语义保证旧键永远不影响新字段。

    }

    private static void MigrateBool(JObject json, JObject target, string oldKey, string newKey, bool current)
    {
        var t = json[oldKey];
        if (t != null && t.Type == JTokenType.Boolean)
            target[newKey] = t.Value<bool>();
    }

    private static void MigrateInt(JObject json, JObject target, string oldKey, string newKey, int current)
    {
        var t = json[oldKey];
        if (t == null) return;
        try
        {
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float)
                target[newKey] = t.Value<int>();
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SpectreReplay] 旧配置 " + oldKey + " 值无法转换，已跳过: " + ex.Message);
        }
    }

    private static void MigrateFloat(JObject json, JObject target, string oldKey, string newKey, float current)
    {
        var t = json[oldKey];
        if (t == null) return;
        try
        {
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float)
                target[newKey] = t.Value<float>();
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SpectreReplay] 旧配置 " + oldKey + " 值无法转换，已跳过: " + ex.Message);
        }
    }

    // 启动入口仍不抛异常，坏分区不会阻挡其它分区；云恢复必须拿到真实结果。
    public static void LoadConfigs(string filePath) => LoadConfigsCore(filePath, false, out _);

    // 云恢复的磁盘事务归调用方所有；此入口只验证/应用内存，不改保存路径或迁移落盘。
    internal static bool TryLoadConfigs(string path, out string error)
        => LoadConfigsCore(path, true, out error);

    private static bool LoadConfigsCore(string filePath, bool strict, out string error)
    {
        error = null;
        // 与 SaveConfigs 对称：路径为空时直接返回，别把 configPath 污染成 null
        // （之后 SaveSettings 会读到它）。File.Exists(null) 本身不抛，但状态不该被写坏。
        if (string.IsNullOrEmpty(filePath))
        {
            error = "config_path_missing";
            Debug.LogWarning("[SpectreReplay] 配置载入被跳过：" + error);
            return false;
        }
        // 启动时缺文件仍需记住将来的保存位置；严格恢复则在预检通过前不改变它。
        if (!strict) configPath = filePath;
        if (!File.Exists(filePath))
        {
            error = "config_file_missing: " + filePath;
            Debug.Log("[SpectreReplay] 配置文件不存在（用默认设置启动）: " + filePath);
            return false;
        }
        try
        {
            var json = ParseConfigData(File.ReadAllBytes(filePath));
            if (strict) ValidateConfigObject(json);
            bool migrated = !HasConfigSections(json) && HasLegacyConfig(json);
            MigrateLegacyConfig(json);
            var failures = new List<string>();
            bool settingsMigrated = false;
            // 分区隔离：Configs.json 是用户会手工编辑的文件，某个值写成别的类型
            // （把 true 写成 "是"、把数字写成带引号的字符串）会让该分区的 Value<T> 抛
            // JsonReaderException。若整个 LoadConfigs 共用一个 try，这一个坏值会连带
            // 丢弃**后面全部**分区——用户看到的是"设置被莫名重置"，原因只有一行日志。
            // 每个分区自带 try 后，坏值只影响它自己所在的分区。
            try
            {
                var sets = json["Sets"];
                ValidateConfigSection(sets, "Sets", typeof(SetsData));
                if (sets != null)
                {
                    Settings.ReplayOn = sets.Value<bool?>("ReplayOn") ?? Settings.ReplayOn;
                    Settings.AutoSave = sets.Value<bool?>("AutoSave") ?? Settings.AutoSave;
                    Settings.CompleteSave = sets.Value<bool?>("CompleteSave") ?? Settings.CompleteSave;
                    Settings.DontSaveWhenAuto = sets.Value<bool?>("DontSaveWhenAuto") ?? Settings.DontSaveWhenAuto;
                    Settings.DontSaveWhenMiss = sets.Value<bool?>("DontSaveWhenMiss") ?? Settings.DontSaveWhenMiss;
                    Settings.LateSave = sets.Value<bool?>("LateSave") ?? Settings.LateSave;
                    Settings.FailSave = sets.Value<bool?>("FailSave") ?? Settings.FailSave;
                    Settings.Backup = sets.Value<bool?>("Backup") ?? Settings.Backup;
                    Settings.CloudSyncOn = sets.Value<bool?>("CloudSyncOn") ?? Settings.CloudSyncOn;
                    Settings.CloudRestoreOnLoad = sets.Value<bool?>("CloudRestoreOnLoad") ?? Settings.CloudRestoreOnLoad;
                    Settings.ManualSave = sets.Value<bool?>("ManualSave") ?? Settings.ManualSave;
                    Settings.CancelSave = sets.Value<bool?>("CancelSave") ?? Settings.CancelSave;
                    Settings.KeybdSoundRecordActive = sets.Value<bool?>("KeybdSoundRecordActive") ?? Settings.KeybdSoundRecordActive;
                    Settings.KeybdSoundCompact = sets.Value<bool?>("KeybdSoundCompact") ?? Settings.KeybdSoundCompact;
                    Settings.KeyConvertEnabled = sets.Value<bool?>("KeyConvertEnabled") ?? Settings.KeyConvertEnabled;
                    Settings.LimitKey = sets.Value<bool?>("LimitKey") ?? Settings.LimitKey;
                    Settings.GetDataFromAsyncInput = sets.Value<bool?>("GetDataFromAsyncInput") ?? Settings.GetDataFromAsyncInput;
                    Settings.MirrorInputToOS = sets.Value<bool?>("MirrorInputToOS") ?? Settings.MirrorInputToOS;

                    Settings.EffectRemoverOn = sets.Value<bool?>("EffectRemoverOn") ?? Settings.EffectRemoverOn;
                    Settings.EffectRemoverEnableSave = sets.Value<bool?>("EffectRemoverEnableSave") ?? Settings.EffectRemoverEnableSave;
                    Settings.EffectRemoverFilters = sets.Value<bool?>("EffectRemoverFilters") ?? Settings.EffectRemoverFilters;
                    Settings.EffectRemoverAdvancedFilters = sets.Value<bool?>("EffectRemoverAdvancedFilters") ?? Settings.EffectRemoverAdvancedFilters;
                    Settings.EffectRemoverParticles = sets.Value<bool?>("EffectRemoverParticles") ?? Settings.EffectRemoverParticles;
                    Settings.EffectRemoverDecorations = sets.Value<bool?>("EffectRemoverDecorations") ?? Settings.EffectRemoverDecorations;
                    Settings.EffectRemoverBackgrounds = sets.Value<bool?>("EffectRemoverBackgrounds") ?? Settings.EffectRemoverBackgrounds;
                    Settings.EffectRemoverCameras = sets.Value<bool?>("EffectRemoverCameras") ?? Settings.EffectRemoverCameras;
                    Settings.EffectRemoverRepeatEvents = sets.Value<bool?>("EffectRemoverRepeatEvents") ?? Settings.EffectRemoverRepeatEvents;
                    Settings.EffectRemoverFrameRate = sets.Value<bool?>("EffectRemoverFrameRate") ?? Settings.EffectRemoverFrameRate;
                    Settings.EffectRemoverHitSounds = sets.Value<bool?>("EffectRemoverHitSounds") ?? Settings.EffectRemoverHitSounds;
                    Settings.EffectRemoverCheckpoints = sets.Value<bool?>("EffectRemoverCheckpoints") ?? Settings.EffectRemoverCheckpoints;
                    Settings.EffectRemoverInputEvents = sets.Value<bool?>("EffectRemoverInputEvents") ?? Settings.EffectRemoverInputEvents;
                    Settings.EffectRemoverPlanetOrbit = sets.Value<bool?>("EffectRemoverPlanetOrbit") ?? Settings.EffectRemoverPlanetOrbit;
                    Settings.EffectRemoverPlanetScale = sets.Value<bool?>("EffectRemoverPlanetScale") ?? Settings.EffectRemoverPlanetScale;
                    Settings.EffectRemoverPlanetRadius = sets.Value<bool?>("EffectRemoverPlanetRadius") ?? Settings.EffectRemoverPlanetRadius;
                    Settings.EffectRemoverTrackAnimations = sets.Value<bool?>("EffectRemoverTrackAnimations") ?? Settings.EffectRemoverTrackAnimations;
                    Settings.EffectRemoverTrackPositions = sets.Value<bool?>("EffectRemoverTrackPositions") ?? Settings.EffectRemoverTrackPositions;
                    Settings.EffectRemoverTrackMoves = sets.Value<bool?>("EffectRemoverTrackMoves") ?? Settings.EffectRemoverTrackMoves;
                    Settings.EffectRemoverTrackColors = sets.Value<bool?>("EffectRemoverTrackColors") ?? Settings.EffectRemoverTrackColors;
                    Settings.EffectRemoverHoldSounds = sets.Value<bool?>("EffectRemoverHoldSounds") ?? Settings.EffectRemoverHoldSounds;
                    Settings.EffectRemoverHideIcons = sets.Value<bool?>("EffectRemoverHideIcons") ?? Settings.EffectRemoverHideIcons;
                    Settings.EffectRemoverRemoveAllDecorations = sets.Value<bool?>("EffectRemoverRemoveAllDecorations") ?? Settings.EffectRemoverRemoveAllDecorations;
                    Settings.EffectRemoverResetTrackOpacity = sets.Value<bool?>("EffectRemoverResetTrackOpacity") ?? Settings.EffectRemoverResetTrackOpacity;
                    Settings.EffectRemoverResetTrackAnimation = sets.Value<bool?>("EffectRemoverResetTrackAnimation") ?? Settings.EffectRemoverResetTrackAnimation;
                    Settings.EffectRemoverResetTrackColor = sets.Value<bool?>("EffectRemoverResetTrackColor") ?? Settings.EffectRemoverResetTrackColor;
                    Settings.EffectRemoverSetCameraZoom = sets.Value<bool?>("EffectRemoverSetCameraZoom") ?? Settings.EffectRemoverSetCameraZoom;
                    Settings.AlwaysShowMaxUsedKeys = sets.Value<bool?>("AlwaysShowMaxUsedKeys") ?? Settings.AlwaysShowMaxUsedKeys;
                    Settings.CrossEraAccuracy = sets.Value<bool?>("CrossEraAccuracy") ?? Settings.CrossEraAccuracy;
                    Settings.FixEditorDecorationPlaceholders = sets.Value<bool?>("FixEditorDecorationPlaceholders") ?? Settings.FixEditorDecorationPlaceholders;
                    Settings.TimelineOn = sets.Value<bool?>("TimelineOn") ?? Settings.TimelineOn;
                    Settings.TimelinePosX = sets.Value<float?>("TimelinePosX") ?? Settings.TimelinePosX;
                    Settings.TimelinePosY = sets.Value<float?>("TimelinePosY") ?? Settings.TimelinePosY;
                    Settings.TimelineWidth = sets.Value<float?>("TimelineWidth") ?? Settings.TimelineWidth;
                }
            }
            catch (Exception ex)
            {
                failures.Add("Sets: " + ex.Message);
                Debug.Log("[SpectreReplay] 配置分区 \"Sets\" 载入失败（其余分区不受影响）: " + ex.Message);
            }
            try
            {
                var ints = json["Ints"];
                ValidateConfigSection(ints, "Ints", typeof(IntsData));
                if (ints != null)
                {
                    // 记住上次停留的页签（越界时回首页，防页签数量变化后指错）
                    /* selected_tab 由新 UI 维护，此处不再持久化 */
                    Settings.SaveButton = ints.Value<int?>("save_button") ?? Settings.SaveButton;
                    // 配置没有记录 Insert 是旧默认值还是手动绑定，已存的键一律保留。
                    Settings.WindowButton = ints.Value<int?>("window_button") ?? Settings.WindowButton;
                    Settings.WindowX = ints.Value<float?>("window_x") ?? Settings.WindowX;
                    Settings.WindowY = ints.Value<float?>("window_y") ?? Settings.WindowY;
                    Settings.WindowWOverride = ints.Value<float?>("window_w") ?? Settings.WindowWOverride;
                    Settings.WindowHOverride = ints.Value<float?>("window_h") ?? Settings.WindowHOverride;
                    Settings.CancelSaveButton = ints.Value<int?>("cancel_save_button") ?? Settings.CancelSaveButton;
                    Settings.KeybdSoundVolume = Mathf.Clamp(ints.Value<int?>("KeybdSoundVolume") ?? Settings.KeybdSoundVolume, 0, 20);
                    Settings.KeySoundMode = Mathf.Clamp(ints.Value<int?>("KeySoundMode") ?? Settings.KeySoundMode, 0, 2);
                    Settings.KeySoundStyle = Mathf.Clamp(ints.Value<int?>("KeySoundStyle") ?? Settings.KeySoundStyle, 0, 6);
                    Settings.KeySoundVolume = Mathf.Clamp(ints.Value<int?>("KeySoundVolume") ?? Settings.KeySoundVolume, 0, 200);
                    Settings.KeySoundOffsetMs = Mathf.Clamp(ints.Value<int?>("KeySoundOffsetMs") ?? Settings.KeySoundOffsetMs, -500, 500);
                    Settings.KeySoundStrength = Mathf.Clamp(ints.Value<int?>("KeySoundStrength") ?? Settings.KeySoundStrength, 0, 100);
                    Settings.KeySoundDynamics = Mathf.Clamp(ints.Value<int?>("KeySoundDynamics") ?? Settings.KeySoundDynamics, 0, 100);
                    Settings.KeySoundRecoveryMs = Mathf.Clamp(ints.Value<int?>("KeySoundRecoveryMs") ?? 240, 10, 1000);
                    Settings.KeySoundRelease = Mathf.Clamp(ints.Value<int?>("KeySoundRelease") ?? Settings.KeySoundRelease, 0, 100);
                    Settings.KeySoundInterval = Mathf.Clamp(ints.Value<int?>("KeySoundInterval") ?? Settings.KeySoundInterval, 35, 450);
                    Settings.MicrophoneOffset = ints.Value<int?>("MicrophoneOffset") ?? Settings.MicrophoneOffset;
                    Settings.EffectRemoverCameraZoomScale = ints.Value<float?>("EffectRemoverCameraZoomScale") ?? Settings.EffectRemoverCameraZoomScale;
                    Settings.RenderWidth = Mathf.Clamp(ints.Value<int?>("render_width") ?? Settings.RenderWidth, 320, 7680);
                    Settings.RenderHeight = Mathf.Clamp(ints.Value<int?>("render_height") ?? Settings.RenderHeight, 240, 4320);
                    Settings.RenderFps = Mathf.Clamp(ints.Value<int?>("render_fps") ?? Settings.RenderFps, 15, 480);
                    int simulationFps = ints.Value<int?>("render_simulation_fps") ?? Settings.RenderSimulationFps;
                    Settings.RenderSimulationFps = simulationFps <= 0 ? 0 : Mathf.Clamp(simulationFps, 15, 480);
                    Settings.RenderFixedSeed = ints.Value<bool?>("render_fixed_seed") ?? Settings.RenderFixedSeed;
                    Settings.RenderSeed = ints.Value<int?>("render_seed") ?? Settings.RenderSeed;
                    // 旧配置：render_encoder=3 表示「纯 CPU」，且当时没有 render_hardware。
                    // 迁移必须发生在 clamp 之前，否则 3 会先被压成 2（Quality），
                    // 玩家「纯 CPU」的意图静默丢失。只在没有 render_hardware 键时迁移，
                    // 避免覆盖玩家后来显式选择的后端。
                    int? rawEncoder = ints.Value<int?>("render_encoder");
                    int? rawHardware = ints.Value<int?>("render_hardware");
                    if (rawHardware == null && rawEncoder == 3)
                    {
                        Settings.RenderHardware = 4;      // Cpu
                        Settings.RenderEncoderMode = 2;   // Quality
                        Debug.Log("[SpectreReplay] 旧配置 render_encoder=3 已迁移为 CPU 后端");
                    }
                    else
                    {
                        Settings.RenderEncoderMode = Mathf.Clamp(rawEncoder ?? Settings.RenderEncoderMode, 0, 2);
                        // 越界值不要 clamp 到 CPU：那会静默掉一个数量级的性能。
                        // 非法后端回 Auto，并留日志。
                        int hardwareValue = rawHardware ?? Settings.RenderHardware;
                        if (hardwareValue < 0 || hardwareValue > 4)
                        {
                            Debug.LogWarning("[SpectreReplay] 配置 render_hardware 非法（" + hardwareValue + "），回退 Auto");
                            hardwareValue = 0;
                        }
                        Settings.RenderHardware = hardwareValue;
                    }
                    Settings.RenderQualityMode = Mathf.Clamp(ints.Value<int?>("render_quality") ?? Settings.RenderQualityMode, 0, 3);
                    // 新增编码参数：旧配置缺键时用默认值（H.264 + ABR），保持升级前行为。
                    Settings.RenderVideoCodec = Mathf.Clamp(ints.Value<int?>("render_video_codec") ?? Settings.RenderVideoCodec, 0, 2);
                    Settings.RenderRateControl = Mathf.Clamp(ints.Value<int?>("render_rate_control") ?? Settings.RenderRateControl, 0, 3);
                    Settings.RenderCrf = Mathf.Clamp(ints.Value<int?>("render_crf") ?? Settings.RenderCrf, 0, 51);
                    Settings.RenderCqp = Mathf.Clamp(ints.Value<int?>("render_cqp") ?? Settings.RenderCqp, 0, 51);
                    Settings.RenderBitrateMbps = Mathf.Clamp(ints.Value<int?>("render_bitrate_mbps") ?? Settings.RenderBitrateMbps, 0, 160);
                    Settings.RenderPreset = Mathf.Clamp(ints.Value<int?>("render_preset") ?? Settings.RenderPreset, 0, 10);
                    // 旧 CpuOnly 的 auto preset 是 veryfast；迁成 Quality 后会变成 fast。
                    // 固定旧默认而不是静默改变速度/体积；显式 preset 按玩家选择保留。
                    if (rawHardware == null && rawEncoder == 3 && Settings.RenderPreset == 0)
                        Settings.RenderPreset = 3;
                    Settings.RenderOutputFormat = Mathf.Clamp(ints.Value<int?>("render_output_format") ?? Settings.RenderOutputFormat, 0, 3);
                    Settings.RenderOutputProfile = Mathf.Clamp(ints.Value<int?>("render_output_profile") ?? Settings.RenderOutputProfile, 0, 1);
                    Settings.RenderBga = ints.Value<bool?>("render_bga") ?? Settings.RenderBga;
                    Settings.RenderGainDb = Mathf.Clamp(ints.Value<int?>("render_gain_db") ?? Settings.RenderGainDb, -60, 12);
                    Settings.RenderControlEnabled = ints.Value<bool?>("render_control_enabled") ?? Settings.RenderControlEnabled;
                    // 旧配置没有这个键：缺省时**跟随渲染格式**，保持升级前的行为
                    // （升级前转换用的就是 RenderOutputFormat）。
                    Settings.ConvertTarget = Mathf.Clamp(ints.Value<int?>("convert_target") ?? Settings.RenderOutputFormat, 0, 3);
                    Settings.RenderCaptureMode = Mathf.Clamp(ints.Value<int?>("render_capture_mode") ?? Settings.RenderCaptureMode, 0, 1);
                    Settings.RenderTailSeconds = Mathf.Clamp(ints.Value<float?>("render_tail") ?? Settings.RenderTailSeconds, 0f, 15f);
                    Settings.RenderOn = ints.Value<bool?>("render_on") ?? Settings.RenderOn;
                    Settings.RenderCursorOn = ints.Value<bool?>("render_cursor_on") ?? Settings.RenderCursorOn;
                    Settings.Render10Bit = ints.Value<bool?>("render_10bit") ?? Settings.Render10Bit;
                    Settings.RenderHdr10 = ints.Value<bool?>("render_hdr10") ?? Settings.RenderHdr10;
                    if (ints["render_overlay_exclude_types"] != null)
                        Settings.RenderOverlayExcludeTypes = ParseOverlayTypes(ints["render_overlay_exclude_types"]);
                    Settings.RenderStopOn = ints.Value<bool?>("render_stop_on") ?? Settings.RenderStopOn;
                    // 键值不 Clamp：它是 KeyCode 数值域，合法集合由 Enum.IsDefined
                    // 在轮询处把关（见 VideoRenderJob.StopRequestedByHotkey）。
                    // Clamp 到某个区间反而会把手改配置里的怪值悄悄改成另一个**看似正常**的键。
                    Settings.RenderStopKey = ints.Value<int?>("render_stop_key") ?? Settings.RenderStopKey;
                    // -1 = 跟随游戏校准，0..500 = 显式毫秒；手改的越界值夹回合法域，
                    // 避免「配置里写 99999、滑条显示不出」的悬空状态。
                    Settings.RenderAudioOffsetMs = Mathf.Clamp(ints.Value<int?>("render_audio_offset_ms") ?? Settings.RenderAudioOffsetMs, -1, 500);
                    Settings.NotificationSeconds = Mathf.Clamp(ints.Value<float?>("notification_seconds") ?? Settings.NotificationSeconds, 1f, 10f);
                    // 0-5 对应 Toast.Pos 的六个锚点；追加新位置时同步扩展上界。
                    Settings.NotificationPos = Mathf.Clamp(ints.Value<int?>("notification_pos") ?? Settings.NotificationPos, 0, 5);
                }
            }
            catch (Exception ex)
            {
                failures.Add("Ints: " + ex.Message);
                Debug.Log("[SpectreReplay] 配置分区 \"Ints\" 载入失败（其余分区不受影响）: " + ex.Message);
            }
            try
            {
                var strs = json["Strings"];
                ValidateConfigSection(strs, "Strings", typeof(StringsData));
                if (strs != null)
                {
                    // Flat OutputDir has already been normalized into Strings above. Keep
                    // unknown config fields intact and use the existing atomic migration write.
                    if (Main.LegacyPaths is LegacyDataPaths paths)
                    {
                        foreach (string key in new[] { "savepath", "render_output_dir" })
                        {
                            string original = strs.Value<string>(key);
                            string updated = paths.Relocate(original);
                            if (updated == original) continue;
                            strs[key] = updated;
                            migrated = true;
                        }
                    }
                    Settings.SavePath = strs.Value<string>("savepath") ?? Settings.SavePath;
                    Settings.InputedKey = strs.Value<string>("inputedKey") ?? Settings.InputedKey;
                    Settings.CurrLanguage = strs.Value<string>("currlanguage") ?? Settings.CurrLanguage;
                    Settings.MicrophoneDeviceName = strs.Value<string>("microphone_device_name") ?? Settings.MicrophoneDeviceName;
                    Settings.KeyCodeConvert = strs.Value<string>("key_code_convert") ?? Settings.KeyCodeConvert;
                    Settings.RenderOutputDir = strs.Value<string>("render_output_dir") ?? Settings.RenderOutputDir;
                }
            }
            catch (Exception ex)
            {
                failures.Add("Strings: " + ex.Message);
                Debug.Log("[SpectreReplay] 配置分区 \"Strings\" 载入失败（其余分区不受影响）: " + ex.Message);
            }
            try
            {
                var strLists = json["StringLists"];
                ValidateConfigSection(strLists, "StringLists", typeof(StringListsData));
                if (strLists != null)
                {
                    var kbKeys = strLists["allowed_keyboard_special_keys"]?.ToObject<HashSet<string>>();
                    if (kbKeys != null)
                        Settings.AllowedKeyboardSpecialKeys = kbKeys;
                    var asyncKeys = strLists["allowed_async_special_keys"]?.ToObject<HashSet<string>>();
                    if (asyncKeys != null)
                        Settings.AllowedAsyncSpecialKeys = asyncKeys;
                }
            }
            catch (Exception ex)
            {
                failures.Add("StringLists: " + ex.Message);
                Debug.Log("[SpectreReplay] 配置分区 \"StringLists\" 载入失败（其余分区不受影响）: " + ex.Message);
            }
            try { settingsMigrated |= AppearanceSettings.Read(json["Appearance"], true); }
            catch (JsonException ex)
            {
                failures.Add("Appearance: " + ex.Message);
                Debug.Log("[SpectreReplay] Appearance: " + ex.Message);
            }
            // 迁移只在实际载入后落盘，不再让预验证暗中写到上一次的 configPath。
            if (!strict && migrated && failures.Count == 0)
            {
                try
                {
                    AtomicFile.WriteAllText(configPath, json.ToString(Formatting.Indented));
                    Debug.Log("[SpectreReplay] legacy config migrated atomically");
                }
                catch (Exception ex)
                {
                    // 启动继续使用已载入的值；严格调用方仍需知道迁移未能持久化。
                    failures.Add("migration_write: " + ex.Message);
                    Debug.LogWarning("[SpectreReplay] legacy config migration write failed; using loaded values: " + ex.Message);
                }
            }
            if (failures.Count != 0)
            {
                error = string.Join("; ", failures);
                return false;
            }
            if (!strict && settingsMigrated) Settings.ConfigSavePending = true;
            Debug.Log("[SpectreReplay] 配置载入成功");
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            Debug.Log("[SpectreReplay] 配置文件 JSON 解析失败（已回退默认设置）: " + ex.Message);
        }
        catch (IOException ex)
        {
            // 文件被占用/读取失败不该炸穿 mod 加载，落默认值即可
            error = ex.Message;
            Debug.Log("[SpectreReplay] 配置文件读取失败（已回退默认设置）: " + ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            // 注意：UnauthorizedAccessException **不是** IOException 的子类
            // （权限/ACL 受限的配置文件、从别的机器拷来的只读文件都会走这里）。
            // Main.Load 没有全局 try/catch，异常穿透就等于整个 mod 加载失败 ——
            // 比"用默认设置启动"严重得多，故必须单独兜住。
            error = ex.Message;
            Debug.Log("[SpectreReplay] 配置文件访问被拒（权限不足）: " + ex.Message);
        }
        catch (System.Exception ex)
        {
            // 兜底：路径非法（ArgumentException）、反序列化器内部的其他异常等。
            // 配置文件损坏/不可读时降级为默认设置，绝不让 mod 起不来。
            error = ex.Message;
            Debug.Log("[SpectreReplay] 配置载入失败（已回退默认设置）: " + ex);
        }
        return false;
    }

}
