<#
  Offline regression checks for developer tooling fixes.
  The checkout is read-only. File operations use a private fake project and game
  directory. This script is intentionally runnable on Windows PowerShell 5.1.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$fail = 0

function Check([bool]$condition, [string]$message) {
    if ($condition) { Write-Host ("  ✓ " + $message) }
    else { Write-Host ("  ✗ " + $message) -ForegroundColor Red; $script:fail++ }
}

function Get-ToolingAst([string]$Source) {
    $tokens = $null
    $parseErrors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseInput($Source, [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors.Count -gt 0) { throw ($parseErrors | Out-String) }
    return $ast
}

function Get-ToolingIf([string]$Source, [string]$Condition) {
    $ast = Get-ToolingAst $Source
    $matches = @($ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.IfStatementAst] -and
            $node.Clauses[0].Item1.Extent.Text -eq $Condition
    }, $true))
    if ($matches.Count -ne 1) { throw ('Expected one production if for ' + $Condition + ', found ' + $matches.Count) }
    return [scriptblock]::Create($matches[0].Extent.Text)
}

function Test-DeployProviderPaths([string]$Source) {
    # Execute only production target resolution. File copies, builds and process checks
    # are outside this AST node. The mods-directory probe is an inert boundary.
    $resolve = Get-ToolingIf $Source '$Loader -eq ''MelonLoader'''
    $nativeDirectory = [Environment]::CurrentDirectory
    $savedModsRoot = $env:SRM_MODS_ROOT
    Push-Location -LiteralPath $PSScriptRoot
    try {
        # Set-Location does not update the process CWD. Force the distinction even when
        # a caller launched PowerShell from tools, so GetFullPath reproduces the bug.
        [Environment]::CurrentDirectory = $root
        $cases = @(
            @{ Id = 'TOOL-DEPLOY-REL-UMM'; Loader = 'UMM'; Explicit = '.\Mods folder\[draft]'; Environment = $null; Relative = 'Mods folder\[draft]' },
            @{ Id = 'TOOL-DEPLOY-REL-MELON'; Loader = 'MelonLoader'; Explicit = '.\Mods folder\[draft]'; Environment = $null; Relative = 'Mods folder\[draft]' },
            @{ Id = 'TOOL-DEPLOY-REL-ENV'; Loader = 'MelonLoader'; Explicit = ''; Environment = '.\Environment Mods\[draft]'; Relative = 'Environment Mods\[draft]' }
        )
        foreach ($case in $cases) {
            $env:SRM_MODS_ROOT = $case.Environment
            try {
                $actual = & {
                    param($Resolution, $Case)
                    function Test-SrmLooksLikeModsRoot { param([string]$Path) return $false }
                    function Get-SrmModsRoot { throw 'Explicit deployment unexpectedly used automatic root selection' }
                    $Loader = $Case.Loader
                    $ModsRoot = $Case.Explicit
                    $gameRoot = $root
                    . $Resolution
                    return $resolved.Root
                } $resolve $case
                $expected = Join-Path $PSScriptRoot $case.Relative
                [pscustomobject]@{
                    Id = $case.Id
                    Passed = [string]::Equals($actual, $expected, [StringComparison]::OrdinalIgnoreCase)
                    Detail = ('relative root follows Set-Location, actual=' + $actual + ', expected=' + $expected)
                }
            } catch {
                [pscustomobject]@{ Id = $case.Id; Passed = $false; Detail = $_.Exception.Message }
            }
        }
    } finally {
        Pop-Location
        [Environment]::CurrentDirectory = $nativeDirectory
        $env:SRM_MODS_ROOT = $savedModsRoot
    }
}

function Test-MutationReceipts([string]$Source) {
    $ast = Get-ToolingAst $Source
    $completion = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Test-MutationRunCompletion'
    }, $true)
    if ($null -eq $completion) { throw 'Missing Test-MutationRunCompletion' }
    . ([scriptblock]::Create($completion.Extent.Text))

    # Both formats have a valid assertion ID, process exit and final receipt. Only
    # a completed behavior check can prove a mutant, even alongside other failures.
    $red = '  ✗ RIR02 真实回放输入修复回归'
    $oldError = '  ✗ RIR13 真实回放输入修复无法执行 Index was out of range.'
    $newError = '  ✗ RIR13 fixture failed: Index was out of range.'
    $valid = Test-MutationRunCompletion -Lines @($red, 'SRM_CHECK_COMPLETE exit=1') -RunExit 1 -ToolingRegression $false
    $legacy = Test-MutationRunCompletion -Lines @($oldError, 'SRM_CHECK_COMPLETE exit=1') -RunExit 1 -ToolingRegression $false
    $mixed = Test-MutationRunCompletion -Lines @($red, $newError, 'SRM_CHECK_COMPLETE exit=2') -RunExit 2 -ToolingRegression $false
    Check ($valid -and -not $legacy -and -not $mixed) 'TOOL-MUT-RECEIPT reject replay input fixture exceptions with valid receipts'
}

