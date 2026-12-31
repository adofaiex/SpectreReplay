using System;
using System.Collections.Generic;
using System.Linq;
using SpectreReplay.API;
using SpectreReplay.Features.Compat;
using UnityEngine;
using static SpectreReplay.SpectreState;

namespace SpectreReplay.Features.Replay;

internal static class ReplayPlayer
{
    // 复用列表，避免 PlayKeyboardEvent 每帧分配 List<INPUT>
    private static readonly List<KeyboardSimulation.INPUT> _inputBuffer = new List<KeyboardSimulation.INPUT>(256);

    // 镜像退回互斥只警告一次：这行日志是「开了 MirrorInputToOS 却没效果」时
    // 玩家能拿到的唯一线索（铁律：没挂上必须能看见）。
    private static bool _loggedMirrorFallback;
    // 只要本轮确实向 OS 发过镜像输入，Stop 就必须继续补发释放；
    // 不能在停止前重新读取 MirrorInputToOS，否则用户中途关掉选项会留下 OS 按键。
    private static bool _mirrorUsedThisPlayback;
    // 首键注入偏差日志的武装位：Start 与 FastForward 各自重新武装
    private static bool _pendingFirstKeyLog = true;
    private static double _gameplayStart = double.NegativeInfinity;
    private static int _pendingCountdownEnd;
    // 推进兜底的一次性日志武装位：只在每次回放的第一处兜底打一行（铁律：不许静默
    // 跳过——不兜底就是卡死，兜底了也必须能在日志里看见，否则玩家只会看到"这次又
    // 卡住了"，我们把这条路径改坏也没人发现）。
    private static bool _pendingAdvanceClampLog = true;
    // 推进卡住告警的一次性武装位（兜底之外的最后一道可观测性，见 ReportAdvanceStall）。
    private static bool _pendingAdvanceStallLog = true;

    internal static void Start()
    {
        if (!is_playing && !SpectreAPI.IsPlayingBlocked)
        {
            Stop();
            _mirrorUsedThisPlayback = false;
            CurrKeyState = new byte[256];
            ManagedInput.Clear();
            AsyncInputInjector.ResetForPlayback();
            PlayIndex = 0;
            // **这里必须从 0 开始，不能按 songposition_minusi 对齐。**
            // 那一刻 songposition_minusi 还是上一局遗留的陈旧值（Rewind() 只重置
            // dspTimeSong / crotchetAtStart，不碰 _songposition_minusi，
            // 见 scrConductor.cs:352-376），用曲中位置去对齐等于直接跳到文件末尾。
            // 检查点/中途开局的对齐由 Patch_Lifecycle 调 FastForward 负责。
            KeyEventIndex = 0;
            _gameplayStart = double.NegativeInfinity;
            _pendingCountdownEnd = 0;
            _pendingFirstKeyLog = true;
            _pendingAdvanceClampLog = true;
            _pendingAdvanceStallLog = true;
            if (!SpectreAPI.TryBeginPlayback()) return;
            is_recording = false;
            HitLocked = true;
            LateSaveMode = false;
            IgnoreMarkFail = true;

            // 把回放按键桥接给 KeyViewer 系显示模组。
            // 这些模组只读 Unity Input 或**它们自己被补丁过的** KeyInput.GetKey，
            // 而回放走的是托管覆盖 + SkyHook 合成事件，两条都不经过 Unity Input——
            // 不桥接的话键位显示器永远是黑的，即使游戏判定完全正常。
            // 在这里而不是 Main.OnToggle：模组加载顺序不保证 KeyViewer 先就绪，
            // 而回放开始时它一定已经在 AppDomain 里了。
            KeyViewerBridge.TryInstall();
            // Quartz（石英）同款待遇：它的雨滴链挂在 SkyHook 前缀上，与回声
            // 抑制器同槽竞争注册顺序，靠它自己看 OS 事件是概率性的。实时桥
            // 直喂它的公共外部驱动，顺序与 Mirror 开关都不再影响显示。
            QuartzLiveBridge.TryInstall();
            // CheryTools（CT）键位显示只轮询 Unity Input，没有外部驱动；
            // 桥在它每帧轮询之后改写结果，同样不依赖镜像开关与窗口聚焦。
            CheryToolsKvBridge.TryInstall();
            // ReplayInput 外部驱动契约（跨 KV 通用约定，RainingKeys 等同类模组
            // 都公开这个类型）：回放开始时发 OnStartInputs 进入受控模式
            // （停物理轮询、只认外部按键调用），结束时 OnEndInputs 还原。
            // 按类型名扫描全部程序集，找到几个驱动几个，不绑某一家。
            ReplayInputBridge.TryInstall();
        }
    }

