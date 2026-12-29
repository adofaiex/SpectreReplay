// 执行提取的真实工具代码；原生 Steam 调用由托管桩替代，不连接 Steam。
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

internal static class SwarmToolRepairCheck
{
    internal static int Run(string projectRoot)
    {
        Console.WriteLine("  ── 工具修复行为检查 ──");
        string repo = Directory.GetParent(projectRoot).FullName;
        string temp = Path.Combine(Path.GetTempPath(), "SpectreReplay-tool-repair-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        int fail = 0;
        void Check(string id, Func<bool> action)
        {
            try
            {
                bool ok = action();
                Console.WriteLine("    " + (ok ? "✓ " : "✗ ") + id);
                if (!ok) fail++;
            }
            catch (Exception ex)
            {
                Console.WriteLine("    ✗ " + id + " fixture failed: " + ex.GetBaseException().Message);
                fail++;
            }
        }
        try
        {
            Check("TOOL-MUT-COMPLETION 变异执行器拒绝崩溃/缺失完成标记，兼容有效红绿及工具分支",
                () => CheckMutationCompletion(repo, temp));
            Check("TOOL-CLOUD-CLEANUP 清理聚合删除失败且所有已初始化路径关闭 Steam",
                () => CheckCleanup(repo));
            Check("TOOL-LOC-CORE 枚举比对采用 ADOFAI_LIBS 的真实程序集，无依赖时可见跳过",
                () => CheckEnumDependency(repo, temp));
        }
        finally
        {
            try { Directory.Delete(temp, true); }
            catch (IOException) { /* LoadFrom 的映像可能仍由运行时持有；只留在独占 Temp。 */ }
            catch (UnauthorizedAccessException) { }
        }
        return fail;
    }

    private static bool CheckMutationCompletion(string repo, string temp)
    {
        string script = Path.Combine(temp, "completion-fixture.ps1");
        File.WriteAllText(script, CompletionFixture, new UTF8Encoding(true));
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
            "-ScriptPath", Path.Combine(repo, "tools", "mutate.ps1") })
            process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000))
        {
            process.Kill(true);
            process.WaitForExit();
            throw new InvalidOperationException("PowerShell completion fixture timed out");
        }
        string text = output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult();
        if (process.ExitCode == 0 && text.Contains("TOOL_COMPLETION_FIXTURE_OK", StringComparison.Ordinal)) return true;
        if (process.ExitCode == 1 && text.Contains("TOOL_COMPLETION_FIXTURE_FAIL ", StringComparison.Ordinal)) return false;
        throw new InvalidOperationException("PowerShell completion fixture exit=" + process.ExitCode + ": " + text);
    }

    private static bool CheckCleanup(string repo)
    {
        var method = Method(Path.Combine(repo, "tools", "SteamCloudProbe", "Program.cs"), "CleanupAll");
        var fixture = Compile(CleanupFixture.Replace("__METHOD__", method.ToString(), StringComparison.Ordinal));
        var output = Console.Out;
        var encoding = Console.OutputEncoding;
        try
        {
            Console.SetOut(new StringWriter());
            return (bool)fixture.GetType("Fixture").GetMethod("Run").Invoke(null, null);
        }
        finally
        {
            Console.SetOut(output);
            Console.OutputEncoding = encoding;
        }
    }

    private static bool CheckEnumDependency(string repo, string temp)
    {
        string locPath = Path.Combine(repo, "tools", "UiPreview", "LocLanguageCheck.cs");
        var method = Method(locPath, "CheckStubEnumValues");
        // 只替换历史机器路径这个外部边界；被测的共享依赖发现和分支保持原样。
        var legacy = method.DescendantNodes().OfType<VariableDeclaratorSyntax>().Single(v => v.Identifier.Text == "legacy");
        method = method.ReplaceNode(legacy, legacy.WithInitializer(SyntaxFactory.EqualsValueClause(
            SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression,
                SyntaxFactory.Literal(Path.Combine(temp, "no-game-install", "UnityEngine.CoreModule.dll"))))));
        string source = "using System; using System.IO; using System.Collections.Generic; using System.Reflection; using System.Text.RegularExpressions;\n"
            + "namespace UiPreview { public static class Fixture { "
            + method + "\n" + Method(locPath, "StubEnumValues")
            + " private static string RepoRoot() => " + SymbolDisplay.FormatLiteral(repo, true) + ";"
            + " public static int Run() => CheckStubEnumValues(); } }";
        var fixture = Compile(source, File.ReadAllText(Path.Combine(repo, "tools", "UiPreview", "SrcUtil.cs")));
        string libs = Path.Combine(temp, "custom-managed");
        Directory.CreateDirectory(libs);
        var coreEnum = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(repo, "tools", "UiPreview", "LocStubs.cs")))
            .GetRoot().DescendantNodes().OfType<EnumDeclarationSyntax>().Single(e => e.Identifier.Text == "SystemLanguage");
        var changedValue = coreEnum.Members.Single(m => m.Identifier.Text == "ChineseSimplified");
        coreEnum = coreEnum.ReplaceNode(changedValue, changedValue.WithEqualsValue(SyntaxFactory.EqualsValueClause(
            SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(999)))));
        var fakeCore = Compilation("namespace UnityEngine { " + coreEnum + " }");
        using (var stream = File.Create(Path.Combine(libs, "UnityEngine.CoreModule.dll"))) Emit(fakeCore, stream);
        var run = fixture.GetType("UiPreview.Fixture").GetMethod("Run");
        string originalLibs = Environment.GetEnvironmentVariable("ADOFAI_LIBS");
        var output = Console.Out;
        try
        {
            using var log = new StringWriter();
            Console.SetOut(log);
            Environment.SetEnvironmentVariable("ADOFAI_LIBS", libs);
            int mismatchFailures = (int)run.Invoke(null, null);
            string mismatchLog = log.ToString();
            bool mismatch = mismatchFailures == 1
                && mismatchLog.Contains("ChineseSimplified", StringComparison.Ordinal)
                && !mismatchLog.Contains("跳过", StringComparison.Ordinal);
            string empty = Path.Combine(temp, "empty-managed");
            Directory.CreateDirectory(empty);
            Environment.SetEnvironmentVariable("ADOFAI_LIBS", empty);
            log.GetStringBuilder().Clear();
            bool visibleSkip = (int)run.Invoke(null, null) == 0
                && log.ToString().Contains("跳过", StringComparison.Ordinal);
            if (!mismatch || !visibleSkip)
            {
                output.WriteLine("      enum fixture mismatch failures=" + mismatchFailures + "; mismatch output=" + mismatchLog.Trim()
                    + "; missing dependency output=" + log.ToString().Trim());
            }
            return mismatch && visibleSkip;
        }
        finally
        {
            Environment.SetEnvironmentVariable("ADOFAI_LIBS", originalLibs);
            Console.SetOut(output);
        }
    }

    private static MethodDeclarationSyntax Method(string path, string name)
        => CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == name);

    private static CSharpCompilation Compilation(params string[] source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p));
        return CSharpCompilation.Create("ToolRepair_" + Guid.NewGuid().ToString("N"),
            source.Select(s => CSharpSyntaxTree.ParseText(s)), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static void Emit(CSharpCompilation compilation, Stream stream)
    {
        var result = compilation.Emit(stream);
        if (!result.Success) throw new InvalidOperationException(string.Join("; ",
            result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
    }

    private static Assembly Compile(params string[] source)
    {
        using var stream = new MemoryStream();
        Emit(Compilation(source), stream);
        return Assembly.Load(stream.ToArray());
    }

    private const string CompletionFixture = """
param([string]$ScriptPath)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)
$tokens = $null; $parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count -ne 0) { throw ('mutate.ps1 parse failed: ' + $parseErrors[0].Message) }
$function = $ast.Find({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Test-MutationRunCompletion'
}, $true)
if ($null -eq $function) { throw 'Missing real Test-MutationRunCompletion' }
. ([scriptblock]::Create($function.Extent.Text))
$cases = @(
    @{ Name='green'; Lines=@('    ✓ ok','SRM_CHECK_COMPLETE exit=0'); Exit=0; Tool=$false; Want=$true },
    @{ Name='red-one'; Lines=@('    ✗ fail','SRM_CHECK_COMPLETE exit=1'); Exit=1; Tool=$false; Want=$true },
    @{ Name='red-count'; Lines=@('    ✗ one','    ✗ two','SRM_CHECK_COMPLETE exit=2'); Exit=2; Tool=$false; Want=$true },
    @{ Name='red-shared-exit'; Lines=@('    ✗ one','    ✗ two','SRM_CHECK_COMPLETE exit=1'); Exit=1; Tool=$false; Want=$true },
    @{ Name='tool-green'; Lines=@('    ✓ ok','SRM_TOOLING_COMPLETE exit=0'); Exit=0; Tool=$true; Want=$true },
    @{ Name='tool-red'; Lines=@('    ✗ fail','SRM_TOOLING_COMPLETE exit=1'); Exit=1; Tool=$true; Want=$true },
    @{ Name='crash-after-green'; Lines=@('    ✓ ok','Unhandled exception. failure'); Exit=-532462766; Tool=$false; Want=$false },
    @{ Name='crash-after-red'; Lines=@('    ✗ fail','Unhandled exception. failure'); Exit=-532462766; Tool=$false; Want=$false },
    @{ Name='truncated-green'; Lines=@('    ✓ ok'); Exit=0; Tool=$false; Want=$false },
    @{ Name='truncated-red'; Lines=@('    ✗ fail'); Exit=1; Tool=$false; Want=$false },
    @{ Name='wrong-receipt'; Lines=@('    ✓ ok','SRM_CHECK_COMPLETE exit=0'); Exit=1; Tool=$false; Want=$false },
    @{ Name='red-zero-exit'; Lines=@('    ✗ fail','SRM_CHECK_COMPLETE exit=0'); Exit=0; Tool=$false; Want=$false },
    @{ Name='green-error-exit'; Lines=@('    ✓ ok','SRM_CHECK_COMPLETE exit=1'); Exit=1; Tool=$false; Want=$false },
    @{ Name='duplicate-receipt'; Lines=@('    ✓ ok','SRM_CHECK_COMPLETE exit=0','SRM_CHECK_COMPLETE exit=0'); Exit=0; Tool=$false; Want=$false },
    @{ Name='trailing-output'; Lines=@('    ✓ ok','SRM_CHECK_COMPLETE exit=0','Unhandled exception. late'); Exit=0; Tool=$false; Want=$false },
    @{ Name='wrong-tool-receipt'; Lines=@('    ✓ ok','SRM_CHECK_COMPLETE exit=0'); Exit=0; Tool=$true; Want=$false },
    @{ Name='compile-failure'; Lines=@('    ✗ fail','fixture.cs(1): error CS1002: ; expected','SRM_CHECK_COMPLETE exit=1'); Exit=1; Tool=$false; Want=$false },
    @{ Name='native-exit-with-receipt'; Lines=@('    ✗ fail','SRM_CHECK_COMPLETE exit=3221225477'); Exit=-1073741819; Tool=$false; Want=$false }
)
foreach ($case in $cases) {
    $actual = Test-MutationRunCompletion -Lines $case.Lines -RunExit $case.Exit -ToolingRegression $case.Tool
    if ($actual -ne $case.Want) { Write-Output ('TOOL_COMPLETION_FIXTURE_FAIL ' + $case.Name); exit 1 }
}
$writer = $ast.Find({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'WriteLinesTo'
}, $true)
if ($null -eq $writer) { throw 'Missing real WriteLinesTo' }
. ([scriptblock]::Create($writer.Extent.Text))
$utf8 = New-Object Text.UTF8Encoding($false)
foreach ($withBom in @($true, $false)) {
    $roundTrip = Join-Path $PSScriptRoot ('writer-' + $withBom + '.ps1')
    [IO.File]::WriteAllText($roundTrip, '# 中文 ✓', (New-Object Text.UTF8Encoding($withBom)))
    WriteLinesTo $roundTrip @('# 中文 ✓')
    $bytes = [IO.File]::ReadAllBytes($roundTrip)
    $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
    if ($hasBom -ne $withBom -or [IO.File]::ReadAllText($roundTrip) -ne "# 中文 ✓`n") {
        Write-Output ('TOOL_COMPLETION_FIXTURE_FAIL writer-bom-' + $withBom); exit 1
    }
}
Write-Output 'TOOL_COMPLETION_FIXTURE_OK'
""";

    private const string CleanupFixture = """
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class Fixture
{
    static int mode, attempts, shutdown;
    static readonly string[] names = { "SpectreReplayProbe/first", "unrelated/user-file", "SpectreReplayProbe/last" };
    static readonly List<IntPtr> strings = new();
    static bool SteamAPI_InitSafe() => mode != 4;
    static void SteamAPI_Shutdown() => shutdown++;
    static IntPtr SteamAPI_SteamRemoteStorage_v016() => mode == 2 ? IntPtr.Zero : new IntPtr(1);
    static int SteamAPI_ISteamRemoteStorage_GetFileCount(IntPtr rs) => names.Length;
    static IntPtr SteamAPI_ISteamRemoteStorage_GetFileNameAndSize(IntPtr rs, int index, out int size)
    { size = 0; var pointer = Marshal.StringToCoTaskMemUTF8(names[index]); strings.Add(pointer); return pointer; }
    static bool SteamAPI_ISteamRemoteStorage_FileDelete(IntPtr rs, string name)
    {
        if (!name.StartsWith("SpectreReplayProbe/", StringComparison.Ordinal)) throw new Exception("Deleted unrelated file");
        attempts++;
        if (mode == 3) throw new InvalidOperationException("delete failed");
        return mode != 0 || attempts != 1;
    }
    __METHOD__
    public static bool Run()
    {
        try
        {
            mode = 0; attempts = shutdown = 0;
            bool ok = CleanupAll() == 1 && attempts == 2 && shutdown == 1;
            mode = 1; attempts = shutdown = 0;
            ok &= CleanupAll() == 0 && attempts == 2 && shutdown == 1;
            mode = 2; attempts = shutdown = 0;
            ok &= CleanupAll() == 1 && attempts == 0 && shutdown == 1;
            mode = 3; attempts = shutdown = 0;
            bool threw = false;
            try { CleanupAll(); } catch (InvalidOperationException) { threw = true; }
            ok &= threw && attempts == 1 && shutdown == 1;
            mode = 4; attempts = shutdown = 0;
            ok &= CleanupAll() == 1 && attempts == 0 && shutdown == 0;
            return ok;
        }
        finally { foreach (var pointer in strings) Marshal.FreeCoTaskMem(pointer); }
    }
}
""";
}
