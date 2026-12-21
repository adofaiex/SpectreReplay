using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

internal static class AnalyzerIdentityCheck
{
    internal static int Run()
    {
        Console.WriteLine("  ── 回放分析关卡身份 ──");
        try
        {
            string source = SrcUtil.Source(Driver.ProjectDir,
                "Features/Replay/Runtime/ReplayAnalyzer.cs");
            var root = CSharpSyntaxTree.ParseText(source).GetRoot();
            var type = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Single(t => t.Identifier.ValueText == "ReplayAnalyzer");
            string methods = string.Join("\n", type.Members
                .OfType<MethodDeclarationSyntax>()
                .Where(m => m.Identifier.ValueText == "LevelIdentityMatches"
                    || m.Identifier.ValueText == "PathsEqual"
                    || m.Identifier.ValueText == "PathComparison"
                    || m.Identifier.ValueText == "HasMatchingContentHashes"
                    || m.Identifier.ValueText == "ComputeAngleHashS"
                    || m.Identifier.ValueText == "ComputeSpeedHashS"
                    || m.Identifier.ValueText == "ComputeTimeHashS"
                    || m.Identifier.ValueText == "ComputeStructureHashS")
                .Select(m => m.WithAttributeLists(default).ToString()));
            string fixture = Fixture.Replace("__METHODS__", methods,
                StringComparison.Ordinal);
            string stableHash = SrcUtil.Source(Driver.ProjectDir,
                "Features/Replay/Codec/StableHash.cs");
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
                .Split(Path.PathSeparator)
                .Where(p => !string.Equals(p, typeof(Driver).Assembly.Location,
                    StringComparison.OrdinalIgnoreCase))
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create(
                "AnalyzerIdentity_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(fixture), CSharpSyntaxTree.ParseText(stableHash) }, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var image = new MemoryStream();
            var emitted = compilation.Emit(image);
            if (!emitted.Success)
                throw new InvalidOperationException(string.Join("; ", emitted.Diagnostics
                    .Where(d => d.Severity == DiagnosticSeverity.Error).Take(12)));
            var fixtureType = Assembly.Load(image.ToArray()).GetType("AnalyzerIdentityFixture");
            var results = (bool[])fixtureType.GetMethod("Run").Invoke(null, null);
            string[] names =
            {
                "AN01 官方同名且内容哈希匹配通过", "AN01 官方不同名关卡拒绝",
                "AN01 官方旧回放缺少稳定哈希拒绝", "AN02 官方速度修改拒绝",
                "AN02 自制同路径且四项内容哈希匹配通过", "AN02 同路径角度修改拒绝",
                "AN02 同路径速度修改拒绝", "AN02 同路径时间修改拒绝",
                "AN02 同路径结构修改拒绝", "AN02 旧自制回放缺少稳定哈希拒绝",
                "AN03 Windows 路径大小写不敏感", "AN03 大小写敏感平台拒绝大小写不同路径",
                "AN03 不同路径拒绝", "AN01 官方/自制类型不一致拒绝",
            };
            int failures = 0;
            for (int i = 0; i < results.Length; i++)
            {
                bool ok = results[i];
                Console.WriteLine("    " + (ok ? "✓ " : "✗ ")
                    + (i < names.Length ? names[i] : "身份 helper fixture #" + i));
                if (!ok) failures++;
            }
            return failures;
        }
        catch (Exception ex)
        {
            Console.WriteLine("    ✗ 身份 helper fixture 无法执行："
                + (ex.InnerException ?? ex).Message);
            return 1;
        }
    }

    private const string Fixture = """
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SpectreReplay.Features.Replay;
using UnityEngine;
namespace UnityEngine {
    public enum RuntimePlatform { WindowsPlayer, WindowsEditor, LinuxPlayer, OSXPlayer }
    public static class Application { public static RuntimePlatform platform; }
}
public sealed class scrFloor {
    public float speed; public bool isCCW; public double entryTime;
    public int holdLength, tapsNeeded, numPlanets, freeroamRegion, freeroamEndEarlyBeats, countdownTicks;
    public bool freeroam;
}
namespace SpectreReplay.Features.Replay {
    public sealed class ReplayData {
        public bool? IsOfficialLevel { get; set; }
        public string InternalLevelName { get; set; }
        public string LevelPath { get; set; }
        public int? FloorHashS { get; set; }
        public int? SpeedHashS { get; set; }
        public int? TimeHashS { get; set; }
        public int? StructureHashS { get; set; }
    }
}
internal static class AnalyzerIdentityFixture {
    __METHODS__
    private static ReplayData Record(bool official, string name, string path,
        float[] angles, scrFloor[] floors) => new ReplayData {
            IsOfficialLevel = official, InternalLevelName = name, LevelPath = path,
            FloorHashS = official ? 0 : ComputeAngleHashS(angles),
            SpeedHashS = ComputeSpeedHashS(floors),
            TimeHashS = ComputeTimeHashS(floors),
            StructureHashS = ComputeStructureHashS(floors),
        };
    public static bool[] Run() {
        var floors = new[] {
            new scrFloor { speed = 1f, entryTime = 0.0, tapsNeeded = 1 },
            new scrFloor { speed = 1.5f, isCCW = true, entryTime = 0.75, tapsNeeded = 2 },
        };
        float[] angles = { 0f, 90f, 180f };
        var official = Record(true, "AR-X", "OfficialLevel AR-X", null, floors);
        var custom = Record(false, null, @"C:\Levels\Demo.adofai", angles, floors);
        var crossKindSamePath = new ReplayData { IsOfficialLevel = true,
            LevelPath = custom.LevelPath, FloorHashS = custom.FloorHashS,
            SpeedHashS = custom.SpeedHashS, TimeHashS = custom.TimeHashS,
            StructureHashS = custom.StructureHashS };
        var missing = new ReplayData { IsOfficialLevel = true, InternalLevelName = "AR-X" };
        var changedAngle = new[] { 0f, 91f, 180f };
        var changedSpeed = new[] {
            floors[0], new scrFloor { speed = 1.75f, isCCW = true, entryTime = 0.75, tapsNeeded = 2 },
        };
        var changedTime = new[] {
            floors[0], new scrFloor { speed = 1.5f, isCCW = true, entryTime = 0.85, tapsNeeded = 2 },
        };
        var changedStructure = new[] {
            floors[0], new scrFloor { speed = 1.5f, isCCW = true, entryTime = 0.75, tapsNeeded = 3 },
        };
        Application.platform = RuntimePlatform.WindowsPlayer;
        bool windowsCaseMatch = LevelIdentityMatches(custom, false, null,
            @"c:\levels\demo.adofai", true, angles, floors);
        Application.platform = RuntimePlatform.LinuxPlayer;
        return new[] {
            LevelIdentityMatches(official, true, " ar-x ", "OfficialLevel AR-X", true, null, floors),
            !LevelIdentityMatches(official, true, "AR-9", "OfficialLevel AR-X", true, null, floors),
            !LevelIdentityMatches(missing, true, "AR-X", "OfficialLevel AR-X", true, null, floors),
            !LevelIdentityMatches(official, true, "AR-X", "OfficialLevel AR-X", true, null, changedSpeed),
            LevelIdentityMatches(custom, false, null, @"C:\Levels\Demo.adofai", true, angles, floors),
            !LevelIdentityMatches(custom, false, null, @"C:\Levels\Demo.adofai", true, changedAngle, floors),
            !LevelIdentityMatches(custom, false, null, @"C:\Levels\Demo.adofai", true, angles, changedSpeed),
            !LevelIdentityMatches(custom, false, null, @"C:\Levels\Demo.adofai", true, angles, changedTime),
            !LevelIdentityMatches(custom, false, null, @"C:\Levels\Demo.adofai", true, angles, changedStructure),
            !LevelIdentityMatches(new ReplayData { IsOfficialLevel = false, LevelPath = @"C:\Levels\Demo.adofai" },
                false, null, @"C:\Levels\Demo.adofai", false, null, floors),
            windowsCaseMatch,
            !LevelIdentityMatches(custom, false, null, @"c:\levels\demo.adofai", true, angles, floors),
            !LevelIdentityMatches(custom, false, null, @"C:\Levels\Other.adofai", true, angles, floors),
            !LevelIdentityMatches(crossKindSamePath, false, null, @"C:\Levels\Demo.adofai", true, angles, floors),
        };
    }
}
""";
}
