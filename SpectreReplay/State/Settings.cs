using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using UnityEngine;

namespace SpectreReplay;

// 模组设置（纯数据）：全部持久化字段的唯一事实源 + 启动归一化（check）+ 键位重映射表。
// 界面绘制在 Pages（经 using static 引用本类字段）；落盘由 ConfigManager 负责。
public static class Settings
{
    // 回放系统总开关：false = 卸载录制/回放/保存/录像的全部补丁（生命周期清理补丁除外）
    public static bool ReplayOn = true;

    public static bool AutoSave = true;
    public static bool CompleteSave = true;
    public static bool DontSaveWhenAuto = true;
    public static bool DontSaveWhenMiss = true;
    public static bool LateSave = true;
    public static bool FailSave = false;
    public static bool Backup = true;

    // ── Steam 云同步（回放自动备份到 Steam 云端）─────────────
    // 默认开：这正是玩家要的"不担心本地文件丢失"。关掉它只是少一步云写入，
    // 本地保存路径完全不受影响。
    public static bool CloudSyncOn = true;
    // 启动时把云端有、本地没有的回放写回本地（换机器/重装后自动找回）。
    // 只回填缺失文件，从不覆盖本地已有文件。
    public static bool CloudRestoreOnLoad = true;

    public static bool ManualSave = true;
    public static bool CancelSave = true;
    // 默认关（2026-11-08 用户要求）：录键盘音要走麦克风、还会让回放体积明显
    // 变大，不该让只想录按键的玩家默认撞上授权与噪声问题。老 Configs.json
    // 里存过 true 的玩家保持原值，只有新配置/缺键时才落到这个默认。
    public static bool KeybdSoundRecordActive = false;

    /// <summary>
    /// 回放时把按键**额外**镜像到操作系统（SendInput）。
    ///
    /// <para><b>它不参与游戏判定。</b>回放期间游戏读的是 <c>RDInput</c>，已被
    /// 托管覆盖（见 <c>Patch_InputInjection</c>），镜像成不成功都不改变任何判定。
    /// 这个开关存在的唯一目的，是让那些**只读 Unity <c>Input.GetKey</c> 的
    /// 第三方键位显示模组**也能看到回放的按键——它们既收不到托管状态，
    /// 也收不到 SkyHook 广播。</para>
    ///
    /// <para><b>默认关</b>：它真的朝系统发按键事件，可能和录屏/按键精灵一类软件
    /// 抢键盘；而且只在游戏窗口聚焦时有效（<c>Application.isFocused</c>），
    /// 切出去就静默失效。需要的人自己开。</para>
    ///
    /// <para>历史上的 <c>ManagedInput.DisableSendInput</c> 常量就是它：
    /// 当时用 <c>const true</c> 写死关闭，现在改为玩家可选。判别逻辑没变——
    /// 只在「回放中 + 窗口聚焦」时镜像。</para>
    /// </summary>
    public static bool MirrorInputToOS = false;

    public static bool KeyConvertEnabled = false;
    /// <summary>
    /// **只模拟映射列表中的按键。**
    ///
    /// 开启（且 <see cref="KeyConvertEnabled"/> 也开）时，映射表里没有的键
    /// 一律不产生输入——只用手柄/宏键盘的几个键打谱时，屏蔽掉其余按键。
    /// 关掉时表外的键照常按原样使用。
    ///
    /// 默认 <c>false</c>：它会让大量按键**静默失效**，必须是玩家自己选的。
    /// 与 <see cref="KeyConvertEnabled"/> 一样，改动后要调
    /// <see cref="BuildKeyCodeConvertTable"/> 重建表，否则当场不生效。
    /// </summary>
    public static bool LimitKey = false;
    public static bool GetDataFromAsyncInput = false;

    /// <summary>
    /// 游戏底部提示条（Notification 弹窗）的**基础停留秒数**。
    ///
    /// <para>本模组所有提示都从这里派生：普通提示 = 该值，需要多留一会儿的提示
    /// = 该值 + 调用点给的差量（见 <see cref="NotificationDuration"/>）。默认 3 秒——
    /// 正是改造前硬编码的那个基数，所以调这个值不会让既有提示的观感突变，
    /// 只是把"多久收起"交给玩家。</para>
    ///
    /// <para>改它的入口在「关于」页（那里是纯界面偏好的归处，不掺录制/回放行为）。</para>
    /// </summary>
    public static float NotificationSeconds = 3f;

