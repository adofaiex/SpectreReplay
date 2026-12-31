# 部署 SpectreReplay 到**加载器真正扫描的**模组目录。
# 与 Spectre 的部署完全独立——两个模组可以各自单独部署、单独回滚。
#
# 目录不硬编码成 `<game>\Mods\SpectreReplay`，交给 tools\_gameroot.ps1 解析：
# 显式参数 → SRM_MODS_ROOT → Mods → UMMMods，判据是「该目录下真有模组」。
# 2026-11-23 实测：加载器扫描的是 `<game>\Mods`（见 tools\_gameroot.ps1 开头），
# UMMMods 不被加载，只作为解析回退。
# UMM 的 DLL 与数据放在该根目录的 SpectreReplay 子目录；MelonLoader DLL 放在扫描根目录，
# 其配置、回放、预设和 ffmpeg 放在同一根目录下的 SpectreReplay 数据目录。
param(
    [ValidateSet('UMM', 'MelonLoader')]
    [string]$Loader = 'UMM',
    [ValidateSet('Release', 'Debug')]
    [string]$Config = 'Release',
    # 手动指定模组父目录（不给就走 Mods → UMMMods 自动解析）
    [string]$ModsRoot
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$projDir = Join-Path $projectRoot 'SpectreReplay'
$loaderProjectDir = Join-Path $projectRoot $(if ($Loader -eq 'UMM') { 'SpectreReplay.Loader.UMM' } else { 'SpectreReplay.Loader.Melon' })
$binDir = Join-Path $projDir "bin\$Config"
$loaderBinDir = Join-Path $loaderProjectDir "bin\$Config"

. (Join-Path $PSScriptRoot '_gameroot.ps1')
$gameRoot = Get-SrmGameRoot
if ($Loader -eq 'MelonLoader') {
    $modsRootSource = 'Mods'
    if (-not [string]::IsNullOrWhiteSpace($ModsRoot)) {
        $modsRoot = $ModsRoot
        $modsRootSource = '显式参数'
    } elseif (-not [string]::IsNullOrWhiteSpace($env:SRM_MODS_ROOT)) {
        $modsRoot = $env:SRM_MODS_ROOT
        $modsRootSource = 'SRM_MODS_ROOT'
    } else {
        $modsRoot = Join-Path $gameRoot 'Mods'
    }
    $resolved = [pscustomobject]@{
        Root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($modsRoot)
        IsValid = (Test-Path -LiteralPath (Join-Path $gameRoot 'MelonLoader') -PathType Container)
        Source = $modsRootSource
    }
} elseif (-not [string]::IsNullOrWhiteSpace($ModsRoot)) {
    # An explicit UMM root is an operator choice. Do not silently redirect it
    # to the default game\Mods just because it is empty before this deployment.
    $explicitRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ModsRoot)
    $resolved = [pscustomobject]@{
        Root = $explicitRoot
        IsValid = (Test-SrmLooksLikeModsRoot -Path $explicitRoot)
        Source = '显式参数'
    }
} else {
    $resolved = Get-SrmModsRoot
}
$modDir = Join-Path $resolved.Root 'SpectreReplay'
$assemblyDir = if ($Loader -eq 'UMM') { $modDir } else { $resolved.Root }
$otherAdapterPaths = if ($Loader -eq 'UMM') {
    @(
        (Join-Path $resolved.Root 'SpectreReplay.Loader.Melon.dll'),
        (Join-Path $resolved.Root 'SpectreReplay-melon\SpectreReplay.Loader.Melon.dll'),
        (Join-Path $gameRoot 'Mods\SpectreReplay.Loader.Melon.dll'),
        (Join-Path $gameRoot 'Mods\SpectreReplay-melon\SpectreReplay.Loader.Melon.dll')
    )
} else {
    @(
        (Join-Path $resolved.Root 'SpectreReplay\SpectreReplay.Loader.UMM.dll'),
        (Join-Path $gameRoot 'Mods\SpectreReplay\SpectreReplay.Loader.UMM.dll'),
        (Join-Path $gameRoot 'UMMMods\SpectreReplay\SpectreReplay.Loader.UMM.dll')
    )
}
$otherAdapters = @($otherAdapterPaths | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Sort-Object -Unique)
if ($otherAdapters.Count -gt 0) {
    Write-Warning ("Other loader adapter(s) are still installed: {0}. Disable or remove those entry DLLs before starting the game; this script leaves them untouched." -f ($otherAdapters -join ', '))
}

