// 共享库：SpectrePatch 属性 / PatchType / PropertyAccessor / PatchPriority
global using SpectreReplay.PatchShared;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using static SpectreReplay.SpectreState;

namespace SpectreReplay.Features.Replay;

// ——— scrController.Won_Update ———————————————————————————————
internal class Patch_Won_Update
{
    [SpectrePatch(typeof(scrController), "Won_Update", PatchType.Postfix, Feature = FeatureKeys.Replay)]
    internal static void Postfix(scrController __instance)
    {
        if (__instance == null) return;
        if (is_recording && Application.isFocused) Record_kbdstate(forceSync: true);
        if (is_playing) Play_keybd_event(flag: true);
    }
}

internal static class ReplayAngleGuard
{
    internal static bool IsSane(float angle)
        => !float.IsNaN(angle) && !float.IsInfinity(angle);
}

// ——— scrPlayer.UpdateHoldKeys ———————————————————————————————
// 游戏此处有个潜伏 bug：命中 midspin 时 Hit() 尾部会向 keyTimes 自补一个待处理
// 按键，函数末段 midspin 分支的第二次 RemoveAt(0) 假定这个补充一定还在。若中途
// 那次 Hit() 提前返回 false（无响应窗口、忽略输入特效等），既不推进地板也不补
// 条目，第二次 RemoveAt 就在空表上抛越界。正常游玩几乎凑不齐触发条件；回放引擎
// 按量化时间注入按键，偶尔恰好凑齐（midspin 链上 keyTimes 恰剩 1 项 + hold 守卫
// 放行 + Hit 空转），渲染期子帧回拨挪动守卫边界，概率进一步上升。
// 抛出只中断当帧的输入模拟——回放状态每帧由录制数据覆盖，吞掉不影响回放/成片。
internal class Patch_HoldKeysCrashGuard
{
    [SpectrePatch(typeof(scrPlayer), "UpdateHoldKeys", PatchType.Finalizer, Feature = FeatureKeys.Replay)]
    internal static Exception Finalizer(Exception __exception)
    {
        if (__exception == null || !is_playing || !(__exception is ArgumentOutOfRangeException))
            return __exception;
        Debug.Log("[SpectreReplay] replay hit the game's UpdateHoldKeys index bug (midspin keyTimes), swallowed");
        return null;
    }
}

// ——— scrController.PlayerControl_Update / Countdown_Update / Checkpoint_Update ——
// 多目标：同一方法挂三个 [SpectrePatch]
internal class Patch_PlayerControlUpdate
{
    // 设备或文件初始化持续失败时限速重试，避免每帧建文件和刷日志。
    private static System.Diagnostics.Stopwatch keybdStartRetryClock;
    // 起录持续失败的计时与「本段失败已提示」位（见 NoteKeybdStartFailure）
    private static System.Diagnostics.Stopwatch keybdStartFailClock;
    private static bool keybdStartFailNotified;
    private static int? keybdAppliedOffsetMs;
    private static double tailStartDsp;
    private static int tailOffsetMs;
    private static int tailInputCalibration;

    // 起录持续失败满 2 秒才提示一次，同一段失败只提示一次。线程刚退出、清理未完这类
    // 瞬时失败通常下一次重试就自愈，不该吓到玩家；线程卡住或设备缺失则会持续下去，
    // 这时必须让玩家看见（原先这些失败只写日志，玩家在游戏里什么也看不到）。
    private static void NoteKeybdStartFailure()
    {
        keybdStartFailClock ??= System.Diagnostics.Stopwatch.StartNew();
        if (keybdStartFailNotified || keybdStartFailClock.ElapsedMilliseconds < 2000) return;
        keybdStartFailNotified = true;
        Debug.Log("[SpectreReplay] 键盘音起录持续失败（录音线程未退出或设备不可用），已提示玩家；本局键盘音可能缺失");
        TriggerMessage(LocalizationManager.GetLocalizedText("note.keybd_start_fail"), type: NotifType.Warning);
    }

