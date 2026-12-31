using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using SkyHook;
using UnityEngine;
using static SpectreReplay.SpectreState;

namespace SpectreReplay.Features.Replay;

// 异步输入录制：在 SkyHook 事件线程上捕获原始按键，主线程每帧统一换算成歌曲时间。
// 换算必须推迟到主线程：dspTimeSong / addoffset 等导体状态只在主线程更新，
// 事件线程直接读会拿到撕裂的基准。KeyEvent 结构保持不变，旧回放文件照常播放。
internal static class AsyncKeyRecorder
{
    private static readonly ConcurrentQueue<SkyHookEvent> Pending = new();
    private static readonly object EventGate = new();
    // 只有 BeginRecording 能打开本局入口。局外切换采样模式不能让常驻钩子开始积压按键。
    private static bool _accepting, _captureAsync;
    // 来源持键由同步快照建立；交接期间的原始边沿可回溯修正快照，不能直接丢弃。
    private static readonly bool[] HeldAtLastEdge = new bool[256];
    private static bool _hasClock, _clockWarningShown;
    private static double _clockPitch, _clockSongTime, _clockCalibration, _clockOffset;
    private static long _inputGapTicks;
    // r152 的全局钩子在窗口失焦后仍分发事件。按原始时间识别回焦后才交付的后台键，
    // 钩子线程只留每键最后一次按下和松开，不在后台无限积压输入。
    private static readonly List<(long Start, long End)> UnfocusedIntervals = new();
    private static readonly (long Down, long Up)[] BackgroundKeys = new (long, long)[256];
    private static volatile bool _hasBackgroundKeys;
    private sealed class PauseInterval
    {
        internal long StartTicks, EndTicks = long.MaxValue;
        internal double SongPosition, Pitch;
    }
    // 保留本局暂停区间，使恢复后才交付的旧回调仍按所属区间换算。
    private static readonly List<PauseInterval> PauseIntervals = new();
    // 暂停菜单中按住的键须等真实松开后才能再次产生玩法 DOWN。
    // 只在主线程按事件顺序更新。若入队时就清除隔离，同批末尾的 UP 会放过更早的重复 DOWN。
    private static readonly long[] SuppressedPauseKeys = new long[256];
    private static readonly long[] LatestReleaseTicks = new long[256];
    // 同步模式在两次轮询之间可能先松开菜单键又按下。钩子只交付松开凭据，
    // 由主线程采样时解除隔离；普通玩法边沿仍以同步快照为准。
    private static readonly long[] SyncReleaseTicks = new long[256];
    // 同步采样录下的新玩法按下，不能再被上一段暂停的迟交 UP 释放。
    private static readonly long[] SynchronousPressTicks = new long[256];
    private sealed class SynchronousHandoff
    {
        internal ReplayData Owner;
        internal byte[] Before, Sample;
        internal long SampleStarted, SampleTicks;
        internal int PrefixCount;
        internal double Position, RawPosition, Pitch, LowerBound;
        internal readonly List<HandoffEdge> Raw = new();
        internal readonly HashSet<KeyEvent> Published = new();
        internal readonly bool[] Observed = new bool[256];
        internal readonly List<HandoffObservation> Tail = new();
        internal readonly HashSet<KeyEvent> KnownTail = new();
        internal int TailCapturedThrough;
    }
    private struct HandoffEdge
    {
        internal ushort Key;
        internal bool Pressed;
        internal long Ticks;
        internal int Order;
    }
    private struct HandoffObservation
    {
        internal KeyEvent Edge;
        // Edge=null 表示全键释放边界，只存一项；迟交重建时按当时持键补UP。
        internal double ReleasePosition;
    }
    private static SynchronousHandoff synchronousHandoff;

    internal static void BeginRecording()
    {
        Application.focusChanged -= OnFocusChanged;
        Application.focusChanged += OnFocusChanged;
        lock (EventGate)
        {
            DiscardPending();
            _accepting = true;
            _captureAsync = UseAsyncInput;
            PauseIntervals.Clear();
            UnfocusedIntervals.Clear();
            if (!Application.isFocused) UnfocusedIntervals.Add((DateTime.Now.Ticks, long.MaxValue));
            Array.Clear(BackgroundKeys, 0, BackgroundKeys.Length);
            _hasBackgroundKeys = false;
            Array.Clear(SuppressedPauseKeys, 0, SuppressedPauseKeys.Length);
            Array.Clear(LatestReleaseTicks, 0, LatestReleaseTicks.Length);
            Array.Clear(SyncReleaseTicks, 0, SyncReleaseTicks.Length);
            Array.Clear(SynchronousPressTicks, 0, SynchronousPressTicks.Length);
        }
        Array.Clear(HeldAtLastEdge, 0, HeldAtLastEdge.Length);
        _hasClock = false;
        _clockWarningShown = false;
        _inputGapTicks = 0;
        synchronousHandoff = null;
    }

