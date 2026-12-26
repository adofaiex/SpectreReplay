using System;
using System.Collections.Generic;
using UnityEngine;
using static SpectreReplay.SpectreState;

namespace SpectreReplay.Features.Replay;

/// <summary>
/// 回放期的「托管输入状态」：由回放数据（KeyEvents）驱动的按住 / 按下 / 抬起。
///
/// 它**是**回放期间游戏输入的唯一来源（见 Patch_RDInput 的覆盖语义），
/// 不是对真实键盘的补充。
///
/// 为什么必须这样：游戏真正消费键盘的是托管输入抽象 <see cref="RDInput"/>——
/// 它的每个 <see cref="RDInputType"/> 最终都落到 <c>Input.GetKey*</c>（需要 OS 级
/// 按键事件）或 <c>AsyncInput.GetKey*</c>（读 SkyHook 静态 mask，只由真实键盘回调写入）。
/// 回放数据一条也写不进去，于是：
///   · <c>mainPressCount</c> 恒 0 ⇒ <c>ValidInputWasTriggered</c> 恒假 ⇒
///     <c>keyTimes</c> 永不灌入；
///   · <c>GetMainHeldKeys</c> 恒空 ⇒ <c>scrPlayer.holdKeys</c> 恒空 ⇒
///     <c>holding</c> 恒假 ⇒ <c>CheckPreHoldFail</c> 把长按判成松手。
///
/// **时序是这套东西的一半。** 游戏在 <c>Simulated_PlayerControl_Update</c> 里读输入
/// （scrPlayer.cs:417/430/433/434），而那个方法由 <c>scrController.PlayerControl_Update</c>
/// 内部调用（:552）。所以记账必须发生在**这两个方法进入之前**（见 Patch_RDInput 的
/// Prefix），否则每帧都是「先读后写」，事件永远晚一帧。
///
/// **「本帧按下」用帧戳而不是清空集合。** 靠清集合的写法在「无待办事件」时
/// 走不到清空（PlayKeyboardEvent 开头就 return），按下状态会一直挂着重复触发。
///
/// 刻意不复用 <see cref="SpectreState.CurrKeyState"/>：那是与录像端共用的采样缓冲区
/// （ReplayRecorder 用 SampleKeyState 直接覆写它），回放侧写它会把录像端状态搅乱。
/// </summary>
internal static class ManagedInput
{
    private static readonly bool[] Held = new bool[256];
    // 回放文件存的是来源键码；多个来源可能被映射到同一个目标 VK。
    // 来源状态用于在来源键仍有任一持有者时维持目标 VK 按住。
    private static readonly bool[] SourceHeld = new bool[256];
    private static readonly ushort[] SourceVk = new ushort[256];
    private static readonly int[] HeldSourceCount = new int[256];
    // 帧戳：值为「事件发生在哪一帧」。int.MaxValue = 从未发生。
    private static readonly int[] PressedFrame = CreateFrameStamps();
    private static readonly int[] PressCountFrame = new int[256];
    private static readonly int[] ReleasedFrame = CreateFrameStamps();

    private static int[] CreateFrameStamps()
    {
        // 首次查询可能早于 Clear()，帧号 0 也可以有真实按键。
        var frames = new int[256];
        Array.Fill(frames, int.MaxValue);
        return frames;
    }

    private struct TickEvent
    {
        internal ushort Vk;
        internal long Tick;
        internal bool Pressed;
        internal bool HeldBefore;
        internal bool HeldAfter;
    }
    // State actually consumed by the native queue, not the final state pumped this frame.
    private static readonly bool[] NativeHeld = new bool[256];
    private static readonly long[] NativeHeldTick = new long[256];
    private static readonly bool[] FailedNativeReleases = new bool[256];
    private static readonly byte[] PhysicalKeySnapshot = new byte[256];
    private static readonly List<TickEvent> InjectedEvents = new();
    private static readonly HashSet<long> NativeFallbackTicks = new();
    private static readonly bool[] CollisionPressSource = new bool[256];
    private static long _nativeTickContext = long.MinValue;