    // —— 命中判定的角度源：本帧将要渲染的角度（越界帧判定） ——
    //
    // 星球角度不是逐帧积分值，而是歌曲位置的导出值（scrPlanet.Update_RefreshAngles，
    // scrPlanet.cs:379，与游戏逐字同式）：
    //   angle = snappedLastAngle + (songposition − player.lastHit) / crotchetAtStart
    //           × π × speed × (isCW ? 1 : −1)
    // 这次刷新跑在 scrController.Update 之后（渲染期子帧回拨正是靠它生效），所以在
    // Update 的 Postfix 里读 chosenPlanet.angle 拿到的是**上一帧**写入的旧值：命中
    // 固定晚一帧触发——越界帧先把旧轨道「冲过砖块」渲染出去，下一帧才命中弹回录制
    // 角度，快歌成片里就是肉眼可见的「新球飘移」。
    //
    // 这里按同一公式、用本帧歌曲位置现算刷新将要写入的值，命中恰好在越界那一帧触发。
    // 渲染期 songposition_minusi 是钉扎等步长值，导出式零估计误差，pitch ≠ 1 也不偏；
    // 若用 deltaTime 差分近似预测，会在 pitch ≠ 1 时整体偏移，故不采用。
    // 判定、砖块、钉扎的读值关系一概不动——U131~U133 守的「星球专用时钟 / 判定钳制 /
    // 钉扎偏移」三种形态都不在这里，本方法只把命中的触发帧对齐到越界帧。
    //
    // 回退条件与游戏刷新的早退一致：crotchetAtStart == 0 或 d_stationary 时游戏本帧
    // 不刷新角度，字段旧值就是本帧渲染值；组件缺失同样回退，行为与旧读法相同。
    private static float GetAngleThisFrame(scrController controller)
    {
        scrPlanet planet = controller?.chosenPlanet;
        scrConductor conductor = ADOBase.conductor;
        if (planet == null || planet.player == null || planet.planetarySystem == null
            || conductor == null || conductor.crotchetAtStart == 0.0 || GCS.d_stationary)
        {
            return GetAngle(controller);
        }
        bool isCW = planet.planetarySystem.isCW;
        double dir = isCW ? 1.0 : -1.0;
        // 常数取游戏刷新用的同一个字面值（float π 提升为 double），不是 Math.PI——
        // 现算值必须与刷新写入值逐位同源，差一个常数就是一次可察觉的相位漂移
        double raw = planet.snappedLastAngle
            + (conductor.songposition_minusi - planet.player.lastHit) / conductor.crotchetAtStart
              * 3.1415927410125732 * planet.planetarySystem.speed * dir;
        return (float)((raw - planet.targetExitAngle) * dir);
    }

