using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using static SpectreReplay.Settings;

namespace SpectreReplay.Features.Replay;

// 根目录沿用旧版 Custom.wav。具名方案各自拥有一个目录，复制时保留原始 WAV 字节。
internal static class KeySoundProfiles
{
    private const string Parameters = "SpectreReplay.keys.json";
    private static string selectionPath;
    private static byte[] loadedParameters;
    internal static string DefaultRoot { get; private set; }
    internal static string Root { get; private set; }
    internal static string Name { get; private set; } = "";
    internal static string[] Names { get; private set; } = new[] { "" };
    internal static string ActiveDirectory => Folder(Root, Name);
    internal static bool Dirty;

    private static string Folder(string root, string name)
    {
        if (name == "") return root;
        if (string.IsNullOrWhiteSpace(name) || name.Length > 48 || name.Trim() != name
            || name.EndsWith(".", StringComparison.Ordinal) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.IndexOfAny(new[] { '/', '\\', ':', '<', '>' }) >= 0)
            throw new ArgumentException("Invalid keyboard profile name");
        return Path.Combine(root, "Profiles", name);
    }

    private static string[] ListNames(string root)
    {
        var names = new List<string> { "" };
        string parent = Path.Combine(root, "Profiles");
        if (Directory.Exists(parent))
        {
            foreach (string dir in Directory.EnumerateDirectories(parent))
                if (File.Exists(Path.Combine(dir, Parameters))) names.Add(Path.GetFileName(dir));
            names.Sort(StringComparer.OrdinalIgnoreCase);
        }
        return names.ToArray();
    }

    private static byte[] Capture() => Encoding.UTF8.GetBytes(new JObject {
        ["Version"] = 1, ["Mode"] = KeySoundMode, ["Style"] = KeySoundStyle,
        ["Volume"] = KeySoundVolume, ["OffsetMs"] = KeySoundOffsetMs, ["Strength"] = KeySoundStrength,
        ["Dynamics"] = KeySoundDynamics, ["RecoveryMs"] = KeySoundRecoveryMs,
        ["Release"] = KeySoundRelease, ["Interval"] = KeySoundInterval
    }.ToString());

    private static byte[] Read(string path)
    {
        if (new FileInfo(path).Length > 16384) throw new InvalidDataException("Keyboard profile too large");
        return File.ReadAllBytes(path);
    }

    private static JObject Parse(byte[] bytes)
    {
        using var reader = new JsonTextReader(new StringReader(Encoding.UTF8.GetString(bytes))) {
            DateParseHandling = DateParseHandling.None, MaxDepth = 4
        };
        var obj = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        if (reader.Read()) throw new InvalidDataException("Unexpected keyboard profile data");
        return obj;
    }

    private static JObject Validate(byte[] bytes)
    {
        var obj = Parse(bytes);
        void Require(string key, int min, int max)
        {
            if (obj[key]?.Type != JTokenType.Integer || (int)obj[key] < min || (int)obj[key] > max)
                throw new InvalidDataException("Invalid keyboard profile setting: " + key);
        }
        Require("Version", 1, 1);
        Require("Mode", 0, 2);
        Require("Style", 0, 6);
        Require("Volume", 0, 200);
        Require("OffsetMs", -500, 500);
        Require("Strength", 0, 100);
        Require("Dynamics", 0, 100);
        if (obj["RecoveryMs"] == null) obj["RecoveryMs"] = 240;
        Require("RecoveryMs", 10, 1000);
        Require("Release", 0, 100);
        Require("Interval", 35, 450);
        return obj;
    }

    internal static void Load(string mod)
    {
        DefaultRoot = Path.GetFullPath(Path.Combine(mod, "KeySounds"));
        // 选中的目录只保存在这台机器上，云端设置恢复不能改变 WAV 写入位置。
        selectionPath = Path.Combine(DefaultRoot, "Selection.json");
        Root = DefaultRoot;
        Name = "";
        Names = new[] { "" };
        loadedParameters = null;
        KeySoundBank.Custom = null;
        Dirty = false;
        if (!File.Exists(selectionPath))
        {
            Activate(DefaultRoot, "", remember: false);
            return;
        }
        try
        {
            var selection = Parse(Read(selectionPath));
            string root = (string)selection["Root"];
            Activate(root == "" ? DefaultRoot : root, (string)selection["Name"], remember: false);
        }
        catch
        {
            Activate(DefaultRoot, "", remember: false);
            throw;
        }
    }