    private static int _heldCount;
    private static bool _loggedFirstInjection;

    internal static bool Active => is_playing;

    /// <summary>
    /// 是否额外把按键镜像到操作系统（SendInput）。
    ///
    /// 这**只影响其它模组的按键显示**，与游戏输入完全无关：游戏读数已经被
    /// 托管状态覆盖，镜像成功或失败都不改变任何判定。
    /// 所以这里可以放心用「窗口聚焦」这种软条件，失败也没有后果。
    ///
    /// 以前这里是 <c>const bool DisableSendInput = true</c> 写死关闭；现在交给
    /// <see cref="Settings.MirrorInputToOS"/>，理由见该字段的注释：SkyHook 广播
    /// 与 KeyViewer 桥接都覆盖不到「只读 Unity Input 的显示模组」，那一类只能靠
    /// 真按键事件。默认仍是关。
    /// </summary>
    internal static bool Mirror
        => Settings.MirrorInputToOS && is_playing && Application.isFocused;

    /// <summary>回放数据里此刻是否还有键按住。</summary>
    internal static bool AnyHeld => _heldCount > 0;

    /// <summary>指定虚拟键码此刻是否处于按住状态。</summary>
    /// <remarks>
    /// 供 <see cref="KeyViewerBridge"/> 把回放按键暴露给按键显示类模组。
    /// 只读、不改任何状态——显示层查询必须是纯查询，否则会和判定链抢同一个状态。
    /// </remarks>
    internal static bool IsHeldVk(ushort vk) => vk < Held.Length && (Held[vk] || Countdown.IsHeld(vk));

    internal static bool IsGameplayHeld(ushort vk) => vk < Held.Length && Held[vk];

    /// <summary>
    /// 指定虚拟键码是否在**本帧**产生了按下沿（供只轮询按键状态的显示模组）。
    /// </summary>
    internal static bool WasPressedThisFrame(ushort vk)
        => vk < PressedFrame.Length && (PressedFrame[vk] == Time.frameCount || Countdown.WasPressed(vk));

    // 倒计时只驱动键显。判定、原生队列和系统镜像继续只读玩法输入。
    // 按来源记住按下时的映射，首拍后才到的 UP 也要释放原目标。
    internal static class Countdown
    {
        private static readonly ushort[] Target = new ushort[256];
        private static readonly int[] HoldCount = new int[256];
        private static readonly int[] DownFrame = CreateFrameStamps();

        internal static bool Owns(ushort source) => source < Target.Length && Target[source] != 0;
        internal static bool IsHeld(ushort vk) => vk < HoldCount.Length && HoldCount[vk] > 0;
        internal static bool WasPressed(ushort vk) => vk < DownFrame.Length && DownFrame[vk] == Time.frameCount;

        internal static bool Track(ushort source, ushort mapped, bool pressed, out ushort vk, bool restore = false)
        {
            vk = mapped;
            if (source >= Target.Length || Owns(source) == pressed) return false;
            if (pressed)
            {
                if (vk == 0 || vk >= HoldCount.Length) return false;
                Target[source] = vk;
                if (!restore) DownFrame[vk] = Time.frameCount;
                if (++HoldCount[vk] > 1) return false;
            }
            else
            {
                vk = Target[source];
                Target[source] = 0;
                if (--HoldCount[vk] > 0) return false;
            }

            if (restore || Held[vk]) return false;
            API.SpectreAPI.RaiseReplayKeyChanged(vk, pressed);
            return true;
        }

        internal static void Clear()
        {
            Array.Clear(Target, 0, Target.Length);
            Array.Clear(HoldCount, 0, HoldCount.Length);
            Array.Fill(DownFrame, int.MaxValue);
        }
    }