    /// <summary>
    /// 提示卡出现位置：0=右上，1=顶部中央，2=底部中央，3=左上，4=右下，5=左下。
    /// 改入口在「关于」页，和提示时长同一组。
    /// </summary>
    // 默认左上：既避开中央画面，也和新 UI 的首屏阅读方向一致。
    public static int NotificationPos = 3;

    /// <summary>
    /// 提示条时长解析：基础值 + <paramref name="extra"/> 秒。
    ///
    /// 用"基础 + 差量"而不是给每个调用点留一个绝对秒数：玩家把基础调成 6 秒时，
    /// 那句要读两行的错误提示应当跟着变成 8 秒，而不是原地停在 5 秒——
    /// 否则"我明明调大了，怎么这条还是很快就没了"会变成一个查不出来的坑。
    /// </summary>
    internal static float NotificationDuration(float extra = 0f)
        => Mathf.Clamp(NotificationSeconds + extra, 0.5f, 30f);

    /// <summary>
    /// 独立设置窗口的开关键（默认 F8）。可在「录制 → 快捷键」中重新绑定。
    /// </summary>
    public static int WindowButton = 289;

    // 独立设置窗口的屏幕位置（-1 = 尚未手动拖动，使用居中默认值）。
    // 用设置文件而不是 PlayerPrefs，保证卸载/换机器时仍可恢复。
    public static float WindowX = -1f;
    public static float WindowY = -1f;
    // 独立设置窗口的自定义尺寸（0 = 未调整，用默认 WindowW/H）。
    // 与 WindowX/Y 同一套持久化通道（Configs.json），不落盘的调整没有意义。
    public static float WindowWOverride = 0f;
    public static float WindowHOverride = 0f;
    public static int SaveButton = 290;
    public static int CancelSaveButton = 291;
    public static int KeybdSoundVolume = 10;
    public static int MicrophoneOffset = 0;

    // 0 关闭，1 仅缺少可播放的录音时补音，2 始终使用模拟音。
    public static int KeySoundMode = 0;
    public static int KeySoundStyle = 0;
    public static int KeySoundVolume = 65;
    public static int KeySoundOffsetMs = 0;
    public static int KeySoundStrength = 75;
    public static int KeySoundDynamics = 60;
    public static int KeySoundRecoveryMs = 240;
    public static int KeySoundRelease = 45;
    public static int KeySoundInterval = 125;

    /// <summary>
    /// 键盘音嵌入回放时是否用「极限」档（8 kHz / 约 4 KB/s）。
    ///
    /// <para>开：负载体积减半，音质略降（实测 SNR 18.4 dB，扫频段 19.7 dB）；
    /// 关：默认「均衡」档（16 kHz / 约 8 KB/s，SNR 19.7 dB）。</para>
    ///
    /// <para><b>默认 false。</b>实际体积取决于全零静音块的占比。持续有底噪的录音
    /// 更接近上述速率，特别在意回放体积的玩家可以切换到极限档。</para>
    /// </summary>
    public static bool KeybdSoundCompact = false;

    public static string SavePath = "";
    public static string InputedKey = "";
    public static string CurrLanguage = "";
    public static string MicrophoneDeviceName = "";
    public static string KeyCodeConvert = "";

    public static bool AlwaysShowMaxUsedKeys = false;

    // 结算/回放面板的「3.3.1 口径」精准度标注（默认开：功能本体就是为看这个
    // 数字而加的）。持久化见 ConfigManager，开关行在回放页。
    public static bool CrossEraAccuracy = true;

    // 编辑器/独立游玩及死亡重开后隐藏默认装饰占位图；保留旧配置键，独立于回放与去特效。
    public static bool FixEditorDecorationPlaceholders = true;

    // ── Special keys filter ─────────────────────────────
    public static HashSet<string> AllowedKeyboardSpecialKeys = new();
    public static HashSet<string> AllowedAsyncSpecialKeys = new();

    // ── EffectRemover settings ──────────────────────────
    // **默认关**（上游是 true，这里有意偏离）。它是唯一会改到**关卡内容本身**
    // 的功能：打开后进关看到的谱面已经不是原谱，而玩家是来录制/回放的，
    // 不是来改谱的。默认开会让「我只是想录一局」的人先撞上一次莫名其妙的
    // 谱面变形，且他不会想到是新装的模组干的。要用的人自己在「去特效」页开。
    public static bool EffectRemoverOn = false;
    public static bool EffectRemoverEnableSave = false;

