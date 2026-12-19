using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace SpectreReplay.Features.Replay;

internal static class KeyboardSimulation
{
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private static volatile bool _dllMissing;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern int GetKeyboardState(byte[] pbKeyState);

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    internal static INPUT MakeInput(byte keyCode, bool press, bool isExtended = false)
    {
        uint flags = press ? 0u : KEYEVENTF_KEYUP;
        if (isExtended) flags |= KEYEVENTF_EXTENDEDKEY;
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = keyCode,
                    wScan = 0,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    /// <summary>
    /// 把当前键盘状态采样进 <paramref name="pbKeyState"/>
    /// （高位 = 按下，与 Win32 GetKeyboardState 同布局）。
    ///
    /// 先直接调 user32；API 缺失或返回失败时退回 Unity 的 <c>Input.GetKey</c>
    /// 逐键查询——那正是游戏自己 RDInputType_Keyboard 用的同一份数据源。
    /// </summary>
    internal static bool SampleKeyState(byte[] pbKeyState)
    {
        if (pbKeyState == null) return false;
        if (!_dllMissing)
        {
            try
            {
                if (GetKeyboardState(pbKeyState) != 0) return true;
            }
            catch (DllNotFoundException)
            {
                _dllMissing = true;
            }
            catch (EntryPointNotFoundException)
            {
                _dllMissing = true;
            }
        }
        Array.Clear(pbKeyState, 0, pbKeyState.Length);
        bool sampledUnityInput = false;
        foreach (KeyCode key in Enum.GetValues(typeof(KeyCode)))
        {
            // Unity 的字母/方向键/修饰键不在 VK 编码域；与 API/热键桥共用同源转换。
            ushort vk = KeyViewerBridge.ToNativeVk(key);
            if (vk == 0 || vk >= pbKeyState.Length) continue;
            try
            {
                if (Input.GetKey(key)) pbKeyState[vk] = 0x80;
                sampledUnityInput = true;
            }
            catch { /* 未支持的 Unity 键不影响其它键的采样。 */ }
        }
        return sampledUnityInput;
    }

    internal static void SendInputs(List<INPUT> inputs)
        => SendInputs(inputs.ToArray());

    internal static void SendInputs(INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        // 非 Windows 上 user32 不存在。**不要用平台判断提前返回**：
        // 那个判断一旦出错，SendInput 会整条静默失效，而这是玩家唯一在用的路径。
        // 只认真实异常，且 latch 起来避免每次按键都抛。
        if (_dllMissing) return;
        uint result;
        try
        {
            result = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        }
        catch (DllNotFoundException)
        {
            _dllMissing = true;
            return;
        }
        catch (EntryPointNotFoundException)
        {
            _dllMissing = true;
            return;
        }
        if (result != inputs.Length)
        {
            // 必须带出 Win32 错误码：P/Invoke 已声明 SetLastError = true，但只说
            // "部分失败"对排查毫无帮助。回放按键没打出去最常见的原因是 UIPI 权限
            // 隔离（游戏以管理员身份运行、注入方不是，反之亦然）——此时
            // GetLastError 返回 5 (ERROR_ACCESS_DENIED)，一眼可辨。
            //
            // 注意：UIPI 失败**不**关闭 SendInput。它可能只是这一批被拒；
            // 关掉它等于让"原本能用的"也失效，损失远大于收益。
            int err = Marshal.GetLastWin32Error();
            Debug.LogWarning($"[SpectreReplay] SendInput 部分失败：已处理 {result}/{inputs.Length} 个按键"
                + $"（Win32 错误码 {err}"
                + (err == 5 ? " = ERROR_ACCESS_DENIED：游戏与注入进程的权限级别不一致，"
                            + "请用相同权限（通常都提权或都不提权）运行游戏" : "")
                + "）");
        }
        // 回声不需要登记：回放期间 Patch_MirrorEchoSuppressor 把钩子事件
        // **整体**吞掉（Esc 除外），不靠认领——第一版按「发送记录认领」有
        // 先天竞态（回声在钩子线程送达时主线程可能还没走到登记），概率性漏。
    }
}