    private static int _takeoverFrame = -1;
    private static bool _takeover;
    internal static bool NativeTakeover
    {
        get
        {
            int frame = Time.frameCount;
            if (_nativeTickContext != long.MinValue && NativeFallbackTicks.Contains(_nativeTickContext)) return false;
            if (_takeoverFrame != frame)
            {
                _takeoverFrame = frame;
                _takeover = is_playing
                    && AsyncInputInjector.Usable
                    && AsyncInputInjector.Healthy;
            }
            return _takeover;
        }
    }

    // A failed synthetic injection changes Healthy within the current frame.
    // Drop the cached native-route decision so subsequent RDInput queries in this
    // frame fall back to the managed event state.
    internal static void InvalidateNativeTakeover() => _takeoverFrame = -1;

    internal static void MarkNativeKeysForCleanup()
    {
        // Reconstruct the latest accepted state separately: a listener may have
        // thrown after enqueueing a key that never reached InjectedEvents.
        var pending = (bool[])NativeHeld.Clone();
        foreach (TickEvent edge in InjectedEvents)
        {
            if (edge.Vk >= FailedNativeReleases.Length || edge.Tick < NativeHeldTick[edge.Vk]) continue;
            pending[edge.Vk] = edge.HeldAfter;
        }
        for (int vk = 0; vk < pending.Length; vk++)
            FailedNativeReleases[vk] |= pending[vk];
    }

    internal static void MarkNativeKeyForCleanup(ushort vk)
    {
        if (vk < FailedNativeReleases.Length)
            FailedNativeReleases[vk] = true;
    }

    internal static void ClearFailedNativeKeys()
    {
        bool hasFailedNativeRelease = false;
        for (int i = 0; i < FailedNativeReleases.Length; i++)
        {
            if (!FailedNativeReleases[i]) continue;
            hasFailedNativeRelease = true;
            break;
        }
        if (!hasFailedNativeRelease) return;

        bool hasPhysicalSnapshot = AsyncInputInjector.TrySnapshotPhysicalKeys(PhysicalKeySnapshot);
        if (!hasPhysicalSnapshot) return;
        for (ushort vk = 0; vk < FailedNativeReleases.Length; vk++)
        {
            if (!FailedNativeReleases[vk]) continue;
            if ((PhysicalKeySnapshot[vk] & 0x80) != 0) continue;
            AsyncKeyCode key = new AsyncKeyCode(vk, AsyncInputInjector.KeyLabelFor(vk));
            AsyncInputManager.keyMask.Remove(key);
            AsyncInputManager.frameDependentKeyMask.Remove(key);
            NativeHeld[vk] = false;
            NativeHeldTick[vk] = 0;
            FailedNativeReleases[vk] = false;
        }
    }

    /// <summary>
    /// 记录一个按键事件。重复的按下 / 重复的抬起都按幂等处理（录音文件里偶发
    /// 连续的 down 或 up 不应让计数漂移，也不应重复刷新本帧帧戳）。
    /// </summary>
    /// <param name="vk">已转换的虚拟键码（<see cref="Settings.key_code_convert"/> 之后）。</param>
    /// <param name="pressed">true 为按下。</param>
    internal static bool Note(ushort vk, bool pressed, ushort source,
        out bool aggregateChanged, out ushort aggregateVk)
    {
        int frame = Time.frameCount;
        aggregateChanged = false;
        aggregateVk = vk;
        if (vk >= Held.Length || !TrackSource(vk, pressed, source,
                out bool sourceChanged, out aggregateChanged, out aggregateVk, out bool aggregatePressed))
            return false;
        if (!sourceChanged) return false;

        if (aggregateChanged)
        {
            Held[aggregateVk] = aggregatePressed;
            _heldCount += aggregatePressed ? 1 : -1;
        }

        if (pressed)
        {
            if (PressedFrame[aggregateVk] != frame) PressCountFrame[aggregateVk] = 0;
            PressedFrame[aggregateVk] = frame;
            // Count every distinct source press, even if another source currently holds
            // the same mapped VK; this is the synchronous mainPressCount equivalent.
            PressCountFrame[aggregateVk]++;
            CollisionPressSource[source] = !aggregateChanged;
        }
        else if (aggregateChanged)
        {
            ReleasedFrame[aggregateVk] = frame;
        }

        if (!_loggedFirstInjection)
        {
            _loggedFirstInjection = true;
            Debug.Log($"[SpectreReplay] 托管输入已接管回放按键（首个键 vk={aggregateVk} "
                + (pressed ? "按下" : "抬起") + $"，帧 {frame}）");
        }

        if (aggregateChanged && !Countdown.IsHeld(aggregateVk))
            API.SpectreAPI.RaiseReplayKeyChanged(aggregateVk, aggregatePressed);
        return true;
    }

