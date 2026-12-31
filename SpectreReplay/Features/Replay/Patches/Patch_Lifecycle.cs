// 共享库：SpectrePatch 属性 / PatchType / PropertyAccessor / PatchPriority
global using SpectreReplay.PatchShared;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using HarmonyLib;
using SpectreReplay.Features.Compat;
using UnityEngine;
using UnityEngine.SceneManagement;
using SpectreReplay.API;
using static SpectreReplay.SpectreState;

namespace SpectreReplay.Features.Replay;

internal static class Patch_RecordingPauseBoundary
{
    // audioPaused 的 setter 直接切换 AudioListener.pause。进入时先取未冻结的时钟，
    // 恢复时等音频解冻后再关区间；暂停期间 controller 不再调用 UpdateInput。
    [SpectrePatch(typeof(scrController), "audioPaused", PatchType.Prefix, PropertyAccessor.Set, Feature = FeatureKeys.Replay)]
    internal static void Prefix(bool value)
    {
        if (value) AsyncKeyRecorder.SetGameplayPaused(true);
    }

    [SpectrePatch(typeof(scrController), "audioPaused", PatchType.Postfix, PropertyAccessor.Set, Feature = FeatureKeys.Replay)]
    internal static void Postfix(bool value)
    {
        if (!value) AsyncKeyRecorder.SetGameplayPaused(false);
    }

    [SpectrePatch(typeof(scrConductor), "Update", PatchType.Postfix, Feature = FeatureKeys.Replay)]
    internal static void ConductorUpdatePostfix() => AsyncKeyRecorder.SampleGameplayPause();
}

internal static class Patch_TimelineMusicSchedule
{
    [SpectrePatch(typeof(scrConductor), "StartMusic", PatchType.Prefix)]
    private static void Prefix(scrConductor __instance, ref Action onSongScheduled)
        => TimelineController.ScheduleSeek(__instance, ref onSongScheduled);
}

internal static class Patch_TimelineEditorSpeed
{
    [SpectrePatch(typeof(scnEditor), nameof(scnEditor.RemakePath), PatchType.Prefix)]
    internal static void Prefix(scnEditor __instance, bool applyEventsToFloors)
    {
        // Play 调用 RemakePath(false)，编辑谱面时的普通重建不应消耗待跳转请求。
        if (!applyEventsToFloors) TimelineController.ApplyEditorSpeedBeforePath(__instance);
    }
}

internal static class Patch_TimelineGameStart
{
    [SpectrePatch(typeof(scnGame), nameof(scnGame.Play), PatchType.Prefix)]
    internal static void Prefix(scnGame __instance, ref int seqID)
    {
        OpenReplayLevel.ApplyGameStart(__instance, ref seqID);
        TimelineController.ApplyGameStartFloor(__instance, ref seqID);
    }
}

// 总开关关闭时回放页仍允许载入和直达。直达请求的生命周期与输入注入开关独立。
internal static class Patch_ReplayGameLoad
{
    [SpectrePatch(typeof(scnGame), nameof(scnGame.LoadAndPlayLevel), PatchType.Prefix)]
    internal static void Prefix(scnGame __instance, string levelPath) => OpenReplayLevel.BeginGameLoad(__instance, levelPath);

    [SpectrePatch(typeof(scnGame), nameof(scnGame.RemakePath), PatchType.Postfix)]
    internal static void Postfix(scnGame __instance, bool applyEventsToFloors, bool remakeLevel)
    {
        if (!applyEventsToFloors && remakeLevel) OpenReplayLevel.PrepareGamePath(__instance);
    }

    [SpectrePatch(typeof(scnGame), nameof(scnGame.Play), PatchType.Postfix)]
    internal static void PlayPostfix(scnGame __instance, bool __result)
    {
        if (!__result) OpenReplayLevel.RejectGameStart(__instance);
    }

    [SpectrePatch(typeof(scnGame), nameof(scnGame.LoadAndPlayLevel), PatchType.Finalizer)]
    internal static Exception Finalizer(scnGame __instance, bool __result, Exception __exception)
    {
        // 即使回退或通知本身失败，也要让原始加载异常及堆栈继续交给游戏。
        try { OpenReplayLevel.FinishGameLoad(__instance, __result, __exception); }
        catch (Exception ex) { Debug.LogException(ex); }
        return __exception;
    }
}

internal static class Patch_ReplayCheckpointProgress
{
    [SpectrePatch(typeof(scrMistakesManager), nameof(scrMistakesManager.LoadCheckpointProgress), PatchType.Prefix)]
    internal static bool Prefix() => !OpenReplayLevel.ConsumeOfficialRequest();
}

// r152 保存与放弃共用 DoQuitAction。只有保存按钮会经过 SaveAndQuit。
internal static class Patch_ReplayEditorSave
{
    internal static scnEditor Saving { get; private set; }

    [SpectrePatch(typeof(scnEditor), "SaveAndQuit", PatchType.Prefix)]
    internal static void Prefix(scnEditor __instance) => Saving = __instance;

    [SpectrePatch(typeof(scnEditor), "SaveAndQuit", PatchType.Finalizer)]
    internal static Exception Finalizer(Exception __exception)
    {
        Saving = null;
        return __exception;
    }
}

// ——— scrUIController.WipeToBlack ——————————————————————————
internal class Patch_WipeToBlack
{
    [SpectrePatch(typeof(scrUIController), "WipeToBlack", PatchType.Prefix)]
    internal static void Prefix() => StopAll();
}

