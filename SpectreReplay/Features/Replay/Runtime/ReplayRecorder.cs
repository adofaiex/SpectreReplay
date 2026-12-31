using System;
using System.Collections.Generic;
using SpectreReplay.Features.Compat;
using UnityEngine;
using static SpectreReplay.SpectreState;

namespace SpectreReplay.Features.Replay;

internal static class ReplayRecorder
{
    internal static void Start()
    {
        if (!is_recording)
        {
            Stop();
            AsyncKeyRecorder.BeginRecording();
            PlayIndex = 0;
            KeyEventIndex = 0;
            is_recording = true;
            is_playing = false;
            PendingSave = true;
            HitLocked = false;
            EmptySaveBlocked = false;
            LateSaveMode = false;
            IgnoreMarkFail = false;
            PrevKeyState = new byte[256];
            // 判定计数是识别重复 Hit 的基线，每局开始时清空。
            CurrentHitFloor = null;
            Array.Clear(HitMarginCounts, 0, HitMarginCounts.Length);
            // 录制诊断是「每一局第一次」语义，不清的话上一局的门状态会压住
            // 这一局的现场（尤其「跳过」类——上一局命中过门，这一局同样的
            // 门再犯就一声不吭了）。
            Patch_Hit.ResetDiagnostics();
        }
    }

    internal static void Stop()
    {
        if (!is_recording)
        {
            return;
        }
        // 最后一帧后的异步边沿也属于本局，必须在翻标志/保存前排空。
        try
        {
            AsyncKeyRecorder.FlushFrame(force: true, final: true);
            // 重开或退出可能发生在上次暂停轮询与下一帧之间。同步模式没有
            // 可靠的原始 UP 来源，关门后再观察一次仍属于本局的旧持键。
            if (!UseAsyncInput || !AsyncInputManager.isActive) AsyncKeyRecorder.SampleGameplayPause();
        }
        finally { AsyncKeyRecorder.EndRecording(); }
        is_recording = false;
        IgnoreMarkFail = false;
        // 与 Patch_Recording 同理：两个数组按 Max(HitMargin)+1 分配，正常等长。
        // 这里更不能抛——本方法负责**保存回放**，越界异常会连带丢掉整段录制。
        // 用较短者收敛，最多少统计末尾几个桶，回放仍能存下来。
        //
        // **统计刷新整段 try 兜底。** is_recording 已在上面翻假，此后任何异常被
        // SpectrePatchHub 的 Guard 吞掉后，这份数据就**再也没人来保存了**。而
        // controller / playerOne 在场景拆解与转场窗口里可能不可用——playerOne
        // 是 `ADOBase.playerManager.players[0]` 的转发，失败形态有三种（instance
        // 为 null 的 NRE、已销毁对象的 MissingReferenceException、players 被清空
        // 的越界），判空覆盖不全，只能整体兜住。取不到就带着已有统计继续走：
        // HitMarginCounts 由 Patch_Hit 逐命中同步，已是最后一条命中时刻的值；
        // EndTile 留空只影响文件名后缀与 IsFullRun（它不在必需字段清单里），
        // 不影响回放本体。
        try
        {
            var marginCounts = scrController.instance.playerOne.marginTracker.hitMarginsCount;
            int count = Math.Min(HitMarginCounts.Length, marginCounts.Length);
            for (int i = 0; i < count; i++)
            {
                HitMarginCounts[i] = marginCounts[i];
            }
            data.EndTile = scrController.instance.currentSeqID;
        }
        catch (Exception ex)
        {
            Debug.Log("[SpectreReplay] 停止录制时读不到结算统计（场景拆解途中？），按已有数据保存: "
                + ex.GetType().Name + " " + ex.Message);
        }
        data.JudgmentList = "[" + string.Join(",", HitMarginCounts) + "]";
        // **xacc 官方口径带检查点惩罚**（审计 D-F8）：percentXAcc =
        // num8 * 0.9875^checkpointsUsed（scrMarginTracker.cs:216）。此前只算
        // 分子/分母——检查点回放的 xacc 显示偏高。次数一并落盘（ChkCount 尾
        // 段），信息页重算与将来的工具才有依据；次数为 0（全程无检查点）时
        // 惩罚是 1，与旧行为逐位一致。编辑器试玩按官方规则豁免，场景取录制元数据，
        // 避免转场收尾时 scnEditor.instance 已销毁而误罚。
        data.CheckpointsUsed = Math.Max(0, scrController.checkpointsUsed);
        data.PercentXacc = ComputePercentXacc();
        if (data.SceneName != "scnEditor")
            data.PercentXacc *= System.Math.Pow(0.9875, data.CheckpointsUsed.Value);
        int peak = data.MaximumUsedKeys ?? 0;
        int cur = ADOBase.controller?.maximumUsedKeys ?? 0;
        data.MaximumUsedKeys = Math.Max(peak, cur);
        data.FileName = CreateFileName();
        // 设置可能在本帧的录音器 Update 之后变更。结算也要遵守关闭请求。
        if (!Settings.KeybdSoundRecordActive)
        {
            data.KeybdSoundStartTick = null;
            AudioRecorder.DisableKeyboardRecording();
        }
        // 清理等待期间下一局可能只录到按键；未起录不能认领上一局的 tmp.wav。
        if (Settings.KeybdSoundRecordActive && data.KeybdSoundStartTick.HasValue)
        {
            data.KeybdSoundFileName = data.FileName + ".wav";
        }
        if (AudioRecorder.Instance.IsRecording)
        {
            data.KeybdSoundHash = AudioRecorder.Instance.StopRecording();
            data.KeybdSoundStop = AudioRecorder.Instance.LastStop;
        }
        if (!LateSaveMode)
        {
            return;
        }
        if (Settings.DontSaveWhenMiss)
        {
            if (HitMarginCompat.FailCount(HitMarginCounts) == 0)
            {
                SaveFile();
            }
            else
            {
                NotifySaveSkipped(LocalizationManager.GetLocalizedText("note.save_skip_miss"),
                    "run has a miss (DontSaveWhenMiss)");
            }
        }
        else
        {
            SaveFile();
        }
        LateSaveMode = false;
    }