    internal static void EndRecording()
    {
        Application.focusChanged -= OnFocusChanged;
        // 最终排空已关闭事件接纳，不再需要交接历史；不要静态保留旧会话及录音。
        lock (EventGate)
        {
            _accepting = false;
            UnfocusedIntervals.Clear();
            Array.Clear(BackgroundKeys, 0, BackgroundKeys.Length);
            _hasBackgroundKeys = false;
        }
        synchronousHandoff = null;
    }

    private static void OnFocusChanged(bool focused)
    {
        long boundary;
        lock (EventGate)
        {
            int last = UnfocusedIntervals.Count - 1;
            bool wasUnfocused = last >= 0 && UnfocusedIntervals[last].End == long.MaxValue;
            if (!_accepting || focused != wasUnfocused) return;
            boundary = DateTime.Now.Ticks;
            if (focused) UnfocusedIntervals[last] = (UnfocusedIntervals[last].Start, boundary);
            else UnfocusedIntervals.Add((boundary, long.MaxValue));
        }
        // 失焦和回焦可能都发生在两次 UpdateInput 之间。只有异步源需要在断档处
        // 重置持键；同步快照相同且没有真实 UP 时，无法判定玩家曾经重按。
        if (focused || !UseAsyncInput || !AsyncInputManager.isActive) return;
        // focusChanged 触发时 isFocused 已为假，此刻还排在队列里的却是前台按键。
        // 先用当前歌曲时钟保存，再设松键边界，避免丢掉切走前一帧的短按。
        try { FlushFrame(force: true, leavingFocus: true); }
        catch (Exception ex) { Debug.LogWarning("[SpectreReplay] 失焦前排空输入失败：" + ex.Message); }
        finally { _inputGapTicks = boundary; }
    }

    private static bool WasUnfocused(long ticks)
    {
        for (int i = UnfocusedIntervals.Count - 1; i >= 0; i--)
            if (ticks >= UnfocusedIntervals[i].Start) return ticks < UnfocusedIntervals[i].End;
        return false;
    }

    private static void ApplyBackgroundKeys(double position)
    {
        lock (EventGate)
        {
            _hasBackgroundKeys = false;
            for (ushort key = 1; key < BackgroundKeys.Length; key++)
            {
                var (down, up) = BackgroundKeys[key];
                BackgroundKeys[key] = default;
                if (up != 0) ObserveRelease(key, up);
                if (down > up) ObservePausePress(key, down, gameplayHeld: false);
                // 同步采样间有明确的后台 UP 才结束旧持键。迟到的 UP 不能截断新按下。
                if (UseAsyncInput || up == 0 || up < SynchronousPressTicks[key] || (PrevKeyState[key] & 0x80) == 0)
                    continue;
                HeldAtLastEdge[key] = false;
                PrevKeyState[key] = 0;
                if (!ManagedInput.IsModHotkey(key))
                    data.KeyEvents.Add(ObserveHandoffState(key, false, position)
                        ?? new KeyEvent { KeyCode = key, IsPressed = false, SongPosition = position });
            }
        }
    }

    // 帧内复用缓冲 + 缓存的比较器：事件本身按到达序排队（SkyHook 单线程回调），
    // 排序只是防时钟乱序的保险，且避免每帧分配
    private static readonly List<SkyHookEvent> FrameBuffer = new();
    private static readonly Comparison<SkyHookEvent> ByEventTick = (a, b)
        => a.GetTimeInTicks().CompareTo(b.GetTimeInTicks());

    internal static void ResumeCapture()
    {
        lock (EventGate) _captureAsync = true;
    }

    internal static void PauseCapture()
    {
        lock (EventGate) _captureAsync = false;
    }

    internal static bool IsGameplayPaused
    {
        get
        {
            lock (EventGate)
                return PauseIntervals.Count != 0 && PauseIntervals[PauseIntervals.Count - 1].EndTicks == long.MaxValue;
        }
    }

    // 同步录制的普通输入继续轮询。暂停时 controller 不再更新，改由导体逐帧
    // 观察松键，缺少 SkyHook 时也能识别跨采样帧的释放与菜单重按。
    internal static void SampleGameplayPause()
    {
        if (!is_recording || data == null || !IsGameplayPaused) return;
        // 启用中的异步源按原始时间排空。逐帧快照可能与钩子错开，抢先补出
        // 边界 UP 或把尚未交付的玩法 DOWN 当成菜单键；恢复时再统一校准。
        if (UseAsyncInput && AsyncInputManager.isActive)
        {
            FlushFrame(force: true);
            return;
        }
        if (ReplayRecorder.RecordKeyboardState(forceSync: true)) SeedHeldState(CurrKeyState);
    }