# 部署完要能说清「写到哪、加载器认不认这个目录」。
# 上一轮的症状正是"部署成功但游戏跑旧代码"，沉默比报错更难查。
if (-not $resolved.IsValid) {
    Write-Warning ("目标目录 {0} 里没有已识别的模组，{1} 可能不扫描它。" -f $resolved.Root, $Loader)
    Write-Warning '（若你的加载器用的是别的目录，用 -ModsRoot 指定）'
    if ($Loader -eq 'UMM') { Format-SrmModsDiagnosis -ModsRoot $ModsRoot | ForEach-Object { Write-Warning $_ } }
}

$dll = Join-Path $binDir 'SpectreReplay.dll'
if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw "build output missing: $dll" }
$loaderDllName = if ($Loader -eq 'UMM') { 'SpectreReplay.Loader.UMM.dll' } else { 'SpectreReplay.Loader.Melon.dll' }
$loaderDll = Join-Path $loaderBinDir $loaderDllName
if (-not (Test-Path -LiteralPath $loaderDll -PathType Leaf)) { throw "loader build output missing: $loaderDll" }

# 游戏在跑时覆盖 dll 会失败（文件被锁），先探一下再动手
$running = Get-Process -Name 'A Dance of Fire and Ice' -ErrorAction SilentlyContinue
if ($running) { throw 'game is running, close it before deploying' }

New-Item -ItemType Directory -Path $modDir, $assemblyDir -Force | Out-Null

# 顺手清掉模组目录里的 <name>.dll.<pid>.cache*。
#
# **旧注释在这里写错了，2026-10-25 实测更正。** 它原来说「UMM 启动时把加载过的
# dll 缓存成 .cache，下次优先用那份缓存；不删就一直跑几轮之前的旧代码」——
# 这个结论站不住，三条证据：
#   ① UnityModManager.dll 里没有任何 ".cache" 字符串（只有反射用的 mCache /
#      fieldInfoCache），UTF-16 格式串里也找不到拼这个文件名的痕迹；
#   ② 实测 9 个模组的 .cache 与对应 dll **逐字节相同**（SHA256 一致）、
#      LastWriteTime 也相同——它是 dll 的完整副本，不是"更早的版本"；
#   ③ Spectre.dll 与 Spectre.dll.<pid>.cache 的 PE 时间戳相同。
# 所以即便真有谁去读 .cache，读到的也是同一份字节，行为不会有差别。
# 生成者至今没定位到（version.dll / 0Harmony / UMM 里都没有对应逻辑，
# 可能来自带 bootstrap 的第三方 loader），但那是另一个问题。
#
# 那为什么还留着这段删除？因为这些文件是纯冗余副本——删掉只会省空间，
# 不会改变任何加载行为。**别再把它当成"修了没效果"的解释**：那个现象的真因
# 通常更朴素（dll 没覆盖成功 / 游戏没重启 / 部署到了加载器不扫描的目录，
# 判定方法见 tools\_gameroot.ps1 开头。
# 只允许缓存文件名使用通配符，部署目录和枚举出来的完整路径都可能带方括号。
Get-ChildItem -LiteralPath $assemblyDir -File -Filter "$([System.IO.Path]::GetFileName($dll)).*.cache*" -ErrorAction SilentlyContinue |
    ForEach-Object {
        Remove-Item -LiteralPath $_.FullName -Force
        Write-Output "removed redundant cache copy: $($_.Name)"
    }