    public static bool EffectRemoverFilters = true;
    public static bool EffectRemoverAdvancedFilters = true;
    public static bool EffectRemoverParticles = true;
    public static bool EffectRemoverDecorations = true;
    public static bool EffectRemoverBackgrounds = true;
    public static bool EffectRemoverCameras = false;
    public static bool EffectRemoverRepeatEvents = false;
    public static bool EffectRemoverFrameRate = true;
    public static bool EffectRemoverHitSounds = true;
    public static bool EffectRemoverCheckpoints = false;
    public static bool EffectRemoverInputEvents = false;
    public static bool EffectRemoverPlanetOrbit = false;
    public static bool EffectRemoverPlanetScale = false;
    public static bool EffectRemoverPlanetRadius = false;
    public static bool EffectRemoverTrackAnimations = false;
    public static bool EffectRemoverTrackPositions = false;
    public static bool EffectRemoverTrackMoves = true;
    public static bool EffectRemoverTrackColors = true;
    public static bool EffectRemoverHoldSounds = false;
    public static bool EffectRemoverHideIcons = false;
    public static bool EffectRemoverRemoveAllDecorations = true;
    public static bool EffectRemoverResetTrackOpacity = false;
    public static bool EffectRemoverResetTrackAnimation = false;
    public static bool EffectRemoverResetTrackColor = true;
    public static bool EffectRemoverSetCameraZoom = false;
    public static float EffectRemoverCameraZoomScale = 250f;

    public static bool TimelineOn = true;
    public static float TimelinePosX = 0f;
    public static float TimelinePosY = -68f;
    public static float TimelineWidth = 960f;