    internal static void Stop(bool naturalEnd = false)
    {
        if (!naturalEnd) KeySoundPlayer.Stop();
        if (!is_playing)
        {
            // 自然结束已经释放输入，重开、卸载或显式停止仍要取消延后起播的尾音。
            if (!naturalEnd) WavLoader.Stop_keybdsound();
            return;
        }
        GCS.hitMarginLimit = Persistence.hitMarginLimit;

        // **先补发抬起，再清空。** 回放数据里常有「只有按下没有抬起」的孤立事件
        // （录制结束时按着的键不会产生 UP：录制在按键那一刻就停了）。这些键的
        // 按住状态会一路挂到 Stop 之后，而 Stop 之后 is_playing=false，
        // RDInput 覆盖随即失效、游戏读回真实键盘——那个键明明是空的，
        // 状态却已经泄漏到结算画面/关卡选择里。
        //
        // 顺序必须是「取快照 → 置 is_playing=false → 按快照发事件」：
        // 先置假才能让 Note 里的日志与查询语义正确，而快照保证我们发的是
        // 停止那一刻真正按住的那些键（清空之后就查不到了）。
        // **镜像松键的门槛必须先于 is_playing 翻假取好。** ManagedInput.Mirror
        // 把 is_playing 算进条件，而 Stop 恰恰先翻假——照旧用那个属性的话
        // 这个松键块恒为死代码，OS 层按住的键会一直滞留到玩家物理再按一次
        // 同一个键（2026-11-07「回放按键滞留」实测的根因；Esc 暂停后退出是
        // 最容易踩中的路径：暂停期泵停转，退出走 Stop，松键再被死门吞掉）。
        // 抬起我们自己按下去的键不需要聚焦也不需要 is_playing：给没按过的
        // 键发 KEYUP 是无操作，按过而漏发才是真滞留。
        bool releaseMirrorKeys = _mirrorUsedThisPlayback;
        List<ushort> stillHeld = ManagedInput.SnapshotHeld(includePendingReleases: true);
        is_playing = false;
        for (int i = 0; i < stillHeld.Count; i++)
            ReleaseLeakedKey(stillHeld[i]);
        Features.VideoRender.RenderOverlayCapture.ResetJrpKeys();
        // 回放结束：清掉托管输入状态，避免残留的按住键继续被 RDInput 报出来
        ManagedInput.Clear();
        if (releaseMirrorKeys)
        {
            var releases = new List<KeyboardSimulation.INPUT>();
            for (int i = 1; i < 256; i++)
            {
                if ((CurrKeyState[i] & 0x80) != 0)
                {
                    releases.Add(KeyboardSimulation.MakeInput((byte)i, false, IsExtendedKey((ushort)i)));
                }
            }
            KeyboardSimulation.SendInputs(releases);
        }
        _mirrorUsedThisPlayback = false;
        // Quartz 实时桥收尾：补发抬起、卸兜底源、把输入通道还给 Quartz 自己。
        QuartzLiveBridge.Shutdown();
        // ReplayInput 契约收尾：OnEndInputs 清容器并还原玩家的普通键位显示。
        // 漏了它会卡在受控模式——物理轮询已停，画面永远停在最后一次按键。
        ReplayInputBridge.Shutdown();
        // 场景已卸时 instance 为 null：noFail 无从复原，但后续清理（键盘音停播、
        // CachedNoFail/IgnoreMarkFail 复位）必须照常跑到尾
        var controller = scrController.instance;
        if (controller != null)
            controller.noFail = CachedNoFail ?? false;
        CachedNoFail = null;
        // 判定模式还原：回放期可能套用过录像的难度（见 Patch_Lifecycle 的自动对齐）。
        // 玩家自己的默认难度存在 Persistence、从未被改过，所以这里还原的是
        // 「本局开始前 GCS 里的值」——与 noFail 的 CachedNoFail 同一套语义。
        if (CachedDifficulty.HasValue)
        {
            GCS.difficulty = CachedDifficulty.Value;
            CachedDifficulty = null;
            SyncDifficultyLabel();
        }
        IgnoreMarkFail = false;
        // **HitLocked 必须在这里复位。** 它是「回放/录制期间由我们接管命中」的闸门，
        // Patch_Recording 的 scrPlayer.Hit Prefix 见到它为真就直接 return false——
        // 游戏自己的判定整局被跳过。停止回放时若只翻 is_playing 而留着它，玩家从
        // 回放页点「停止」继续打这一关，会发现**怎么打都不判定**，只能重开关卡；
        // 这个状态还会跟着进下一次录制（hit 全被吞，录出一份没有命中的回放）。
        HitLocked = false;
        SyncEditorNoFailButton();
        try
        {
            if (naturalEnd) Patch_PlayerControlUpdate.SyncKeyboardSound(finishing: true);
            else WavLoader.Stop_keybdsound();
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }
    }

    /// <summary>
    /// 给一个只按下、从未抬起的回放键补发抬起。
    ///
    /// <para>只走 SkyHook 广播（如果那条链可用）：合成一个 KeyReleased 事件
    /// 灌回事件管线，游戏自己的 keyMask 与订阅 KeyUpdated 的模组都会看到
    /// 正确的抬起。SendInput 路径不需要补——它本来就在每次 Stop 时按
    /// <c>CurrKeyState</c> 发抬起（见 Stop 后半段）。</para>
    /// </summary>
    private static void ReleaseLeakedKey(ushort vk)
    {
        try
        {
            if (!AsyncInputInjector.Injectable)
            {
                ManagedInput.MarkNativeKeysForCleanup();
                return;
            }
            // 用当前钉扎/实时位置都行：这里只关心「事件到达且是抬起」，
            // 时间戳落在现在即可（Inject 内部按 dsp 基准换算）。
            scrConductor conductor = ADOBase.conductor;
            if (conductor == null || conductor.song == null)
            {
                ManagedInput.MarkNativeKeysForCleanup();
                return;
            }
            double pos = CurrentSongPosition(conductor, out bool ready);
            if (!ready || !AsyncInputInjector.Inject(vk, false, pos))
                ManagedInput.MarkNativeKeysForCleanup();
        }
        catch (Exception ex)
        {
            // 补发抬起是清理性质的，失败不该影响 Stop 的其余步骤
            Debug.LogWarning("[SpectreReplay] 补发按键抬起失败 vk=" + vk + ": " + ex.Message);
        }
    }

    internal static void FastForward(int targetFloor, bool runStartAlignment = false)
    {
        if (data == null) return;

        _pendingCountdownEnd = 0;
        int startTile = data.StartTile ?? 0;
        _gameplayStart = ADOBase.lm != null && startTile >= 0 && startTile < ADOBase.lm.listFloors.Count
            ? ADOBase.lm.listFloors[startTile].entryTimeAfterExtraBeats
            : double.NegativeInfinity;

        // 兜底保持 0（从头播），不要落到 Count。
        // PlayIndex = Count 会让 Patch_Playback 的完成判定
        // `PlayIndex >= Count && KeyEventIndex >= Count` 在**开始那一帧**成立，
        // 于是回放立即自我 StopPlaying——玩家看到的就是「跳转后按键完全没有反应」。
        // 从头播最多是错位，落在末尾是直接结束，后者严重得多。
        PlayIndex = 0;
        for (int i = 0; i < data.HitSnapshots.Count; i++)
        {
            if (data.HitSnapshots[i].CurrentFloorID >= targetFloor)
            {
                PlayIndex = i;
                break;
            }
        }
        // 边界检查要含下界：只判上界时负的 targetFloor 会通过检查，
        // 紧接着 listFloors[targetFloor] 抛 IndexOutOfRangeException。
        //
        // 取不到目标时间时（lm 未就绪、索引越界）**不要动 KeyEventIndex**，
        // 保持 Start() 给的 0 继续走。此时无法判断该从哪条事件接上，把游标
        // 推到末尾等于把整局按键全部丢掉；从当前位置继续虽然可能重复前几个事件，
        // 但按键至少还在。
        if (ADOBase.lm != null && targetFloor >= 0 && targetFloor < ADOBase.lm.listFloors.Count)
        {
            // **锚点必须与游戏判定开启点同源。** 检查点开始时游戏走 States.
            // Checkpoint：音乐淡入、位置从 entryTime 之前起走，判定要等位置
            // 到达 entryTimeAfterExtraBeats 才开始——期间玩家的按键游戏根本
            // 不认（判定未开），键游标若锚在 entryTime 会把这段「前导期按键」
            // 当成有效首键，等判定开始才注入，首键晚 345ms（2026-11-07 实测）。
            // 锚到 entryTimeAfterExtraBeats：前导期按键跳过，首个有效键与判定
            // 开启同拍。
            double targetTime = ADOBase.lm.listFloors[targetFloor].entryTimeAfterExtraBeats;
            KeyEventIndex = data.KeyEvents.Count;
            for (int i = 0; i < data.KeyEvents.Count; i++)
            {
                if (data.KeyEvents[i].SongPosition >= targetTime)
                {
                    KeyEventIndex = i;
                    break;
                }
            }
            // 中间开始对齐诊断（2026-11-07「按键提前」排查）：游戏的检查点
            // 判定要等位置到达 entryTimeAfterExtraBeats（entryTime + extraBeats
            // 拍的前导）才开始，键游标却锚在 entryTime——两者之差就是「提前量」
            // 的候选来源，首键时间落在哪一段一看便知。
            double afterExtra = ADOBase.lm.listFloors[targetFloor].entryTimeAfterExtraBeats;
            string firstKey = KeyEventIndex < data.KeyEvents.Count
                ? data.KeyEvents[KeyEventIndex].SongPosition.ToString("0.000")
                : "无";
            Debug.Log("[SpectreReplay] FastForward 对齐：floor=" + targetFloor
                + " entryTime=" + targetTime.ToString("0.000")
                + " 判定开始=" + afterExtra.ToString("0.000")
                + " 首键=" + firstKey
                + " keyIndex=" + KeyEventIndex + "/" + data.KeyEvents.Count);
        }

        // 开局先清空键显，避免在第一帧把倒计时结束时的按住态提前点亮。
        int restoreFrom = runStartAlignment ? KeyEventIndex : 0;
        RebuildHeldInputs(restoreFrom);
        // 仅从录像本身的起点回放预备段。中途检查点前面的事件属于已跳过的玩法。
        if (runStartAlignment && targetFloor == startTile && KeyEventIndex > 0)
        {
            _pendingCountdownEnd = KeyEventIndex;
            KeyEventIndex = 0;
        }
        _pendingFirstKeyLog = true;

    }

