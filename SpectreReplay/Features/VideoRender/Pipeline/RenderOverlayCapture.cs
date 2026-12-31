// 渲染期 overlay 时钟换轨 + 第三方画布 opt-in 进片。
//
// 背景（0.1.6 用户观察）：「游戏画面」来源拍的是后备缓冲，键显/雨滴本来
// 就在片里——但 JRP 雨滴动画吃 KeyViewer.CurrentTicks（Stopwatch 墙钟），
// 渲染期游戏时间被钉到虚拟时钟后，片里的雨滴全是快放废片（用户观察：
// 渲染时雨速不变）。修法：渲染会话内给 CurrentTicks 挂手工前缀
// （PatchManager.RegisterManualPrefix；目标是外部 mod 的属性 getter，
// JRP 未安装就整段跳过），返回「锚点 + UnscaledDeltaPin 虚拟时钟增量」
// ——与画面同一个权威时钟，雨速与歌曲同步。**与画面来源无关**：
// 纯净相机 / 游戏画面两种来源都在会话开始时装配。
//
// 第三方画布 opt-in（SpectreAPI.RegisterRenderOverlay）：「纯净相机」来源
// 默认干净（键显/第三方 UI 一律不进片），别的 mod 显式登记自己的 Canvas
// 才会在纯净相机渲染时临时切 ScreenSpaceCamera 挂上渲染相机（order 30000
// 压过场景），会话结束恢复；「游戏画面」来源拍的就是后备缓冲，登记与否
// 画布本来就在，切模式反而是双重绘制，故不适用。
//
// 时钟域：JRP 的 CurrentTicks 是它自己 Stopwatch 的 **Elapsed** 相对刻度
// （1e7 ticks/秒），ToStopwatchTicks 的 _eventOffsetTicks 也是在正常游玩时
// 按这个相对域建立的。锚点必须取 JRP 自己的 Stopwatch.Elapsed，**不能**取
// Stopwatch.GetTimestamp() 的绝对 QPC 刻度——两者相差整个进程运行时长，
// 混用会让 StartTime 与 CurrentTicks 差出几十秒，雨滴瞬间消失（2026-11-08
// 实测「雨滴更炸裂」正是这个域错位）。
//
// **前缀绝不抛异常**：JRP 的显示线程与 RainManager 都在读它，任何异常都会
// 打断显示模组；失败姿态是放行（return true → JRP 墙钟），宁可雨滴速度
// 不对，不能带崩别人的 mod。锚点就绪后再向显示线程发布，运行期只读。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace SpectreReplay.Features.VideoRender;

internal static class RenderOverlayCapture
{
    // 第三方画布在纯净相机里的排序：与 Status 提示条同一档
    // （order 100 → 30000），压过场景与其它 UI。
    private const int OverlayOrder = 30000;

    private sealed class Entry
    {
        public Canvas Canvas;
        public RenderMode OldMode;
        public Camera OldWorldCamera;
        public int OldSortingOrder;
        public bool Switched;      // 已切到 ScreenSpaceCamera
    }

    private static readonly List<Entry> entries = new();
    private static Camera captureCamera;
    // Each capture session owns a frozen copy; settings-page matching deliberately
    // continues to read Settings.RenderOverlayExcludeTypes in ExcludedCount.
    private static IReadOnlyList<string> sessionExcludeTypes;

    private static System.Reflection.MethodInfo clockTarget;
    private static FieldInfo clockStopwatchField;
    private static readonly System.Reflection.MethodInfo clockPrefix
        = AccessTools.Method(typeof(RenderOverlayCapture), nameof(CurrentTicksPrefix));
    private static long anchorJrpTicks;
    private static long lastJrpTicks;
    private static double anchorVirtualSeconds;
    private static volatile bool anchorTaken;
    // JRP 1.6 的 get_CurrentTicks 带 aggressiveinlining：JIT 可能把值内联进
    // 雨滴循环，只补 getter 会漏掉内联副本（雨滴继续吃墙钟，成片里快好几倍）。
    // 这些是已经替换过调用点的目标方法，会话结束逐个还原。
    private static readonly List<MethodInfo> clockCallSites = new();
    private static readonly MethodInfo rainClockTranspiler
        = AccessTools.Method(typeof(RenderOverlayCapture), nameof(RainClockTranspiler));