// ——— scnEditor.SwitchToEditMode ———————————————----———————
internal class Patch_SwitchToEditMode
{
    [SpectrePatch(typeof(scnEditor), "SwitchToEditMode", PatchType.Prefix)]
    internal static void Prefix(scnEditor __instance)
    {
        TimelineController.CancelPendingSeek();
        Features.VideoRender.VideoRender.CancelForSceneExit();
        // 编辑器试玩过关（LateSave）后退出试玩也走这条路：场景切换的三个
        // case（scnLevelSelect/scnLoading/scnTaroMenu0）在编辑器里永不经过，
        // 不在这里落盘的话 LateSaveMode 挂着的本局录制会被 StopAll 直接丢掉，
        // 唯一剩下的保存入口就是结算后手动按保存热键。
        if (LateSaveMode)
        {
            PlayActions.StopRecording();
            // 落盘和 DontSaveWhenMiss 判定都在 Stop() 内部完成；
            // 这里再显式 SaveFile 会双存（Toast ×2、事件 ×2、云同步 ×2）。
            LateSaveMode = false;
        }
        StopAll();
    }
}

// ——— scrController.Restart ——————————————————————————————————
internal class Patch_Restart
{
    [SpectrePatch(typeof(scrController), "Restart", PatchType.Prefix)]
    internal static void Prefix(scrController __instance) => StopAll();
}

// ——— scrController.QuitToMainMenu ——————————————————————————
internal class Patch_QuitToMainMenu
{
    [SpectrePatch(typeof(scrController), "QuitToMainMenu", PatchType.Prefix)]
    internal static void Prefix(scrController __instance)
    {
        TimelineController.CancelPendingSeek();
        StopAll();
    }
}

// ——— scrController.Start_Rewind ————————————————————————————
internal class Patch_StartRewind
{
    internal static string LastReject;

    internal static void ResetRejectLog() => LastReject = null;

    [SpectrePatch(typeof(scrController), "Start_Rewind", PatchType.Prefix, Feature = FeatureKeys.Replay)]
    internal static void Prefix()
    {
        // 捕获期间再来一次 Start_Rewind = 关卡被重置，时间轴锚点立即失效。
        // 不中止的话渲染会一直钉在旧锚点上，表现为「回放不动、进度条也不动」。
        // 内部自带 CaptureInProgress 守卫：启动阶段的多次 Start_Rewind 是正常的，
        // 不会被误判（那时捕获循环还没开始）。
        VideoRender.VideoRender.NotifyPlaybackRestarted();
        KeySoundCapture.Cancel();
        // 渲染期把倍速钉回回放记录值。scnEditor.Play() 在程序化调用时无条件
        // 写成 1x，而 Start_Rewind 是重开/换关的统一点——这里每轮补一次，
        // TryStartPlayback 的倍速校验才可能通过（详见 VideoRender 的说明）。
        if (VideoRender.VideoRender.Active)
            VideoRender.VideoRender.ApplySpeedOverrideTo(ADOBase.editor);
        if (Settings.KeybdSoundRecordActive && RecordMode)
        {
            // 这里原本还有两行遗留调试：Debug.Log(Settings.MicrophoneDeviceName) 和
            // Debug.Log(ValidateDevice(...))。后者为了让日志有内容又调了一遍
            // ValidateDevice，紧接着下面的条件又调一次——而 ValidateDevice 每次都要
            // 读 Microphone.devices 枚举所有输入设备，于是每次重开都多枚举一轮，
            // 外加两条无来源前缀的日志。Start_Rewind 是重开/换关/进关都会走的热路径。
            if (AudioRecorder.Instance.ValidateDevice(Settings.MicrophoneDeviceName))
                AudioRecorder.Instance.startMicrophone(Settings.MicrophoneDeviceName);
        }
    }

    [SpectrePatch(typeof(scrController), "Start_Rewind", PatchType.Postfix, Feature = FeatureKeys.Replay)]
    internal static void Postfix()
    {
        PlayActions.StopPlaying();
        PlayActions.StopRecording();
        HitLocked = false;
        Settings.checklang();

        Scene scene = SceneManager.GetActiveScene();
        Debug.Log(scene.name + " [模式] PlayMode=" + PlayMode + " RecordMode=" + RecordMode
            + " is_playing=" + is_playing + " is_recording=" + is_recording);

        switch (scene.name)
        {
            case "scnLevelSelect":
            case "scnLoading":
            case "scnTaroMenu0":
                if (!LateSaveMode) break;
                PlayActions.StopRecording();
                if (Settings.DontSaveWhenMiss)
                {
                    if (HitMarginCompat.FailCount(HitMarginCounts) == 0) SaveFile();
                }
                else SaveFile();
                LateSaveMode = false;
                break;

            default:
                if (scene.name == "scnCLS") break;

                if (PlayMode)
                {
                    TryStartPlayback();
                    break;
                }

                if (RecordMode) TryStartRecording();
                break;
        }
        // 拒播后音乐协程可能直接被重开中断，不能等它的回调清理旧跳转。
        if (!is_playing) TimelineController.CancelPendingSeek();
    }

    private static void Reject(string userMessage, string detail = null)
    {
        // 同一份原因既进日志，也留给渲染的等待阶段快速失败用。只留最后一条。
        LastReject = userMessage + (string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")");
        Debug.Log("[SpectreReplay] TryStartPlayback 拒绝: " + userMessage
            + (string.IsNullOrEmpty(detail) ? "" : " | " + detail));
        TriggerMessage(userMessage, type: NotifType.Warning);
    }

