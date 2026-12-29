<#
  Offline regression checks for developer tooling fixes.
  This script only reads source files; it never deploys, starts Steam, or edits the
  checkout. It is intentionally runnable on Windows PowerShell 5.1.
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

$previousErrorAction = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
$probe = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'tools\mutate-regression.ps1') -Filter '__TOOLING_NO_MATCH__' 2>&1
$probeExit = $LASTEXITCODE
$ErrorActionPreference = $previousErrorAction
$probeText = ($probe | Out-String)
$ok = $probeExit -ne 0 -and $probeText.Contains('没有匹配到任何变异')
Check $ok 'TOOL-EMPTYFILTER mutation regression rejects an empty filter result'

$ok = $deploy.Contains('} elseif (-not [string]::IsNullOrWhiteSpace($ModsRoot)) {') -and
      $deploy.Contains('IsValid = (Test-SrmLooksLikeModsRoot -Path $explicitRoot)') -and
      $deploy.Contains("Source = '显式参数'")
Check $ok 'TOOL-DEPLOYROOT explicit UMM ModsRoot is kept instead of falling back'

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
