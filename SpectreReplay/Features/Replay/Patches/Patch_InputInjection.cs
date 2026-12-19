using System;
using System.Collections.Generic;
using UnityEngine;
using SpectreReplay.Features.Compat;
using static SpectreReplay.SpectreState;

namespace SpectreReplay.Features.Replay;

internal static class Patch_RDInput
{
    // ── 注入时机（**顺序是这套东西的另一半**）──────────────────
    // 游戏在 Simulated_PlayerControl_Update 里读输入（scrPlayer.cs:417/430/433/434），
    // 而那个方法由 PlayerControl_Update 内部调用（scrController.cs:552，同步链）
    // 或由 UpdateInput → ProcessKeyInputs 调用（异步链）。
    // 所以在两条链的**入口 Prefix** 上记账，才能保证"先写后读"。
    // 记在 Postfix 上等于每帧先读后写，事件永远晚一帧。
    [SpectrePatch(typeof(scrController), "PlayerControl_Update", PatchType.Prefix, Feature = FeatureKeys.Replay)]
    internal static void PlayerControl_Prefix()
    {
        try { ReplayPlayer.PumpInput(); }
        catch (Exception ex) { Debug.LogException(ex); }
        try { RecordPatchWatchdog(); }
        catch (Exception ex) { Debug.LogException(ex); }
    }

    // ── 录制中补丁看门狗 ─────────────────────────────────────
    // 「录制前核对」与首个命中之间存在被外部重写的窗口：2026-11-07 编辑器
    // 试玩实测，核对全绿之后 Jipper 系模组惰性初始化，JAPatcher 按旧快照
    // 重写 scrPlayer.Hit 的补丁集，前缀整局没执行，HitSnapshots 录成 0。
    // 泵前缀每帧都跑，而 scrController.PlayerControl_Update 不是 Jipper 系
    // 的补丁目标，这里活着就能守录制：每 30 帧静默复核一次，缺失当场补挂，
    // 命中从下一帧起零丢失。
    private static int _watchdogTick;
    private static bool _watchdogArmed;
    private static int _rebuildCount;

    private static void RecordPatchWatchdog()
    {
        if (!is_recording)
        {
            _watchdogArmed = false;
            return;
        }
        if (!_watchdogArmed)
        {
            _watchdogArmed = true;
            _rebuildCount = 0;
        }
        if (++_watchdogTick < 30) return;
        _watchdogTick = 0;
        SpectrePatchHub.EnsureAppliedQuiet(typeof(Patch_Hit), typeof(Patch_UpdateInputConsumeAsync),
            typeof(Patch_PlayerControlUpdate), typeof(Patch_Won_Update));
        // **执行探针**：地板推进过就必然已有命中快照。「账面在而前缀不执行」
        // （2026-11-07 实测：JAPatcher 重写后 HarmonyX 账仍显示在位、前缀整局
        // 不执行）时账面核对天然失明，只能强拆重挂重建 detour。每局限 3 次；
        // 重建一旦见效快照开始累积，条件自然不再成立。
        var controller = scrController.instance;
        if (controller == null || controller.currFloor == null || data == null) return;
        if (data.HitSnapshots.Count > 0) return;
        if (controller.currFloor.seqID <= (data.StartTile ?? 0)) return;
        if (_rebuildCount >= 3) return;
        _rebuildCount++;
        SpectrePatchHub.ForceRebuild(typeof(Patch_Hit));
    }

    // UpdateInput 在 AsyncInputManager.isActive 时由 scrConductor.Update 每帧调用
    // （scrConductor.cs:797-800）。它的早退在方法体内，Prefix 仍在其之前。
    [SpectrePatch(typeof(scrController), "UpdateInput", PatchType.Prefix, Feature = FeatureKeys.Replay)]
    internal static void UpdateInput_Prefix()
    {
        try { ReplayPlayer.PumpInput(); }
        catch (Exception ex) { Debug.LogException(ex); }
    }

    [SpectrePatch(typeof(scrController), "UpdateInput", PatchType.Postfix, Feature = FeatureKeys.Replay)]
    internal static void UpdateInput_Postfix()
    {
        try { ManagedInput.ClearFailedNativeKeys(); }
        catch (Exception ex) { Debug.LogException(ex); }
    }

