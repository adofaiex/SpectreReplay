using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using UnityFileDialog;

namespace SpectreReplay.Ui;

internal static class FolderPicker
{
    internal static string PickFolder(string start, string title)
    {
        // 3.4.2 的 Windows 版 ufb 即使收到目录模式也会弹出文件选择框。
        string initial = ExistingDirectory(start);
        string selected = Environment.OSVersion.Platform == PlatformID.Win32NT
            ? WindowsDialog.Pick(initial, title)
            : FileBrowser.PickFolder(initial, null, null, title);
        if (string.IsNullOrWhiteSpace(selected)) return null;
        if (!Directory.Exists(selected))
            throw new DirectoryNotFoundException();
        return selected;
    }

    // 旧配置可能存着误选的文件，渲染输出目录也可能尚未创建。
    private static string ExistingDirectory(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return null;
            for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
                if (dir.Exists) return dir.FullName;
        }
        catch (ArgumentException) { }
        catch (NotSupportedException) { }
        catch (IOException) { }
        return null;
    }

    private static class WindowsDialog
    {
        private const uint PickFolders = 0x20;
        private const uint ForceFileSystem = 0x40;
        private const uint NoChangeDir = 0x8;
        private const uint PathMustExist = 0x800;
        private const uint FileSystemPath = 0x80058000;
        private const int Canceled = unchecked((int)0x800704C7);
        private const int ChangedMode = unchecked((int)0x80010106);
        private static readonly Guid FileOpenDialog = new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
        private static readonly Guid OpenDialogInterface = new Guid("D57C7288-D4AD-4768-BE02-9D969532D960");
        private static readonly Guid ShellItemInterface = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");

        internal static string Pick(string start, string title)
        {
            int hr = CoInitializeEx(IntPtr.Zero, 2); // COINIT_APARTMENTTHREADED
            if (hr != ChangedMode)
            {
                Marshal.ThrowExceptionForHR(hr);
                try { return Show(GetActiveWindow(), start, title); }
                finally { CoUninitialize(); }
            }

            // 有的宿主已经把主线程初始化成 MTA。只把原生对话框交给 STA，
            // 等待中的 Unity 窗口无法处理跨线程的模态消息，故在该线程上独立显示。
            string selected = null;
            Exception error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    Marshal.ThrowExceptionForHR(CoInitializeEx(IntPtr.Zero, 2));
                    try { selected = Show(IntPtr.Zero, start, title); }
                    finally { CoUninitialize(); }
                }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error != null) throw new InvalidOperationException(error.Message, error);
            return selected;
        }

        private static string Show(IntPtr owner, string start, string title)
        {
            Marshal.ThrowExceptionForHR(CoCreateInstance(in FileOpenDialog, IntPtr.Zero, 1,
                in OpenDialogInterface, out IntPtr dialog));
            try
            {
                Marshal.ThrowExceptionForHR(Method<GetOptions>(dialog, 10)(dialog, out uint options));
                Marshal.ThrowExceptionForHR(Method<SetOptions>(dialog, 9)(dialog,
                    options | PickFolders | ForceFileSystem | NoChangeDir | PathMustExist));
                if (!string.IsNullOrEmpty(title))
                    Marshal.ThrowExceptionForHR(Method<SetTitle>(dialog, 17)(dialog, title));
                if (start != null && SHCreateItemFromParsingName(start, IntPtr.Zero,
                        in ShellItemInterface, out IntPtr initial) >= 0)
                {
                    try { Marshal.ThrowExceptionForHR(Method<SetFolder>(dialog, 12)(dialog, initial)); }
                    finally { Release(initial); }
                }

                int hr = Method<ShowDialog>(dialog, 3)(dialog, owner);
                if (hr == Canceled) return null;
                Marshal.ThrowExceptionForHR(hr);
                Marshal.ThrowExceptionForHR(Method<GetResult>(dialog, 20)(dialog, out IntPtr item));
                try
                {
                    Marshal.ThrowExceptionForHR(Method<GetDisplayName>(item, 5)(item, FileSystemPath, out IntPtr path));
                    try { return Marshal.PtrToStringUni(path); }
                    finally { Marshal.FreeCoTaskMem(path); }
                }
                finally { Release(item); }
            }
            finally { Release(dialog); }
        }

        // Unity Mono 的 COM 包装支持因版本而异。按 Windows SDK 的 IFileDialog 和
        // IShellItem 方法顺序调用，槽位包括 IUnknown 的三个方法。
        private static T Method<T>(IntPtr instance, int slot) where T : Delegate
        {
            IntPtr table = Marshal.ReadIntPtr(instance);
            return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(table, slot * IntPtr.Size));
        }

        private static void Release(IntPtr instance) => Method<ReleaseReference>(instance, 2)(instance);
        private delegate uint ReleaseReference(IntPtr instance);
        private delegate int ShowDialog(IntPtr dialog, IntPtr owner);
        private delegate int SetOptions(IntPtr dialog, uint options);
        private delegate int GetOptions(IntPtr dialog, out uint options);
        private delegate int SetFolder(IntPtr dialog, IntPtr folder);
        private delegate int SetTitle(IntPtr dialog, [MarshalAs(UnmanagedType.LPWStr)] string title);
        private delegate int GetResult(IntPtr dialog, out IntPtr item);
        private delegate int GetDisplayName(IntPtr item, uint format, out IntPtr path);

        [DllImport("user32.dll")]
        private static extern IntPtr GetActiveWindow();
        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr reserved, uint flags);
        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();
        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IntPtr instance);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr context, in Guid iid, out IntPtr item);
    }
}