    // 重建关卡前后都用游戏的实际砖时间。首次开播前时间轴索引可能还没有楼层。
    internal static int FindFloorAtTime(double target)
    {
        var floors = ADOBase.lm?.listFloors;
        if (floors == null || floors.Count == 0) return -1;
        int targetFloor = 0;
        for (int i = 0; i < floors.Count; i++)
        {
            if (floors[i].entryTime <= target)
                targetFloor = i;
            else
                break;
        }

        return targetFloor;
    }

    /// <summary>
    /// 从任意歌曲时间继续回放。按键游标按时间二分，命中游标按目标砖块对齐。
    /// </summary>
    internal static bool SeekToTime(double targetSongPosition)
    {
        if (data == null) return false;
        double target = targetSongPosition;
        if (double.IsNaN(target) || double.IsInfinity(target))
            target = 0.0;

        int targetFloor = FindFloorAtTime(target);
        if (targetFloor < 0) return false;
        FastForward(targetFloor);

        int keyIndex = 0;
        int upper = data.KeyEvents.Count;
        while (keyIndex < upper)
        {
            int middle = keyIndex + (upper - keyIndex) / 2;
            if (data.KeyEvents[middle].SongPosition < target) keyIndex = middle + 1;
            else upper = middle;
        }
        KeyEventIndex = keyIndex;

        RebuildHeldInputs();
        _pendingFirstKeyLog = true;

        return true;
    }

    /// <summary>
    /// Rebuild the complete input state at the current key cursor.
    /// Both replay judgment and the Quartz KeyViewer must see the same prefix;
    /// keeping this in one place prevents a seek path from updating only one side.
    /// </summary>
    private static void RebuildHeldInputs(int restoreFrom = 0)
    {
        KeySoundPlayer.Stop();
        CurrKeyState = new byte[256];
        ManagedInput.Clear();
        Features.VideoRender.RenderOverlayCapture.ResetQuartzKeys();
        Features.VideoRender.RenderOverlayCapture.ResetJrpKeys();
        QuartzLiveBridge.ResetLive();

        if (data?.KeyEvents != null)
        {
            int end = Math.Max(0, Math.Min(KeyEventIndex, data.KeyEvents.Count));
            int start = Math.Max(0, Math.Min(restoreFrom, end));
            for (int i = start; i < end; i++)
            {
                var ev = data.KeyEvents[i];
                ushort num = ev.KeyCode < Settings.key_code_convert.Length
                    ? Settings.key_code_convert[ev.KeyCode]
                    : (ushort)0;
                // Hotkeys were recorded in older replays; Restore does not write
                // a frame stamp, so restoring them would leave them stuck down.
                if (ev.IsPressed && (num == 0 || num == 27 || ManagedInput.IsModHotkey(num))) continue;
                if (ev.SongPosition < _gameplayStart || ManagedInput.Countdown.Owns(ev.KeyCode))
                    ManagedInput.Countdown.Track(ev.KeyCode, num, ev.IsPressed, out _, restore: true);
                else
                    ManagedInput.Restore(num, ev.IsPressed, ev.KeyCode);
            }
        }

        // **实时桥只喂净按住态，不喂历史边沿。** 游标之前的每条事件都会被
        // Restore 走一遍（成对抵消，游戏侧状态正确），但把每条 down 也喂给
        // 雨滴队列的话，开局/跳转的那一帧里每个历史按键都喷一次雨——玩家
        // 看到的就是「刚开始播放就一排键被按下」（2026-11-07 实测；今天的
        // 无条件对齐让它从检查点开局扩大到了每次 0:00 开局）。显示层只关心
        // 「此刻什么还按着」，所以等净态算完再一次性播种。
        QuartzLiveBridge.SeedHeld();
        // ReplayInput 契约没有状态播种接口，只有边沿：重发 OnStartInputs 把容器
        // 重建回干净受控态，再按净按住态逐键补 Down。跳过段的历史边沿不喂
        // ——与上面 Quartz「只喂净按住态」同一取舍。
        ReplayInputBridge.Reseed();
        foreach (ushort vk in ManagedInput.SnapshotHeld())
        {
            Features.VideoRender.RenderOverlayCapture.QuartzKey(vk, true);
            Features.VideoRender.RenderOverlayCapture.JrpKey(vk, true);
        }
        // Public subscribers also need the rebuilt held set, but not the skipped edges.
        ManagedInput.BroadcastHeld();

        // Keep the SendInput mirror in sync so Stop() releases exactly the keys
        // that remain held after the rebuild.
        for (int vk = 1; vk < CurrKeyState.Length; vk++)
        {
            if (_mirrorUsedThisPlayback && ManagedInput.IsGameplayHeld((ushort)vk)) CurrKeyState[vk] = 128;
        }
    }