    public static bool RenderOn = true;
    public static int RenderCaptureMode = 1;  // 0 纯净相机 1 游戏画面(含UI)
    public static int RenderWidth = 1920;
    public static int RenderHeight = 1080;
    public static int RenderFps = 60;
    // 0 follows output FPS, preserving existing configurations and render timing.
    public static int RenderSimulationFps = 0;
    public static bool RenderFixedSeed = false;
    public static int RenderSeed = 1;
    public static int RenderEncoderMode = 0;   // 速度/画质：0 自动 1 最快 2 质量
    public static int RenderQualityMode = 1;   // 画质档：0 低 1 标准 2 高 3 极致
    // 硬件后端：0 自动 1 NVENC 2 QSV 3 AMF 4 强制 CPU。
    // 与 RenderEncoderMode 分离：前者只决定速度/画质，后者只决定后端。
    public static int RenderHardware = 0;
    // 视频编码：0 H.264（默认，保持旧成片兼容）1 H.265 2 AV1。WebM 容器强制 VP9，
    // 这个值只在 mp4/mkv/mov 生效。AV1 软件优先 SVT，退回 libaom；硬件按可用性。
    public static int RenderVideoCodec = 0;
    // 10-bit SDR：ARGB64 采集 + yuv420p10le / BT.709，减少渐变 banding。
    // 不保留 >1.0 的超白（HDR10 是 2B-2 的独立转换链）；光标叠加在此模式禁用。
    public static bool Render10Bit;
    // HDR10：ARGBHalf 采集 + zscale(sRGB→PQ, BT.709→BT.2020) + x265 HDR10。
    // 仅 H.265 + CleanCamera；光标叠加禁用。源是 Gamma/sRGB，>1.0 按 sRGB 曲线解析延拓。
    public static bool RenderHdr10;
    // 纯净相机 overlay 排除：按组件类型全名/短名匹配；空 = 自动接管。
    // 不手填 GameObject 名——运行时对象名不稳定，组件类型更可靠。
    public static List<string> RenderOverlayExcludeTypes = new();
    // 码率控制：0 ABR（目标码率）1 CRF（质量）2 CQP（量化）3 CBR（恒定码率）。
    // CRF/CQP 的数值域与 x264/x265 一致；WebM 的 VP9 只支持 ABR/CRF，CQP/CBR 会
    // 自动退回 ABR（见 VideoEncoder.EncoderArguments）。
    public static int RenderRateControl = 0;
    public static int RenderCrf = 20;
    public static int RenderCqp = 23;
    // 目标码率（Mbps）。0 = 按分辨率/帧率/画质档自动估算；>0 = 玩家显式覆盖。
    public static int RenderBitrateMbps = 0;
    // 软件编码预设：0 = 按画质档自动；1..10 = ultrafast..placebo。
    // NVENC/VP9 不使用这个值（它们有自己的 preset 映射）。
    public static int RenderPreset = 0;
    public static int RenderOutputFormat = 0;  // 输出容器：0 mp4 1 mkv 2 webm 3 mov（见 VideoEncoder.OutContainer）
    public static int RenderOutputProfile;
    public static bool RenderBga;
    public static int RenderGainDb;
    public static bool RenderControlEnabled;
    public static int ConvertTarget = 0;       // 转换目标容器：0 mp4 1 mkv 2 webm 3 mov
    public static float RenderTailSeconds = 3f;
    public static bool RenderCursorOn = false;
    // 是否允许在渲染途中按一个快捷键**提前结束**，把「从开始渲染到按键那一刻」
    // 的画面导出——也就是渲染不再受回放文件长度限制。
    //
    // **默认关**（理由与 RenderCursorOn 同一类）：它会改变成片的长度。开着时
    // 一按那个键，视频就在那里结束；默认语义仍应是「整份回放录完」，要提前
    // 结束得玩家自己打开并指定按键——否则一句「这视频怎么短了」无从解释。
    public static bool RenderStopOn = false;
    // 提前结束键（KeyCode 数值，与 SaveButton / CancelSaveButton 同一域）。
    // 290 / 291 已被录制页的「保存 / 取消保存」占用，这里取 292（F11）：避开
    // 它们，也避开游戏常用的字母区与 Esc（Esc 是各处的取消键）。
    public static int RenderStopKey = 292;
    public static string RenderOutputDir = ""; // 留空 = SavePath/RenderVideos
    // 音画偏移（毫秒）：-1 = 跟随游戏校准，≥0 = 显式覆盖（0..500，与界面滑条同域）。
    //
    // **为什么要跟着校准走。** 实机游玩时游戏内部视觉时间轴比音频时间轴滞后校准量
    // （inputOffset）——这个滞后已被玩家的扬声器/耳机延迟补偿抵消，所以实机看起来
    // 是准的。离线渲染没有那道硬件补偿，校准会原样烧进成片：音频比画面提前校准那么
    // 多（用户实测 inputOffset=120ms，第一击的处理帧比预期晚 ~150ms）。合成时把混音
    // 轨平移校准量（歌曲/键盘音/打击音一起动，保持相对关系）即可复现实机观感；
    // 显式覆盖留给不想跟随校准的玩家（0 = 完全对齐，不要实机滞后）。
    public static int RenderAudioOffsetMs = -1;

    // 键位重映射：list 为持久化 JSON 源（KeyCodeConvert），array 为运行时映射表
    internal static List<KeyValuePair<ushort, ushort>> key_code_convert_list = new List<KeyValuePair<ushort, ushort>>();
    internal static ushort[] key_code_convert = new ushort[256];

    // —— 数据初始化助手 ————————————————————————————

    internal static Color[] FillColor(Color c)
    {
        var arr = new Color[6];
        for (int i = 0; i < arr.Length; i++)
            arr[i] = c;
        return arr;
    }

    // —— 启动归一化 / 键表构建 ————————————————————————