    internal static bool RecordKeyboardState(bool forceSync = false, bool reconcileAsyncHandoff = false)
    {
        if (data == null) return false;
        if (ADOBase.controller != null)
        {
            int prev = data.MaximumUsedKeys ?? 0;
            int cur = ADOBase.controller.maximumUsedKeys;
            if (cur > prev)
                data.MaximumUsedKeys = cur;
        }

        // 指针轨迹与按键共用这个逐帧入口，但必须在异步早退**之前**采样：
        // 异步输入只接管按键事件的记账，指针两条路径都要每帧跑。
        // 暂停时额外轮询只为观察旧持键的释放，菜单鼠标移动不属于歌曲轨迹。
        bool paused = AsyncKeyRecorder.IsGameplayPaused;
        if (!paused) RecordCursor();
        // 关闭监听时若导体暂不可用，保留的尾部队列在同步入口恢复后排空。
        bool pollingFallback = UseAsyncInput && !AsyncInputManager.isActive;
        if (!UseAsyncInput) AsyncKeyRecorder.FlushFrame(force: true);
        else if (pollingFallback || (forceSync && paused)) AsyncKeyRecorder.FlushFrame(force: true);
        if (!Application.isFocused) return false;

        // 游戏可在暂停菜单关闭钩子，此后导体不再调用 UpdateInput。恢复钩子后
        // 去重基线要包含回退期间的最后一个同步快照，才能识别后续真实松键。
        if (!forceSync && UseAsyncInput && !pollingFallback)
            return false;
        long sampleStarted = DateTime.Now.Ticks;
        KeyboardSimulation.SampleKeyState(CurrKeyState);
        long sampleFinished = reconcileAsyncHandoff ? DateTime.Now.Ticks : 0;
        // **必须自己确认导体可用。** 本方法由 Won_Update / UpdateInput 的补丁
        // 直接调用，而那两个补丁**没有 try**（Patch_Won_Update.Postfix 只对
        // __instance 判了空）：conductor 在结算转场/场景卸载期间会被销毁，
        // 那时解引用抛的是 NRE，会直接灌进游戏自己的 Won_Update，而不是被本模组
        // 吞掉——表现为转场瞬间游戏报错、这一帧的按键与结算处理一起中断。
        // 回放侧（ReplayPlayer）早就为同一理由加了同样的判断，录制侧漏了。
        //
        // 拿不到导体时直接返回：CurrKeyState 本帧已采样过，下一帧会重新采样，
        // 不会留下错位的 PrevKeyState。
        var conductor = ADOBase.conductor;
        if (conductor == null)
            return false;
        double samplePosition = AsyncKeyRecorder.FilterSynchronousPauseSample(conductor.songposition_minusi, sampleStarted);
        if (reconcileAsyncHandoff)
        {
            if (conductor.song == null) return false;
            AsyncKeyRecorder.RecordSynchronousHandoff(conductor, sampleStarted, sampleFinished, samplePosition);
            return true;
        }
        AsyncKeyRecorder.ObserveSynchronousState(samplePosition);
        var events = data.KeyEvents;
        for (int i = 1; i < 256; i++)
        {
            // **本模组热键不录。** 详见 ManagedInput.IsModHotkey 的说明：
            // 它们会在回放时被重放成玩法输入，让非编辑器关卡在结算画面自动退出。
            if (ManagedInput.IsModHotkey(i))
            {
                // 仍要同步 Prev，否则松开那一刻会被当成一次「抬起」录进去，
                // 在回放里凭空产生一个孤立的 UP 事件。
                PrevKeyState[i] = CurrKeyState[i];
                continue;
            }
            if ((PrevKeyState[i] & 0x80) == 0 && (CurrKeyState[i] & 0x80) != 0)
            {
                events.Add(new KeyEvent
                {
                    KeyCode = (ushort)i,
                    IsPressed = true,
                    SongPosition = samplePosition
                });
            }
            else if ((PrevKeyState[i] & 0x80) != 0 && (CurrKeyState[i] & 0x80) == 0)
            {
                events.Add(new KeyEvent
                {
                    KeyCode = (ushort)i,
                    IsPressed = false,
                    SongPosition = samplePosition
                });
            }
            PrevKeyState[i] = CurrKeyState[i];
        }
        if (pollingFallback) AsyncKeyRecorder.SeedHeldState(PrevKeyState);
        return true;
    }