    /// <summary>
    /// Seed Quartz with the held set after its driver is installed.
    /// ReplayPlayer.FastForward runs before VideoFrameSource enters driver mode,
    /// so events consumed during that interval never reach Quartz's queue.
    /// </summary>
    internal static void SyncQuartzHeld()
    {
        Features.VideoRender.RenderOverlayCapture.ResetQuartzKeys();
        foreach (ushort vk in ManagedInput.SnapshotHeld())
        {
            Features.VideoRender.RenderOverlayCapture.QuartzKey(vk, true);
            Features.VideoRender.RenderOverlayCapture.JrpKey(vk, true);
        }
    }

    internal static bool TryGetSongPosition(out double songPosition)
    {
        songPosition = 0.0;
        if (!is_playing)
            return false;
        songPosition = CurrentSongPosition(ADOBase.conductor, out bool ready);
        return ready;
    }
    internal static void PlayKeyboardEvent(bool flag)
    {
        // data 为空时（回放数据尚未装载/已被清空）直接返回：本方法每帧被调用，
        // 缺这一句就是每帧一次 NullReferenceException
        if (data == null || data.KeyEvents == null)
        {
            return;
        }

        // **结束判定必须排在「已耗尽」早退之前。**
        //
        // 最后一条按键事件通常在 PlayerControl 阶段就灌完了（KeyEventIndex 已经
        // 追平 Count）。之后关卡进入结算态，PlayerControl_Update 不再运行，
        // <see cref="Patch_PlayerControlUpdate"/> 里那条「命中与按键都耗尽就 Stop」
        // 的判定随之停摆；此时唯一还在每帧执行的就是本方法（Won_Update 的 Postfix）。
        //
        // 而它原先的第一道检查是「KeyEventIndex >= Count 就 return」——正好把
        // 这个唯一能收尾的入口挡在门外。后果不是「少一条提示」这么轻：
        // is_playing 永远为真 ⇒ ManagedInput.Active 永远为真 ⇒ RDInput 的
        // GetMain/GetState/GetStateKeys 全被回放数据覆盖，真人键盘完全失灵，
        // 结算画面按什么都不响应，只能去设置页手动卸载回放才能退出关卡。
        // 2026-10-24 实测：不渲染、仅正常播放回放，结束后同样必须卸载才能退出。
        //
        // 判据只认「按键已耗尽」，**不要求命中快照也吃完**：flag=true 只来自
        // Won_Update 的 Postfix，那时关卡已经打完，命中推进早就停了
        // （PlayerControl_Update 不再运行）。再要求 PlayIndex 追平，只要还剩
        // 几个快照没吃完就永远判不到结束——等于没修。
        if (flag && KeyEventIndex >= data.KeyEvents.Count)
        {
            KeyEventIndex = 0;
            PlayIndex = 0;
            Debug.Log("[SpectreReplay] replay finished (keys exhausted in Won state), stopping playback");
            PlayActions.StopPlaying(naturalEnd: true);
            TriggerMessage(LocalizationManager.GetLocalizedText("note.stop_playing"));
            return;
        }

        if (KeyEventIndex < 0 || KeyEventIndex >= data.KeyEvents.Count)
        {
            return;
        }
        // 本方法由 scrController.Won_Update 的 Postfix **每帧**调用（结算阶段亦如此）。
        // conductor 为空/已销毁时（场景卸载中、关卡尚未就绪）直接返回：否则每帧抛一次
        // 异常，而 Unity 已销毁的对象再访问其成员会抛 MissingReferenceException。
        scrConductor conductor = ADOBase.conductor;
        if (conductor == null)
        {
            return;
        }
        // 与 PumpInput() 同因：songposition_minusi 在同一帧的 Update 末尾才重算，
        // 这里读到的是上一帧的值。按游戏自己的公式现场算。
        double songPosition = CurrentSongPosition(conductor, out bool ready);
        if (!ready) return;

        PumpInput(songPosition, conductor);
        if (KeyEventIndex >= data.KeyEvents.Count)
        {
            if (flag)
            {
                KeyEventIndex = 0;
                PlayIndex = 0;
                PlayActions.StopPlaying(naturalEnd: true);
                TriggerMessage(LocalizationManager.GetLocalizedText("note.stop_playing"));
            }
        }
    }

    /// <summary>
    /// 把已经到时的按键事件灌进托管输入状态（以及 SendInput 缓冲）。
    ///
    /// **必须在游戏读输入之前调用。** 游戏读输入的时序是
    /// <c>PlayerControl_Update → Simulated_PlayerControl_Update</c>（scrController.cs:552），
    /// 后者内部按 :417 → :430 → :433 → :434 依次读 <c>ValidInputWasReleased</c> /
    /// <c>ValidInputWasTriggered</c>（含 mainPressCount）/ <c>holding</c> / <c>keyTimes</c>。
    /// 所以注入挂在两条驱动链的入口 Prefix 上（见 Patch_RDInput），
    /// 而 <see cref="PlayKeyboardEvent"/>（Won_Update 的 Postfix）只是结算阶段的兜底——
    /// 它跑在读取之后，只补 SendInput，不能作为主路径。
    /// </summary>
    internal static void PumpInput()
    {
        if (!is_playing) return;
        if (data == null || data.KeyEvents == null) return;
        if (KeyEventIndex < 0 || KeyEventIndex >= data.KeyEvents.Count) return;
        scrConductor conductor = ADOBase.conductor;
        if (conductor == null) return;
        double songPosition = CurrentSongPosition(conductor, out bool ready);
        if (!ready) return;
        PumpInput(songPosition, conductor);
    }