    /// <summary>
    /// 把 <see cref="key_code_convert_list"/> 这张「码位 → 目标键」的对照表展开成
    /// 256 项查找表 <see cref="key_code_convert"/>，供录制/回放每帧按码位索引。
    ///
    /// 三种末态：
    ///   · 功能关闭 → 恒等表（num → num），等于不改写任何键；
    ///   · 功能开启 → 表内条目取映射值，表外按 <see cref="LimitKey"/> 决定
    ///     「不模拟(0)」还是恒等；
    ///   · 中间态 0xFFFF 只是「尚未赋值」的哨兵，返回前保证被消干净（见方法末尾）。
    ///
    /// 名字用 PascalCase 并直述行为。原名 <c>BuildKeyCodeConvertTable</c> 是上游
    /// Spectre 的 snake_case 写法，改名属纯标识符重构（wire 与行为未动）；
    /// port-diff 的 $renameFold 已登记折回，移植比对不受影响。
    /// </summary>
    internal static void BuildKeyCodeConvertTable()
    {
        key_code_convert = new ushort[256];

        if (!KeyConvertEnabled)
        {
            for (ushort num = 0; num < 256; num++)
                key_code_convert[num] = num;
            return;
        }

        // 先全部标成「尚未赋值」。注意这里**不能**直接填 0：0 是「不模拟」。
        for (int i = 0; i < 256; i++)
            key_code_convert[i] = 0xFFFF;

        foreach (KeyValuePair<ushort, ushort> item in key_code_convert_list)
        {
            // 两端都必须落在键码域内：配置 JSON 手写可注入越界值，
            // 回放侧会拿映射结果去索引（CurrKeyState / 键表），越界直接抛。
            // 不合法条目保持 0xFFFF，交给下面的兜底决定。
            if (item.Key < 256 && item.Value < 256)
                key_code_convert[item.Key] = item.Value;
        }

        for (ushort num = 0; num < 256; num++)
        {
            if (key_code_convert[num] != 0xFFFF) continue;
            // 表外：限制模式下一律不模拟，否则恒等。
            // 0 与 27(Esc) 在回放侧本来就跳过，所以「不模拟」用 0 表达最省事，
            // 且不会额外吞掉一颗本来就不该被模拟的键。
            key_code_convert[num] = LimitKey ? (ushort)0 : num;
        }
    }

    internal static void checklang()
    {
        LocalizationManager.GetLanguages();
    }

