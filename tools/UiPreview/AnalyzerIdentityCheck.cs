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
                    || m.Identifier.ValueText == "PathsEqual")
                .Select(m => m.WithAttributeLists(default).ToString()));
            string fixture = Fixture.Replace("__METHODS__", methods,
                StringComparison.Ordinal);
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
                .Split(Path.PathSeparator)
                .Where(p => !string.Equals(p, typeof(Driver).Assembly.Location,
                    StringComparison.OrdinalIgnoreCase))
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create(
                "AnalyzerIdentity_" + Guid.NewGuid().ToString("N"),
                new[] { CSharpSyntaxTree.ParseText(fixture) }, references,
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
                "AN01 官方同名关卡通过", "AN01 官方不同名关卡拒绝", "AN01 官方缺少身份字段拒绝",
                "AN01 自制路径大小写差异通过", "AN01 自制不同路径拒绝", "AN01 旧自制回放缺路径拒绝",
                "AN01 官方/自制类型不一致拒绝",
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
using System.IO;
using SpectreReplay.Features.Replay;
namespace SpectreReplay.Features.Replay {
    public sealed class ReplayData {
        public bool? IsOfficialLevel { get; set; }
        public string InternalLevelName { get; set; }
        public string LevelPath { get; set; }
    }
}
internal static class AnalyzerIdentityFixture {
    __METHODS__
    public static bool[] Run() {
        var official = new ReplayData { IsOfficialLevel = true, InternalLevelName = "AR-X",
            LevelPath = @"C:\Levels\Demo.adofai" };
        var custom = new ReplayData { IsOfficialLevel = false, LevelPath = @"C:\Levels\Demo.adofai" };
        var missing = new ReplayData { IsOfficialLevel = false };
        return new[] {
            LevelIdentityMatches(official, true, " ar-x ", null),
            !LevelIdentityMatches(official, true, "AR-9", null),
            !LevelIdentityMatches(new ReplayData { IsOfficialLevel = true }, true, "AR-X", null),
            LevelIdentityMatches(custom, false, null, @"c:\levels\demo.adofai"),
            !LevelIdentityMatches(custom, false, null, @"C:\Levels\Other.adofai"),
            !LevelIdentityMatches(missing, false, null, @"C:\Levels\Demo.adofai"),
            !LevelIdentityMatches(official, false, null, @"C:\Levels\Demo.adofai"),
        };
    }
}
""";
}