    /// <summary>
    /// 按 scrConductor 自己的公式现场求歌曲位置（scrConductor.cs:850-857）。
    ///
    /// <paramref name="ready"/> 为 false 表示时钟还没建立：此时返回值的量级
    /// 是"音频系统启动以来的秒数"，拿它去比事件时间会把整局按键一次灌完。
    /// 这是「播放一瞬间全部模拟完」的成因。
    /// </summary>
    private static double CurrentSongPosition(scrConductor conductor, out bool ready)
    {
        ready = false;

        // **渲染期以钉扎时间轴为唯一时间源。**
        //
        // 渲染时画面侧（songposition_minusi 的 getter 被替换）与命中侧
        // （Patch_PlayerControlUpdate 读同一个钉扎值）都按 VideoRender.PinnedSongPosition
        // 推进，而这里原本按 dspTime 现场重算——那是**另一条时钟**。两条时钟的速率
        // 只在渲染恰好等于实时时才一致；离线渲染慢于实时（编码/回读是瓶颈）时
        // 二者越走越开，按键于是整体早于或晚于画面，听起来就是「回放慢拍子」。
        //
        // 三处（画面 / 命中 / 按键）必须同源，所以渲染期直接取钉扎值。
        // 非渲染期 TimePinned 恒为假，原样走下面的游戏公式，行为不变。
        if (Features.VideoRender.VideoRender.TryReadPinnedPosition(out double pinned))
        {
            ready = true;
            return pinned;
        }

        if (conductor == null || conductor.song == null) return 0.0;

        if (!GCS.d_oldConductor && !GCS.d_webglConductor)
        {
            // dspTimeSong 未排定时恰好是 0（Rewind 里显式置 0），此时下面的式子
            // 退化成 (dspTime - 0) * pitch，是几万秒量级的伪值，必须挡掉。
            //
            // 判据必须是 `== 0`，**不能用 `<= 0`**：从检查点起跑时游戏会执行
            // ScrubMusicToTime，把 dspTimeSong 设成 dspTime - entryTime，也就是一个
            // 大负数（例：29 - 214 = -184.9）。那个负数正是「歌曲从第 214 秒开始」的
            // 表达方式，挡掉它会让整段回放一个按键都灌不进去。
            if (conductor.dspTimeSong == 0.0) return 0.0;
            ready = true;
            return (conductor.dspTime - conductor.dspTimeSong - (double)scrConductor.calibration_i)
                   * (double)conductor.song.pitch - conductor.addoffset;
        }

        ready = true;
        return (double)(conductor.song.time - scrConductor.calibration_i)
               - conductor.addoffset / (double)conductor.song.pitch;
    }

    private static void PumpInput(double songPosition, scrConductor conductor)
    {
        if (!is_playing) return;
        if (data == null || data.KeyEvents == null) return;
        if (KeyEventIndex < 0 || KeyEventIndex >= data.KeyEvents.Count) return;

        if (conductor == null || conductor.song == null) return;

        // 时钟是否就绪由调用方的 CurrentSongPosition 判定（ready=false 已在上层返回），
        // 这里拿到的一定是同一时刻算出的真实歌曲位置。

        // 时钟就绪时已过首拍（如关闭倒计时），沿用原先的开局锚点，避免补播整个前缀。
        if (_pendingCountdownEnd > 0)
        {
            if (songPosition >= _gameplayStart) KeyEventIndex = _pendingCountdownEnd;
            _pendingCountdownEnd = 0;
            if (KeyEventIndex >= data.KeyEvents.Count) return;
        }

        KeySoundPlayer.Pump(songPosition, conductor);
        // 无待办事件时提前返回，避免空 List 分配
        if (songPosition < data.KeyEvents[KeyEventIndex].SongPosition)
            return;

        const int MaxEventsPerFrame = 64;
        int pumped = 0;

        var inputs = _inputBuffer;
        inputs.Clear();
        bool asyncInject = AsyncInputInjector.Injectable && AsyncInputInjector.Healthy;
        // SendInput（镜像显示）与合成事件注入**并存**：OS 级按键是给只读
        // Unity Input 的显示模组看的。它的回声会被 SkyHook 钩子再捕一次，
        // Patch_MirrorEchoSuppressor 在 HookCallback 入口把回声掐掉，判定
        // 只认合成事件一份。抑制补丁没挂上（游戏改形状/挂载失败）时退回
        // 互斥——宁可显示模组失明，不能同一颗键判两遍。
        // 挂载状态必须查 SpectrePatchHub（属性补丁的登记册）；PatchManager
        // 的挂载集只记手工补丁类，查那边恒 false（2026-10-30 实测的错账）。
        bool suppressorArmed = PatchShared.SpectrePatchHub.IsApplied(typeof(Patch_MirrorEchoSuppressor));
        bool sendInput = ManagedInput.Mirror && (!asyncInject || suppressorArmed);
        if (ManagedInput.Mirror && asyncInject && !suppressorArmed && !_loggedMirrorFallback)
        {
            _loggedMirrorFallback = true;
            Debug.LogWarning("[SpectreReplay] 镜像到 OS 未生效：回声抑制补丁未挂载，"
                + "退回互斥（防止同一颗键判两遍）");
        }
        while (KeyEventIndex < data.KeyEvents.Count
            && pumped < MaxEventsPerFrame
            && songPosition >= data.KeyEvents[KeyEventIndex].SongPosition)
        {
            var ev = data.KeyEvents[KeyEventIndex];
            // 回放文件里的键码是 ushort，损坏/伪造文件可能越界；映射表恒为 256 长度，
            // 直接索引会在每帧回放里抛 IndexOutOfRange。越界键按被屏蔽键（0）处理跳过
            ushort num = ev.KeyCode < Settings.key_code_convert.Length
                ? Settings.key_code_convert[ev.KeyCode]
                : (ushort)0;
            bool sourceChanged = false;
            bool aggregateChanged = false;
            ushort aggregateVk = num;
            if (!ev.IsPressed || (num != 0 && num != 27 && !ManagedInput.IsModHotkey(num)))
            {
                // 托管输入侧：把回放状态并进 RDInput 的查询结果（见 Patch_RDInput）。
                // 与平台/聚焦无关，也【不】受 IsBlockedKey 影响——那个表是给
                // SendInput 用的（OS 级注入修饰键会干扰系统），托管路径没有这个问题。
                // 不过滤修饰键：原版 holdKeys 由 RDInput.GetMainHeldKeys 填充，
                // Shift/Ctrl/Alt 同样算「按住」；若在此滤掉，录音里只按住修饰键的长条
                // 会在回放时被判成松手。Esc(27) 与 0（未映射/无效）仍排除。
                bool displayChanged;
                if (ev.SongPosition < _gameplayStart || ManagedInput.Countdown.Owns(ev.KeyCode))
                {
                    displayChanged = ManagedInput.Countdown.Track(ev.KeyCode, num, ev.IsPressed, out aggregateVk);
                }
                else
                {
                    sourceChanged = ManagedInput.Note(num, ev.IsPressed, ev.KeyCode,
                        out aggregateChanged, out aggregateVk);
                    displayChanged = aggregateChanged && !ManagedInput.Countdown.IsHeld(aggregateVk);
                    if (_pendingFirstKeyLog && sourceChanged)
                    {
                        _pendingFirstKeyLog = false;
                        double keyTime = ev.SongPosition;
                        Debug.Log("[SpectreReplay] 回放首键注入：键时间 " + keyTime.ToString("0.000")
                            + "s，当前位置 " + songPosition.ToString("0.000")
                            + "s，偏差 " + ((songPosition - keyTime) * 1000.0).ToString("F0")
                            + "ms（正=晚打，负=早打）");
                    }
                }
                // Quartz, ReplayInput, and the other KeyViewer consumers expose a
                // target-key state, so only the aggregate 0↔1 edge is broadcast.
                if (displayChanged)
                {
                    Features.VideoRender.RenderOverlayCapture.QuartzKey(aggregateVk, ev.IsPressed);
                    QuartzLiveBridge.Edge(aggregateVk, ev.IsPressed);
                    ReplayInputBridge.Edge(aggregateVk, ev.IsPressed);
                }
                // The async game input path is event/count based. Keep every real
                // source edge (including two distinct downs mapped to one target VK).
                bool injected = false;
                if (sourceChanged && (ev.IsPressed || aggregateChanged)
                    && asyncInject && AsyncInputInjector.Healthy)
                {
                    try
                    {
                        injected = AsyncInputInjector.Inject(aggregateVk, ev.IsPressed,
                            ev.SongPosition, out long eventTicks, ev.RecordedSongPosition);
                        if (injected)
                        {
                            bool heldBefore = !aggregateChanged || !ev.IsPressed;
                            ManagedInput.AssociateInjectedEvent(ev.KeyCode, aggregateVk, ev.IsPressed,
                                heldBefore, ManagedInput.IsGameplayHeld(aggregateVk), eventTicks);
                        }
                    }
                    catch (Exception ex) { Debug.LogException(ex); }
                }
                if (displayChanged && !injected)
                    Features.VideoRender.RenderOverlayCapture.JrpKey(aggregateVk, ev.IsPressed,
                        ev.SongPosition, ev.RecordedSongPosition);
            }
            // 松键认实际发过的 OS DOWN，不重读聚焦、镜像选项或新热键门槛。
            bool releaseMirrored = !ev.IsPressed && aggregateVk < CurrKeyState.Length
                && (CurrKeyState[aggregateVk] & 0x80) != 0;
            if (aggregateChanged && aggregateVk != 0
                && (releaseMirrored || (ev.IsPressed && sendInput
                    && !IsBlockedKey(aggregateVk) && !ManagedInput.IsModHotkey(aggregateVk))))
            {
                _mirrorUsedThisPlayback = true;
                inputs.Add(KeyboardSimulation.MakeInput((byte)aggregateVk, ev.IsPressed,
                    IsExtendedKey(aggregateVk)));
                CurrKeyState[aggregateVk] = (byte)(ev.IsPressed ? 128u : 0u);
            }
            KeyEventIndex++;
            pumped++;
        }
        KeyboardSimulation.SendInputs(inputs);
    }