    // 游戏从队列取出事件后按 tick 排序。只约束同一目标键，防止抬起排到按下之前，
    // 或第二个来源的按下先占用原生 keyMask。两个来源同刻按下仍交给原来的碰撞计数。
    internal static long OrderInjectionTick(ushort vk, bool pressed, long tick)
    {
        long previous = NativeHeldTick[vk];
        bool wasPressed = NativeHeld[vk];
        for (int i = InjectedEvents.Count - 1; i >= 0; i--)
        {
            TickEvent edge = InjectedEvents[i];
            if (edge.Vk != vk) continue;
            previous = edge.Tick;
            wasPressed = edge.Pressed;
            break;
        }
        if (tick < previous || (tick == previous && pressed != wasPressed)) return previous + 1;
        return tick;
    }

    internal static void AssociateInjectedEvent(ushort source, ushort vk, bool pressed,
        bool heldBefore, bool heldAfter, long tick)
    {
        if (source >= CollisionPressSource.Length || tick <= 0 || vk >= Held.Length) return;
        InjectedEvents.Add(new TickEvent
        {
            Vk = vk,
            Tick = tick,
            Pressed = pressed,
            HeldBefore = heldBefore,
            HeldAfter = heldAfter
        });
        if (!pressed || !CollisionPressSource[source]) return;
        NativeFallbackTicks.Add(tick);
        _takeoverFrame = -1;
    }

    internal static void BeginNativeTick(long tick)
    {
        _nativeTickContext = tick;
    }
    internal static void EndNativeTick()
    {
        long tick = _nativeTickContext;
        _nativeTickContext = long.MinValue;
        if (tick == long.MinValue) return;
        foreach (TickEvent edge in InjectedEvents)
        {
            if (edge.Tick > tick || edge.Tick < NativeHeldTick[edge.Vk]) continue;
            NativeHeld[edge.Vk] = edge.HeldAfter;
            NativeHeldTick[edge.Vk] = edge.Tick;
        }
        NativeFallbackTicks.Remove(tick);
        InjectedEvents.RemoveAll(edge => edge.Tick <= tick);
    }

    // Injection-time timestamp validation is not a queue expiry. Retain metadata
    // until ProcessKeyInputs consumes it or the real native queue is cleared.
    internal static void ClearNativeEvents()
    {
        _nativeTickContext = long.MinValue;
        InjectedEvents.Clear();
        NativeFallbackTicks.Clear();
        Array.Clear(NativeHeld, 0, NativeHeld.Length);
        Array.Clear(NativeHeldTick, 0, NativeHeldTick.Length);
    }

    private static bool TryGetNativeTickPresses(ushort vk, out int count)
    {
        count = 0;
        if (_nativeTickContext == long.MinValue || !NativeFallbackTicks.Contains(_nativeTickContext)) return false;
        foreach (TickEvent edge in InjectedEvents)
            if (edge.Tick == _nativeTickContext && edge.Vk == vk && edge.Pressed) count++;
        return true;
    }