    internal static void SetGameplayPaused(bool paused)
    {
        if (!is_recording || data == null) return;
        if (!paused)
        {
            lock (EventGate)
            {
                if (PauseIntervals.Count == 0 || PauseIntervals[PauseIntervals.Count - 1].EndTicks != long.MaxValue) return;
            }
            // 结束区间前排空暂停观察，再用实际键盘协调持键。
            // 只补边界 UP，并把仍按着的菜单键隔离到它们真正松开。
            FlushFrame(force: true);
            if (ReplayRecorder.RecordKeyboardState(forceSync: true)) SeedHeldState(CurrKeyState);
            lock (EventGate) PauseIntervals[PauseIntervals.Count - 1].EndTicks = DateTime.Now.Ticks;
            return;
        }
        lock (EventGate)
        {
            PauseInterval active = PauseIntervals.Count == 0 ? null : PauseIntervals[PauseIntervals.Count - 1];
            bool wasPaused = active != null && active.EndTicks == long.MaxValue;
            if (wasPaused == paused) return;
            long nowTicks = DateTime.Now.Ticks;
            scrConductor conductor = ADOBase.conductor;
            double position = data.KeyEvents.Count == 0 ? double.NegativeInfinity : data.KeyEvents[data.KeyEvents.Count - 1].SongPosition;
            double pitch = 1;
            if (conductor != null && conductor.song != null)
            {
                pitch = conductor.song.pitch;
                position = Math.Max(position, pitch * (AudioSettings.dspTime - conductor.dspTimeSong
                    - scrConductor.calibration_i) - conductor.addoffset);
            }
            else
            {
                if (double.IsNegativeInfinity(position)) position = 0;
                Debug.LogWarning("[SpectreReplay] 暂停边界缺少歌曲时钟，使用最后记录位置保全松键");
            }
            PauseIntervals.Add(new PauseInterval { StartTicks = nowTicks, SongPosition = position, Pitch = pitch });
        }
        // 导体与音频尚未冻结，先落账此前已收到的正常输入。
        FlushFrame(force: true);
        SeedHeldState(PrevKeyState);
    }

    internal static double FilterSynchronousPauseSample(double songPosition, long sampleStarted)
    {
        // 采样与原始事件的消费均在主线程。没有暂停历史时无需再扫描键盘。
        if (PauseIntervals.Count == 0 && UnfocusedIntervals.Count == 0) return songPosition;
        PauseInterval last = PauseIntervals.Count == 0 ? null : PauseIntervals[PauseIntervals.Count - 1];
        bool paused = last?.EndTicks == long.MaxValue;
        lock (EventGate)
        {
            for (ushort key = 1; key < CurrKeyState.Length; key++)
            {
                if (SyncReleaseTicks[key] != 0)
                {
                    ObserveRelease(key, SyncReleaseTicks[key]);
                    SyncReleaseTicks[key] = 0;
                }
                if ((CurrKeyState[key] & 0x80) == 0)
                {
                    ObserveRelease(key, sampleStarted);
                    continue;
                }
                if (SuppressedPauseKeys[key] == 0 && (!paused || (PrevKeyState[key] & 0x80) != 0))
                {
                    if (!paused && (PrevKeyState[key] & 0x80) == 0) SynchronousPressTicks[key] = sampleStarted;
                    continue;
                }
                // 快照的来源从本次观察开始。更早的迟交 UP 不能释放这个菜单持键。
                if (SuppressedPauseKeys[key] == 0) SuppressedPauseKeys[key] = sampleStarted;
                CurrKeyState[key] = 0;
            }
        }
        return paused ? last.SongPosition : songPosition;
    }

    private static void ObservePausePress(ushort key, long eventTicks, bool gameplayHeld)
    {
        if (gameplayHeld) return; // 原持键的重复 DOWN 不改变其身份。
        if (LatestReleaseTicks[key] <= eventTicks)
            SuppressedPauseKeys[key] = Math.Max(SuppressedPauseKeys[key], eventTicks);
    }

    private static void ObserveRelease(ushort key, long eventTicks)
    {
        LatestReleaseTicks[key] = Math.Max(LatestReleaseTicks[key], eventTicks);
        if (eventTicks >= SuppressedPauseKeys[key]) SuppressedPauseKeys[key] = 0;
    }