    private static void TryStartPlayback()
    {
        try
        {
            Debug.Log("[SpectreReplay] TryStartPlayback 进入（PlayMode=" + PlayMode
                + " RecordMode=" + RecordMode + " is_playing=" + is_playing + "）");
            TimelineController.RefreshCurrentLevel();
            // 起点校验必须使用当前关卡的砖数，设置页留下的标志可能来自另一张谱。
            int fullRunTotal = ADOBase.lm != null && ADOBase.lm.listFloors != null
                ? ADOBase.lm.listFloors.Count : -1;
            IsFullRun = data != null && data.StartTile.HasValue && data.EndTile.HasValue
                && data.StartTile == 0
                && fullRunTotal > 0
                && data.EndTile == fullRunTotal - 1;
            Debug.Log("[SpectreReplay] fullrun 判定: StartTile=" + data?.StartTile
                + " EndTile=" + data?.EndTile + " listFloors=" + fullRunTotal
                + " => IsFullRun=" + IsFullRun + " scene=" + SceneManager.GetActiveScene().name);
            if (!DebugMode || !debug_skip_Verification)
            {
                // fail-open 的落点（同 TryStartRecording）：核心补丁真挂不上
                // （Error 而非版本跳过）就拒绝播放——播一半断链比不播更糟。
                if (!SpectrePatchHub.IsAvailable(FeatureKeys.Replay))
                {
                    Reject(LocalizationManager.GetLocalizedText("note.patches_broken"),
                        "ReplayPatchUnavailable");
                    return;
                }
                if (DataIntegrity.Check())
                {
                    Reject(LocalizationManager.GetLocalizedText("note.play_error7"), "DataIntegrity");
                    return;
                }
                var blocks = SpectreAPI.SnapshotBlocks();
                if (blocks.Count != 0)
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var kv in blocks)
                        sb.Append(kv.Key).Append(':').Append(kv.Value).Append('\n');
                    Reject(LocalizationManager.GetLocalizedText("note.play_error8"), "BlockPlaying: " + sb);
                    return;
                }
                if (scrPlayerManager.instance.players.Count() != 1)
                {
                    Reject(LocalizationManager.GetLocalizedText("note.play_error8"),
                        "players=" + scrPlayerManager.instance.players.Count());
                    return;
                }
                if (data.IsOfficialLevel == true)
                {
                    // if (data.SceneName != SceneManager.GetActiveScene().name)
                    // {
                    //     TriggerMessage(LocalizationManager.GetLocalizedText("note.play_error1") + data.SongName, 3f, NotifType.Warning);
                    //     return;
                    // }
                    if (!string.IsNullOrEmpty(data.InternalLevelName)
                        && data.InternalLevelName != GCS.internalLevelName)
                    {
                        Reject(LocalizationManager.GetLocalizedText("note.play_error1") + data.SongName);
                        Debug.Log("[SpectreReplay]   细节 internal: 录="
                            + data.InternalLevelName + " 现=" + GCS.internalLevelName);
                        return;
                    }
                }
                // ── 谱面哈希校验：稳定段优先，旧字段回落 ─────────────────────
                // HashesV2 尾段在场（2026-11-02 起的新录制）→ 用 FNV-1a 稳定哈希
                // 比对：跨 Unity/Mono 升级依旧成立，且顺带启用速度/时间表校验
                // （旧字段里这两项一直只录不比）。段缺席（旧回放）→ 按旧字段
                // 比较——旧值是录制当运行的 GetHashCode，只有同运行可复现，
                // 跨运行会误判；这是既有语义，不在旧文件上变卦。
                if (data.FloorHashS.HasValue)
                {
                    // 2026-11-07 用户裁定：楼层/速度/时间三个哈希不再参与播放门。
                    // 编辑器里动过谱面（哪怕只改了速度事件）回放就会被误拦，而
                    // 「数据异常」的拦截表现比速度对不上导致的按键漂移更难排查。
                    // 三个哈希仍照录进 HashesV2、信息页照显示，只是不再比对；
                    // 事件表校验（长按/多压/行星数/自由漫游/倒计时）保留——它拦的
                    // 是回放根本没法播的结构性差异。
                    if (data.StructureHashS.HasValue)
                    {
                        int structureHashS = ComputeFloorStructureHashS();
                        if (structureHashS != data.StructureHashS.Value)
                        {
                            Reject(LocalizationManager.GetLocalizedText("note.play_error2"));
                            Debug.Log("[SpectreReplay]   细节 structureHashS: 录="
                                + data.StructureHashS.Value + " 现=" + structureHashS
                                + "（谱面的事件表变过：长按/多压/行星数/自由漫游/倒计时）");
                            return;
                        }
                    }
                }
                else
                {
                    int floorHash = ADOBase.isOfficialLevel
                        ? 0
                        : (scnGame.instance.levelData.isOldLevel
                            ? scnGame.instance.levelData.pathData.GetHashCode()
                            : ComputeAngleHash(scnGame.instance.levelData.angleData));
                    if (floorHash != data.FloorHash)
                    {
                        Reject(LocalizationManager.GetLocalizedText("note.play_error2"));
                        Debug.Log("[SpectreReplay]   细节 floorHash: 录="
                            + data.FloorHash + " 现=" + floorHash);
                        return;
                    }
                    // 结构校验（旧回放）：旧回放没有这个字段（尾部可选段，
                    // 2026-11-01 引入），HasValue 才比对——「没有记录」不能当成
                    // 「结构一致」。
                    if (data.StructureHash.HasValue)
                    {
                        int structureHash = ComputeFloorStructureHash();
                        if (structureHash != data.StructureHash.Value)
                        {
                            Reject(LocalizationManager.GetLocalizedText("note.play_error2"));
                            Debug.Log("[SpectreReplay]   细节 structureHash: 录="
                                + data.StructureHash.Value + " 现=" + structureHash
                                + "（谱面的事件表变过：长按/多压/行星数/自由漫游/倒计时）");
                            return;
                        }
                    }
                }
                if (!ADOBase.isOfficialLevel
                    && (data.Pitch != scnGame.instance.levelData.pitch
                        || data.Bpm != (double)scnGame.instance.levelData.bpm))
                {
                    Reject(LocalizationManager.GetLocalizedText("note.play_error2"));
                    Debug.Log("[SpectreReplay]   细节 pitch/bpm: 录="
                        + data.Pitch + "/" + data.Bpm
                        + " 现=" + scnGame.instance.levelData.pitch + "/" + scnGame.instance.levelData.bpm);
                    return;
                }
                if (!IsFullRun && data.EndTile is int endTileVal)
                {
                    if (GCS.checkpointNum < data.StartTile || GCS.checkpointNum > endTileVal)
                    {
                        Reject(LocalizationManager.GetLocalizedText("note.play_error4") + data.StartTile);
                        Debug.Log("[SpectreReplay]   细节 checkpointNum=" + GCS.checkpointNum
                            + " 区间=" + data.StartTile + ".." + endTileVal);
                        return;
                    }
                }
                // 不要求与录像起点相等：回放按 GCS.checkpointNum 调
                // ReplayPlayer.FastForward 对齐按键游标，能从区间内任意砖块起跑。
                // 只需拒绝**早于录像起点**：那之前没有按键数据，音画对不上。
                else if (!IsFullRun && GCS.checkpointNum < data.StartTile)
                {
                    // detail 只进日志（见 Reject 注释），所以用 ASCII 与其余几处
                    // （"DataIntegrity" / "BlockPlaying: "）保持一致，别把中文漏进界面文案扫描。
                    Reject(LocalizationManager.GetLocalizedText("note.play_error4") + data.StartTile,
                        "checkpointNum=" + GCS.checkpointNum + " < StartTile=" + data.StartTile);
                    return;
                }
                double expectedSpeed = 1.0;
                double actualSpeed = 1.0;
                if (SceneManager.GetActiveScene().name == "scnEditor")
                {
                    actualSpeed = GCS.editorQuickPitchedPlaying ? scnEditor.instance.playbackSpeed : 1f;
                    expectedSpeed = data.QuickPitched == true ? (data.PlaybackSpeed ?? 1.0) : 1.0;
                }
                else
                {
                    actualSpeed = (GCS.speedTrialMode || GCS.practiceMode) ? GCS.currentSpeedTrial : 1f;
                    expectedSpeed = data.SpeedTrailMode == true ? (data.SpeedTrail ?? 1.0) : 1.0;
                }
                if (actualSpeed != expectedSpeed)
                {
                    Reject(LocalizationManager.GetLocalizedText("note.play_error5") + ReplayFileInfo.FormatSpeed(expectedSpeed),
                        "expected=" + expectedSpeed + " actual=" + actualSpeed);
                    return;
                }

                // **判定模式不一致时自动套用录像的设置，而不是拒绝播放。**
                // 录制时是什么难度（严格/标准/宽松），回放就按什么难度判——
                // 否则同一份按键数据在「标准」下是 Perfect、在「严格」下就变成
                // Early/Late，判定与录制时对不上。
                //
                // **必须放在全部校验通过之后。** 曾经排在校验流程中间（起点砖/
                // 倍速校验之前）：那三道校验被拒时，GCS.difficulty 已经被改成
                // 回放值而 CachedDifficulty 里锁着玩家原值——回放没开始，
                // ReplayPlayer.Stop 的还原因 is_playing=false 直接跳过，玩家的
                // 难度就被泄漏成回放的难度；下次回放另一难度的录像时这里会把
                // 泄漏值当成「玩家原设置」重新存进 CachedDifficulty，真正的
                // 偏好从此永久丢失。挪到末尾后，走到这里 = 必然开播，还原链
                // 必然有机会执行。
                //
                // 玩家自己的默认难度存在 Persistence 里**不动**：这里只改本次
                // 会话的 GCS.difficulty，回放结束（ReplayPlayer.Stop）时还原。
                //
                // 用 Enum.TryParse + IsDefined 而不是直接赋值：回放文件是玩家
                // 可编辑的文本，写个 "99" 进去会让判定窗口按不存在的档位走，
                // 且不抛异常、回放照常开始。解析失败就保持当前难度（退回旧行为）。
                if (GCS.difficulty.ToString() != data.JudgeMode)
                {
                    if (Enum.TryParse(data.JudgeMode, out Difficulty storedDifficulty)
                        && Enum.IsDefined(typeof(Difficulty), storedDifficulty))
                    {
                        CachedDifficulty = GCS.difficulty;
                        GCS.difficulty = storedDifficulty;
                        Debug.Log("[SpectreReplay] 判定模式自动对齐: " + CachedDifficulty
                            + " → " + storedDifficulty + "（回放结束后还原）");
                        SyncDifficultyLabel();
                    }
                    else
                    {
                        // 解析不出合法难度：保持当前难度继续播放。判定可能与该录像
                        // 录制时不一致，但拒绝播放会让玩家什么都做不了。
                        Debug.Log("[SpectreReplay] 判定模式无法解析: \"" + data.JudgeMode
                            + "\"，保持当前难度 " + GCS.difficulty);
                    }
                }
            }
            else Debug.Log("Debug模式跳过校验");