    private static bool MatchesNativeTick(ButtonState state, int vk, long tick)
    {
        switch (state)
        {
            case ButtonState.WentDown:
                foreach (TickEvent edge in InjectedEvents)
                    if (edge.Tick == tick && edge.Vk == vk && edge.Pressed) return true;
                return false;
            case ButtonState.WentUp:
                foreach (TickEvent edge in InjectedEvents)
                    if (edge.Tick == tick && edge.Vk == vk && !edge.Pressed) return true;
                return false;
            case ButtonState.IsDown:
                long latestPastTick = NativeHeldTick[vk];
                bool heldAtTick = NativeHeld[vk];
                foreach (TickEvent edge in InjectedEvents)
                {
                    if (edge.Vk != vk || edge.Tick > tick || edge.Tick < latestPastTick) continue;
                    latestPastTick = edge.Tick;
                    heldAtTick = edge.HeldAfter;
                }
                return heldAtTick;
            default:
                return false;
        }
    }

    // Track one source edge and report only a 0↔1 transition for its mapped VK.
    private static bool TrackSource(ushort requestedVk, bool pressed, ushort source,
        out bool sourceChanged, out bool aggregateChanged, out ushort aggregateVk,
        out bool aggregatePressed)
    {
        sourceChanged = false;
        aggregateChanged = false;
        aggregateVk = requestedVk;
        aggregatePressed = false;
        if (source >= SourceHeld.Length) return false;

        bool wasSourceHeld = SourceHeld[source];
        if (wasSourceHeld == pressed)
        {
            if (wasSourceHeld)
            {
                aggregateVk = SourceVk[source];
                aggregatePressed = true;
            }
            return true;
        }

        sourceChanged = true;
        if (pressed)
        {
            aggregateVk = requestedVk;
            bool wasAggregateHeld = HeldSourceCount[aggregateVk] > 0;
            SourceHeld[source] = true;
            SourceVk[source] = aggregateVk;
            HeldSourceCount[aggregateVk]++;
            aggregatePressed = true;
            aggregateChanged = !wasAggregateHeld;
        }
        else
        {
            aggregateVk = SourceVk[source];
            bool wasAggregateHeld = HeldSourceCount[aggregateVk] > 0;
            SourceHeld[source] = false;
            if (HeldSourceCount[aggregateVk] > 0) HeldSourceCount[aggregateVk]--;
            aggregatePressed = HeldSourceCount[aggregateVk] > 0;
            aggregateChanged = wasAggregateHeld != aggregatePressed;
        }
        return true;
    }

    /// <summary>
    /// 只恢复「此刻是否按住」，**不写帧戳**。
    ///
    /// 供跳转后重建状态用：被跳过的事件里那些按下后还没抬起的键，此刻仍是按住。
    /// 不能复用 <see cref="Note"/>——它会写 PressedFrame，导致所有重建的键在跳转
    /// 那一帧同时被判成 "WentDown"，凭空多出一次按下沿。
    /// </summary>
    internal static void Restore(ushort vk, bool pressed, ushort source)
    {
        if (vk >= Held.Length || !TrackSource(vk, pressed, source,
                out bool sourceChanged, out bool aggregateChanged, out ushort aggregateVk,
                out bool aggregatePressed) || !sourceChanged)
            return;
        if (!aggregateChanged) return;
        Held[aggregateVk] = aggregatePressed;
        NativeHeld[aggregateVk] = aggregatePressed;
        _heldCount += aggregatePressed ? 1 : -1;
    }

    // ── 本模组热键的回放隔离 ─────────────────────────────────────────
    //
    // **这是一类必须挡掉的键。** 保存(F9)/放弃保存(F10)/中止渲染(F11) 是
    // 界面热键，不是玩法输入。它们在录制时会被 `RecordKeyboardState` 原样记进
    // 回放，播放时又被原样重放，于是：
    //
    //   · 结算画面（Won 状态）下，`scrController.Won_Update` 会问
    //     `AnyValidInputWasTriggered()` —— 它落到 `RDInput.GetMain(IsDown)`，
    //     而回放期这个查询被 <see cref="ManagedInput"/> 接管。热键一被重放，
    //     就会被判成「玩家按了继续」，于是**非编辑器关卡直接退出关卡**
    //     （源码条件：`!ADOBase.isLevelEditor && flag && winTime 已过 1 秒`）。
    //     视频渲染正好撞在这条路径上：尾巴没录完，作业被当成「回放被重启」丢掉。
    //   · 录制时按 F9 存盘，那一刻 `Stop()` 已执行、键还没抬起，所以回放里
    //     常出现**只有按下没有抬起**的孤立事件，按住状态一直挂到结束。
    //
    // 键码域是原生 VK（录制侧 GetKeyboardState / SkyHook 都给 VK），而配置里的
    // 三个热键是 Unity KeyCode，必须换算后再比。换算有开销，缓存起来，
    // 只在设置变化时重算。
    private static int _hotSrcSave = int.MinValue, _hotSrcCancel, _hotSrcStop;
    private static int _hotVkSave = -1, _hotVkCancel = -1, _hotVkStop = -1;