    private static bool IsSuppressedPausePress(ushort key, long eventTicks)
        => SuppressedPauseKeys[key] != 0 && eventTicks >= SuppressedPauseKeys[key];

    private static bool TryGetPausePosition(long eventTicks, out double position, out bool duringPause)
    {
        foreach (PauseInterval pause in PauseIntervals)
        {
            if (eventTicks > pause.EndTicks) continue;
            duringPause = eventTicks >= pause.StartTicks;
            position = duringPause ? pause.SongPosition
                : pause.SongPosition + (eventTicks - pause.StartTicks) / 10000000.0 * pause.Pitch;
            return true;
        }
        position = 0;
        duringPause = false;
        return false;
    }

    internal static void OnKeyUpdated(SkyHookEvent keyEvent)
    {
        // 鼠标不参与键盘回放
        if (keyEvent.Label == KeyLabel.MouseLeft || keyEvent.Label == KeyLabel.MouseMiddle
            || keyEvent.Label == KeyLabel.MouseRight || keyEvent.Label == KeyLabel.MouseX1
            || keyEvent.Label == KeyLabel.MouseX2)
            return;
        // 与最终停止共用接纳锁：关门之前接纳的边沿全部排空，之后属于局外。
        lock (EventGate)
        {
            if (!_accepting) return;
            long eventTicks = (long)keyEvent.GetTimeInTicks();
            if (WasUnfocused(eventTicks) && keyEvent.Key < BackgroundKeys.Length)
            {
                ref var key = ref BackgroundKeys[keyEvent.Key];
                if (keyEvent.Type == SkyHook.EventType.KeyReleased) key.Up = Math.Max(key.Up, eventTicks);
                else key.Down = Math.Max(key.Down, eventTicks);
                _hasBackgroundKeys = true;
                return;
            }
            // 同步模式只借用暂停区间的原始边沿补充持键身份，普通输入仍由轮询录制。
            if (!_captureAsync && (!TryGetPausePosition(eventTicks, out _, out bool duringPause) || !duringPause))
            {
                if (PauseIntervals.Count != 0 && keyEvent.Type == SkyHook.EventType.KeyReleased && keyEvent.Key < SyncReleaseTicks.Length)
                    SyncReleaseTicks[keyEvent.Key] = Math.Max(SyncReleaseTicks[keyEvent.Key], eventTicks);
                return;
            }
            Pending.Enqueue(keyEvent);
        }
    }

    // 不录制期间持续丢弃，避免积压的旧事件在下一次录制开始时混入
    internal static void DiscardPending()
    {
        while (Pending.TryDequeue(out _)) { }
    }

    // Set the event-source baseline from the synchronous keyboard snapshot.
    // Pending is intentionally preserved: events captured during subscription setup
    // are filtered against this state instead of being lost in the handoff window.
    internal static void SeedHeldState(byte[] currentState)
    {
        Array.Clear(HeldAtLastEdge, 0, HeldAtLastEdge.Length);
        if (currentState == null) return;
        int length = Math.Min(currentState.Length, HeldAtLastEdge.Length);
        for (int i = 0; i < length; i++)
            HeldAtLastEdge[i] = (currentState[i] & 0x80) != 0;
    }

    // 采样已经完成，但其间的内核事件可能还没交付。保留交接前基线与完整快照，
    // 原始边沿到达后只重建这个固定小段，不让最终采样状态吞掉更早的短点击。
    // 采样期间发生的边沿可能比逐键快照新；后续第一次观察则固定其后的状态，
    // 包括当时与旧基线相同、尚未发布成 KeyEvent 的观察。
    internal static void RecordSynchronousHandoff(scrConductor conductor, long sampleStarted, long sampleFinished, double? samplePosition = null)
    {
        long nowTicks = DateTime.Now.Ticks;
        double dsp = AudioSettings.dspTime;
        double lowerBound = data.KeyEvents.Count == 0 ? double.NegativeInfinity
            : data.KeyEvents[data.KeyEvents.Count - 1].SongPosition;
        synchronousHandoff = new SynchronousHandoff
        {
            Owner = data,
            Before = (byte[])PrevKeyState.Clone(),
            Sample = (byte[])CurrKeyState.Clone(),
            SampleStarted = sampleStarted,
            SampleTicks = sampleFinished,
            PrefixCount = data.KeyEvents.Count,
            Position = Math.Max(lowerBound, samplePosition ?? conductor.songposition_minusi),
            RawPosition = conductor.song.pitch * (dsp + (sampleFinished - nowTicks) / 10000000.0 - conductor.dspTimeSong
                - scrConductor.calibration_i) - conductor.addoffset,
            Pitch = conductor.song.pitch,
            LowerBound = lowerBound
        };
        RebuildSynchronousHandoff(synchronousHandoff);
        Array.Copy(CurrKeyState, PrevKeyState, CurrKeyState.Length);
    }