            // 默认值 (HitMarginLimit)0 = None，是"最宽松"的保守侧。
            // **必须 Enum.IsDefined 拒掉数字串**：`Enum.TryParse("99")` 会成功并
            // 产出 (HitMarginLimit)99，而这个值会被**直接赋给 GCS.hitMarginLimit**——
            // scrFloor.LightUp 与判定路径都会读它。越界值不会抛异常，只会让
            // 判定窗口按一个不存在的档位走，且回放照常开始。回放文件是玩家可编辑的
            // 文本，这一项比 ReplayAnalyzer 里那处更敏感（那里只影响显示宽度）。
            StoredHitMarginLimit = (HitMarginLimit)0;
            if (data.HitMarginLimit != null
                && Enum.TryParse<HitMarginLimit>(data.HitMarginLimit, out var result)
                && Enum.IsDefined(typeof(HitMarginLimit), result))
                StoredHitMarginLimit = result;
            GCS.hitMarginLimit = StoredHitMarginLimit;
            CachedNoFail = scrController.instance.noFail;
            scrController.instance.noFail = true;
            SyncEditorNoFailButton();

            // **回放前核对（与录制前同一套自愈，见 EnsureApplied 文档）。**
            // 五类是回放判定的输入链与消费端：
            //   RDInput = PumpInput 泵 + GetMain/GetState/GetStateKeys 覆盖
            //   （没它回放按键进不了判定）；
            //   PlayerControlUpdate = 快照消费（ReplayHit）+ 键盘音同步；
            //   MirrorEchoSuppressor = 回放期物理键盘隔离（没它实键污染判定）；
            //   Hit = HitLocked 闸门（回放期挡游戏自身的 Hit，ReplayHit 短暂
            //   放行）；HoldStateInjection = 长按松键注入。
            // JALib 摘掉任何一条的表现都是「回放不对劲」而不是报错，必须自愈。
            SpectrePatchHub.EnsureApplied("before-play",
                typeof(Patch_RDInput), typeof(Patch_PlayerControlUpdate),
                typeof(Patch_MirrorEchoSuppressor), typeof(Patch_Hit),
                typeof(Patch_HoldStateInjection));