    private static void EnsureHotkeyCache()
    {
        if (_hotSrcSave == SpectreReplay.Settings.SaveButton
            && _hotSrcCancel == SpectreReplay.Settings.CancelSaveButton
            && _hotSrcStop == SpectreReplay.Settings.RenderStopKey)
            return;
        _hotSrcSave = SpectreReplay.Settings.SaveButton;
        _hotSrcCancel = SpectreReplay.Settings.CancelSaveButton;
        _hotSrcStop = SpectreReplay.Settings.RenderStopKey;
        _hotVkSave = ToNativeVk((KeyCode)_hotSrcSave);
        _hotVkCancel = ToNativeVk((KeyCode)_hotSrcCancel);
        _hotVkStop = ToNativeVk((KeyCode)_hotSrcStop);
    }

    /// <summary>
    /// <paramref name="vk"/>（原生 VK）是否是本模组的界面热键。
    /// 录制侧据此不记、播放侧据此不注入——两边都要挡，因为存量回放里已经录进去了。
    /// </summary>
    internal static bool IsModHotkey(int vk)
    {
        if (vk <= 0) return false;
        EnsureHotkeyCache();
        return vk == _hotVkSave || vk == _hotVkCancel || vk == _hotVkStop;
    }

    /// <summary>停止时只给玩法键和待清理键补发原生 UP。显示和 API 合并倒计时按住态。</summary>
    internal static List<ushort> SnapshotHeld(bool includePendingReleases = false)
    {
        var list = new List<ushort>();
        for (ushort vk = 0; vk < Held.Length; vk++)
        {
            bool held = includePendingReleases ? Held[vk] || FailedNativeReleases[vk] : IsHeldVk(vk);
            if (held) list.Add(vk);
        }
        return list;
    }

    /// <summary>清空状态。开始 / 停止 / 快进（跳转）时调用，避免上一段的按住状态残留。</summary>
    internal static void Clear()
    {
        List<ushort> released = SnapshotHeld();
        Countdown.Clear();
        _takeoverFrame = -1;
        _takeover = false;
        ClearNativeEvents();
        Array.Clear(CollisionPressSource, 0, CollisionPressSource.Length);
        Array.Clear(Held, 0, Held.Length);
        Array.Clear(SourceHeld, 0, SourceHeld.Length);
        Array.Clear(SourceVk, 0, SourceVk.Length);
        Array.Clear(HeldSourceCount, 0, HeldSourceCount.Length);
        for (int i = 0; i < PressedFrame.Length; i++)
        {
            PressedFrame[i] = int.MaxValue;
            PressCountFrame[i] = 0;
            ReleasedFrame[i] = int.MaxValue;
        }
        _heldCount = 0;
        _loggedFirstInjection = false;
        // Reset/seek/stop is also an external edge: subscribers must not keep a key
        // highlighted after the managed state has been cleared.
        foreach (ushort vk in released)
            API.SpectreAPI.RaiseReplayKeyChanged(vk, false);
    }

    internal static void BroadcastHeld()
    {
        for (ushort vk = 0; vk < Held.Length; vk++)
            if (IsHeldVk(vk)) API.SpectreAPI.RaiseReplayKeyChanged(vk, true);
    }