    /// <summary>
    /// 回放推进兜底：这一击"按角度重判"不会计入、而录制里它推进了砖块时，返回改写后的
    /// 星球角度（落进游戏一定会计入的窗口边缘）；不需要改写时返回 null。
    ///
    /// <para><b>为什么必须有。</b>泵的推进条件是"当前砖 == 快照砖"：重判拒绝这一击，
    /// 砖块不动，而下一条快照记在下一块砖上——条件再也不会成立，行星原地打转、曲子照放，
    /// 而游戏的 noFail 兜底（<c>Die()</c> 里那次强制 <c>Hit(null)</c>）被 HitLocked 挡掉，
    /// 没有任何自愈路径。触发条件是"重判窗口比录制时窄"，不是坏文件：录制判的是音频
    /// tick（时间），回放判的是角度，两者只在有效 BPM 低时等价（详见
    /// <see cref="HitAdvanceGuard"/> 的说明与 2026-11-19 Atohs 实测）。</para>
    ///
    /// <para><b>为什么不按 60/45/30 复刻窗口。</b>高倍速段真实窗口由时间下限决定
    /// （780 BPM 下 Counted 是 152°/94°，不是 60°），自己算就会在边界上判错：该收的
    /// 没收 → 还是卡死；不该收的收了 → 判定被篡改。这里取游戏自己的
    /// <c>scrMisc.GetAdjustedAngleBoundaryInDeg</c>，与本帧判定用的是同一个函数。</para>
    ///
    /// <para><b>为什么还要看 HitMarginLimit。</b>档位抬高门槛：None 只要求"计入"，
    /// PerfectsOnly / PurePerfectOnly 分别要求 Perfect / Pure 档，窗口更窄。</para>
    /// </summary>
    internal static double? AdvanceClampAngle(scrPlayer player, HitSnapshot hitdata, bool nextAdvances)
    {
        if (player == null || hitdata == null || !nextAdvances) return null;
        // 这些情况游戏本来就会无条件计入（SwitchChosen:661 的判据），不存在"重判不认"，
        // 别去动角度：midspin / nofail 兜底命中 / 下一块砖是 auto / 录制那一击是 autoplay。
        // （autoplay 看 hitdata.IsAuto，不看 player.auto：后者含上一击的 RDC.auto 残留。）
        if (hitdata.MidspinInfiniteMargin || hitdata.NoFailHit || hitdata.NextFloorAuto) return null;
        if (hitdata.IsAuto && !RDC.useOldAuto) return null;
        // **自由漫游段必须原样重放。** gameworld == false 时 SwitchChosen 走的是落点
        // 选择分支（scrPlanet.cs:659-682）：角度只用来 snap 到某块砖、不参与判定。
        // 把录制角度收进判定窗口，等于把行星挪到另一个方向、选错落点——和"判定被
        // 篡改"同级。这里读的就是 SwitchChosen 自己的那个源
        // （scrPlanet.controller => scrController.instance），不是另一份状态。
        scrController controller = scrController.instance;
        if (controller == null || !controller.gameworld) return null;

        scrPlanet planet = player.planetarySystem?.chosenPlanet;
        scrConductor conductor = ADOBase.conductor;
        if (planet == null || conductor == null || conductor.song == null) return null;

        // 与游戏同口径：SwitchChosen 传给 GetHitMarginInDeg 的是 (float)(bpm * speed)，
        // 这里也按 float 收敛——边界上的最后一两度差异会让"收不收"翻面。
        double bpmTimesSpeed = (float)((double)conductor.bpm * player.planetarySystem.speed);
        if (Math.Abs(bpmTimesSpeed) < 1e-6) return null;
        // marginScale 与 SwitchChosen 同源：取下一块砖的（没有下一块就是 1）。
        double marginScale = player.currFloor != null && player.currFloor.nextfloor != null
            ? player.currFloor.nextfloor.marginScale
            : 1.0;
        if (!GameCompat.AngleBoundary(GCS.difficulty, bpmTimesSpeed, conductor.song.pitch, marginScale,
                out double countedDeg, out double perfectDeg, out double pureDeg))
            return null;

        double boundaryDeg = HitAdvanceGuard.RequiredBoundaryDeg(
            (int)GCS.hitMarginLimit, countedDeg, perfectDeg, pureDeg);
        if (!HitAdvanceGuard.TryClampCurrAngle(hitdata.CurrAngle, boundaryDeg, forceCounted: false,
                nextAdvances: true, out double clampedRad))
            return null;

        // CurrAngle = (angle - targetExitAngle) * dir，dir = isCW ? +1 : -1；dir 是 ±1，
        // 所以反解用乘不用除。返回的仍是"星球角度"字段值。
        double dir = player.planetarySystem.isCW ? 1.0 : -1.0;

        if (_pendingAdvanceClampLog)
        {
            _pendingAdvanceClampLog = false;
            // 角度按"偏早/偏晚 + 绝对值"打，别打带符号的 ±：录制角度是负的时
            // 会印成「收进 ±-93.59°」（第一版就是这么出的洋相）。
            double recordedDeg = hitdata.CurrAngle * HitAdvanceGuard.RadToDeg;
            double clampedDeg = clampedRad * HitAdvanceGuard.RadToDeg;
            Debug.Log("[SpectreReplay] 推进兜底：floor=" + hitdata.CurrentFloorID
                + (recordedDeg < 0.0 ? " 录制偏早 " : " 录制偏晚 ") + Math.Abs(recordedDeg).ToString("F2")
                + "° 超出窗口 ±" + boundaryDeg.ToString("F2") + "°（" + GCS.difficulty
                + " / " + GCS.hitMarginLimit + "）→ 收进 " + Math.Abs(clampedDeg).ToString("F2") + "° 再判");
        }

        return hitdata.TargetExitAngle + clampedRad * dir;
    }