    private static void RebuildSynchronousHandoff(SynchronousHandoff handoff)
    {
        var events = handoff.Owner.KeyEvents;
        CaptureHandoffTail(handoff);
        events.RemoveRange(handoff.PrefixCount, events.Count - handoff.PrefixCount);
        handoff.Published.Clear();
        byte[] held = (byte[])handoff.Before.Clone();
        var duringSample = new HashSet<ushort>();
        // 同一份历史可以重建多次。实时状态可能早已松开，仍要在历史内部隔离菜单重复。
        var menuHeld = new HashSet<ushort>();
        handoff.Raw.Sort((a, b) => a.Ticks != b.Ticks
            ? a.Ticks.CompareTo(b.Ticks) : a.Order.CompareTo(b.Order));
        foreach (HandoffEdge edge in handoff.Raw)
        {
            if (!edge.Pressed)
            {
                ObserveRelease(edge.Key, edge.Ticks);
                menuHeld.Remove(edge.Key);
            }
            double position = handoff.RawPosition
                + (edge.Ticks - handoff.SampleTicks) / 10000000.0 * handoff.Pitch;
            if (TryGetPausePosition(edge.Ticks, out double pausePosition, out bool duringPause))
            {
                if (duringPause && edge.Pressed)
                {
                    if ((held[edge.Key] & 0x80) == 0) menuHeld.Add(edge.Key);
                    ObservePausePress(edge.Key, edge.Ticks, (held[edge.Key] & 0x80) != 0);
                    // 快照已过滤仍按住的菜单键。采样前的旧菜单 DOWN 不能撤销
                    // 已确认的新玩法按下；旧持键在菜单里松开重按则仍以原始边沿为准。
                    if (edge.Ticks >= handoff.SampleStarted || (handoff.Before[edge.Key] & 0x80) != 0)
                        duringSample.Add(edge.Key);
                    continue;
                }
                position = pausePosition;
            }
            if (edge.Pressed && (menuHeld.Contains(edge.Key) || IsSuppressedPausePress(edge.Key, edge.Ticks))) continue;
            if (edge.Ticks >= handoff.SampleStarted) duringSample.Add(edge.Key);
            if (((held[edge.Key] & 0x80) != 0) == edge.Pressed) continue;
            held[edge.Key] = (byte)(edge.Pressed ? 128 : 0);
            if (ManagedInput.IsModHotkey(edge.Key)) continue;
            // 同步时钟可能只在上一帧更新过；只在两次已知采样之间解释这段边沿，
            // 不允许晚到的旧 tick 跑到前一次已提交状态之前或本次快照之后。
            PublishHandoffEdge(handoff, edge.Key, edge.Pressed,
                Math.Max(handoff.LowerBound, Math.Min(handoff.Position, position)));
        }
        for (ushort key = 1; key < held.Length; key++)
        {
            bool pressed = (handoff.Sample[key] & 0x80) != 0;
            // 采样期间的事件可能发生在这个键已被读过之后；该键以事件末态为准，
            // 不用一个可能更早的快照捏造相反边沿。完全无回调的键仍由快照补记。
            if (duringSample.Contains(key)) continue;
            if (((held[key] & 0x80) != 0) == pressed) continue;
            held[key] = (byte)(pressed ? 128 : 0);
            if (ManagedInput.IsModHotkey(key)) continue;
            PublishHandoffEdge(handoff, key, pressed, handoff.Position);
        }
        // 重放完整观察后缀，而非只看已发布事件：先到的UP可能被旧up基线去重，
        // 迟到DOWN修正交接后，该UP必须重新成为真实边沿。已发布但现在重复的
        // 后缀也保留在Tail里，供下一次迟交重建重新判断，避免重复或遗失。
        foreach (HandoffObservation observation in handoff.Tail)
        {
            KeyEvent edge = observation.Edge;
            if (edge == null)
            {
                for (ushort key = 0; key < held.Length; key++)
                {
                    if ((held[key] & 0x80) == 0) continue;
                    held[key] = 0;
                    if (ManagedInput.IsModHotkey(key)) continue;
                    var release = new KeyEvent { KeyCode = key, IsPressed = false, SongPosition = observation.ReleasePosition };
                    events.Add(release);
                    handoff.KnownTail.Add(release);
                }
                continue;
            }
            if (((held[edge.KeyCode] & 0x80) != 0) == edge.IsPressed) continue;
            held[edge.KeyCode] = (byte)(edge.IsPressed ? 128 : 0);
            if (!ManagedInput.IsModHotkey(edge.KeyCode)) events.Add(edge);
        }
        handoff.TailCapturedThrough = events.Count;
        foreach (ushort key in duringSample)
        {
            HeldAtLastEdge[key] = (held[key] & 0x80) != 0;
            PrevKeyState[key] = held[key];
        }
    }