function Test-LiteralToolPaths {
    # Keep both working directories inside the fixture, including when testing the
    # old GetFullPath mutant. The child deploy script sees only fake binaries.
    function Get-Process { [CmdletBinding()] param([string]$Name) }
    $savedGame = $env:ADOFAI_GAME
    $savedMods = $env:SRM_MODS_ROOT
    $nativeDirectory = [Environment]::CurrentDirectory
    $tempRoot = [IO.Path]::GetTempPath()
    $sandbox = New-Item -ItemType Directory -Path (Join-Path $tempRoot ([IO.Path]::GetRandomFileName()))
    Push-Location -LiteralPath $sandbox.FullName
    try {
        [Environment]::CurrentDirectory = $sandbox.FullName
        $env:SRM_MODS_ROOT = $null
        $env:ADOFAI_GAME = Join-Path $sandbox.FullName 'game'
        $checkout = Join-Path $sandbox.FullName '[src]'
        $tools = Join-Path $checkout 'tools'
        [IO.Directory]::CreateDirectory($tools) | Out-Null
        foreach ($file in @('deploy.ps1', '_gameroot.ps1', 'mutate-regression.ps1', 'mutate.ps1')) {
            [IO.File]::Copy((Join-Path $PSScriptRoot $file), (Join-Path $tools $file))
        }

        $ErrorActionPreference = 'Continue'
        $probe = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $tools 'mutate-regression.ps1') -Filter '__TOOLING_NO_MATCH__' 2>&1
        $probeExit = $LASTEXITCODE
        $ErrorActionPreference = 'Stop'
        Check ($probeExit -ne 0 -and ($probe | Out-String).Contains('没有匹配到任何变异')) 'TOOL-EMPTYFILTER reject empty filters in a bracketed checkout'

        [IO.Directory]::CreateDirectory((Join-Path $env:ADOFAI_GAME 'MelonLoader')) | Out-Null
        foreach ($item in @('SpectreReplay\bin\Release\SpectreReplay.dll', 'SpectreReplay\bin\Release\SpectreReplay.pdb',
                'SpectreReplay\info.json', 'SpectreReplay.Loader.UMM\bin\Release\SpectreReplay.Loader.UMM.dll',
                'SpectreReplay.Loader.Melon\bin\Release\SpectreReplay.Loader.Melon.dll', 'tools\ffmpeg.exe')) {
            $path = Join-Path $checkout $item
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
            [IO.File]::WriteAllText($path, [IO.Path]::GetFileName($path))
        }
        foreach ($loader in @('UMM', 'MelonLoader')) {
            $parent = Join-Path $env:ADOFAI_GAME $loader
            $target = Join-Path $parent '[draft]'
            $neighbor = Join-Path $parent 'd'
            $data = Join-Path $target 'SpectreReplay'
            $cache = 'SpectreReplay.dll.123.cache'
            $files = @('SpectreReplay.dll', 'SpectreReplay.pdb')
            if ($loader -eq 'UMM') {
                $assemblies = $data
                $neighbor = Join-Path $neighbor 'SpectreReplay'
                $files += @('SpectreReplay.Loader.UMM.dll', 'info.json')
            } else {
                $assemblies = $target
                $files += 'SpectreReplay.Loader.Melon.dll'
            }
            foreach ($directory in @($assemblies, $neighbor)) {
                [IO.Directory]::CreateDirectory($directory) | Out-Null
                [IO.File]::WriteAllText((Join-Path $directory $cache), 'sentinel')
            }
            [IO.Directory]::CreateDirectory((Join-Path $target 'Spectre')) | Out-Null
            [IO.File]::WriteAllText((Join-Path $target 'Spectre\info.json'), '{}')
            try {
                $output = & (Join-Path $tools 'deploy.ps1') -Loader $loader -ModsRoot $target
                $ok = -not [IO.File]::Exists((Join-Path $assemblies $cache)) -and
                    [IO.File]::ReadAllText((Join-Path $neighbor $cache)) -eq 'sentinel' -and
                    [IO.Directory]::GetFileSystemEntries($neighbor).Length -eq 1 -and
                    [IO.File]::ReadAllText((Join-Path $data 'ffmpeg.exe')) -eq 'ffmpeg.exe' -and
                    ($loader -eq 'UMM' -or $output -contains '  Replays/')
                foreach ($file in $files) {
                    $ok = $ok -and [IO.File]::ReadAllText((Join-Path $assemblies $file)) -eq $file
                }
                Check $ok ('TOOL-DEPLOY-LITERAL ' + $loader + ' copy, cache cleanup and listing stay inside [draft]')
            } catch {
                Check $false ('TOOL-DEPLOY-LITERAL ' + $loader + ' ' + $_.Exception.Message)
            }
        }
    } finally {
        Pop-Location
        [Environment]::CurrentDirectory = $nativeDirectory
        $env:ADOFAI_GAME = $savedGame
        $env:SRM_MODS_ROOT = $savedMods
        if ($sandbox.Parent.FullName -ne [IO.DirectoryInfo]::new($tempRoot).FullName.TrimEnd('\')) { throw 'Unexpected fixture directory' }
        Remove-Item -LiteralPath $sandbox.FullName -Recurse -Force
    }
}

function Test-ApiMutationRoutes([string]$Source) {
    # Run the real argument-selection chain with subprocess execution excluded.
    $route = Get-ToolingIf $Source '$Which -eq ''MUT-RK-VOLUME-PREFS'''
    $cases = @(
        @{ Id = 'MUT-API1'; Expected = '--no-build -c Release' },
        @{ Id = 'MUT-API2'; Expected = '--no-build -c Release' },
        @{ Id = 'MUT-API3'; Expected = '--no-build -c Release' },
        @{ Id = 'MUT-API-BLOCK-GENERATION'; Expected = '--no-build -c Release -- --replay-fixes' },
        @{ Id = 'MUT-AP01'; Expected = '--no-build -c Release -- --render-pipeline' },
        @{ Id = 'MUT-AP17'; Expected = '--no-build -c Release -- --render-pipeline' },
        @{ Id = 'MUT-AP01-extra'; Expected = '--no-build -c Release' }
    )
    $errors = @()
    foreach ($case in $cases) {
        $actual = & {
            param($Route, $Case)
            $Which = $Case.Id
            $RenderGroup = 'all'
            $runArgs = @('--no-build', '-c', 'Release')
            . $Route
            return ($runArgs -join ' ')
        } $route $case
        if ($actual -ne $case.Expected) { $errors += ($case.Id + ' actual=' + $actual + ', expected=' + $case.Expected) }
    }
    return [pscustomobject]@{
        Passed = $errors.Count -eq 0
        Detail = if ($errors.Count -eq 0) { 'API1/2/3 keep the full gate, AP numeric IDs use render-pipeline' } else { $errors -join ' | ' }
    }
}

$generator = [IO.File]::ReadAllText((Join-Path $root 'tools\i18n\gen-locdata.py'))
$mutate = [IO.File]::ReadAllText((Join-Path $root 'tools\mutate.ps1'))
$deploy = [IO.File]::ReadAllText((Join-Path $root 'tools\deploy.ps1'))
$cloud = [IO.File]::ReadAllText((Join-Path $root 'tools\SteamCloudProbe\Program.cs'))

$ok = $generator.Contains('os.path.dirname(__file__)') -and
      -not $generator.Contains('D:\Projects\SpectreReplay')
Check $ok 'TOOL-I18N-ROOT generator resolves its root from __file__'

$validator = [regex]::Match($mutate, '\$__labels = @\(\[regex\]::Matches\(\$__swBody,\s*"([^"]+)"\)')
$ok = $validator.Success -and $validator.Groups[1].Value -eq "'(MUT-[A-Za-z0-9-]+)'\s*\{"
Check $ok 'TOOL-DUPREGEX mutation duplicate check accepts hyphenated IDs'

Test-LiteralToolPaths
Test-MutationReceipts $mutate

$ok = $deploy.Contains('} elseif (-not [string]::IsNullOrWhiteSpace($ModsRoot)) {') -and
      $deploy.Contains('IsValid = (Test-SrmLooksLikeModsRoot -Path $explicitRoot)') -and
      $deploy.Contains("Source = '显式参数'")
Check $ok 'TOOL-DEPLOYROOT explicit UMM ModsRoot is kept instead of falling back'

foreach ($result in (Test-DeployProviderPaths $deploy)) {
    Check $result.Passed ($result.Id + ' ' + $result.Detail)
}
$routeResult = Test-ApiMutationRoutes $mutate
Check $routeResult.Passed ('TOOL-API-ROUTE ' + $routeResult.Detail)

$namesStart = $cloud.IndexOf('private static int NameEncodingTest()', [StringComparison]::Ordinal)
$namesEnd = if ($namesStart -ge 0) {
    $cloud.IndexOf('private static int CheckCloudState()', $namesStart, [StringComparison]::Ordinal)
} else { -1 }
$namesBody = if ($namesEnd -gt $namesStart) { $cloud.Substring($namesStart, $namesEnd - $namesStart) } else { '' }
$ok = $namesBody.Contains('int fail = 0;') -and
      $namesBody.Contains('if (!ok) fail++;') -and
      $namesBody.Contains('if (!ex) fail++;') -and
      $namesBody.Contains('return fail == 0 ? 0 : 1;')
Check $ok 'TOOL-STEAMNAMES Steam names probe propagates write and existence failures'

$toolExit = if ($fail -eq 0) { 0 } else { 1 }
if ($toolExit -eq 0) { Write-Host '全部工具回归检查通过' }
# Emit this only after every check; partial output must never prove a mutation.
Write-Host ('SRM_TOOLING_COMPLETE exit=' + $toolExit)
exit $toolExit