    // 原生 UpdateInput 按 eventTick 分组并对每组各调用 ProcessKeyInputs。
    // 多来源同VK时只在被HashSet合并的tick组内用托管来源计数，不能整帧回退，
    // 否则同帧多个tick组会重复读取整帧PressCount。
    [SpectrePatch(typeof(scrController), "ProcessKeyInputs", PatchType.Prefix, Feature = FeatureKeys.Replay)]
    internal static void ProcessKeyInputs_Prefix(long __0)
        => ManagedInput.BeginNativeTick(__0);

    [SpectrePatch(typeof(scrController), "ProcessKeyInputs", PatchType.Finalizer, Feature = FeatureKeys.Replay)]
    internal static Exception ProcessKeyInputs_Finalizer(Exception __exception)
    {
        ManagedInput.EndNativeTick();
        return __exception;
    }

    // Native focus/hook resets discard queued events as well as held masks.
    [SpectrePatch(typeof(AsyncInputManager), "ClearKeys", PatchType.Postfix, Feature = FeatureKeys.Replay)]
    internal static void ClearKeys_Postfix()
        => ManagedInput.ClearNativeEvents();

    // 检查点前导期也要泵（2026-11-07「中间开始按键提前/晚打」实测）：中间
    // 开始时游戏走 States.Checkpoint——音乐已 scrub、歌曲位置已从起点起走，
    // 但 PlayerControl_Update 在前导期不跑，泵挂在它上面会让首键等到状态
    // 切换后再过 ~345ms 才注入，开局即错位。前导期位置尚未到首键时间，
    // 提前挂上不会早打；切进 PlayerControl 的那一拍起，按键与判定同帧对齐。
    [SpectrePatch(typeof(scrController), "Checkpoint_Update", PatchType.Prefix, Feature = FeatureKeys.Replay)]
    internal static void Checkpoint_Prefix()
    {
        try { ReplayPlayer.PumpInput(); }
        catch (Exception ex) { Debug.LogException(ex); }
    }

    // ── RDInput.GetMain(ButtonState) ──────────────────────────
    // mainPressCount / mainHeldCount 的来源。回放期间整个覆盖。
    [SpectrePatch(typeof(RDInput), "GetMain", PatchType.Postfix, Feature = FeatureKeys.Replay)]
    internal static void GetMain_Postfix(ref int __result, ButtonState state)
    {
        // NativeTakeover 时放行：事件已进 AsyncInputManager.keyQueue，游戏自己按 tick
        // 分组算 mainPressCount。这里再覆盖会把每个 tick 组都算成「本帧刚按下」。
        if (!ManagedInput.Active) return;
        if (TimelineController.InputCaptured)
        {
            __result = 0;
            return;
        }
        if (state == ButtonState.IsUp) return;
        if (ManagedInput.NativeTakeover) return;
        __result = ManagedInput.Count(state);
    }

    // ── RDInput.GetState(InputAction, ButtonState) ────────────
    // action1Press / action2Press / confirmPress / 方向盘等走这里。
    [SpectrePatch(typeof(RDInput), "GetState", PatchType.Postfix, Feature = FeatureKeys.Replay)]
    internal static void GetState_Postfix(ref bool __result, InputAction inputAction, ButtonState state)
    {
        if (!ManagedInput.Active || !IsGameplayAction(inputAction)) return;
        if (TimelineController.InputCaptured)
        {
            __result = false;
            return;
        }
        if (state == ButtonState.IsUp) return;
        if (ManagedInput.NativeTakeover) return;
        __result = ManagedInput.Matches(inputAction, state);
    }

    // ── RDInput.GetStateKeys ───────────────────────────────────
    // GetMainPressKeys / GetMainHeldKeys 的实现，也是 holdKeys 的唯一来源。
    // 必须在这一层覆盖：GetStateKeys 读的是各 RDInputType 内部的 pressCount.keys /
    // heldCount.keys（在 Main 里填充），只改 GetMain 的返回值不会让这些列表有内容。
    //
    // 版本分叉（r150 改了签名）：
    //   r147–r149  List<AnyKeyCode> GetStateKeys(ButtonState state)             ← 方法内新建表后返回
    //   r150+      void GetStateKeys(List<AnyKeyCode> keys, ButtonState state)    ← 填充调用方缓冲
    // 与 Patch_SpecialKeys.GetSpecialInput 同一模式：各钉一半，门控跳过的那条不算失败。