    private static void CaptureHandoffTail(SynchronousHandoff handoff)
    {
        var events = handoff.Owner.KeyEvents;
        for (int i = Math.Max(handoff.TailCapturedThrough, handoff.PrefixCount + handoff.Published.Count); i < events.Count; i++)
            if (handoff.KnownTail.Add(events[i])) handoff.Tail.Add(new HandoffObservation { Edge = events[i] });
        handoff.TailCapturedThrough = events.Count;
    }

    private static KeyEvent ObserveHandoffState(ushort key, bool pressed, double position)
    {
        var handoff = synchronousHandoff;
        if (handoff == null || !ReferenceEquals(handoff.Owner, data)) return null;
        // 第一次绝对状态观察之后，普通去重便不再依赖交接基线。仅额外保留
        // 每键的第一次观察；后续真实边沿复用已发布对象，不复制整局原始回调。
        // 热键不发布到回放，故其后续状态也须显式保留，防回溯覆盖实时基线。
        if (handoff.Observed[key] && !ManagedInput.IsModHotkey(key)) return null;
        CaptureHandoffTail(handoff);
        handoff.Observed[key] = true;
        var edge = new KeyEvent { KeyCode = key, IsPressed = pressed, SongPosition = position };
        handoff.Tail.Add(new HandoffObservation { Edge = edge });
        handoff.KnownTail.Add(edge);
        return edge;
    }

    internal static void ObserveSynchronousState(double position)
    {
        if (synchronousHandoff == null || !ReferenceEquals(synchronousHandoff.Owner, data)) return;
        for (ushort key = 1; key < CurrKeyState.Length; key++)
            ObserveHandoffState(key, (CurrKeyState[key] & 0x80) != 0, position);
    }

    private static SynchronousHandoff ObserveGapRelease(double position)
    {
        var handoff = synchronousHandoff;
        if (handoff == null || !ReferenceEquals(handoff.Owner, data)) return null;
        CaptureHandoffTail(handoff);
        // 断档是新的强制基线，不能只保留每键第一次观察：当时up的键也可能
        // 有尚未交付的旧DOWN，之后重建必须仍在这个边界释放它。
        handoff.Tail.Add(new HandoffObservation { ReleasePosition = position });
        return handoff;
    }

    private static void PublishHandoffEdge(SynchronousHandoff handoff, ushort key, bool pressed, double position)
    {
        var edge = new KeyEvent { KeyCode = key, IsPressed = pressed, SongPosition = position };
        var events = handoff.Owner.KeyEvents;
        // 固定前缀之后整体替换小段；后续同步采样可能拥有完全相同的歌曲时间，
        // 仍必须排在交接之后。全局按时间 upper_bound 会把后续 UP 反插到旧 DOWN 前。
        events.Insert(handoff.PrefixCount + handoff.Published.Count, edge);
        handoff.Published.Add(edge);
    }