            // **必须先 StartPlaying 再 FastForward。**
            // ReplayPlayer.Start() 会把 PlayIndex / KeyEventIndex 清零；反过来调的话，
            // FastForward 算好的游标会被紧接着清零，等于每次跳转都从文件开头重灌
            // 整局事件——大关卡里追平过程长达数百帧，追平瞬间还会被判定为"已到尾部"
            // 直接停止回放。
            PlayActions.StartPlaying();
            // **静默未启动同样是泄漏态。** 校验时（SnapshotBlocks）无阻断、到这里
            // 之间被外部 mod 调 BlockPlaying 阻断的话，
            // ReplayPlayer.Start 会整个跳过（is_playing 保持 false）且不抛异常——
            // 上面接管的全局设置（难度 / noFail / hitMarginLimit）就没人还原了。
            // 在此显式判一次：没启动就还原并按被阻断上报。
            if (!is_playing)
            {
                if (CachedDifficulty.HasValue)
                {
                    GCS.difficulty = CachedDifficulty.Value;
                    CachedDifficulty = null;
                    SyncDifficultyLabel();
                }
                if (CachedNoFail.HasValue)
                {
                    var failController = scrController.instance;
                    if (failController != null)
                        failController.noFail = CachedNoFail.Value;
                    CachedNoFail = null;
                }
                // **命中判定限制（HitMarginLimit）也要还。** 它与难度/noFail 同为
                // 「回放期接管」的全局设置，还原口径照 ReplayPlayer.Stop：玩家自己的
                // 选择存在 Persistence.hitMarginLimit（PlayerPrefs generalPrefs 的
                // "hitMarginLimit" 键，设置菜单里可改）。只还原其中两项，玩家会带着
                // 录像的档位继续正常游玩——这个档位是**玩家可见**的：None（默认，最
                // 宽松）/ PerfectsOnly / PurePerfectOnly，决定 scrFloor.LightUp 会
                // 不会 SetToRandomColor（Rando 闪色）、ffxCheckpoint 的检查点行为，
                // 以及命中是否计入（IsCounted）。
                GCS.hitMarginLimit = Persistence.hitMarginLimit;
                Reject(LocalizationManager.GetLocalizedText("note.play_error8"),
                    "Playback blocked between validation and StartPlaying");
                return;
            }
            // **对齐无条件执行（2026-11-07 修正）**：此前「checkpointNum ==
            // StartTile 就跳过」——但检查点开始的判定要等
            // entryTimeAfterExtraBeats（前导淡入结束）才开启，录像里落在
            // 前导期内的按键游戏本来就不认；游标停在 0 会把它们当首键，
            // 等判定开始才注入，首键晚 ~350ms（实测）。FastForward 的锚点
            // 已改到 entryTimeAfterExtraBeats，起点相同也走一遍对齐，
            // 首个有效键与判定同拍。从录像起点开始时，前导按键按原时间驱动键显。
            if (is_playing)
                ReplayPlayer.FastForward(GCS.checkpointNum, runStartAlignment: true);
            if (is_playing)
                ResetRejectLog();
            TriggerMessage(LocalizationManager.GetLocalizedText("note.start_playing"));
        }
        catch (Exception ex)
        {
            Debug.Log("load error: " + ex);
            // **失败路径必须把接管的全局设置还回去。** 难度对齐与 noFail 接管
            // 都在 try 内（对齐点之后还有 hitMarginLimit / noFail / FastForward
            // 一整段），中途抛异常时回放没开播，ReplayPlayer.Stop 的还原链
            // （is_playing=false 直接 return）永远不会执行——难度与 noFail 就此
            // 泄漏到玩家的正常游玩里。is_playing 为真说明回放已实际启动，还原
            // 交给 Stop；为假才是泄漏态，就地还原。
            if (!is_playing)
            {
                if (CachedDifficulty.HasValue)
                {
                    GCS.difficulty = CachedDifficulty.Value;
                    CachedDifficulty = null;
                    SyncDifficultyLabel();
                }
                if (CachedNoFail.HasValue)
                {
                    var failController = scrController.instance;
                    if (failController != null)
                        failController.noFail = CachedNoFail.Value;
                    CachedNoFail = null;
                }
                // 命中判定限制（HitMarginLimit）同属回放期接管的全局设置，异常路径也不能漏（口径同 Stop）
                GCS.hitMarginLimit = Persistence.hitMarginLimit;
            }
            TriggerMessage(LocalizationManager.GetLocalizedText("note.play_error7"), type: NotifType.Warning);
        }
    }

    private static void TryStartRecording()
    {
        try
        {
            // **fail-open 的落点（2026-11-02 用户裁定）。**版本新不停用；但核心
            // 补丁实际挂载失败（签名变了 Resolve/Apply 报 Error）时必须拦——
            // 硬着头皮录出来的回放整份是坏的。IsAvailable 对 feature 关闭/
            // 版本分叉跳过的 spec 都算可用，只有真 Error 才拦。
            // 局部变量命名是给 ㊿a 的判据锚：录制/播放两个门共享 IsAvailable
            // 文本，变异验证需要一个只属于录制门的标识。
            bool replayPatchesUsable = SpectrePatchHub.IsAvailable(FeatureKeys.Replay);
            if (!replayPatchesUsable)
            {
                TriggerMessage(LocalizationManager.GetLocalizedText("note.patches_broken"),
                    type: NotifType.Warning);
                Debug.Log("[SpectreReplay] 录制拒绝：Replay 核心补丁存在挂载错误（见探针日志）");
                return;
            }
            if (data == null) data = new ReplayData();
            if (LateSaveMode)
            {
                if (Settings.DontSaveWhenMiss)
                {
                    if (HitMarginCompat.FailCount(HitMarginCounts) == 0) SaveFile();
                }
                else SaveFile();
                LateSaveMode = false;
            }
            if (scrPlayerManager.instance.players.Count() != 1)
            {
                TriggerMessage(LocalizationManager.GetLocalizedText("note.play_error8"), type: NotifType.Warning);
                return;
            }
            data.Reset();
            data.StartTime = DateTimeOffset.UtcNow;
            // 游戏版本号：与 StartTime 同一批「整链在场、没人赋值」的缺口。
            // 探测失败（Release == -1）时留空，不写 r-1 这种没意义的东西。
            data.SpVersion = SpectrePatchHub.Release > 0 ? "r" + SpectrePatchHub.Release : "";
            data.StartTile = GCS.checkpointNum;
            data.SceneName = SceneManager.GetActiveScene().name;
            data.JudgeMode = GCS.difficulty.ToString();
            data.SpeedTrail = GCS.currentSpeedTrial;
            data.SpeedTrailMode = GCS.speedTrialMode || GCS.practiceMode;
            data.PracticeLength = GCS.practiceMode ? GCS.practiceLength : 0;
            data.StartCheckpointsUsed = Math.Max(0, scrController.checkpointsUsed);
            data.InternalLevelName = GCS.internalLevelName ?? "";
            data.IsOfficialLevel = ADOBase.isOfficialLevel;
            data.QuickPitched = GCS.editorQuickPitchedPlaying;
            data.IfNoFail = ADOBase.controller?.noFail ?? GCS.useNoFail;
            data.FloorHash = ADOBase.isOfficialLevel
                ? 0
                : (scnGame.instance.levelData.isOldLevel
                    ? scnGame.instance.levelData.pathData.GetHashCode()
                    : ComputeAngleHash(scnGame.instance.levelData.angleData));
            var speeds = new System.Collections.Generic.List<double>();
            var times = new System.Collections.Generic.List<double>();
            for (int i = 0; i < ADOBase.lm.listFloors.Count; i++)
            {
                if (i > 0) times.Add(ADOBase.lm.listFloors[i].entryTime - ADOBase.lm.listFloors[i - 1].entryTime);
                speeds.Add(ADOBase.lm.listFloors[i].speed * (ADOBase.lm.listFloors[i].isCCW ? -1f : 1f));
            }
            data.SpeedHash = ComputeDoubleListHash(speeds);
            data.TimeHash = ComputeTimeListHash(times);
            // 结构校验：长按/多压/行星数/自由漫游/倒计时 tick 全部来自**事件表**
            // （游戏载入路径 scnGame.cs:498/586/717/1212），不在 angleData 里——
            // 楼层校验对「只改事件不动角度」的谱面改动是瞎的。按楼层序列拼这些
            // 事件产物，播放时与现算值比对（旧回放没有此字段则跳过）。
            data.StructureHash = ComputeFloorStructureHash();
            // 稳定哈希双写：新段（HashesV2 尾段）存 FNV-1a 跨运行时值；旧字段
            // 保持运行时 GetHashCode——同运行的旧构建读新文件仍走旧字段比较。
            // 旧关卡（isOldLevel）没有角度数组，FloorHash 用 pathData 的运行时
            // 哈希，稳定版无从计算——四件套缺一，整段不写（回落旧字段）。
            data.FloorHashS = ADOBase.isOfficialLevel
                ? 0
                : (scnGame.instance.levelData.isOldLevel
                    ? (int?)null
                    : ComputeAngleHashS(scnGame.instance.levelData.angleData));
            data.SpeedHashS = ComputeDoubleListHashS(speeds);
            data.TimeHashS = ComputeTimeListHashS(times);
            data.StructureHashS = ComputeFloorStructureHashS();
            data.LevelPath = "";
            if (ADOBase.isOfficialLevel)
            {
                data.ArtistName = "OfficialLevel";
                string songName = GCS.internalLevelName ?? "";
                if (data.SceneName != "scnGame" && data.SceneName != "scnEditor")
                    songName = data.SceneName;
                data.SongName = songName;
                data.LevelPath = "OfficialLevel " + songName;
                data.Pitch = 0;
                data.Bpm = CurrentBpm();
            }
            else
            {
                data.ArtistName = (scnGame.instance.levelData.artist ?? "").Trim();
                string song = (scnGame.instance.levelData.song ?? "").Trim();
                if (string.IsNullOrEmpty(song))
                {
                    song = scnGame.instance.levelData.songFilename;
                    int dot = song.IndexOf('.');
                    if (dot != -1) song = song.Substring(0, dot);
                }
                data.SongName = song;
                data.LevelPath = scnGame.instance.levelPath ?? "";
                data.Pitch = scnGame.instance.levelData.pitch;
                data.Bpm = scnGame.instance.levelData.bpm;
            }
            data.PlaybackSpeed = SceneManager.GetActiveScene().name == "scnEditor"
                ? scnEditor.instance.playbackSpeed : 1.0;
            data.AudioBufferSize = Persistence.audioBufferSize;
            data.HoldBehavior = Persistence.holdBehavior.ToString();
            data.HitMarginLimit = Persistence.hitMarginLimit.ToString();
            data.LoadedMods = string.Join("\n", Main.GetLoadedMods());
            data.DeviceId = SystemInfo.deviceUniqueIdentifier;
            data.ModVersion = Main.Loader?.CurrentVersion?.ToString() ?? "?";
            // **录制前核对关键前缀还挂在方法上。** JALib（Jipper 全家桶公共库，
            // 自动联网更新）的 JAPatcher 给自家 mod（JipperResourcePack 的
            // Bpm.OnHit 正好压在 scrPlayer.Hit 上）挂补丁时按捕获快照重写目标
            // 方法的整套补丁集，捕获早于我们的挂载时我们的前缀直接消失——
            // 2026-10-31 实测：探针显示挂载成功、整局一次没执行，HitSnapshots
            // 录成 0 条（回放报「数据为空」）。四类都是录制数据的来源：
            // Hit = 命中快照；UpdateInputConsumeAsync = 异步按键落账；
            // PlayerControlUpdate = 轮询按键落账 + 键盘音基准；Won_Update =
            // 结算画面强制同步。缺了当场重新挂上，摘要行每次必打。
            SpectrePatchHub.EnsureApplied("before-record",
                typeof(Patch_Hit), typeof(Patch_UpdateInputConsumeAsync),
                typeof(Patch_PlayerControlUpdate), typeof(Patch_Won_Update));
            PlayActions.StartRecording();
            TriggerMessage(LocalizationManager.GetLocalizedText("note.start_recording"));
        }
        catch (Exception ex)
        {
            Debug.Log("start recording error: " + ex);
        }
    }

    /// <summary>
    /// 当前这关的 BPM（官方关卡也要能用）。
    ///
    /// **为什么不直接用 <c>scnGame.instance.levelData.bpm</c>。** 那是最短的一条路，
    /// 但 <c>scnGame.instance</c> 是 `public static scnGame instance;`（scnGame.cs:28），
    /// 只在 <c>scnGame.Awake</c> 里赋值——编辑器、从回放重开、练习模式这些时点
    /// 取它可能拿到 null，而这里在 <c>TryStartRecording</c> 的 try 里，一旦
    /// 抛异常整次录制就失败（日志里只有一句 "start recording error"）。
    ///
    /// **为什么 conductor 是安全的。** <c>scrConductor.instance</c> 的 getter 自带
    /// <c>FindAnyObjectByType</c> 兜底（scrConductor.cs:270-278），且它的 bpm 就是
    /// `SetupConductorWithLevelData` 从同一份 levelData 抄过来的（:380），两者
    /// 语义完全等价。取不到就返回 0（= 面板显示「?」，与旧行为一致），不抛。
    /// </summary>
    private static double CurrentBpm()
    {
        try
        {
            var c = ADOBase.conductor;
            return c != null ? c.bpm : 0.0;
        }
        catch
        {
            return 0.0;
        }
    }

    // 复用缓冲，避免每元素分配；最终用运行时的 string.GetHashCode()，
    // 与旧版 string.Join("", parts).GetHashCode() 完全等价（同一运行时算法），保证旧 replay 文件兼容。
    // 数值统一 InvariantCulture 格式化：默认 G 格式无分组分隔符、负号同为 "-"，
    // 点号小数区输出与旧行为逐字节一致（存量回放仍兼容）；
    // 逗号小数区不再因区域差异在他机重算出不同哈希而误报 play_error2。
    private static readonly System.Text.StringBuilder _hashBuilder = new System.Text.StringBuilder(4096);

    private static int ComputeAngleHash(IEnumerable<float> angles)
    {
        _hashBuilder.Clear();
        foreach (var x in angles)
        {
            float norm = x >= 0f ? x % 360f : 360f - -x % 360f;
            _hashBuilder.Append(norm.ToString(CultureInfo.InvariantCulture));
        }
        return _hashBuilder.ToString().GetHashCode();
    }

    // ── 稳定哈希（FNV-1a，跨运行时不变）────────────────────────────
    // 与旧算子共用同一套归一化（先转 InvariantCulture 文本），只是把最后的
    // string.GetHashCode() 换成 StableHash.Of——GetHashCode 是运行时实现
    // 细节，Unity/Mono 升级可能整体更换；FNV-1a 的规范冻结不变。
    // 旧字段保持运行时哈希：同运行的旧构建读新文件仍走旧字段比较。

    private static int ComputeAngleHashS(IEnumerable<float> angles)
    {
        _hashBuilder.Clear();
        foreach (var x in angles)
        {
            float norm = x >= 0f ? x % 360f : 360f - -x % 360f;
            _hashBuilder.Append(norm.ToString(CultureInfo.InvariantCulture));
        }
        return StableHash.Of(_hashBuilder.ToString());
    }

    private static int ComputeDoubleListHashS(IEnumerable<double> values)
    {
        _hashBuilder.Clear();
        foreach (var v in values)
            _hashBuilder.Append(v.ToString(CultureInfo.InvariantCulture));
        return StableHash.Of(_hashBuilder.ToString());
    }

    private static int ComputeTimeListHashS(IEnumerable<double> values)
    {
        _hashBuilder.Clear();
        foreach (var d in values)
            _hashBuilder.Append(d.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
        return StableHash.Of(_hashBuilder.ToString());
    }

    private static int ComputeFloorStructureHashS()
    {
        _hashBuilder.Clear();
        var floors = ADOBase.lm.listFloors;
        for (int i = 0; i < floors.Count; i++)
        {
            var f = floors[i];
            _hashBuilder.Append(f.holdLength).Append('|')
                .Append(f.tapsNeeded).Append('|')
                .Append(f.numPlanets).Append('|')
                .Append(f.freeroam ? 1 : 0).Append('|')
                .Append(f.freeroamRegion).Append('|')
                .Append(f.freeroamEndEarlyBeats).Append('|')
                .Append(f.countdownTicks).Append('\n');
        }
        return StableHash.Of(_hashBuilder.ToString());
    }

    private static int ComputeDoubleListHash(IEnumerable<double> values)
    {
        _hashBuilder.Clear();
        foreach (var v in values)
            _hashBuilder.Append(v.ToString(CultureInfo.InvariantCulture));
        return _hashBuilder.ToString().GetHashCode();
    }

    private static int ComputeTimeListHash(IEnumerable<double> values)
    {
        _hashBuilder.Clear();
        foreach (var d in values)
            _hashBuilder.Append(d.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
        return _hashBuilder.ToString().GetHashCode();
    }

    /// <summary>
    /// 结构校验：按楼层序列拼「事件表产物的判定相关属性」的哈希。
    ///
    /// <para>覆盖范围与理由（游戏载入路径实测，scnGame.cs）：
    /// holdLength ← 事件 duration（:498）；tapsNeeded ← 事件 taps（:1212）；
    /// numPlanets ← 行星数事件（:586）；freeroam / freeroamRegion /
    /// freeroamEndEarlyBeats ← 自由漫游事件（:717），其中 EndEarlyBeats 还进
    /// 命中时点的 lastHit 计算（scrController.cs:2876）；countdownTicks ← 倒计时
    /// 事件。速度值（floor.speed × 方向）与进入时刻已由 SpeedHash/TimeHash
    /// 单独盖住，这里不重复。全部是 int，确定性源自关卡文件本身。</para>
    /// </summary>
    private static int ComputeFloorStructureHash()
    {
        _hashBuilder.Clear();
        var floors = ADOBase.lm.listFloors;
        for (int i = 0; i < floors.Count; i++)
        {
            var f = floors[i];
            _hashBuilder.Append(f.holdLength).Append('|')
                .Append(f.tapsNeeded).Append('|')
                .Append(f.numPlanets).Append('|')
                .Append(f.freeroam ? 1 : 0).Append('|')
                .Append(f.freeroamRegion).Append('|')
                .Append(f.freeroamEndEarlyBeats).Append('|')
                .Append(f.countdownTicks).Append('\n');
        }
        return _hashBuilder.ToString().GetHashCode();
    }
}