    // r147–r149：r147 里是 `new List<AnyKeyCode>()` 后逐项 AddRange 再返回，
    // 所以替换 __result 不会碰到内部缓存；Clear 后填我方按键全集，语义与 r150+ 一致。
    [SpectrePatch(typeof(RDInput), "GetStateKeys", PatchType.Postfix,
        Feature = FeatureKeys.Replay, MaxVersion = 149)]
    internal static void GetStateKeys_PostfixOld(ref List<AnyKeyCode> __result, ButtonState state)
    {
        if (!ManagedInput.Active) return;
        if (TimelineController.InputCaptured)
        {
            if (__result != null)
                __result.Clear();
            return;
        }
        if (state == ButtonState.IsUp) return;
        if (ManagedInput.NativeTakeover) return;
        List<AnyKeyCode> list = __result;
        if (list == null) list = new List<AnyKeyCode>();
        else list.Clear();
        ManagedInput.Append(list, state);
        __result = list;
    }

    // r150+：直接填充调用方传进来的缓冲。
    [SpectrePatch(typeof(RDInput), "GetStateKeys", PatchType.Postfix,
        Feature = FeatureKeys.Replay, MinVersion = 150)]
    internal static void GetStateKeys_Postfix(List<AnyKeyCode> keys, ButtonState state)
    {
        // NativeTakeover 时放行：pressCount/heldCount 已由游戏按真实事件累积，
        // 覆盖成「此刻按住的全集」会丢掉 pressCount（WentDown）的语义。
        if (!ManagedInput.Active || keys == null) return;
        if (TimelineController.InputCaptured)
        {
            keys.Clear();
            return;
        }
        if (state == ButtonState.IsUp) return;
        if (ManagedInput.NativeTakeover) return;
        keys.Clear();
        ManagedInput.Append(keys, state);
    }

    /// <summary>
    /// 会推动玩法的动作键。只有这些在回放期间被覆盖——
    /// Cancel/Back/Quit/Restart 属于界面控制，必须保留真实键盘，
    /// 否则回放期间按 Esc 暂停不了、按 R 重开不动。
    /// </summary>
    private static bool IsGameplayAction(InputAction action)
    {
        switch (action)
        {
            case InputAction.Action1:
            case InputAction.Action2:
            case InputAction.Confirm:
            case InputAction.Left:
            case InputAction.Right:
            case InputAction.Up:
            case InputAction.Down:
            case InputAction.LeftAlt:
            case InputAction.RightAlt:
            case InputAction.FaceUp:
            case InputAction.FaceLeft:
                return true;
            default:
                return false;
        }
    }
}

internal static class Patch_HoldStateInjection
{
    [SpectrePatch(typeof(scrPlayer), "ValidInputWasReleased", PatchType.Postfix, Feature = FeatureKeys.Replay)]
    internal static void Postfix(scrPlayer __instance)
    {
        try
        {
            if (!ManagedInput.Active || __instance == null) return;

            List<AnyKeyCode> keys = __instance.holdKeys;
            if (keys == null) return;
            keys.Clear();
            // **必须与 ValidInputWasReleased 内部比较的那份数据同源**（scrPlayer.cs:880）。
            // 原生异步链接管时，它取的是 keyMask 里的 AsyncKeyCode(key, label)：
            //   · 粒度：那条链是**事件 tick** 粒度，ManagedInput 是**帧**粒度；
            //   · 形态：RDInputType_AsyncKeyboard.Main 还会按 label 过滤（:225），
            //     合成的 Label=Unknown 值进不了游戏的 heldCount。
            // 两套状态从源头分叉的后果是：holding 短暂为真、下一帧又被判松手。
            if (ManagedInput.NativeTakeover)
                GameCompat.AppendMainHeldKeys(keys);
            else
                ManagedInput.Append(keys, ButtonState.IsDown);
        }
        catch
        {
            // 注入是锦上添花：任何异常都不能影响原版判定流程。
        }
    }
}