    /// <summary>
    /// 把本帧的指针位置按歌曲时间记进轨迹。
    ///
    /// 坐标除以当时的 Screen 尺寸归一化后再存——成片分辨率、CleanCamera 的任意
    /// 输出尺寸都只是乘回各自的尺度，录制分辨率不进格式。静止段只保留首尾
    /// 两个时间锚，供渲染端线性插值，同时避免每个静止帧都占字节。
    /// songposition 为负（倒计时）照录，与按键同一语义。
    /// </summary>
    private static void RecordCursor()
    {
        // 与键盘路径同一理由：结算转场/场景卸载途中导体可能已销毁，直接返回
        var conductor = ADOBase.conductor;
        if (conductor == null) return;
        if (Screen.width <= 0 || Screen.height <= 0) return;

        Vector3 mp = Input.mousePosition;
        float nx = mp.x / Screen.width;
        float ny = mp.y / Screen.height;

        double time = conductor.songposition_minusi;
        var track = data.CursorTrack;
        if (track.Count > 0)
        {
            var last = track[^1];
            // 同刻或倒退时仍按原静止去重语义保留旧锚，不引入乱序样本。
            if (time <= last.SongPosition
                && Math.Abs(nx - last.X) < 1e-4f && Math.Abs(ny - last.Y) < 1e-4f)
                return;
            if (time > last.SongPosition
                && Math.Abs(nx - last.X) < 1e-4f && Math.Abs(ny - last.Y) < 1e-4f)
            {
                // 下一次移动只能从静止末帧开始插值，不能提前漂过整段静止。
                if (track.Count > 1)
                {
                    var previous = track[^2];
                    if (previous.X == last.X && previous.Y == last.Y
                        && previous.SongPosition < last.SongPosition)
                    {
                        last.SongPosition = time;
                        return;
                    }
                }
                track.Add(new CursorSample { SongPosition = time, X = last.X, Y = last.Y });
                return;
            }
        }
        track.Add(new CursorSample
        {
            SongPosition = time,
            X = nx,
            Y = ny
        });
    }
}