    /// <summary>
    /// 推进卡住的**只报告**诊断（不改任何状态）。
    ///
    /// <para><b>为什么需要。</b>泵的条件是"当前砖 == 快照砖"：数据砖跑在游戏砖前面、
    /// 而角度早已越过该击的触发角 = 这一击不会被消费，后面每一条也都不会被消费——
    /// 回放从此静止（曲子照放、行星原地打转、没有任何报错）。2026-11-19 那次 Strict
    /// 卡死就是这种形态，日志里一个字都没有，只能靠离线复刻整份数据才定位。
    /// 兜底（<see cref="AdvanceClampAngle"/>）负责能修的那一类，这条负责"再出别的
    /// 原因时至少能看见"。</para>
    ///
    /// <para>只记一次：同一份回放重复打印没有信息量，反而会把真线索挤出日志。</para>
    /// </summary>
    internal static void ReportAdvanceStall(scrController controller, HitSnapshot expected, float angle)
    {
        if (!_pendingAdvanceStallLog || controller == null || expected == null) return;
        // 自由漫游段的角度不参与判定（落点选择分支），砖号也不代表顺序；那里没有
        // "重判拒绝导致卡死"这回事，别报。
        if (!controller.gameworld) return;
        scrFloor gameFloor = controller.currFloor;
        if (gameFloor == null) return;
        // 自由漫游区里砖号不代表顺序（行星可能落在任意一块），此时"数据砖在前"是正常
        // 现象而不是卡死；只有同一区内才谈推进顺序。
        if (expected.curFreeRoamSection != controller.curFreeRoamSection) return;
        if (expected.CurrentFloorID <= gameFloor.seqID) return;
        // 角度还没到触发角：属于正常等待，不是卡死。
        if ((double)angle < expected.CurrAngle) return;
        _pendingAdvanceStallLog = false;
        Debug.LogWarning("[SpectreReplay] 回放推进卡住：数据砖=" + expected.CurrentFloorID
            + " 游戏砖=" + gameFloor.seqID
            + " playIndex=" + PlayIndex
            + " 本帧角度=" + angle.ToString("F3")
            + " 触发角=" + expected.CurrAngle.ToString("F3")
            + "（这一击没有推进砖块，泵会永远等它）");
    }