    // 启动时兜底：保存路径/语言/麦克风/键表缺省值补齐与解析
    internal static void check(string path = "")
    {
        SavePath = string.IsNullOrEmpty(SavePath) ? path : SavePath;
        bool microphoneSettingsChanged = false;
        // 提示卡锚点跟配置同步（ConfigManager 只读进 Settings，绘制侧读 Toast.Pos）。
        Ui.Toast.Pos = NotificationPos;
        if (!string.IsNullOrEmpty(CurrLanguage) && CurrLanguage.StartsWith("lang:", StringComparison.Ordinal))
        {
            string manual = CurrLanguage.Substring(5);
            if (LocalizationManager.langCodeToLanguage.ContainsKey(manual))
            {
                Ui.Loc.OverrideLanguage = manual;
            }
            else
            {
                Ui.Loc.OverrideLanguage = "";
                CurrLanguage = LocalizationManager.GetLangCode(RDString.language);
            }
        }
        else
        {
            Ui.Loc.OverrideLanguage = "";
            CurrLanguage = string.IsNullOrEmpty(CurrLanguage) ? LocalizationManager.GetLangCode(RDString.language) : CurrLanguage;
        }
        Ui.Loc.RefreshLanguage();
        LocalizationManager.GetLanguages();
        // 每次 check 只取一份设备快照：None / 旧设备名都会切到当前可用设备；
        // 完全无设备时保留明确的 None 并关掉录音项，避免热路径每半秒重试。
        string previousMicrophone = MicrophoneDeviceName;
        bool previousRecordSetting = KeybdSoundRecordActive;
        string[] microphones = Microphone.devices;
        string selectedMicrophone = AudioRecorder.ResolveConfiguredDevice(
            MicrophoneDeviceName, microphones, persist: false);
        MicrophoneDeviceName = selectedMicrophone ?? "None";
        if (selectedMicrophone == null)
            KeybdSoundRecordActive = false;
        // 云端恢复与设备失效都可能绕过设置页的关闭回调，此时 clip 可能已经释放。
        if (!KeybdSoundRecordActive) AudioRecorder.DisableKeyboardRecording();
        microphoneSettingsChanged = !string.Equals(previousMicrophone, MicrophoneDeviceName, StringComparison.Ordinal)
            || previousRecordSetting != KeybdSoundRecordActive;
        if (string.IsNullOrEmpty(KeyCodeConvert))
        {
            key_code_convert_list = new List<KeyValuePair<ushort, ushort>>();
            KeyCodeConvert = JsonConvert.SerializeObject(key_code_convert_list, Formatting.Indented);
        }
        else
        {
            try
            {
                key_code_convert_list = JsonConvert.DeserializeObject<List<KeyValuePair<ushort, ushort>>>(KeyCodeConvert);
            }
            catch
            {
                key_code_convert_list = new List<KeyValuePair<ushort, ushort>>();
                KeyCodeConvert = JsonConvert.SerializeObject(key_code_convert_list, Formatting.Indented);
            }
            key_code_convert_list ??= new List<KeyValuePair<ushort, ushort>>();
        }
        // 提示条停留时长：手改配置文件可能写进 0 或 999。夹到有意义区间——
        // 0 秒等于「弹出来看不见」，999 秒则永不消失，两种都像模组坏了。
        NotificationSeconds = Mathf.Clamp(NotificationSeconds, 1f, 10f);
        // 热键：手改配置可能写进任意整数。直接 (KeyCode)int 会得到一个未定义键，
        // 表现为「按了没反应」且日志里没有线索。逐个校验，非法值回退默认并告警。
        // 面板键不允许 None：None 会让玩家再也打不开设置页。
        WindowButton = NormalizeHotkey(WindowButton, 289, "WindowButton", disallowNone: true);
        SaveButton = NormalizeHotkey(SaveButton, 290, "SaveButton", disallowNone: false);
        CancelSaveButton = NormalizeHotkey(CancelSaveButton, 291, "CancelSaveButton", disallowNone: false);
        RenderStopKey = NormalizeHotkey(RenderStopKey, 292, "RenderStopKey", disallowNone: false);
        // 编码参数：手改配置可能写进越界值。x264/x265 的 CRF/CQP 域是 0..51，
        // 码率上限按 160 Mbps 收（4K 高帧率也够用），预设只接受已知的 10 档。
        RenderOutputProfile = Mathf.Clamp(RenderOutputProfile, 0, 1);
        RenderGainDb = Mathf.Clamp(RenderGainDb, -60, 12);
        RenderVideoCodec = Mathf.Clamp(RenderVideoCodec, 0, 2);
        RenderEncoderMode = Mathf.Clamp(RenderEncoderMode, 0, 2);
        RenderHardware = Mathf.Clamp(RenderHardware, 0, 4);
        RenderRateControl = Mathf.Clamp(RenderRateControl, 0, 3);
        RenderCrf = Mathf.Clamp(RenderCrf, 0, 51);
        RenderCqp = Mathf.Clamp(RenderCqp, 0, 51);
        RenderBitrateMbps = Mathf.Clamp(RenderBitrateMbps, 0, 160);
        RenderPreset = Mathf.Clamp(RenderPreset, 0, 10);
        // overlay 排除类型：去空、去重、限长；非法项不影响其它项。
        if (RenderOverlayExcludeTypes == null)
            RenderOverlayExcludeTypes = new List<string>();
        RenderOverlayExcludeTypes = RenderOverlayExcludeTypes
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToList();
        checklang();
        BuildKeyCodeConvertTable();
        // 这里不能有 `== 0xFFFF → num` 的兜底：BuildKeyCodeConvertTable 已保证末态
        // 没有 0xFFFF（限制模式填 0、否则填恒等），多一道会把「0 = 不模拟」
        // 整个盖成恒等映射。
        SpectreState.save_button = (KeyCode)SaveButton;
        SpectreState.cancel_save_button = (KeyCode)CancelSaveButton;
        if (microphoneSettingsChanged)
            CommitSafe();
    }

    /// <summary>热键归一化：必须是已定义的 KeyCode；非法时回退默认并留日志。</summary>
    private static int NormalizeHotkey(int value, int fallback, string name, bool disallowNone)
    {
        bool defined = Enum.IsDefined(typeof(KeyCode), value);
        if (defined && (!disallowNone || value != 0))
            return value;
        Debug.LogWarning("[SpectreReplay] 配置热键 " + name + " 非法（" + value
            + "），已回退默认值 " + fallback);
        return fallback;
    }

    // 已迁移但尚未写回的配置，或上一次未保存成功的编辑。
    internal static bool ConfigSavePending;

    /// <summary>保存当前设置；若本次写盘失败，下次关窗时再试。</summary>
    internal static void CommitSafe()
    {
        try
        {
            if (Main.Loader == null) return;
            ConfigSavePending = !ConfigManager.SaveConfigs(System.IO.Path.Combine(Main.Loader.Path, "Configs.json"));
        }
        catch (System.Exception ex)
        {
            ConfigSavePending = true;
            UnityEngine.Debug.LogWarning("[SpectreReplay] 设置保存失败：" + ex.Message);
        }
    }

}