    [SpectrePatch(typeof(scrController), "PlayerControl_Update", PatchType.Postfix, Feature = FeatureKeys.Replay)]
    [SpectrePatch(typeof(scrController), "Countdown_Update", PatchType.Postfix, Feature = FeatureKeys.Replay)]
    [SpectrePatch(typeof(scrController), "Checkpoint_Update", PatchType.Postfix, Feature = FeatureKeys.Replay)]
    internal static void Postfix(scrController __instance)
    {
        if (__instance == null) return;

        bool keybdWanted = is_recording && Settings.KeybdSoundRecordActive
            && !AudioRecorder.Instance.IsRecording
            && !data.KeybdSoundStartTick.HasValue;
        // 即使清理未结束或设备起录失败，短局保存时也需要知道本局请求过音轨。
        if (keybdWanted) data.KeybdSoundRequested = true;
        if (!keybdWanted)
        {
            // 不需要起录（未开录制 / 已在录 / 已占位）：清掉失败计时，下一段失败重新计。
            keybdStartFailClock = null;
            keybdStartFailNotified = false;
        }
        else if (AudioRecorder.Instance.IsCleanupPending)
        {
            // 上一局的录音线程还没退出：起录被挡住。这同样是起录失败，须计入持续时间，
            // 否则线程真卡住时玩家什么都看不到（原先这里直接跳过，没有任何提示）。
            NoteKeybdStartFailure(); // 线程收尾中
        }
        else if (keybdStartRetryClock == null || keybdStartRetryClock.ElapsedMilliseconds >= 500)
        {
            string filePath = Path.Combine(Settings.SavePath, "tmp.wav");
            // 清掉遗留的 tmp.wav：若上次录音因崩溃或强退而异常结束，tmp.wav 会留在
            // 磁盘上（SaveFile 才会把它改名挂到回放上）。不清理的话，这次录到的声音
            // 会被残留文件覆盖，回放挂错键盘音且极难察觉。
            try
            {
                if (File.Exists(filePath)) File.Delete(filePath);
            }
            catch (Exception ex)
            {
                // 清不掉不阻断录音：旧文件顶多是音频不对，录了总比不录好
                Debug.LogWarning("[SpectreReplay] 清理陈旧 tmp.wav 失败（本次录音可能挂上旧音频）: " + ex.Message);
            }
            // 起录帧拿不到导体是常态（倒计时/检查点阶段切场景）。**不能在这里 return**：
            // 那会同时跳过本帧的 Record_kbdstate，更糟的是 tick 永远缺着——回放侧
            // 判到没有基准就整段不播，键盘声整段消失且没有任何提示
            // （HasKeybdSound 仍为 true，没有别处会报）。
            // 记 NaN 占位：它让下面"缺 tick 就补"的分支接管，导体就绪后立刻补真值。
            // **不能拿 0 当占位**：0 是合法基准（录制恰从歌曲 0 秒起），与"没记到"
            // 无法区分，那样的回放会被当成没有基准而整段不播。
            // 只有真正起录才占位；失败时保持 null，让后续帧重试，且不跳过按键录制。
            if (AudioRecorder.Instance.StartRecording(filePath, Settings.MicrophoneDeviceName))
            {
                data.KeybdSoundStartTick = double.NaN;
                keybdStartRetryClock = null;
            }
            else
            {
                keybdStartRetryClock = System.Diagnostics.Stopwatch.StartNew();
                NoteKeybdStartFailure();
            }
        }

        // 补起始时间戳：起录帧没有导体时留下的是 NaN，这里每帧试着换成真值。
        // 只补一次（非 NaN 即视为已记），不覆盖已记下的真值。
        if (is_recording && Settings.KeybdSoundRecordActive
            && AudioRecorder.Instance.IsRecording
            && data.KeybdSoundStartTick is double pendingTick
            && double.IsNaN(pendingTick))
        {
            scrConductor tickConductor = ADOBase.conductor;
            if (tickConductor != null)
                data.KeybdSoundStartTick = tickConductor.songposition_minusi;
        }

        if (is_recording && Application.isFocused) Record_kbdstate();
        if (!is_playing)
        {
            keybdAppliedOffsetMs = null;
            // 输入已归还玩家，非循环 AudioSource 仍可播完尾音。主动中断由 Stop 处理。
            return;
        }

        if (PlayIndex < 0) { KeyEventIndex = 0; PlayIndex = 0; }

        var hitSnapshots = data.HitSnapshots;
        if (hitSnapshots.Count == 0)
        {
            PlayActions.StopPlaying();
            // type 必须给 Warning：Info 走 completeIcon，错误提示顶着绿色大对勾
            // 出场（2026-10-31 用户实测截图），成功与失败在视觉上无法区分。
            TriggerMessage(LocalizationManager.GetLocalizedText("note.data_empty"), type: NotifType.Warning);
            return;
        }

        if (PlayIndex < hitSnapshots.Count)
        {
            var hc = hitSnapshots[PlayIndex];
            if (__instance.currFloor.seqID != hc.CurrentFloorID
                || __instance.curFreeRoamSection > hc.curFreeRoamSection)
            {
                while (PlayIndex < hitSnapshots.Count
                    && (hitSnapshots[PlayIndex].CurrentFloorID < __instance.currFloor.seqID
                        || hitSnapshots[PlayIndex].curFreeRoamSection < __instance.curFreeRoamSection))
                    PlayIndex++;
                if (PlayIndex >= hitSnapshots.Count)
                {
                    PlayActions.StopPlaying();
                    TriggerMessage(LocalizationManager.GetLocalizedText("note.data_empty"), type: NotifType.Warning);
                    return;
                }
                hc = hitSnapshots[PlayIndex];
            }

            // **必须传 __instance**，不能用无参 GetAngle()：后者读静态 scrController.instance，
            // 与这里判定砖块的 __instance 在编辑器/场景切换中间态可能不是同一个对象。
            // 取的是**本帧将要渲染**的角度（GetAngleThisFrame）：星球角度是歌曲位置的
            // 导出值、刷新跑在本 Postfix 之后，读字段拿到的是上一帧的旧值——命中固定
            // 晚一帧，越界帧先把旧轨道冲过砖块渲染出去、下一帧才弹回录制角度
            // （快歌成片的「新球飘移」），详见 GetAngleThisFrame 的注释。
            float angle = GetAngleThisFrame(__instance);
            // ── 单帧命中上限 + 角度健全性检查 ─────────────────────────
            // 这个 while 是**不可逆**的：每轮 PlayIndex++，一旦某一帧角度算坏
            // （Infinity 会让 `angle >= CurrAngle` 恒真），整份命中快照会在**一帧内**
            // 被吃完——玩家看到的就是「播放时一瞬间模拟完」，而且回不来。
            //
            // 角度算坏的入口不止一个：conductor.Rewind() 会把 crotchetAtStart 置 0
            // （scrConductor.cs:355），下一次 Update 才由 60/bpm 补回；这中间的
            // `(songpos - lastHit) / crotchetAtStart` 就是 ±Infinity。
            //
            // 所以两道闸都要有：
            //   ① 非有限角度 → 本帧一次都不许吃（NaN 虽然不会被 >= 命中，但别依赖这点）；
            //   ② 单帧上限 → 即使角度合法地很大（极小 bpm / 极端倍速），也只推进
            //      有限步，宁可慢一帧也不要把整份数据吞掉。
            const int MaxHitsPerFrame = 256;
            int drainedThisFrame = 0;
            while (__instance.currFloor.seqID == hc.CurrentFloorID
                && (double)angle >= hc.CurrAngle
                && __instance.curFreeRoamSection == hc.curFreeRoamSection
                && ReplayAngleGuard.IsSane(angle)
                && drainedThisFrame < MaxHitsPerFrame)
            {
                // 用补丁入参 __instance 而不是 scrController.instance：入参由 Harmony 传入、
                // 必然是正在执行该方法的实例，而静态 instance 在场景卸载/重载的中间态
                // 可能为 null 或已指向另一个实例
                //
                // 推进兜底：录制里这一击推进了砖块（下一条快照记在当前砖之后），而按角度
                // 重判未必认（高速段 Strict/PerfectsOnly 的窗口远窄于录制时，见
                // HitAdvanceGuard）。不收角度就会永久卡死——砖块不动 = 泵的条件
                // "当前砖 == 快照砖"再也不会成立。数据已经证明这一击成立，按录制结论收。
                bool nextAdvances = HitAdvanceGuard.ProvesAdvance(hc.CurrentFloorID,
                    PlayIndex + 1 < hitSnapshots.Count ? hitSnapshots[PlayIndex + 1].CurrentFloorID : (int?)null,
                    data.EndTile);
                ReplayHit(__instance.playerOne, hc,
                    ReplayPlayer.AdvanceClampAngle(__instance.playerOne, hc, nextAdvances));
                // 渲染期子帧回拨：放在 ReplayHit 之后——命中内部状态全部来自录制数据、
                // 与 pin 无关；回拨只影响本帧后续的行星刷新/相机/渲染，让画面呈现恰好
                // 命中而非越过后（越过量 0~1/输出帧率，密集段每帧多命中会叠加）。
                // pin 每帧由渲染循环重算，回拨只在当帧生效，不累积
                if (Features.VideoRender.VideoRender.Active && angle > hc.CurrAngle)
                {
                    // 渲染期回拨同样要防 conductor 为空：缺失时只是这次不做回拨，
                    // 而抛异常会打断整帧的命中推进
                    scrConductor cond = ADOBase.conductor;
                    if (cond == null) break;
                    double overRad = angle - hc.CurrAngle;
                    double speed = __instance.playerOne.planetarySystem.speed;
                    if (Math.Abs(speed) > 1e-6)
                    {
                        double dt = overRad * cond.crotchetAtStart / (Math.PI * Math.Abs(speed));
                        Features.VideoRender.VideoRender.PinnedSongPosition =
                            cond.songposition_minusi - dt;
                    }
                }
                PlayIndex++;
                drainedThisFrame++;
                if (PlayIndex >= hitSnapshots.Count) break;
                // 重读同样取本帧现算值：命中后段锚点已切到新砖、回拨已把钉扎位置
                // 移到录制命中时刻，字段值既旧也不是本帧渲染值
                angle = GetAngleThisFrame(__instance);
                hc = hitSnapshots[PlayIndex];
                if (__instance.currFloor.seqID != hc.CurrentFloorID
                    || __instance.curFreeRoamSection > hc.curFreeRoamSection)
                {
                    break;
                }
            }

            // 卡死诊断：数据砖跑在游戏砖前面、角度早已越过触发角 ⇒ 这一击没被消费、
            // 后面每一条也都不会被消费（回放静止、曲子照放、零报错）。只报告不改状态——
            // 能修的那一类已经由上面的 AdvanceClampAngle 兜住，这条留给"别的原因"。
            if (PlayIndex < hitSnapshots.Count)
                ReplayPlayer.ReportAdvanceStall(__instance, hitSnapshots[PlayIndex], angle);
        }

        Play_keybd_event(flag: false);

        if (PlayIndex >= hitSnapshots.Count
            && KeyEventIndex >= data.KeyEvents.Count)
        {
            KeyEventIndex = 0;
            PlayIndex = 0;
            PlayActions.StopPlaying(naturalEnd: true);
            keybdAppliedOffsetMs = null;
            TriggerMessage(LocalizationManager.GetLocalizedText("note.stop_playing"));
            return;
        }

        SyncKeyboardSound();
    }