Copy-Item -LiteralPath $dll -Destination (Join-Path $assemblyDir 'SpectreReplay.dll') -Force
$pdb = Join-Path $binDir 'SpectreReplay.pdb'
if (Test-Path -LiteralPath $pdb -PathType Leaf) {
    Copy-Item -LiteralPath $pdb -Destination (Join-Path $assemblyDir 'SpectreReplay.pdb') -Force
}
Copy-Item -LiteralPath $loaderDll -Destination (Join-Path $assemblyDir $loaderDllName) -Force
if ($Loader -eq 'UMM') {
    Copy-Item -LiteralPath (Join-Path $projDir 'info.json') -Destination (Join-Path $assemblyDir 'info.json') -Force
}

# ffmpeg 是外部程序，没有它视频渲染会在启动编码器时直接失败。
# 放置（有来源才复制，覆盖模组目录里的旧文件）：优先工程 tools/ 下的那份；没有就从 Spectre 模组
# **复制**一份（只读 Spectre，不改它），免得两个模组引用不同版本导致输出参数对不上。
# Spectre 不一定和 SpectreReplay 在同一个父目录（本机在 UMMMods，Mods 里没有它），所以用
# Get-SrmSpectreFfmpeg 按全部候选父目录去找，不再只看 $resolved.Root。
#
# 判定看的是**游戏会不会找到它**，而不是「这次有没有复制」：Get-SrmFfmpeg 与
# VideoEncoder.LocateEncoder 同口径（模组目录 → 游戏根目录 → PATH）。原先只检查来源、
# 不看目的地，模组目录里早就有的 ffmpeg.exe 也会被报成 not found（2026-11-23 实测）。
$ownFfmpeg = Join-Path $projectRoot 'tools\ffmpeg.exe'
if (Test-Path -LiteralPath $ownFfmpeg -PathType Leaf) {
    Copy-Item -LiteralPath $ownFfmpeg -Destination (Join-Path $modDir 'ffmpeg.exe') -Force
    Write-Output 'ffmpeg: copied from project tools/'
} else {
    $spectreFfmpeg = Get-SrmSpectreFfmpeg -ModsRoot $ModsRoot
    if ($spectreFfmpeg) {
        Copy-Item -LiteralPath $spectreFfmpeg -Destination (Join-Path $modDir 'ffmpeg.exe') -Force
        Write-Output "ffmpeg: copied from Spectre (read-only): $spectreFfmpeg"
    }
}

$ffmpegPath = Get-SrmFfmpeg -ModsRoot $ModsRoot
if ($ffmpegPath) {
    Write-Output "ffmpeg: found at $ffmpegPath (game lookup: mod folder -> game root -> PATH)"
} else {
    Write-Warning 'ffmpeg.exe not found in mod folder, game root or PATH: recording works, video render will fail.'
}

foreach ($d in 'Replays', 'Videos') {
    New-Item -ItemType Directory -Path (Join-Path $modDir $d) -Force | Out-Null
}

Write-Output "deployed ($Loader) assemblies: $assemblyDir"
Write-Output "data directory: $modDir"
foreach ($name in @('SpectreReplay.dll', $loaderDllName, 'SpectreReplay.pdb', 'info.json')) {
    $path = Join-Path $assemblyDir $name
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        $file = Get-Item -LiteralPath $path
        Write-Output ("  {0}  ({1} bytes)" -f $file.Name, $file.Length)
    }
}
if ($modDir -ne $assemblyDir) {
    Write-Output 'data contents:'
    Get-ChildItem -LiteralPath $modDir | ForEach-Object {
        if ($_.PSIsContainer) { Write-Output ("  {0}/" -f $_.Name) }
        else { Write-Output ("  {0}  ({1} bytes)" -f $_.Name, $_.Length) }
    }
}