    /// <summary>把本帧满足 <paramref name="state"/> 的回放键追加进 <paramref name="keys"/>，返回追加数。</summary>
    internal static int Append(List<AnyKeyCode> keys, ButtonState state)
    {
        if (keys == null) return 0;
        // 空闲段短路（仅 IsDown——不能用于 WentDown，理由见 Count）
        if (state == ButtonState.IsDown && _heldCount == 0 && _nativeTickContext == long.MinValue) { return 0; }
        int frame = Time.frameCount;
        int added = 0;
        for (int vk = 0; vk < Held.Length; vk++)
        {
            int repetitions = state == ButtonState.WentDown && TryGetNativeTickPresses((ushort)vk, out int tickPresses)
                ? tickPresses
                : state == ButtonState.WentDown && PressedFrame[vk] == frame
                    ? PressCountFrame[vk] : Matches(state, vk, frame) ? 1 : 0;
            for (int repeat = 0; repeat < repetitions; repeat++)
            {
            // **必须是 AsyncKeyCode，不能是 KeyCode。**
            // scrPlayer.ValidInputWasReleased 清理 holdKeys 时按类型分岔
            // （scrPlayer.cs:888-905）：非 AsyncKeyCode 项走
            // <c>value.IndexOf(item)</c>，而 AnyKeyCode 的默认判等是
            // <c>o1 == o2</c>（装箱引用比较，见 AnyKeyCode.cs:80-83）——
            // 对 boxed KeyCode 永远返回 -1，于是**每帧都被判定为松手**：
            // RemoveAt + result = true，长按地板当场 Die。
            // AsyncKeyCode 分支用的是它自己的 <c>operator ==</c>（值比较），
            // 只要 holdKeys 与 GetMainHeldKeys 产出同一种值就能存活。
            keys.Add(new AnyKeyCode(new AsyncKeyCode((ushort)vk)));
            added++;
            }
        }
        return added;
    }

    /// <summary>本帧满足 <paramref name="state"/> 的回放键数量。</summary>
    internal static int Count(ButtonState state)
    {
        if (state == ButtonState.WentDown && _nativeTickContext != long.MinValue
            && NativeFallbackTicks.Contains(_nativeTickContext))
        {
            int tickCount = 0;
            foreach (TickEvent edge in InjectedEvents)
                if (edge.Tick == _nativeTickContext && edge.Pressed) tickCount++;
            return tickCount;
        }
        // 空闲段短路：IsDown 只读 Held[]，零键时必为 0。**不能对 WentDown 用
        // 同一早退**——同帧内按下又抬起会把 _heldCount 送回 0，而 PressedFrame
        // 已写入该帧，早退会吞掉这个合法的按下沿（240fps 下快节拍常见）。
        if (state == ButtonState.IsDown && _heldCount == 0 && _nativeTickContext == long.MinValue) return 0;
        int frame = Time.frameCount;
        int count = 0;
        for (int vk = 0; vk < Held.Length; vk++)
        {
            if (state == ButtonState.WentDown && PressedFrame[vk] == frame)
                count += PressCountFrame[vk];
            else if (Matches(state, vk, frame))
                count++;
        }
        return count;
    }

    private static bool Matches(ButtonState state, int vk, int frame)
    {
        if (_nativeTickContext != long.MinValue && NativeFallbackTicks.Contains(_nativeTickContext))
            return MatchesNativeTick(state, vk, _nativeTickContext);

        switch (state)
        {
            case ButtonState.WentDown: return PressedFrame[vk] == frame;
            case ButtonState.IsDown: return Held[vk];
            case ButtonState.WentUp: return ReleasedFrame[vk] == frame;
            // IsUp 的动作查询由 Patch_InputInjection 保留给游戏自己的 isReleaseCount
            // 列表。这里保留 false，避免把「所有没有按住的 VK」伪造成按键列表。
            default: return false;
        }
    }