    internal static void SyncKeyboardSound(bool finishing = false)
    {
        if (!HasKeybdSound)
            return;

        // HasKeybdSound 只保证载入那一刻 clip 非空（ReplayManager:275）。AudioClip /
        // AudioSource 都是 Unity 对象，被销毁后是假 null：标志仍为 true，但读
        // .length / .time 会抛 MissingReferenceException——本补丁挂在
        // PlayerControl_Update 这类每帧调用的 Postfix 上，抛一次就打断一整帧的
        // 输入更新。判空用 Unity 语义（==，能识别已销毁）并顺手清标志。
        if (WavLoader.loaded_clip == null || WavLoader.musicSource == null)
        {
            // clip 被销毁、source 还活着时，必须把它停掉；source 缺失时也经统一入口
            // 清掉静态 clip，避免旧动态对象悬挂到下一次导出/回放。
            WavLoader.ClearLoadedClip();
            keybdAppliedOffsetMs = null;
            HasKeybdSound = false;
            return;
        }

        // **没有基准就整段不播**，两种来源：null = 本机从未起录（旧回放/没录到），
        // NaN = 起录后始终没拿到导体（见上面起录那段）。拿 0 或 NaN 去对齐会把
        // wav 起点对到歌曲中段，键盘声整体前移一大段、听起来"像在乱响"，比不播更糟。
        //
        // **0 与负数都是合法基准**：0 是"恰好从歌曲 0 秒起录"；负数是"在倒计时里起录"
        // （实测 -0.57，录制侧原样记下）。旧判断写的是 <= 0.0，把这两类整段静音——
        // 而导出端走 AudioListener 实时混音仍有声，于是表现成"回放没声、导出却有"。
        // 负 tick 在下面 num = songpos - tick 里是**正确**基准：回放倒计时中 num < 0
        // 不播，到 songpos == tick 时 num 恰为 0，wav 从头起播，与录制时刻严丝合缝。
        //
        // 留着的 source 必须先停：否则它会被导出端的 AudioListener 混音录进去。
        // 但**不清 HasKeybdSound**——那是"这一份回放本该有键盘音"的标志，云端回放
        // 用它判"本该有却丢了"（CloudReplay:524）。这里只是没有时间基准、这一帧
        // 算不出来，被误报成音频丢失会触发一次没必要的重新下载。
        if (KeySoundPlayer.UseSynth || data.KeybdSoundStartTick is not double keybdStartTick
            || double.IsNaN(keybdStartTick))
        {
            if (WavLoader.musicSource.isPlaying)
                WavLoader.Stop_keybdsound();
            keybdAppliedOffsetMs = null;
            return;
        }

        // conductor / song 为空时直接返回：本补丁挂在 PlayerControl_Update 这类每帧
        // 调用的 Postfix 上，缺这一句就是每帧一次异常（同上面对 loaded_clip 的处理）。
        // 判空用 Unity 语义（==，能识别已销毁对象）。
        scrConductor conductor = ADOBase.conductor;
        if (conductor == null || conductor.song == null)
        {
            if (finishing) WavLoader.Stop_keybdsound();
            // 时间暂不可算时清 offset 快照；重新可算的第一帧会强制重新定位。
            keybdAppliedOffsetMs = null;
            // 这里**不清** HasKeybdSound：导体为空也可能只是切状态/结算重开的瞬时态，
            // 清掉就再也回不来了，整局剩下的键盘声全没（且没有任何提示）。clips/source
            // 真正被销毁的情况上面已经判过，本分支只是"这帧算不了时间"。
            return;
        }

        // 键盘声是实时录音，wav 时间轴 = 真实时间；songposition 是歌曲时间，n 倍速谱面
        // 下推进速度是墙钟的 n 倍。song.pitch 即歌曲实际播放速率（倍速/调速/移调都在这），
        // 歌曲时间差先除回速率换算成真实时间，AudioSource 保持 1× 播放——否则 wav 被
        // 时间压缩 n 倍（倍速谱面键盘声提前跑完、音调变尖），两个 offset 也只在真实时间域有效
        // 单回放的覆盖值优先，没有才用全局设置（「回放文件优先、本地配置兜底」）。
        // 偏移是**替换**不是叠加：覆盖值就是这一份该用的偏移，再叠一次全局偏移
        // 会让调好的人反复对不上。音量单位 0..20（10 = 100%），与全局设置同量纲。
        KeybdPrefs prefs = data.KeybdPrefs;
        int volumeStep = Mathf.Clamp(
            prefs.HasVolume ? prefs.Volume : Settings.KeybdSoundVolume, 0, 20);

        // 输入泵运行时可以在解除静音后重新定位。最后一帧必须交给音频时钟继续走。
        if (!finishing && (prefs.IsMuted || volumeStep <= 0))
        {
            if (WavLoader.musicSource.isPlaying)
                WavLoader.Stop_keybdsound();
            keybdAppliedOffsetMs = null;
            return;
        }

        int calibration = scrConductor.currentPreset.inputOffset;
        int effectiveOffsetMs = prefs.CursorOffsetMs(Settings.MicrophoneOffset, calibration);
        float rate = Mathf.Max(0.05f, Mathf.Abs(conductor.song.pitch));
        double elapsed = (conductor.songposition_minusi - keybdStartTick) / rate;
        float num = (float)(elapsed + effectiveOffsetMs / 1000.0);
        if (finishing)
        {
            tailStartDsp = AudioSettings.dspTime - elapsed;
            tailOffsetMs = effectiveOffsetMs;
            tailInputCalibration = calibration;
        }

        float effectiveVolume = prefs.IsMuted ? 0f : volumeStep / 10f;
        // volume 是实时设置：播放已经开始时也必须更新，不能只在 Play 时写一次。
        WavLoader.SetKeyboardVolume(effectiveVolume);
        if (finishing && num < 0f && num >= -1f && conductor.songposition_minusi >= keybdStartTick)
        {
            // 短录音可能在最后一击之后才应起播。输入泵已结束，交由音频时钟调度。
            var source = WavLoader.musicSource;
            source.Stop();
            source.clip = WavLoader.loaded_clip;
            source.pitch = 1f;
            source.time = 0f;
            source.PlayDelayed(-num);
        }
        else if (num >= 0f && num < WavLoader.loaded_clip.length)
        {
            bool offsetChanged = !WavLoader.musicSource.isPlaying || !keybdAppliedOffsetMs.HasValue
                || keybdAppliedOffsetMs.Value != effectiveOffsetMs;
            if (WavLoader.musicSource.clip != WavLoader.loaded_clip)
                WavLoader.musicSource.clip = WavLoader.loaded_clip;
            if (offsetChanged || Math.Abs(WavLoader.musicSource.time - num) > 0.02f)
                WavLoader.musicSource.time = num;
            keybdAppliedOffsetMs = effectiveOffsetMs;
            WavLoader.musicSource.pitch = 1f;
            if (!WavLoader.musicSource.isPlaying)
                WavLoader.Play_keybdsound(WavLoader.loaded_clip, effectiveVolume);
        }
        else if (WavLoader.musicSource.isPlaying)
            WavLoader.Stop_keybdsound();
    }