    /// <summary>
    /// 渲染会话开始时调一次（**与画面来源无关**，两种来源都必须）——
    /// JRP 雨滴吃墙钟，不换轨的话「游戏画面」成片里雨速全是错的。
    /// </summary>
    internal static void InstallClockOverride(IReadOnlyList<string> overlayExcludeTypes)
    {
        // Copy again at the session boundary so even another caller's mutable list
        // cannot change exclusions after this capture has started.
        IReadOnlyList<string> source = overlayExcludeTypes
            ?? (IReadOnlyList<string>)SpectreReplay.Settings.RenderOverlayExcludeTypes
            ?? Array.Empty<string>();
        sessionExcludeTypes = new List<string>(source).AsReadOnly();
        InstallClockPatch();
        InstallQuartzDriver();
    }

    /// <summary>
    /// 仅「纯净相机」来源调：启用第三方画布的 opt-in 合成（切模式在此生效）。
    /// </summary>
    internal static void InstallCameraCapture(Camera mainCamera)
    {
        captureCamera = mainCamera;
        ReapplyIfNeeded();
    }

    /// <summary>每帧调（仅纯净相机生效）：登记的画布被重建时重新查找套用。</summary>
    internal static void ReapplyIfNeeded()
    {
        if (captureCamera == null || sessionExcludeTypes == null) return;
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            Entry e = entries[i];
            if (e.Canvas == null)
            {
                // 画布随场景/mod 卸载销毁：登记一并除名（持有已无意义）
                entries.RemoveAt(i);
                continue;
            }
            if (IsExcluded(e.Canvas, sessionExcludeTypes))
            {
                // 被玩家排除：若之前已切换，先还原；本轮不再接管。
                RestoreEntry(e);
                continue;
            }
            if (e.Switched) continue;
            e.OldMode = e.Canvas.renderMode;
            e.OldWorldCamera = e.Canvas.worldCamera;
            e.OldSortingOrder = e.Canvas.sortingOrder;
            // 先指相机再切模式：切到 ScreenSpaceCamera 的瞬间若 worldCamera 为空，
            // Unity 会抓 Camera.main 兜底——渲染期那不是我们的取像相机。
            e.Canvas.worldCamera = captureCamera;
            e.Canvas.renderMode = RenderMode.ScreenSpaceCamera;
            e.Canvas.sortingOrder = OverlayOrder;
            e.Switched = true;
        }
    }

    private static void RestoreEntry(Entry e)
    {
        if (!e.Switched) return;
        try
        {
            e.Canvas.sortingOrder = e.OldSortingOrder;
            e.Canvas.renderMode = e.OldMode;
            e.Canvas.worldCamera = e.OldWorldCamera;
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }
        e.Switched = false;
    }

    /// <summary>
    /// 画布上是否有组件类型命中排除表。按类型全名或短名匹配；空表 = 不排除。
    /// 不手填 GameObject 名：运行时对象名不稳定。
    /// </summary>
    private static bool IsExcluded(Canvas canvas, IReadOnlyList<string> list)
    {
        if (canvas == null || list == null || list.Count == 0) return false;
        foreach (Component c in canvas.GetComponents<Component>())
        {
            if (c == null) continue;
            Type type = c.GetType();
            if (list.Contains(type.FullName, StringComparer.Ordinal)
                || list.Contains(type.Name, StringComparer.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>当前被排除的登记画布数量（UI 显示「已匹配 N 个对象」）。</summary>
    internal static int ExcludedCount()
    {
        int count = 0;
        foreach (Entry e in entries)
        {
            if (e.Canvas != null && IsExcluded(e.Canvas, SpectreReplay.Settings.RenderOverlayExcludeTypes)) count++;
        }
        return count;
    }

    /// <summary>渲染会话结束时调一次（幂等，两种来源都调）。时钟补丁卸载、已切换的画布恢复。</summary>
    internal static void Restore()
    {
        try
        {
            UninstallQuartzDriver();
            UninstallClockPatch();
            foreach (Entry e in entries)
            {
                RestoreEntry(e);
            }
        }
        finally
        {
            captureCamera = null;
            sessionExcludeTypes = null;
            anchorTaken = false;
        }
    }

    /// <summary>外部 mod 经 SpectreAPI 登记。重复登记无副作用；画布销毁自动除名。</summary>
    internal static void RegisterExternal(Canvas canvas)
    {
        if (canvas == null || entries.Any(e => e.Canvas == canvas)) return;
        entries.Add(new Entry { Canvas = canvas });
        ReapplyIfNeeded();
    }

    internal static void UnregisterExternal(Canvas canvas)
    {
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            Entry e = entries[i];
            if (e.Canvas != canvas) continue;
            RestoreEntry(e);
            entries.RemoveAt(i);
        }
    }

    private static void InstallClockPatch()
    {
        if (clockTarget != null) return;
        try
        {
            Type kv = AccessTools.TypeByName("JipperResourcePack.KeyViewerContents.KeyViewer");
            if (kv == null) return;   // JRP 未安装：没有雨滴，无需换轨
            clockTarget = AccessTools.PropertyGetter(kv, "CurrentTicks");
            clockStopwatchField = kv.GetField("Stopwatch",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (clockTarget == null)
            {
                Debug.LogWarning("[SpectreReplay] 雨滴时钟换轨未生效：JRP 的 CurrentTicks 属性形状变了"
                    + "（游戏画面来源的成片里雨滴将跟随墙钟，速度不对）");
                return;
            }
            if (clockStopwatchField == null)
            {
                Debug.LogWarning("[SpectreReplay] 雨滴时钟换轨未生效：JRP 的 Stopwatch 字段形状变了"
                    + "（雨滴将跟随墙钟）");
                return;
            }
            PatchManager.RegisterManualPrefix(clockTarget, clockPrefix);

            int patched = 0;
            // 事件时间 → Stopwatch 域的换算；雨滴 StartTime 由它决定。
            patched += InstallCallSitePatch(kv, "ToStopwatchTicks");
            // SkyHook 事件入口：ToStopwatchTicks 自身也带 aggressiveinlining，
            // 可能被内联进这里——入口里的调用同样要换。
            patched += InstallCallSitePatch(kv, "OnKeyEvent");
            jrpInstance = kv.GetField("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            jrpListener = clockCallSites.Find(site => site.Name == "OnKeyEvent");
            if (jrpInstance == null || jrpListener == null)
                Debug.LogWarning("[SpectreReplay] JRP 按键接口不可用，倒计时和失焦期间无法补发显示事件");
            // 雨滴位置：elapsed = (CurrentTicks - StartTime) / 3e6 * rainSpeed。
            Type rain = AccessTools.TypeByName("JipperResourcePack.KeyViewerContents.RainManager");
            if (rain != null) patched += InstallCallSitePatch(rain, "Update");
            // KPS 队列修剪也读 CurrentTicks；同域替换，避免与虚拟时间混算。
            Type updater = kv.GetNestedType("KeyViewerUpdater",
                BindingFlags.Public | BindingFlags.NonPublic);
            if (updater != null) patched += InstallCallSitePatch(updater, "Update");

            // 主线程预取锚点；运行期只读，避免并发首写。
            PrimeAnchor();

            if (patched == 0)
            {
                Debug.LogWarning("[SpectreReplay] JRP 雨滴时钟：调用点替换 0 处"
                    + "（getter 补丁仍在，但若被内联雨滴将继续跟随墙钟）");
            }
            else
            {
                Debug.Log("[SpectreReplay] JRP 雨滴时钟：调用点替换 " + patched
                    + " 处（防 aggressiveinlining 绕过 getter 补丁）");
            }
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
            UninstallClockPatch();
        }
    }

    /// <summary>把目标方法里对 JRP <c>get_CurrentTicks</c> 的调用换成虚拟时钟。</summary>
    private static int InstallCallSitePatch(Type type, string methodName)
    {
        // **按方法名匹配，不限参数表**：ToStopwatchTicks(long) 带参数，
        // 零参数查找会让它静默漏替换（2026-11-08 实测：3 处只换到 2 处，
        // StartTime 留在墙钟域，雨滴起始位置飞出屏幕）。
        MethodInfo m = AccessTools.Method(type, methodName);
        if (m == null) return 0;
        PatchManager.RegisterManualTranspiler(m, rainClockTranspiler);
        clockCallSites.Add(m);
        return 1;
    }

    private static void UninstallClockPatch()
    {
        ResetJrpKeys();
        jrpInstance = null;
        jrpListener = null;
        jrpReceiver = null;
        anchorTaken = false;
        foreach (MethodInfo site in clockCallSites)
        {
            try { PatchManager.UnpatchManualTranspiler(site); }
            catch (Exception ex) { Debug.LogException(ex); }
        }
        clockCallSites.Clear();
        if (clockTarget != null)
        {
            try { PatchManager.UnpatchManualPrefix(clockTarget); }
            catch (Exception ex) { Debug.LogException(ex); }
        }
        clockTarget = null;
        clockStopwatchField = null;
    }

    // 倒计时只进显示器，失焦时也不会向游戏广播。复用 JRP 的事件入口，让它
    // 自己处理队列、雨滴和 KPS。只有未被正常广播交付的边沿会走这个入口。
    private static FieldInfo jrpInstance;
    private static MethodInfo jrpListener;
    private static Action<SkyHook.SkyHookEvent> jrpReceiver;
    private static readonly Dictionary<ushort, (bool Down, long Ticks)> jrpKeys = new();

    internal static void JrpKey(ushort vk, bool down, double position = double.NaN, double? recorded = null)
    {
        if (!anchorTaken || jrpListener == null || jrpInstance == null) return;
        // 一个后续监听器抛错时，UnityEvent 可能已经将本次边沿交给 JRP。
        if (jrpKeys.TryGetValue(vk, out var last) ? last.Down == down : !down) return;
        try
        {
            object viewer = jrpInstance.GetValue(null);
            if (viewer == null) return;
            if (!ReferenceEquals(jrpReceiver?.Target, viewer))
                jrpReceiver = (Action<SkyHook.SkyHookEvent>)jrpListener.CreateDelegate(
                    typeof(Action<SkyHook.SkyHookEvent>), viewer);
            Replay.AsyncInputInjector.DeliverKeyEvent(vk, down, DateTime.Now.Ticks, position, recorded, jrpReceiver);
        }
        catch (Exception ex)
        {
            jrpListener = null;
            Debug.LogWarning("[SpectreReplay] JRP 按键显示补发失败: " + ex.Message);
        }
    }

    internal static void ResetJrpKeys()
    {
        if (jrpKeys.Count == 0) return;
        foreach (ushort key in jrpKeys.Keys.ToArray()) JrpKey(key, false);
        jrpKeys.Clear();
    }

    // Quartz KeyViewer exposes a public interop driver specifically for offline
    // capture. Its rain managers read KvClock.Now; without Begin(), that remains
    // a Stopwatch wall clock while game time is pinned, so rain plays at real-time
    // speed in a slowed/offline render. Reflection is required because Quartz
    // modules are byte-loaded and are not compile-time references of this mod.
    private static object quartzDriver;
    private static System.Reflection.MethodInfo quartzBegin;
    private static System.Reflection.MethodInfo quartzKey;
    private static System.Reflection.MethodInfo quartzEnd;
    private static Func<double> quartzClock;
    private static readonly Dictionary<ushort, KeyCode> quartzKeyCodes
        = new Dictionary<ushort, KeyCode>();
    private static bool quartzKeyMapReady;
    private static readonly HashSet<ushort> quartzHeld = new HashSet<ushort>();

    private static void InstallQuartzDriver()
    {
        if (quartzDriver != null) return;
        try
        {
            Type driver = AccessTools.TypeByName("Quartz.Features.KeyViewer.KvExternalDriver");
            if (driver == null) return;
            quartzBegin = AccessTools.Method(driver, "Begin", new[] { typeof(Func<double>) });
            quartzKey = AccessTools.Method(driver, "Key", new[] { typeof(KeyCode), typeof(bool) });
            quartzEnd = AccessTools.Method(driver, "End");
            if (quartzBegin == null || quartzKey == null || quartzEnd == null)
            {
                Debug.LogWarning("[SpectreReplay] Quartz KeyViewer 时钟换轨未生效："
                    + "KvExternalDriver 接口形状变了（视频里的雨滴仍跟随墙钟）");
                return;
            }
            // 普通关卡在安装钉钟之前就会 Begin。只暴露本次渲染已经过的时间，
            // 避免钉钟时突然跳过游戏已运行的秒数，或把旧会话的基值带进来。
            quartzClock = () => UnscaledDeltaPin.Installed ? UnscaledDeltaPin.Elapsed : 0d;
            quartzBegin.Invoke(null, new object[] { quartzClock });
            quartzDriver = driver;
            Debug.Log("[SpectreReplay] Quartz KeyViewer 已接入渲染虚拟时钟（雨滴跟随成片时间轴）");
        }
        catch (Exception ex)
        {
            quartzDriver = null;
            Debug.LogWarning("[SpectreReplay] Quartz KeyViewer 时钟换轨失败，雨滴将跟随墙钟: "
                + ex.GetType().Name + " " + ex.Message);
        }
    }

    private static void UninstallQuartzDriver()
    {
        if (quartzDriver == null) return;
        try
        {
            quartzEnd?.Invoke(null, null);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SpectreReplay] Quartz KeyViewer 时钟恢复失败: "
                + ex.GetType().Name + " " + ex.Message);
        }
        quartzDriver = null;
        quartzBegin = null;
        quartzKey = null;
        quartzEnd = null;
        quartzClock = null;
        // 会话结束清空 held：下一次会话不能对上次遗留的 vk 发抬起，
        // 否则可能把新会话刚按下的同名键提前抬起。
        ClearQuartzHeldOnUninstall();
    }

    private static void ClearQuartzHeldOnUninstall()
    {
        quartzHeld.Clear();
    }

    /// <summary>
    /// Feed the replay edge to Quartz at the point ReplayPlayer consumes it.
    /// A no-op unless this render session successfully entered Quartz driver mode.
    /// </summary>
    internal static void QuartzKey(ushort vk, bool down)
    {
        if (quartzDriver == null || quartzKey == null) return;
        try
        {
            KeyCode key = QuartzKeyCode(vk);
            if (key == KeyCode.None) return;
            quartzKey.Invoke(null, new object[] { key, down });
            if (down) quartzHeld.Add(vk);
            else quartzHeld.Remove(vk);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SpectreReplay] Quartz KeyViewer 按键注入失败: "
                + ex.GetType().Name + " " + ex.Message);
        }
    }

    internal static KeyCode QuartzKeyCode(ushort vk)
    {
        if (!quartzKeyMapReady) BuildQuartzKeyMap();
        return quartzKeyCodes.TryGetValue(vk, out KeyCode key) ? key : KeyCode.None;
    }

    private static void BuildQuartzKeyMap()
    {
        quartzKeyMapReady = true;
        // Replay events are Win32 virtual-key codes; KeyCode values are a
        // different enum. Reuse SkyHook's own table in reverse rather than
        // maintaining a second 256-entry keyboard table.
        foreach (KeyCode key in Enum.GetValues(typeof(KeyCode)))
        {
            if (key == KeyCode.None) continue;
            try
            {
                SkyHook.KeyLabel label = SkyHook.SkyHookKeyMapper.UnityKeyToSkyHookKey(key);
                if (label == SkyHook.KeyLabel.Unknown) continue;
                int native = SkyHook.SkyHookKeyMapper.KeyLabelToNativeKeyCode(label);
                if (native > 0 && native <= ushort.MaxValue && !quartzKeyCodes.ContainsKey((ushort)native))
                    quartzKeyCodes[(ushort)native] = key;
            }
            catch
            {
                // A missing engine mapping only means that key cannot drive
                // Quartz; replay judgment is unaffected.
            }
        }
        // SkyHook currently lacks VK_APPS; Quartz can still display it.
        if (!quartzKeyCodes.ContainsKey(93)) quartzKeyCodes[93] = KeyCode.Menu;
    }

    /// <summary>
    /// Forget edges before a timeline seek. ReplayPlayer reconstructs the held
    /// set from the replay prefix and calls QuartzKey for those keys next.
    /// </summary>
    internal static void ResetQuartzKeys()
    {
        if (quartzDriver == null || quartzKey == null) return;
        try
        {
            foreach (ushort vk in new List<ushort>(quartzHeld))
            {
                KeyCode key = QuartzKeyCode(vk);
                if (key != KeyCode.None) quartzKey.Invoke(null, new object[] { key, false });
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[SpectreReplay] Quartz KeyViewer 跳转清理失败: "
                + ex.GetType().Name + " " + ex.Message);
        }
        quartzHeld.Clear();
    }

    // 渲染期 KeyViewer.CurrentTicks 的替身：锚点 + 虚拟时钟增量。
    // 锚点在主线程安装补丁或完成时钟钉扎后预取（PrimeAnchor），运行期只读；
    // 避免 JRP 显示线程与 RainManager 并发首写 long/double 的撕裂/竞态。
    private static bool TryVirtualTicks(out long ticks)
    {
        ticks = 0;
        if (!VideoRender.Active || !UnscaledDeltaPin.Installed) return false;
        // 锚点只由主线程 PrimeAnchor 写；运行期若仍未预取，直接退回墙钟，
        // 不在输入线程补写，彻底关闭并发首窗口。
        if (!anchorTaken) return false;
        // 绝对秒含游戏启动以来的时间，长时间挂机后过早转成 float 会吞掉高帧率下的整帧。
        ticks = anchorJrpTicks
            + (long)((UnscaledDeltaPin.CurrentUnscaledD - anchorVirtualSeconds) * TimeSpan.TicksPerSecond);
        return true;
    }

    /// <summary>主线程预取锚点；运行期只读，避免并发首写。</summary>
    internal static void PrimeAnchor()
    {
        if (anchorTaken) return;
        if (clockTarget == null || clockStopwatchField == null) return;
        if (!VideoRender.Active || !UnscaledDeltaPin.Installed) return;
        long jrp = ReadJrpClockTicks();
        double virtualSeconds = UnscaledDeltaPin.CurrentUnscaledD;
        anchorJrpTicks = jrp;
        anchorVirtualSeconds = virtualSeconds;
        anchorTaken = true;
        Debug.Log("[SpectreReplay] JRP 雨滴时钟已换轨：锚点 " + anchorJrpTicks
            + "，虚拟 " + anchorVirtualSeconds.ToString("0.000") + "s");
    }

    private static bool CurrentTicksPrefix(ref long __result)
    {
        if (!VideoRender.Active || !UnscaledDeltaPin.Installed) return true;
        __result = RainClockTicks();
        return false;
    }

    /// <summary>
    /// Transpiler 注入的替代时钟。会话外/未钉扎时退回 Stopwatch 原域
    /// （Windows 上 JRP 的 CurrentTicks 就是 Stopwatch ticks，两者可直接相减）。
    /// </summary>
    internal static long RainClockTicks()
        => TryVirtualTicks(out long ticks) ? ticks : ReadJrpClockTicks();

    // 只有当前回放分发的事件才携带歌曲位置。实体按键和显示线程仍读取渲染帧时钟。
    private static long RainClockToStopwatchTicks(long eventTicks)
    {
        long now = RainClockTicks();
        var delivery = Replay.AsyncInputInjector.Delivering;
        if (!anchorTaken || !delivery.HasValue || delivery.Value.Ticks != eventTicks) return now;

        var edge = delivery.Value;
        long stamp = now;
        var conductor = ADOBase.conductor;
        if (conductor != null && conductor.song != null && VideoRender.TryReadPinnedPosition(out double position))
        {
            // 同帧里的短按仍有实际持续时间。旧存档时钟跳变时退回调度时间，
            // 原始位置与帧位置相减后除以音高，才是该按键在视频里经过的秒数。
            double pitch = conductor.song.pitch;
            double age = (position - edge.Position) / pitch;
            if (edge.Recorded is double recorded)
            {
                double originalAge = (position - recorded) / pitch;
                if (originalAge >= 0 && originalAge <= 2) age = originalAge;
            }
            if (age > 0 && age <= 2) stamp -= (long)Math.Round(age * TimeSpan.TicksPerSecond);
        }
        if (jrpKeys.TryGetValue(edge.Key, out var previous)) stamp = Math.Max(previous.Ticks, stamp);
        jrpKeys[edge.Key] = (edge.Pressed, stamp);
        return stamp;
    }

    // JRP 1.6 的实例调用还会压入接收者，替换桥须一并消费。
    private static long RainClockInstanceToStopwatchTicks(object instance, long eventTicks)
        => RainClockToStopwatchTicks(eventTicks);

    /// <summary>
    /// 复刻 JRP 的 get_CurrentTicks 刻度：Frequency==1e7 时用 ElapsedTicks，
    /// 否则用 Elapsed.Ticks（两者都是 1e7 ticks/秒）。读不到时返回 0。
    /// </summary>
    private static long ReadJrpClockTicks()
    {
        try
        {
            if (clockStopwatchField?.GetValue(null) is Stopwatch watch)
            {
                lastJrpTicks = Stopwatch.Frequency == 10_000_000L
                    ? watch.ElapsedTicks
                    : watch.Elapsed.Ticks;
                return lastJrpTicks;
            }
        }
        catch
        {
            // 外部 mod 的字段读取失败：调用方按自身兜底处理
        }
        return lastJrpTicks;
    }

    // 2 ms 的短按在 JRP 默认雨速下可能只有 0.8 像素高，移动时会隔帧消失。
    // 限制只作用于整屏成片的最终显示尺寸，RawRain 的时长、位置和回放数据仍按原值计算。
    private static void SetFinishedRainSize(RectTransform rect, Vector2 size)
    {
        if (VideoRender.CaptureInProgress && VideoRender.CapturesWholeScreen && size.y > 0f)
        {
            float scale = Math.Abs(rect.lossyScale.y);
            if (scale > 0f && size.y * scale < 1f)
            {
                var canvas = rect.GetComponentInParent<Canvas>();
                if (canvas != null && canvas.rootCanvas.renderMode == RenderMode.ScreenSpaceOverlay)
                    size.y = 1f / scale;
            }
        }
        rect.sizeDelta = size;
    }

    /// <summary>
    /// 把方法体内对 <c>KeyViewer.get_CurrentTicks</c> 的调用替换成
    /// <see cref="RainClockTicks"/>。原地改 opcode/operand，保留 label 与异常块。
    /// </summary>
    private static IEnumerable<CodeInstruction> RainClockTranspiler(
        IEnumerable<CodeInstruction> instructions)
    {
        var list = instructions.ToList();
        MethodInfo bridge = AccessTools.Method(typeof(RenderOverlayCapture), nameof(RainClockTicks));
        MethodInfo bridgeLong = AccessTools.Method(typeof(RenderOverlayCapture),
            nameof(RainClockToStopwatchTicks));
        MethodInfo bridgeInstanceLong = AccessTools.Method(typeof(RenderOverlayCapture),
            nameof(RainClockInstanceToStopwatchTicks));
        MethodInfo setRainSize = AccessTools.Method(typeof(RenderOverlayCapture), nameof(SetFinishedRainSize));
        int patched = 0;
        for (int i = 0; i < list.Count; i++)
        {
            // 只匹配 new Vector2(XSize, raw.FinalSizeY) 对应的属性写入。
            // 按住期间逐帧增长、达到上限及移出视口时的裁切走 JRP 原逻辑。
            if (i >= 2 && (list[i].opcode == OpCodes.Callvirt || list[i].opcode == OpCodes.Call)
                && list[i].operand is MethodInfo setter && setter.DeclaringType == typeof(RectTransform)
                && setter.Name == "set_sizeDelta" && list[i - 1].opcode == OpCodes.Newobj
                && list[i - 1].operand is ConstructorInfo ctor && ctor.DeclaringType == typeof(Vector2)
                && list[i - 2].opcode == OpCodes.Ldfld && list[i - 2].operand is FieldInfo height
                && height.DeclaringType?.FullName == "JipperResourcePack.KeyViewerContents.RawRain"
                && height.Name == "FinalSizeY")
            {
                list[i].opcode = OpCodes.Call;
                list[i].operand = setRainSize;
                continue;
            }
            if (list[i].opcode != OpCodes.Call
                || !(list[i].operand is MethodInfo callee))
                continue;
            if (callee.Name == "get_CurrentTicks")
            {
                list[i].opcode = OpCodes.Call;
                list[i].operand = bridge;
                patched++;
            }
            else if (callee.Name == "ToStopwatchTicks"
                && callee.GetParameters().Length == 1
                && callee.GetParameters()[0].ParameterType == typeof(long))
            {
                // ToStopwatchTicks(long) 的调用点也换成虚拟时钟。
                // 显式参数之外，实例调用还会压入 this。替换桥必须同时消费
                // 接收者和事件时间戳，避免 JIT 编译时 InvalidProgramException。
                list[i].opcode = OpCodes.Call;
                list[i].operand = callee.IsStatic ? bridgeLong : bridgeInstanceLong;
                patched++;
            }
        }
        if (patched == 0)
        {
            Debug.LogWarning("[SpectreReplay] JRP 雨滴时钟：目标方法里没找到 "
                + "get_CurrentTicks/ToStopwatchTicks 调用（JRP 更新后雨滴可能继续跟随墙钟）");
        }
        return list;
    }
}