    // UpdateInput 的 Prefix 每帧调用（主线程）。force 排空关闭监听后的旧模式队列；
    // final 只用于最终停止：不会再等到下一帧，缺时钟也必须显式降级保全边沿。
    internal static void FlushFrame(bool force = false, bool final = false, bool leavingFocus = false)
    {
        if (final)
        {
            lock (EventGate) _accepting = false;
        }
        if (!is_recording || data == null || (!force && !Settings.GetDataFromAsyncInput))
        {
            DiscardPending();
            return;
        }
        bool focused = leavingFocus || Application.isFocused;
        if (!focused && !final && !UseAsyncInput) return;
        // 已记录失焦时间段时，OnKeyUpdated 会单独处理后台输入。保留队列中
        // 时间戳早于断档的迟到前台事件，直到回焦或最终排空。
        bool trackedGap = !focused && _inputGapTicks != 0 && UnfocusedIntervals.Count != 0
            && UnfocusedIntervals[UnfocusedIntervals.Count - 1].End == long.MaxValue;
        if (trackedGap && !final) return;
        if (!trackedGap && (!focused || (!force && !AsyncInputManager.isActive)))
        {
            if (_inputGapTicks == 0) _inputGapTicks = DateTime.Now.Ticks;
            // 局外点击不入账，但松开可以结束此前的菜单隔离。强排空也只补旧持键 UP。
            while (Pending.TryDequeue(out SkyHookEvent edge))
                if (edge.Type == SkyHook.EventType.KeyReleased && edge.Key < SuppressedPauseKeys.Length)
                    ObserveRelease(edge.Key, (long)edge.GetTimeInTicks());
            // 持续失焦只保留一个断档，避免每次暂停轮询都重复写入交接历史。
            if (!final) return;
        }
        // **取基准之前必须确认导体可用。** 换算式的每一项都挂在导体上，而
        // scrController.UpdateInput 在结算转场/场景卸载期间仍会跑，此时
        // ADOBase.conductor 可能已经销毁、或 song 尚未就绪。
        //
        // 这个判断的位置很关键：必须放在**出队之前**。原实现先 while 把 Pending
        // 全部搬进 FrameBuffer、再在循环体里解引用，异常被外层补丁的 catch 吞掉
        // ——事件已经从队列里拿走了，于是那一批按键彻底丢失，而玩家只看到
        // "我明明按了却没录上"。这里提前返回则事件留在队列里，下一帧导体就绪后
        // 照常换算（SkyHook 时间戳是绝对 tick，晚一帧换算不影响精度）。
        bool approximateClock = false;
        scrConductor conductor = ADOBase.conductor;
        if (conductor != null && conductor.song != null)
        {
            _clockPitch = conductor.song.pitch;
            _clockSongTime = conductor.dspTimeSong;
            _clockCalibration = scrConductor.calibration_i;
            _clockOffset = conductor.addoffset;
            _hasClock = true;
            _clockWarningShown = false;
        }
        else if (!force || !_hasClock)
        {
            if (!final)
            {
                // 普通模式切换还会有下一帧，保留队列等待精确换算。
                if (force && Pending.TryPeek(out _) && !_clockWarningShown)
                {
                    _clockWarningShown = true;
                    Debug.LogWarning("[SpectreReplay] 异步尾部事件缺少歌曲时钟，保留到导体恢复后处理");
                }
                return;
            }
            // Stop 随后就会保存/替换 data，不能假称还能等导体恢复。没有任何
            // 歌曲基准便不可能恢复绝对时间；以最后记录位置（空录制为0）为锚，
            // 按1x保留尾部事件的相对间隔，并明确记录这是近似时间。
            approximateClock = true;
            if (Pending.TryPeek(out _))
                Debug.LogWarning("[SpectreReplay] 停止录制从未获得歌曲时钟：尾部按键按最后记录位置（无记录为0）及1x相对间隔保全，时间为近似值");
        }
        if (_hasBackgroundKeys && focused && conductor != null)
            ApplyBackgroundKeys(conductor.songposition_minusi);
        if (_inputGapTicks == 0 && !Pending.TryPeek(out _)) return;

        // SkyHook 时间戳是绝对 tick，与基准何时取样无关；一帧只取一对基准，
        // dspTime 与系统时钟取得越近换算越准
        long nowTicks = DateTime.Now.Ticks;
        long dspNowTicks = (long)(AudioSettings.dspTime * 10000000.0);

        // 前台事件可能比 focusChanged 回调更迟交付。按原始时间将断档插在
        // 最后一条旧输入和第一条新输入之间，再释放仍按住的键。
        void CloseInputGap()
        {
            if (_inputGapTicks == 0) return;
            // 同步模式平时只推进轮询基线。直接失焦停录时也要释放已入账的持键。
            if (!UseAsyncInput) SeedHeldState(PrevKeyState);
            // 断档内仍丢弃局外输入；恢复时补齐旧持键的松开，再接收新按下。
            // 无导体时保留断档，沿用下方正常边沿的时钟等待/最终降级规则。
            double lastPosition = data.KeyEvents.Count == 0 ? 0
                : data.KeyEvents[data.KeyEvents.Count - 1].SongPosition;
            double gapDsp = (_inputGapTicks + dspNowTicks - nowTicks) / 10000000.0;
            double gapPosition = approximateClock ? lastPosition : Math.Max(lastPosition,
                _clockPitch * (gapDsp - _clockSongTime - _clockCalibration) - _clockOffset);
            if (TryGetPausePosition(_inputGapTicks, out double pauseGapPosition, out _))
                gapPosition = Math.Max(lastPosition, pauseGapPosition);
            SynchronousHandoff gapHandoff = ObserveGapRelease(gapPosition);
            for (ushort key = 0; key < HeldAtLastEdge.Length; key++)
            {
                if (!HeldAtLastEdge[key]) continue;
                HeldAtLastEdge[key] = false;
                PrevKeyState[key] = 0;
                if (!ManagedInput.IsModHotkey(key))
                {
                    var release = new KeyEvent { KeyCode = key, IsPressed = false, SongPosition = gapPosition };
                    data.KeyEvents.Add(release);
                    // 已由上面的全键边界表示，不重复捕获为普通后缀观察。
                    gapHandoff?.KnownTail.Add(release);
                }
            }
            _inputGapTicks = 0;
        }
        FrameBuffer.Clear();
        while (Pending.TryDequeue(out SkyHookEvent ev))
        {
            // 新同步 DOWN 已替代旧持键。把旧暂停 UP 放进新交接窗口会被下界
            // 钳到新 DOWN，产生一次额外短按。
            if (ev.Type == SkyHook.EventType.KeyReleased && ev.Key < SynchronousPressTicks.Length
                && (long)ev.GetTimeInTicks() < SynchronousPressTicks[ev.Key]
                && TryGetPausePosition((long)ev.GetTimeInTicks(), out _, out bool wasPaused) && wasPaused)
                continue;
            FrameBuffer.Add(ev);
        }
        if (FrameBuffer.Count == 0)
        {
            CloseInputGap();
            return;
        }
        FrameBuffer.Sort(ByEventTick);
        long firstTick = (long)FrameBuffer[0].GetTimeInTicks();
        double fallbackPosition = data.KeyEvents.Count == 0 ? 0
            : data.KeyEvents[data.KeyEvents.Count - 1].SongPosition;

        bool rebuildHandoff = false;
        foreach (SkyHookEvent ev in FrameBuffer)
        {
            if (ev.Key >= HeldAtLastEdge.Length) continue;
            long eventTicks = (long)ev.GetTimeInTicks();
            if (synchronousHandoff != null && ReferenceEquals(synchronousHandoff.Owner, data)
                && eventTicks <= synchronousHandoff.SampleTicks)
            {
                synchronousHandoff.Raw.Add(new HandoffEdge { Key = ev.Key, Pressed = ev.Type == SkyHook.EventType.KeyPressed,
                    Ticks = eventTicks, Order = synchronousHandoff.Raw.Count });
                rebuildHandoff = true;
            }
        }
        if (rebuildHandoff) RebuildSynchronousHandoff(synchronousHandoff);
        foreach (SkyHookEvent ev in FrameBuffer)
        {
            if (ev.Key >= HeldAtLastEdge.Length) continue;
            if (synchronousHandoff != null && ReferenceEquals(synchronousHandoff.Owner, data)
                && (long)ev.GetTimeInTicks() <= synchronousHandoff.SampleTicks) continue;
            if (_inputGapTicks != 0 && (long)ev.GetTimeInTicks() >= _inputGapTicks) CloseInputGap();
            bool pressed = ev.Type == SkyHook.EventType.KeyPressed;
            if (!pressed) ObserveRelease(ev.Key, (long)ev.GetTimeInTicks());
            double dsp = ((long)ev.GetTimeInTicks() + dspNowTicks - nowTicks) / 10000000.0;
            double songPos = approximateClock
                ? fallbackPosition + ((long)ev.GetTimeInTicks() - firstTick) / 10000000.0
                : _clockPitch * (dsp - _clockSongTime - _clockCalibration) - _clockOffset;
            if (TryGetPausePosition((long)ev.GetTimeInTicks(), out double pausePosition, out bool duringPause))
            {
                if (duringPause && pressed)
                {
                    ObservePausePress(ev.Key, (long)ev.GetTimeInTicks(), HeldAtLastEdge[ev.Key]);
                    continue;
                }
                songPos = pausePosition;
            }
            if (pressed && IsSuppressedPausePress(ev.Key, (long)ev.GetTimeInTicks())) continue;
            KeyEvent observed = ObserveHandoffState(ev.Key, pressed, songPos);
            if (HeldAtLastEdge[ev.Key] == pressed) continue;
            HeldAtLastEdge[ev.Key] = pressed;
            PrevKeyState[ev.Key] = (byte)(pressed ? 128 : 0);
            // 本模组热键不录（原因见 ManagedInput.IsModHotkey）：它们会在回放时
            // 被当成玩法输入，导致非编辑器关卡在结算画面自动退出。状态仍更新，
            // 这样热键抬起不会污染之后的基线。
            if (ManagedInput.IsModHotkey(ev.Key))
                continue;
            data.KeyEvents.Add(observed ?? new KeyEvent
            {
                KeyCode = ev.Key,
                IsPressed = pressed,
                SongPosition = songPos
            });
        }
        CloseInputGap();
    }
}