    // 结算后歌曲时钟可能停住。只在偏移变化时重排，音量变化不打断已排程的尾音。
    internal static void RefreshKeyboardTail()
    {
        var source = WavLoader.musicSource;
        if (is_playing || data == null || !HasKeybdSound || source == null || !source.isPlaying
            || WavLoader.loaded_clip == null || source.clip != WavLoader.loaded_clip) return;
        if (KeySoundPlayer.UseSynth) { WavLoader.Stop_keybdsound(); return; }

        var prefs = data.KeybdPrefs;
        int offset = prefs.CursorOffsetMs(Settings.MicrophoneOffset, tailInputCalibration);
        if (offset != tailOffsetMs)
        {
            double cursor = AudioSettings.dspTime - tailStartDsp + offset / 1000.0;
            if (cursor < -1.0 || cursor >= source.clip.length)
            {
                // 拖动滑条暂时越界时，保留上一次有效排程的寿命。调回可听区间时
                // 仍可定位，手动停止、换局或自然播完则照常由 isPlaying 终止。
                WavLoader.SetKeyboardVolume(0f);
                return;
            }

            tailOffsetMs = offset;
            source.Stop();
            source.time = (float)Math.Max(0.0, cursor);
            if (cursor < 0.0) source.PlayDelayed((float)-cursor);
            else source.Play();
        }
        int volume = prefs.HasVolume ? prefs.Volume : Settings.KeybdSoundVolume;
        WavLoader.SetKeyboardVolume(prefs.IsMuted ? 0f : Mathf.Clamp(volume, 0, 20) / 10f);
    }
}