    /// <summary>
    /// <paramref name="action"/> 在本帧是否成立。键表取自 <see cref="RDInputType_Keyboard"/>
    /// 的公开静态表——与游戏自己判定 Action1/Action2/Confirm 用的是同一份定义。
    /// </summary>
    internal static bool Matches(InputAction action, ButtonState state)
    {
        int frame = Time.frameCount;
        switch (action)
        {
            case InputAction.Restart: return Any(state, frame, KeyCode.R);
            case InputAction.Cancel:
            case InputAction.Back: return Any(state, frame, KeyCode.Escape);
            case InputAction.Quit: return Any(state, frame, KeyCode.Q);
            case InputAction.Left: return Any(state, frame, KeyCode.LeftArrow);
            case InputAction.Right: return Any(state, frame, KeyCode.RightArrow);
            case InputAction.Up: return Any(state, frame, KeyCode.UpArrow);
            case InputAction.Down: return Any(state, frame, KeyCode.DownArrow);
            case InputAction.LeftAlt: return Any(state, frame, KeyCode.LeftShift);
            case InputAction.RightAlt: return Any(state, frame, KeyCode.RightShift);
            case InputAction.FaceUp: return Any(state, frame, KeyCode.S);
            case InputAction.FaceLeft: return Any(state, frame, KeyCode.A);
            case InputAction.Action1: return Any(state, frame, RDInputType_Keyboard.LeftKeys);
            case InputAction.Action2: return Any(state, frame, RDInputType_Keyboard.RightKeys);
            case InputAction.Confirm: return Any(state, frame, RDInputType_Keyboard.ConfirmKeys);
            // UpAlt / DownAlt：游戏自身恒返回 false（RDInputType_Keyboard.cs:366-374）。
            default: return false;
        }
    }

    /// <summary>
    /// Unity <see cref="KeyCode"/> → 原生虚拟键码。
    ///
    /// **两套编码只在少数键上恰好同值。** <c>KeyCode.Space</c>=32=VK_SPACE、
    /// <c>KeyCode.Escape</c>=27=VK_ESCAPE、<c>KeyCode.Return</c>=13=VK_RETURN 相同，
    /// 但字母与方向键全部错位：<c>KeyCode.Q</c>=113 而 VK_Q=81、
    /// <c>KeyCode.LeftArrow</c>=276 而 VK_LEFT=37、
    /// <c>KeyCode.LeftShift</c>=304 而 VK_LSHIFT=160。
    ///
    /// <see cref="Held"/> 按下标存的是**原生 VK**（ReplayPlayer 写入的是映射后的 VK），
    /// 所以凡是从 <see cref="KeyCode"/> 进来的查询都必须先换算。
    /// 换算失败时退回原值——调用方会因越界返回 false，不会误判成「按住了」。
    /// </summary>
    private static int ToNativeVk(KeyCode k)
    {
        // 换算走 KeyViewerBridge 的静态缓存（构建一次，见其注释）：Unknown(-1)
        // 退回原值——调用方会因越界返回 false，不会误判成「按住」。
        int vk = KeyViewerBridge.CachedNativeVk(k);
        return vk < 0 ? (int)k : vk;
    }

    private static bool Any(ButtonState state, int frame, KeyCode vk)
    {
        // **必须换算成原生 VK 再查。** 直接用 (int)vk 会让所有字母键/方向键/
        // 修饰键查错位置：Q 查 113 而事件存在 81，于是 Action1 永远不亮；
        // LeftArrow 查 276 直接越界。只有 Space/Esc/Enter 因为两套编码同值才
        // 一直「碰巧正常」——这正是这类错位最难发现的原因。
        int index = ToNativeVk(vk);
        return index >= 0 && index < Held.Length && Matches(state, index, frame);
    }

    private static bool Any(ButtonState state, int frame, KeyCode[] set)
    {
        // 遍历键表而不是遍历 256 个 VK：键表最多 20 项，且天然跳过表外键
        // （例如 KeypadEnter = 271 超出 256 的数组长度，在 Held 上直接越界）
        for (int i = 0; i < set.Length; i++)
            if (Any(state, frame, set[i])) return true;
        return false;
    }
}