    internal static void SaveChanges(bool restored = false)
    {
        if (restored) Dirty = loadedParameters != null;
        if (!Dirty) return;
        string path = Path.Combine(ActiveDirectory, Parameters);
        var bytes = Capture();
        if (loadedParameters != null && bytes.AsSpan().SequenceEqual(loadedParameters))
        {
            Dirty = false;
            return;
        }
        bool saved = loadedParameters == null ? AtomicFile.WriteNewAllBytes(path, bytes)
            : AtomicFile.TryReplaceUnchanged(path, loadedParameters, bytes);
        if (!saved) throw new IOException("Keyboard profile changed on disk");
        loadedParameters = bytes;
        Dirty = false;
    }

    private static void Activate(string root, string name, bool remember)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root) || (root != DefaultRoot && !Directory.Exists(root)))
            throw new DirectoryNotFoundException(root);
        string dir = Folder(root, name);
        string path = Path.Combine(dir, Parameters);
        byte[] bytes = name == "" && !File.Exists(path) ? null : Read(path);
        var values = bytes == null ? null : Validate(bytes);
        var bank = KeySoundBank.ReadCustom(dir);
        var names = ListNames(root);
        if (remember)
        {
            var selection = new JObject { ["Root"] = root == DefaultRoot ? "" : root, ["Name"] = name };
            AtomicFile.WriteAllText(selectionPath, selection.ToString());
        }
        // 先完成全部校验、解码和选择记录落盘，再一次性切换运行状态。
        if (values != null)
        {
            KeySoundMode = (int)values["Mode"];
            KeySoundStyle = (int)values["Style"];
            KeySoundVolume = (int)values["Volume"];
            KeySoundOffsetMs = (int)values["OffsetMs"];
            KeySoundStrength = (int)values["Strength"];
            KeySoundDynamics = (int)values["Dynamics"];
            KeySoundRecoveryMs = (int)values["RecoveryMs"];
            KeySoundRelease = (int)values["Release"];
            KeySoundInterval = (int)values["Interval"];
        }
        Root = root;
        Name = name;
        Names = names;
        loadedParameters = bytes;
        KeySoundBank.Custom = bank;
    }

    internal static void Select(string name) => Switch(Root, name, copy: false);

    internal static void Create(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Empty keyboard profile name");
        string dir = Folder(Root, name);
        if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length != 0)
            throw new IOException("Keyboard profile already exists");
        Switch(Root, name, copy: true);
    }

    internal static void ChangeRoot(string root)
    {
        if (!Path.IsPathRooted(root) || !Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        root = new DirectoryInfo(root).FullName;
        if (string.Equals(root, Root, StringComparison.OrdinalIgnoreCase)) return;
        bool empty = !File.Exists(Path.Combine(root, Parameters)) && !File.Exists(Path.Combine(root, KeySoundBank.FileName));
        Switch(root, "", copy: empty);
    }

    private static void Switch(string root, string name, bool copy)
    {
        if (KeySoundCapture.Active) throw new InvalidOperationException("Keyboard recording in progress");
        if (loadedParameters == null && !File.Exists(Path.Combine(ActiveDirectory, Parameters))) Dirty = true;
        SaveChanges();
        if (!copy)
        {
            Activate(root, name, remember: true);
            return;
        }

        string dir = Folder(root, name);
        string path = Path.Combine(dir, Parameters);
        var bytes = Capture();
        var bank = KeySoundBank.Custom;
        bool copied = false;
        if (!AtomicFile.WriteNewAllBytes(path, bytes)) throw new IOException("Keyboard profile already exists");
        try
        {
            bank?.CopyTo(dir);
            copied = bank != null;
            Activate(root, name, remember: true);
        }
        catch
        {
            try { if (copied) bank.DiscardCopy(dir); }
            finally { AtomicFile.DiscardIfUnchanged(path, bytes); }
            throw;
        }
    }
}