    internal static bool ReplayHitOld(scrPlayer player, HitSnapshot hitdata, double? angleOverride = null)
    {
        player.consecMultipressCounter = 0;
        // 命中路径上 controller 一定存在（游戏正是在派发命中），但场景卸载的中间态里
        // 静态 instance 可能已为 null。**只跳过依赖 controller 的两项赋值**并继续往下走：
        // 中途 return 会让后续的行星角度 / auto 标志 / SwitchChosen 都不执行，留下
        // "半个命中"的状态（行星没转、auto 没设），比缺两项 controller 级设置更糟。
        scrController controller = scrController.instance;
        if (controller != null)
        {
            controller.multipressPenalty = false;
            controller.noFailInfiniteMargin = hitdata.NoFailHit;
        }
        player.failBar.overloadCounter = 0f;
        bool isAuto = hitdata.IsAuto;
        player.planetarySystem.chosenPlanet.SetTargetExitAngle(hitdata.TargetExitAngle);
        player.midspinInfiniteMargin = hitdata.MidspinInfiniteMargin;
        player.failBar.overloadCounter = hitdata.OverloadCounter;
        player.planetarySystem.chosenPlanet.angle = angleOverride ?? hitdata.CachedAngle;
        RDC.auto = hitdata.IsAuto;
        player.responsive = true;
        IgnoreMarkFail = false;
        if (hitdata.NoFailHit)
        {
            scrMissIndicator val = player.planetarySystem.chosenPlanet.MarkFail();
            if (val != null)
            {
                val.BlinkForSeconds(3f);
            }
        }
        scrMisc.Vibrate(50L);
        if (!player.responsive || player.isReunifying)
        {
            return false;
        }
        if (ADOBase.isLevelEditor && ADOBase.controller.paused)
        {
            return false;
        }
        bool flag = player.planetarySystem.chosenPlanet.currfloor.nextfloor != null && player.planetarySystem.chosenPlanet.currfloor.nextfloor.auto;
        player.planetarySystem.chosenPlanet.cachedAngle = player.planetarySystem.chosenPlanet.angle;
        scrFloor currFloor = player.planetarySystem.chosenPlanet.player.currFloor;
        player.planetarySystem.chosenPlanet.next.planetRenderer.ChangeFace(true, false);
        scrPlanet chosenPlanet = player.planetarySystem.chosenPlanet;
        // SwitchChosen 在 r150 起多了一个 long? hitTick 形参：老版 0 参、新版 1 参，
        // 直接调用会按编译期签名绑定，旧游戏上抛 MissingMethodException，必须走兼容层择路
        player.planetarySystem.chosenPlanet = GameCompat.SwitchChosen(player.planetarySystem.chosenPlanet);
        bool result = chosenPlanet != player.planetarySystem.chosenPlanet;
        // r150 起准度条喂数搬进了 scrController.UpdateHitErrorMeter（由 scrPlayer.Hit 调用，
        // 内部还会自取 HitMargin 决定 tick 颜色）。此处若再按老签名补一次就会双记。
        // 有 UpdateHitErrorMeter 的版本一律交给游戏自己喂
        if (!GameCompat.HasUpdateHitErrorMeter
            && ADOBase.controller.errorMeter != null && ADOBase.controller.gameworld
            && (int)Persistence.hitErrorMeterSize > 0)
        {
            float num = (float)(chosenPlanet.cachedAngle - chosenPlanet.targetExitAngle);
            if (currFloor.isCCW)
            {
                num *= -1f;
            }
            if (!player.midspinInfiniteMargin)
            {
                // 走到这里必然是旧版（r150 起由 UpdateHitErrorMeter 自喂，上面已 return 掉）：
                // 旧 AddHit 没有 HitMargin 形参，margin 传参会被兼容层丢弃，仅供新签名分支占位
                if ((player.auto || flag) && !RDC.useOldAuto)
                {
                    GameCompat.ErrorMeterAddHit(ADOBase.controller.errorMeter, 0f,
                        HitMarginCompat.Absent, 1f, player.planetarySystem.chosenPlanet, currFloor);
                }
                else
                {
                    GameCompat.ErrorMeterAddHit(ADOBase.controller.errorMeter, num,
                        HitMarginCompat.Absent, (float)player.currFloor.marginScale,
                        player.planetarySystem.chosenPlanet, currFloor);
                }
            }
        }
        if (ADOBase.playerIsOnIntroScene)
        {
            return result;
        }
        bool flag2 = player.planetarySystem.chosenPlanet.currfloor.holdLength == -1 || (player.planetarySystem.chosenPlanet.currfloor.holdLength > -1 && ADOBase.controller.lastCamPulseFloor < player.planetarySystem.chosenPlanet.currfloor.seqID);
        ADOBase.controller.lastCamPulseFloor = player.planetarySystem.chosenPlanet.currfloor.seqID;
        scrCamera camy = ADOBase.controller.camy;
        if (flag2)
        {
            camy.UpdateFollowCam(false);
        }
        if (camy.isPulsingOnHit && flag2)
        {
            camy.Pulse();
        }
        bool flag3 = true;
        if (ADOBase.lm != null && ADOBase.controller.gameworld)
        {
            if (player.currFloor.midSpin || (player.currFloor.seqID > 0 && ADOBase.lm.listFloors[player.currFloor.seqID - 1].holdLength > -1))
            {
                flag3 = false;
            }
            if (player.currFloor.seqID > 1 && ADOBase.lm.listFloors[player.currFloor.seqID - 1].midSpin && ADOBase.lm.listFloors[player.currFloor.seqID - 2].holdLength > -1)
            {
                flag3 = false;
            }
        }
        if (flag3)
        {
            if (scnEditor.instance != null)
            {
                scnEditor.instance.OttoBlink();
            }
            if (VirtualAvatarCanvas.instance != null)
            {
                VirtualAvatarCanvas.instance.Hit(player.playerID);
            }
        }
        if (player.currFloor.midSpin)
        {
            player.midspinInfiniteMargin = true;
            player.keyTimes.Add(Time.unscaledTimeAsDouble);
        }
        else
        {
            player.midspinInfiniteMargin = false;
        }
        player.planetarySystem.chosenPlanet.Update_RefreshAngles();
        if (!hitdata.NextFloorAuto && hitdata.RDC_auto)
        {
            RDC.auto = true;
        }
        else
        {
            RDC.auto = false;
        }
        // 收尾：controller 缺失时跳过（不抛）
        scrController tailController = scrController.instance;
        if (tailController != null)
        {
            tailController.noFailInfiniteMargin = false;
        }
        IgnoreMarkFail = true;
        return result;
    }

    internal static bool ReplayHit(scrPlayer player, HitSnapshot hitdata, double? angleOverride = null)
    {
        if (debug_use_old_hit)
        {
            return ReplayHitOld(player, hitdata, angleOverride);
        }
        player.consecMultipressCounter = 0;
        // 同 ReplayHitOld：只跳过依赖 controller 的两项，其余照常
        scrController controller = scrController.instance;
        if (controller != null)
        {
            controller.multipressPenalty = false;
            controller.noFailInfiniteMargin = hitdata.NoFailHit;
        }
        player.failBar.overloadCounter = 0f;
        bool isAuto = hitdata.IsAuto;
        player.planetarySystem.chosenPlanet.SetTargetExitAngle(hitdata.TargetExitAngle);
        player.midspinInfiniteMargin = hitdata.MidspinInfiniteMargin;
        player.failBar.overloadCounter = hitdata.OverloadCounter;
        // angleOverride 只由 AdvanceClampAngle 给出（重判窗口比录制时窄的那些击），
        // 平时就是录制角度本身。
        player.planetarySystem.chosenPlanet.angle = angleOverride ?? hitdata.CachedAngle;
        RDC.auto = hitdata.IsAuto;
        player.responsive = true;
        IgnoreMarkFail = false;
        if (hitdata.NoFailHit)
        {
            scrMissIndicator val = player.planetarySystem.chosenPlanet.MarkFail();
            if (val != null)
            {
                val.BlinkForSeconds(3f);
            }
        }
        HitLocked = false;
        // 【绝不透传录制的 HitTick】它是 SkyHook 的原始 tick，换算歌曲时间要减
        // AsyncInputManager.offsetTick——那是【本次运行】启动时才校准的锚点，每局都不同。
        // 拿录制局的原始 tick 在回放局换算会得到完全错位的时间差 → GetHitMarginInSec
        // 判出不计数 → 回放强制 noFail 吞掉失败 → 行星原地打转、永不前进（"卡输入"）。
        // 回放已精确恢复了 angle / targetExitAngle：传 null 让 SwitchChosen 走
        // GetHitMarginInDeg 的角度分支（录制前缀在 AdjustAngle 之后取角，角度里已含
        // tick 的精确度），判定与录制瞬间一致。HitTick 仅作录制元数据保留在文件里。
        bool result = GameCompat.PlayerHit(player, isAuto, null);
        HitLocked = true;
        if (!hitdata.NextFloorAuto && hitdata.RDC_auto)
        {
            RDC.auto = true;
        }
        else
        {
            RDC.auto = false;
        }
        // 收尾：controller 缺失时跳过（不抛）
        scrController tailController = scrController.instance;
        if (tailController != null)
        {
            tailController.noFailInfiniteMargin = false;
        }
        IgnoreMarkFail = true;
        return result;
    }
}
