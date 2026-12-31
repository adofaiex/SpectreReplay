# 变异验证（移植 Spectre 后重写）：把修复退回旧样子，看闸门会不会变红。
#
# 移植后离屏闸门只保留三层：LocCheck（文案完整性）/ HardTextCheck（硬编码中文）/
# ReplayCheck（回放格式往返，真实编解码源码）。以下变异分别证明这三组断言真的会红：
#   MUT-P1   ReplayEncoder.WriteMetadata 交换 SongName/ArtistName 写入顺序
#   MUT-P2   ReplayDecoder.ReadCount 去掉越界防护（垃圾 count 必须被拒）
#   MUT-P3   Loc 键恢复大小写 typo（ui.noKey）→ LocCheck 必须红（反向对照 -ExpectGreen 全绿）
#   MUT-P4   页面写死中文 → HardTextCheck 必须红（反向对照 -ExpectGreen 全绿）
#   MUT-P5   文案表文件里写死界面中文（Loc.Hint 改回中文常量）→ 必须红
#   MUT-P6   删掉某语言的一条运行时文案（LocalizationManager 的 rendervideo.disabled）
#            → LocRuntimeCheck 必须红；这条专门证明“14 语言一致性”不是摆设
#   MUT-P7   只删中文表的一条键（render.progress）→ 表对账必须红
#             这类漂移在“页面引用到的键”视角下完全看不见，只有全量对账才抓得到
#   MUT-P0   等价改写（改注释措辞）→ 闸门必须保持全绿，证明"全绿"本身可达
#             注意：-ExpectGreen 只对**真的不该变红**的变异成立。P1~P4 都是
#             故意的缺陷注入，配 -ExpectGreen 一定红（那是设计如此，不是 bug）。
#
# 用法：
#     powershell -NoProfile -ExecutionPolicy Bypass -File tools\mutate.ps1 MUT-P1
#     powershell -NoProfile -ExecutionPolicy Bypass -File tools\mutate.ps1 MUT-P3 -ExpectGreen
# 跑完自动还原原文件。
#
# 注意：这个文件必须存成 UTF-8 带 BOM（同 verify.ps1）。
#>
param(
    [Parameter(Mandatory = $true)][string]$Which,
    [ValidateSet('all', 'lifecycle', 'bga', 'output', 'presets', 'compat')][string]$RenderGroup = 'all',
    [switch]$ExpectGreen
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src  = Join-Path $root 'SpectreReplay'
$utf8 = New-Object Text.UTF8Encoding($false)

# **控制台解码必须设成 UTF-8**（同 verify.ps1）。5.1 读原生输出默认按 OEM 码页，
# 而 dotnet 写的是 UTF-8：`✓`/`✗` 全成乱码，good/bad 都数到 0。
# 后果比 verify.ps1 那边更隐蔽——变异执行器会把「一条都没解析到」判成
# 「这条变异没让闸门变红 ⇒ 断言是假的」，于是**判据本身被冤枉**。
# 2026-10-19 实测：MUT-CR4 明明修坏了旧格式回落，这里却报「断言 0 条」并判假。
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
$OutputEncoding = [Console]::OutputEncoding
$touched = New-Object System.Collections.ArrayList


# 相对路径的解析根。绝大多数变异改主项目源码（SpectreReplay\ 下），
# 但也有要改闸门自身的（tools\UiPreview\*.cs）。用 'repo:' 前缀显式指定仓库根，
# 不搞"猜路径"——猜错的失败方式是静默改到别的位置或抛"找不到"。
function PathOf([string]$rel) {
    if ($rel.StartsWith('repo:')) { return Join-Path $root $rel.Substring(5) }
    return Join-Path $src $rel
}

# ── 页面集合：逻辑路径 `Pages\Pages.cs` ───────────────────────────────
#
# 2026-11-18 把 3371 行的 Pages.cs 按职责拆成六个 partial 文件（RecordPage /
# PlaybackPage / RenderPage / EffectsPage / AboutPage / CloudPanel），而本文件里
# 有 51 条变异仍按 `Pages\Pages.cs` 定位锚点。若逐条改路径，一是要改 122 处、
# 二是以后再加一页还得再改——所以这里把它保留成**逻辑路径**：
#   · Backup / ReplaceExact / Lines / SetLines 认这个路径就等于「认全部页面文件」；
#   · Lines 拼接时插入边界行，SetLines 按边界行拆回各自的文件，
#     因此行内增删改（$ls[$i] = ... 这类）仍然成立；
#   · ReplaceExact 仍要求**整个页面集合**里恰好命中 1 次，口径没放松。
$PagesSelector = 'Pages\Pages.cs'
$PagesBoundary = '// @@SRM-PAGE-BOUNDARY@@ '

function ResolveTargets([string]$rel) {
    if ($rel -eq $PagesSelector) {
        $dir = Join-Path $src 'Pages'
        if (-not (Test-Path -LiteralPath $dir -PathType Container)) { throw "找不到 $rel（Pages 目录不存在）" }
        # 严格与 SrcUtil.PageFiles 同口径：只收 partial class Pages 的 7 个文件，
        # 排除独立类 ReplayInfoPanel.cs（拆分前不在 Pages.cs 内，避免无关重写与锚点污染）。
        $all = @(Get-ChildItem -LiteralPath $dir -Filter '*.cs' -File |
            Where-Object { $_.Name -ne 'ReplayInfoPanel.cs' } |
            Sort-Object Name |
            ForEach-Object { $_.FullName })
        if ($all.Count -eq 0) { throw "找不到 $rel（Pages 目录里没有源文件）" }
        return $all
    }
    return @(PathOf $rel)
}

function Backup([string]$rel) {
    foreach ($p in (ResolveTargets $rel)) {
        if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { throw "找不到 $rel" }
        # 同一个文件只备份一次：二次备份会把**已变异**的内容存成"原件"，
        # 还原时等于没还原（这类事故排查起来极其费时）。
        $already = $false
        foreach ($t in $touched) { if ($t.Full -eq $p) { $already = $true; break } }
        if ($already) { continue }
        # 临时名要剥掉 repo: 前缀——冒号不是合法路径字符
        $tag = ((Split-Path -Leaf $p) -replace '[\\/]', '__')
        $backupRoot = Join-Path $root '.tmp_ship_20261126\mutation-backups'
        if (-not (Test-Path -LiteralPath $backupRoot -PathType Container)) { New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null }
        $saved = Join-Path $backupRoot ('mut_' + $Which + '_' + $tag)
        Copy-Item -LiteralPath $p -Destination $saved -Force
        $beforeHash = (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash
        [void]$touched.Add(@{ Rel = $rel; Full = $p; Saved = $saved; Hash = $beforeHash })
        Write-Host ('SOURCE-BEFORE ' + $p + ' SHA256=' + $beforeHash)
    }
}

function Lines([string]$rel) {
    if ($rel -ne $PagesSelector) { return [IO.File]::ReadAllLines((PathOf $rel)) }
    $out = New-Object System.Collections.Generic.List[string]
    foreach ($p in (ResolveTargets $rel)) {
        $out.Add($PagesBoundary + (Split-Path -Leaf $p))
        foreach ($l in [IO.File]::ReadAllLines($p)) { $out.Add($l) }
    }
    return $out.ToArray()
}

function WriteLinesTo([string]$path, $out) {
    # **必须自己拼行尾，不能用 WriteAllLines。** 它按 Environment.NewLine 写，
    # Windows 上把整文件 LF 改成 CRLF；而仓库 .gitattributes 强制 eol=lf，
    # 多行锚点判据（Contains 带 "\n"）随即假红——2026-11-15 实测：MUT-U130
    # 改 VideoRenderJob.cs 后，毫不相干的 ㊴g 一起变红。
    # PowerShell 5.1 parses a BOM-less script as ANSI. Preserve the preamble
    # while applying a mutation, just as backup restoration preserves its bytes.
    $original = [IO.File]::ReadAllBytes($path)
    $writeEncoding = $utf8
    if ($original.Length -ge 3 -and $original[0] -eq 0xEF -and $original[1] -eq 0xBB -and $original[2] -eq 0xBF) {
        $writeEncoding = New-Object Text.UTF8Encoding($true)
    }
    [IO.File]::WriteAllText($path, ($out -join "`n") + "`n", $writeEncoding)
}

function SetLines([string]$rel, [string[]]$out) {
    if ($rel -ne $PagesSelector) { WriteLinesTo (PathOf $rel) $out; return }
    $dir = Join-Path $src 'Pages'
    $cur = $null
    $buf = New-Object System.Collections.Generic.List[string]
    foreach ($l in $out) {
        if ($l.StartsWith($PagesBoundary)) {
            if ($cur) { WriteLinesTo $cur $buf }
            $cur = Join-Path $dir $l.Substring($PagesBoundary.Length)
            $buf = New-Object System.Collections.Generic.List[string]
            continue
        }
        if (-not $cur) { throw '页面拼接体缺少边界行（锚点被改到边界上了？）' }
        $buf.Add($l)
    }
    if ($cur) { WriteLinesTo $cur $buf }
}

function ReplaceExact([string]$rel, [string]$old, [string]$new) {
    if ($args.Count -ne 0) {
        throw ($rel + '：ReplaceExact 多出 ' + $args.Count + ' 个实参')
    }
    $lines = Lines $rel
    # 多行锚点先统一行尾，再对整段做唯一匹配；单行仍走原有逐行路径。
    if ($old.Contains("`n")) {
        $text = $lines -join "`n"
        $old = $old.Replace("`r`n", "`n")
        $new = $new.Replace("`r`n", "`n")
        $at = $text.IndexOf($old, [StringComparison]::Ordinal)
        if ($at -lt 0 -or $text.IndexOf($old, $at + 1, [StringComparison]::Ordinal) -ge 0) {
            throw "$rel 的多行锚点必须恰好命中 1 次"
        }
        $updated = $text.Substring(0, $at) + $new + $text.Substring($at + $old.Length)
        SetLines $rel ($updated -split "`n")
        return
    }
    $hit = 0
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i].Contains($old)) {
            $lines[$i] = $lines[$i].Replace($old, $new)
            $hit++
        }
    }
    if ($hit -ne 1) { throw "$rel 里 '$old' 命中 $hit 次（应为 1）" }
    SetLines $rel $lines
}

function Cleanup() {
    $failed = @()
    foreach ($t in $touched) {
        $dst = $(if ($t.ContainsKey('Full')) { $t.Full } else { PathOf $t.Rel })
        if (-not (Test-Path -LiteralPath $t.Saved -PathType Leaf)) {
            $failed += ($t.Rel + ' 的备份不见了（' + $t.Saved + '）')
            continue
        }
        try {
            Copy-Item -LiteralPath $t.Saved -Destination $dst -Force -ErrorAction Stop
            $afterHash = (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash
            if ($afterHash -ne $t.Hash) { throw ('SHA256 mismatch: ' + $t.Hash + ' != ' + $afterHash) }
            Write-Host ('SOURCE-RESTORED ' + $dst + ' SHA256=' + $afterHash + ' MATCH=True')
            Remove-Item -LiteralPath $t.Saved -Force -ErrorAction Stop
        } catch {
            $failed += ($t.Rel + ' 还原失败：' + $_.Exception.Message)
            continue
        }
        # Copy-Item 会保留源文件的 LastWriteTime，还原后该文件比上一次
        # 构建产物还旧 —— 增量构建据此判定"没变过"，继续沿用带变异的
        # 旧二进制，于是**下一次**变异跑的是上一次的代码（已实测：
        # MUT-P3 还原后 MUT-P4 仍报 ui.nokey）。顶到当下即可破除。
        (Get-Item -LiteralPath $dst).LastWriteTime = Get-Date
    }
    if ($failed.Count -gt 0) {
        throw ('还原失败，源码可能仍停在变异态：' + ($failed -join '；'))
    }
    $touched.Clear()
}

# 对方法内第一处锚点做替换，避免多个码控分支有同样返回语句时改错分支。
function ReplaceAfter([string]$rel, [string]$anchor, [string]$old, [string]$new) {
    $ls = Lines $rel
    $hits = @()
    for ($i = 0; $i -lt $ls.Count; $i++) { if ($ls[$i].Contains($anchor)) { $hits += $i } }
    if ($hits.Count -ne 1) { throw "$rel 中方法锚点 '$anchor' 命中 $($hits.Count) 次" }
    for ($i = $hits[0] + 1; $i -lt [Math]::Min($ls.Count, $hits[0] + 80); $i++) {
        if ($ls[$i].Contains($old)) {
            $ls[$i] = $ls[$i].Replace($old, $new)
            SetLines $rel $ls
            return
        }
    }
    throw "$rel 的 '$anchor' 后找不到 '$old'"
}

trap {
    Cleanup
    Write-Host ("变异失败并已还原：" + $_.Exception.Message) -ForegroundColor Red
    exit 2
}

$ENC = 'Features\Replay\Codec\ReplayEncoder.cs'
$DEC = 'Features\Replay\Codec\ReplayDecoder.cs'
# 界面文案表在 LocData.cs（14 语言块）。Loc.cs 现在只剩选择逻辑，不含任何键值。
$LOC = 'Ui\LocData.cs'
$ONGUI = 'Ui\OnGui.cs'
$LMMGR = 'State\LocalizationManager.cs'

# ── 变异名唯一性自检（2026-10-18 实测踩到）────────────────────────────
# PowerShell 的 switch 是**字符串分派**：同一个 label 出现两次时，**只有第一个
# 会被选中，第二个成为永不执行的死代码** —— 而它的失效样子完全无声：
# 名字在脚本里搜得到、块里注释写得明明白白、跑 -Which <名> 也有输出，
# 只是跑的是别人的那条变异。
#
# 本次实测：三条加密变异插进来用了 MUT-C1/C2/C3 这组已经被「旧配置迁移」占用的
# 名字，于是它们永远轮不到执行。**计数还从 104 掉到 101**（去重后按名字数），
# 反而更容易被误读成「插进去的块丢了」——真正的病灶是重名。
#
# 注释里不要用 ASCII 双引号：PowerShell 在注释中仍把它当字符串定界符。
$__selfPath = $MyInvocation.MyCommand.Path
$__selfText = [IO.File]::ReadAllText($__selfPath)
$__swIdx = $__selfText.IndexOf('switch ($Which)')
# 锚点必须**拼接出来**，不能直接写成字面量：否则 IndexOf 会先命中本行自己，
# 把检查范围截成"自检代码本身"，于是永远查不到重名(实测踩到，静默空转)。
$__throwAnchor = 'throw "' + '未知变异'
$__thrIdx = $__selfText.IndexOf($__throwAnchor)
if ($__swIdx -ge 0 -and $__thrIdx -gt $__swIdx) {
    $__swBody = $__selfText.Substring($__swIdx, $__thrIdx - $__swIdx)
    $__labels = @([regex]::Matches($__swBody, "'(MUT-[A-Za-z0-9-]+)'\s*\{") |
        ForEach-Object { $_.Groups[1].Value })
    $__dups = @($__labels | Group-Object | Where-Object { $_.Count -gt 1 })
    if ($__dups.Count -gt 0) {
        $__msg = (@($__dups | ForEach-Object { $_.Name + ' x' + $_.Count }) -join ', ')
        throw ('变异名重复：' + $__msg + ' —— switch 只会选中第一条，同名的其余定义永远不执行')
    }
}

# Follow-up and decoration mutations require their targeted behavior assertions.
$followupExpected = @{
    'MUT-RJB-TOAST' = 'RJB-TOAST'
    'MUT-RJB-TIMELINE' = 'RJB-TIMELINE'
    'MUT-AUDIT-FOCUS-PENDING' = 'RIR29'
    'MUT-AUDIT-FOCUS-DELAY' = 'RIR30'
    'MUT-AUDIT-HIT-FRAME' = 'RIR31'
    'MUT-UI-RF-INITIAL-WARM' = 'UI-WINDOW-WARM'
    'MUT-UI-RF-INITIAL-SKIN' = 'UI-WINDOW-SKIN'
    'MUT-RJB-RESET' = 'RJB-RESET'
    'MUT-RJB-REASON' = 'RJB-REASON'
    'MUT-RJB-STOP' = 'RJB-STOP'
    'MUT-RJB-OWNER' = 'RJB-OWNER'
    'MUT-RJB-END' = 'RJB-END'
    'MUT-RJB-RANGE' = 'RJB-RANGE'
    'MUT-RJB-PRESSURE' = 'RJB-PRESSURE'
    'MUT-RJB-SCREEN' = 'RJB-SCREEN'
    'MUT-RJB-QUARTZ' = 'RJB-QUARTZ'
    'MUT-AUDIT-OPEN-RECOVERY' = 'AUDIT-OPEN-RECOVERY'
    'MUT-AUDIT-OPEN-REJECT' = 'AUDIT-OPEN-PLAY-RESULT'
    'MUT-AUDIT-OPEN-QUICK' = 'AUDIT-OPEN-QUICK'
    'MUT-AUDIT-OPEN-HIDDEN' = 'AUDIT-OPEN-HIDDEN'
    'MUT-AUDIT-RESTORE-HISTORY' = 'ER20'
    'MUT-AUDIT-RESTORE-PARTICLE' = 'ER21'
    'MUT-AUDIT-HANDOFF-MENU' = 'RIR23'
    'MUT-AUDIT-PORTAL-SAMPLE' = 'RIR24'
    'MUT-AUDIT-WON-SAMPLE' = 'RIR25'
    'MUT-AUDIT-BACKGROUND-KEY' = 'RIR26'
    'MUT-AUDIT-SYNC-FOCUS' = 'RIR27'
    'MUT-AUDIT-HOOK-SUSPENDED' = 'RIR28'
    'MUT-AUDIT-LOAD-LOCAL' = 'CLOUD-LOAD-LOCAL'
    'MUT-AUDIT-LOAD-REMOTE' = 'CLOUD-LOAD-REMOTE'
    'MUT-AUDIT-CLOUD-SINGLE' = 'CLOUD-SWITCH-SINGLE'
    'MUT-AUDIT-CLOUD-BATCH' = 'CLOUD-SWITCH-BATCH'
    'MUT-AUDIT-CLOUD-WAV' = 'CLOUD-LEGACY-WAV'
    'MUT-AUDIT-CLOUD-EXISTS' = 'CLOUD-QUERY-FAILED'
    'MUT-UI-RF-CLOUD-END' = 'UI-CLOUD-SYNC-END'
    'MUT-JRP-CALL-PIXEL' = 'JRP-RAIN-PIXEL'
    'MUT-JRP-CALL-ORIGIN' = 'JRP-QUARTZ-ORIGIN'
    'MUT-JRP-CALL-COUNTDOWN' = 'JRP-DIRECT-COUNTDOWN'
    'MUT-JRP-CALL-PITCH' = 'JRP-TIME-PITCH'
    'MUT-JRP-CALL-RECORDED' = 'JRP-TIME-RECORDED'
    'MUT-JRP-CALL-ORDER' = 'JRP-TIME-WRAP'
    'MUT-JRP-CALL-FOCUS' = 'JRP-DIRECT-FOCUS'
    'MUT-JRP-CALL-STOP' = 'JRP-DIRECT-STOP'
    'MUT-JRP-CALL-ROLLBACK' = 'JRP-INSTALL-ROLLBACK'
    'MUT-RB-CT-CLOCK' = 'RB-CT-CLOCK'
    'MUT-TOOLING-DEPLOY-REL-UMM' = 'TOOL-DEPLOY-REL-UMM'
    'MUT-TOOLING-DEPLOY-REL-MELON' = 'TOOL-DEPLOY-REL-MELON|TOOL-DEPLOY-REL-ENV'
    'MUT-TOOLING-API-ROUTE' = 'TOOL-API-ROUTE'
    'MUT-TOOLING-DEPLOY-COPY' = 'TOOL-DEPLOY-LITERAL'
    'MUT-TOOLING-DEPLOY-CACHE' = 'TOOL-DEPLOY-LITERAL'
    'MUT-TOOLING-DEPLOY-REMOVE' = 'TOOL-DEPLOY-LITERAL'
    'MUT-TOOLING-DEPLOY-LIST' = 'TOOL-DEPLOY-LITERAL'
    'MUT-TOOLING-REGRESSION-LITERAL' = 'TOOL-EMPTYFILTER'
    'MUT-TOOLING-MUT-RECEIPT' = 'TOOL-MUT-RECEIPT'
    'MUT-API1' = 'MUT-API1'; 'MUT-API2' = 'MUT-API2'; 'MUT-API3' = '② ReplayKeyChanged'
    'MUT-AUDIT-PAUSE-FOCUS-UP' = 'RIR14'
    'MUT-AUDIT-PAUSE-SYNC-REPRESS' = 'RIR15'
    'MUT-AUDIT-PAUSE-LATE-MENU' = 'RIR16'
    'MUT-AUDIT-PAUSE-RAW-ORDER' = 'RIR17'
    'MUT-AUDIT-PAUSE-FOCUS-DRAIN' = 'RIR18'
    'MUT-AUDIT-PAUSE-STOP-POLL' = 'RIR19'
    'MUT-AUDIT-PAUSE-FOCUS-SAMPLE' = 'RIR20'
    'MUT-AUDIT-PAUSE-STALE-UP' = 'RIR21'
    'MUT-AUDIT-PAUSE-INACTIVE-STOP' = 'RIR22'
    'MUT-UI-RF-STARTUP-TIMING' = 'UI-STARTUP-TIMING'
    'MUT-AUDIT-EDITOR-HIDDEN-ORDINAL' = 'ER13'
    'MUT-AUDIT-EDITOR-QUEUE' = 'ER14'
    'MUT-AUDIT-EDITOR-PENDING' = 'ER15'
    'MUT-AUDIT-EDITOR-GUARD-CLEAN' = 'ER16'
    'MUT-AUDIT-EDITOR-GUARD-HISTORY' = 'ER16'
    'MUT-AUDIT-CONDITION-SPLIT' = 'ER17'
    'MUT-AUDIT-CONDITION-NONE' = 'ER17'
    'MUT-AUDIT-CONDITION-FLOOR' = 'ER18'
    'MUT-AUDIT-CONDITION-ACTIVE' = 'ER18'
    'MUT-AUDIT-CONDITION-FALLBACK' = 'ER18'
    'MUT-AUDIT-DECORATION-TAGS' = 'ER19'
    'MUT-AUDIT-TAIL-PENDING' = 'RFIX08-TAIL-DRAIN'
    'MUT-AUDIT-MUX-ANGLE' = 'RFIX08-RELEASE-ANGLE'
    'MUT-AUDIT-MUX-HITTEXT' = 'RFIX08-RELEASE-HITTEXT'
    'MUT-AUDIT-JRP-PRECISION' = 'RFIX06-JRP-PRECISION'
    'MUT-JRP1' = 'JRP-CALL-INSTANCE|JRP-CALL-STATIC'
    'MUT-JRP-CALL-INSTANCE' = 'JRP-CALL-INSTANCE'
    'MUT-JRP-CALL-STATIC' = 'JRP-CALL-STATIC'
    'MUT-JRP-CALL-GETTER' = 'JRP-CALL-GETTER'
    'MUT-SFIX16' = 'AS18'
    'MUT-U74' = '㊾b'
    'MUT-U117' = 'RFIX08-RELEASE-HITTEXT'
    'MUT-ASR4' = 'AS04'
    'MUT-ASR8' = 'AS06'
    'MUT-ASR11' = 'AS06'
    'MUT-ASR12' = 'AS07'
    'MUT-ASR13' = 'AS07'
    'MUT-ASR14' = 'AS07'
    'MUT-ASR15' = 'AS08'
    'MUT-ASR16' = 'AS08'
    'MUT-SRR8' = 'SR08'
    'MUT-SHR11' = 'AS11'
    'MUT-SHR12' = 'AS11'
    'MUT-SHR14' = 'AS11'
    'MUT-PRACTICE-SAVE' = 'PRAC01'
    'MUT-PRACTICE-LOAD' = 'PRAC01'
    'MUT-PRACTICE-RESET' = 'PRAC01'
    'MUT-PRACTICE-ZERO' = 'PRAC02'
    'MUT-PRACTICE-VERSION' = 'PRAC02'
    'MUT-PRACTICE-SPARSE' = 'PRAC03'
    'MUT-PRACTICE-FUTURE' = 'PRAC04'
    'MUT-PRACTICE-PREFS' = 'PRAC04'
    'MUT-PRACTICE-NEGATIVE' = 'PRAC05'
    'MUT-PRACTICE-OVERFLOW' = 'PRAC05'
    'MUT-PRACTICE-INITIAL-SAVE' = 'PRAC06'
    'MUT-PRACTICE-INITIAL-LEGACY' = 'PRAC06'
    'MUT-PRACTICE-INITIAL-RESET' = 'PRAC06'
    'MUT-PRACTICE-INITIAL-VERSION' = 'PRAC07'
    'MUT-PRACTICE-INITIAL-NEGATIVE' = 'PRAC08'
    'MUT-AUDIT-OPEN-COUNT' = 'AUDIT-OPEN-COUNT'
    'MUT-AUDIT-OPEN-INITIAL' = 'AUDIT-OPEN-COUNT'
    'MUT-AUDIT-OPEN-PITCH' = 'AUDIT-OPEN-PITCH'
    'MUT-AUDIT-OPEN-RETRY' = 'AUDIT-OPEN-RETRY'
    'MUT-AUDIT-OPEN-DISABLED' = 'AUDIT-OPEN-DISABLED'
    'MUT-AUDIT-OPEN-MISSING' = 'AUDIT-OPEN-DISABLED'
    'MUT-V6' = 'AUDIT-OPEN-FLOOR'
    'MUT-AUDIT-OPEN-SPEED' = 'AUDIT-OPEN-SPEED'
    'MUT-AUDIT-OPEN-PRACTICE' = 'AUDIT-OPEN-PRACTICE'
    'MUT-AUDIT-OPEN-RECORD' = 'AUDIT-OPEN-PRACTICE'
    'MUT-AUDIT-OPEN-LEGACY' = 'AUDIT-OPEN-PRACTICE'
    'MUT-AUDIT-OPEN-SAVE' = 'AUDIT-OPEN-SAVE'
    'MUT-AUDIT-OPEN-UNSAVED' = 'AUDIT-OPEN-SAVE'
    'MUT-AUDIT-OPEN-ERROR' = 'AUDIT-OPEN-ERROR'
    'MUT-AUDIT-OPEN-START' = 'AUDIT-OPEN-START'
    'MUT-AUDIT-OPEN-BOUNDS' = 'AUDIT-OPEN-START'
    'MUT-AUDIT-OPEN-GENERATION' = 'AUDIT-OPEN-PROGRESS'
    'MUT-AUDIT-OPEN-PROGRESS' = 'AUDIT-OPEN-PROGRESS'
    'MUT-AUDIT-OPEN-PROMPT' = 'AUDIT-OPEN-PROMPT'
    'MUT-AUDIT-OPEN-FLOOR' = 'AUDIT-OPEN-FLOOR'
    'MUT-AUDIT-OPEN-CUSTOM' = 'AUDIT-OPEN-CUSTOM'
    'MUT-AUDIT-TOAST-DURATION' = 'AUDIT-TOAST-DURATION'
    'MUT-AUDIT-SAVE-SOUND' = 'AUDIT-SAVE-SOUND'
    'MUT-AUDIT-START-REQUEST' = 'LC-KEYBD-REQUEST'
    'MUT-AUDIT-START-MISSING' = 'AUDIT-SAVE-SOUND'
    'MUT-AUDIT-START-RESET' = 'AUDIT-SAVE-SOUND'
    'MUT-AUDIT-START-DISABLE' = 'RFIX01'
    'MUT-AUDIT-GETDATA-FALSE' = 'AUDIT-GETDATA-FALSE'
    'MUT-AUDIT-CURSOR-LIMIT' = 'AUDIT-CURSOR-LIMIT'
    'MUT-AUDIT-COUNT-KEYS' = 'AUDIT-RECORD-COUNT'
    'MUT-AUDIT-COUNT-HITS' = 'AUDIT-RECORD-COUNT'
    'MUT-AUDIT-RECORD-BUDGET' = 'AUDIT-RECORD-BUDGET'
    'MUT-AUDIT-CURSOR-LEGACY' = 'AUDIT-CURSOR-LEGACY'
    'MUT-AUDIT-CURSOR-SKIP-VALIDATION' = 'AUDIT-CURSOR-LEGACY'
    'MUT-AUDIT-EVENT-REBIND' = 'ER01|ER02'
    'MUT-AUDIT-EDITOR-PLAYTEST' = 'ER04'
    'MUT-AUDIT-EDITOR-LINEAR' = 'ER05'
    'MUT-AUDIT-DECORATION-OCCURRENCE' = 'ER09'
    'MUT-AUDIT-FLOOR-IDENTITY' = 'ER06'
    'MUT-AUDIT-FLOOR-OCCURRENCE' = 'ER07'
    'MUT-AUDIT-FLOOR-PLAYTEST' = 'ER08'
    'MUT-AUDIT-FLOOR-PLAYTYPE' = 'ER12'
    'MUT-AUDIT-FLOOR-TYPE-CACHE' = 'ER12'
    'MUT-AUDIT-PARTICLE-LIFECYCLE' = 'ER10'
    'MUT-AUDIT-PARTICLE-ACTIVE-REBIND' = 'ER10'
    'MUT-AUDIT-PARTICLE-CLOSE-EMPTY' = 'ER10'
    'MUT-AUDIT-PLAYTEST-NEXT-ORDINAL' = 'ER11'
    'MUT-AUDIT-IDLE-TYPE-CACHE' = 'ER12'
    'MUT-AUDIT-CHECKPOINT-TAG' = 'ER03'
    'MUT-AUDIT-START-RANGE' = 'RIR01'
    'MUT-AUDIT-ASYNC-PAUSE' = 'RIR02'
    'MUT-AUDIT-PAUSE-SAMPLE' = 'RIR04'
    'MUT-AUDIT-PAUSE-HANDOFF' = 'RIR05'
    'MUT-AUDIT-PAUSE-OLD-UP' = 'RIR06'
    'MUT-AUDIT-PAUSE-MENU-IDENTITY' = 'RIR07'
    'MUT-AUDIT-PAUSE-QUEUED-REPEAT' = 'RIR07'
    'MUT-AUDIT-PAUSE-NEGATIVE-CLOCK' = 'RIR08'
    'MUT-AUDIT-PAUSE-SYNC-EDGES' = 'RIR09'
    'MUT-AUDIT-PAUSE-SYNC-POLL' = 'RIR10'
    'MUT-AUDIT-PAUSE-CURSOR' = 'RIR11'
    'MUT-AUDIT-CLOSED-CAPTURE' = 'RIR12'
    'MUT-AUDIT-PAUSE-BATCH-RELEASE' = 'RIR13'
    'MUT-AUDIT-PAUSE-BATCH-HANDOFF' = 'RIR13'
    'MUT-AUDIT-KEYVIEWER-TAP' = 'RIR03'
    'MUT-AUDIT-JRP-ANCHOR' = 'RFIX06-JRP'
    'MUT-AUDIT-RT-SNAPSHOT' = 'RFIX07-RT-SNAPSHOT'
    'MUT-AUDIT-RT-OWNERSHIP' = 'RFIX07-RT-OWNERSHIP'
    'MUT-AUDIT-RT-PRECULL' = 'RFIX07-RT-PIXELS'
    'MUT-AUDIT-RT-PRECULL-RELEASE' = 'RFIX07-RT-CALLBACKS'
    'MUT-AUDIT-RT-PRECULL-GUARD' = 'RFIX07-RT-CALLBACKS'
    'MUT-AUDIT-RT-PRECULL-ISOLATION' = 'RFIX07-RT-CALLBACKS'
    'MUT-AUDIT-CAPTURE-CANCEL-DRIVER' = 'RFIX08-CANCEL-BACKPRESSURE'
    'MUT-AUDIT-CAPTURE-CANCEL-EOF' = 'RFIX08-CANCEL-EOF'
    'MUT-AUDIT-CAPTURE-CLOSED' = 'RFIX08-SOURCE-CLOSED'
    'MUT-AUDIT-CAPTURE-SOURCE-DRAIN' = 'RFIX08-SOURCE-DRAIN'
    'MUT-AUDIT-CAPTURE-NORMAL-DRAIN' = 'RFIX08-NORMAL-DRAIN'
    'MUT-CLOUD-CANCEL-OWNED' = 'CLOUD-CANCEL-OWNED'
    'MUT-CLOUD-CANCEL-LATE' = 'CLOUD-CANCEL-LATE'
    'MUT-CLOUD-CANCEL-UI' = 'CLOUD-CANCEL-UI'
    'MUT-CLOUD-CANCEL-UNLOAD' = 'CLOUD-CANCEL-UNLOAD'
    'MUT-CLOUD-CANCEL-OWNER' = 'CLOUD-CANCEL-UI'
    'MUT-CLOUD-CANCEL-BUSY' = 'CLOUD-CANCEL-UNLOAD'
    'MUT-CLOUD-CANCEL-CACHE' = 'CLOUD-CANCEL-UNLOAD'
    'MUT-CLOUD-CANCEL-GATE' = 'CLOUD-CANCEL-OWNED'
    'MUT-CLOUD-CANCEL-HASH' = 'CLOUD-CANCEL-LATE'
    'MUT-CLOUD-CANCEL-UPLOAD' = 'CLOUD-CANCEL-UPLOAD'
    'MUT-CLOUD-CANCEL-BATCH' = 'CLOUD-CANCEL-BATCH'
    'MUT-CLOUD-CANCEL-RESTART' = 'CLOUD-CANCEL-RESTART'
    'MUT-CLOUD-CANCEL-STALE' = 'CLOUD-CANCEL-STALE'
    'MUT-CLOUD-CANCEL-CHANGED' = 'CLOUD-CANCEL-CHANGED'
    'MUT-CF1' = 'AC09'; 'MUT-CF2' = 'AC10'; 'MUT-CF3' = 'AC11'; 'MUT-CF4' = 'F35'
    'MUT-CF5' = 'F33|F34'; 'MUT-CF6' = 'F38'; 'MUT-CF7' = 'AC12|AC13'
    'MUT-CF8' = 'F36|F37'; 'MUT-CF9' = 'F30|R44'; 'MUT-LC31' = 'LC31'
    'MUT-ANALYZER-ID' = 'AN01'; 'MUT-ANALYZER-HASH' = 'AN02'; 'MUT-ANALYZER-CASE' = 'AN03'
    'MUT-CF10' = 'AC14'; 'MUT-CF11' = 'F39'; 'MUT-CF12' = 'F40'
    'MUT-CF13' = 'F41'; 'MUT-CF14' = 'F42'; 'MUT-CF15' = 'SU31'
    'MUT-AC2' = 'AC02|AC06'; 'MUT-AC4' = 'AC04'; 'MUT-AC6' = 'AC07'
    'MUT-CF16' = 'F43'; 'MUT-CF17' = 'F51'; 'MUT-CF18' = 'F50'; 'MUT-CF19' = 'AR33'
    'MUT-CF20' = 'F45'; 'MUT-CF21' = 'F46'; 'MUT-CF22' = 'F38'; 'MUT-CF23' = 'AC18'
    'MUT-CF24' = 'AC20'; 'MUT-CF25' = 'D01'; 'MUT-CF26' = 'F49'; 'MUT-CF27' = 'F52'
    'MUT-CF28' = 'AR34'; 'MUT-CF29' = 'AR35'
    'MUT-TIMING1' = '㉕c'; 'MUT-TIMING2' = '㉕c'; 'MUT-TIMING3' = '㉕c'
    'MUT-CLOUD1' = 'R40'; 'MUT-WAVRATE1' = 'WAV-ACTUAL-RATE'; 'MUT-ATOMIC1' = 'ATOMIC-CONCURRENCY'
    'MUT-CLOUD2' = 'CLOUD-REPLAY-INDEPENDENT'; 'MUT-CLOUD3' = 'R40'; 'MUT-CLOUD4' = 'CLOUD-RESTORE-RETRY'
    'MUT-CURSOR1' = 'CURSOR-VALIDATION'; 'MUT-RIBRIDGE1' = 'RI8'; 'MUT-ASYNCFIELD1' = 'ASYNC-INJECT-FIELD'
    'MUT-CURSOR-LEGACY' = 'CURSOR-LEGACY'; 'MUT-KEY-TIME' = 'KEY-TIME-VALIDATION'
    'MUT-INJECTTAKEOVER1' = 'ASYNC-FAIL-FALLBACK'; 'MUT-ASYNCFALLBACK1' = 'ASYNC-FAIL-STICKY'
    'MUT-ASYNCQUEUE1' = 'ASYNC-FAIL-STICKY'
    'MUT-ASYNCRELEASE1' = 'F14h'; 'MUT-ASYNCREALINPUT1' = 'F14i'; 'MUT-ASYNCRELEASE2' = 'F14j'; 'MUT-ASYNCEDGE1' = 'F14k'; 'MUT-ASYNCINFLIGHT1' = 'F14n'
    'MUT-ASYNCINJECTEX1' = 'F14o'; 'MUT-KEYSAMPLEFAIL1' = 'F28'; 'MUT-UNITYEVENTLOCK1' = 'ASYNC-HOOK-CAPTURE'; 'MUT-ASYNCENABLED1' = 'ASYNC-HOOK-CAPTURE'
    'MUT-HELDVIEW' = 'F14p'; 'MUT-HELDRETRY' = 'F14q'; 'MUT-CFGRESTART' = 'F01r'; 'MUT-CFGQUERY' = 'F01s'; 'MUT-LISTFAIL' = 'AC22'
    'MUT-CFGROLLBACK' = 'F03r'; 'MUT-CFGMANUALQUERY' = 'F03q'
    'MUT-MAINTHREAD1' = 'MAINTHREAD-PREINSTALL'; 'MUT-MAINTHREAD2' = 'MAINTHREAD-PREINSTALL'
    'MUT-ISUP1' = 'UT13'; 'MUT-ISUP2' = 'UT14'; 'MUT-ISUP3' = 'UT14'; 'MUT-NOSOUND1' = 'SAVE-NO-SOUND'
    'MUT-LDR32' = 'LDR32'
    'MUT-LDR33-MELON-VERSION' = 'LDR33'
    'MUT-BD22' = 'BD10'
    'MUT-U36' = '⑱b'; 'MUT-U37' = '⑱c'; 'MUT-U39' = '⑱e'
    'MUT-RFIX01' = 'RFIX01'; 'MUT-RFIX02' = 'RFIX02'; 'MUT-RFIX03' = 'RFIX03'
    'MUT-RFIX03-REPEAT' = 'RFIX03'; 'MUT-RFIX04' = 'RFIX04'; 'MUT-RFIX05' = 'RFIX05'
    'MUT-RFIX03-TRACK' = 'RFIX03TRACK'
    'MUT-RFIX03-LIMIT' = 'RFIX03LIMIT'
    'MUT-RFIX03-FULL' = 'RFIX03FULL'
    'MUT-RFIX05-EXIT' = 'RFIX05'; 'MUT-RFIX06' = 'RFIX06'; 'MUT-RFIX06-INVALID' = 'RFIX06'
    'MUT-RFIX07' = 'RFIX07'; 'MUT-RFIX08' = 'RFIX08'; 'MUT-RFIX09' = 'RFIX09'; 'MUT-RFIX10' = 'RFIX10'
    'MUT-RFIX01-STOPPED' = 'RFIX01R'; 'MUT-RFIX06-CLIP' = 'RFIX06R'; 'MUT-RFIX10-LEGACY' = 'RFIX10R'
    'MUT-RFIX03-RACE' = 'RFIX03R'; 'MUT-RFIX04-RACE' = 'RFIX04R'; 'MUT-RFIX04-ROLLBACK' = 'RFIX04R'
    'MUT-RFIX01-SNAPSHOT' = 'RFIX01F'; 'MUT-RFIX03-READER' = 'RFIX03L'; 'MUT-RFIX03-BACKUP' = 'RFIX03B'
    'MUT-RFIX03-INTERRUPT' = 'RFIX03X'; 'MUT-RFIX03-READONLY' = 'RFIX03O'
    'MUT-RFIX03-HISTORY' = 'RFIX03H'; 'MUT-RFIX03-BUSY' = 'RFIX03K'
    'MUT-RFIX04-PUBLISH' = 'RFIX04P'; 'MUT-RFIX04-BACKUP' = 'RFIX04B'; 'MUT-RFIX04-QUOTA' = 'RFIX04Q'
    'MUT-RFIX04-CLEANUP-IDLE' = 'RFIX04E'
    'MUT-RFIX04-MAIN' = 'RFIX04M'
    'MUT-RFIX04-EMBED' = 'RFIX04E'; 'MUT-RFIX04-SOURCE' = 'RFIX04S'
    'MUT-RFIX04-SILENT' = 'RFIX04N'
    'MUT-RFIX04-BODY' = 'RFIX04T'; 'MUT-RFIX04-CLOUD' = 'RFIX04C'
    'MUT-RFIX09-END' = 'RFIX09E'; 'MUT-RFIX09-DELAY' = 'RFIX09D'; 'MUT-RFIX09-STOP' = 'RFIX09S'
    'MUT-RFIX09-VOLUME' = 'RFIX09V'; 'MUT-RFIX09-UI' = 'RFIX09U'
    'MUT-RFIX03-FINAL' = 'RFIX03F'; 'MUT-RFIX05-REPLACED' = 'RFIX05R'
    'MUT-RFIX04-LOCK' = 'RFIX04L'; 'MUT-RFIX04-DURATION' = 'RFIX04D'
    'MUT-RFIX09-MUTED' = 'RFIX09M'; 'MUT-RFIX09-OFFSET' = 'RFIX09O'
    'MUT-RFIX09-GLOBAL' = 'RFIX09G'; 'MUT-RFIX09-PENDING' = 'RFIX09P'
    'MUT-RFIX11-READ' = 'RFIX11R'; 'MUT-RFIX11-SAVE' = 'RFIX11S'; 'MUT-RFIX11-BOUND' = 'RFIX11B'
    'MUT-RFIX11-CURSOR' = 'RFIX11C'; 'MUT-RFIX11-PREFS' = 'RFIX11W'; 'MUT-RFIX11-INJECT' = 'RFIX11I'
    'MUT-RFIX11-TICK' = 'RFIX11T'; 'MUT-RFIX11-AGE' = 'RFIX11A'
    'MUT-RFIX03-RETAIN' = 'RFIX03Z'; 'MUT-RFIX03-FOREIGN' = 'RFIX03Y'
    'MUT-RFIX04-PREEMBED' = 'RFIX04I'; 'MUT-RFIX04-OVERSIZE' = 'RFIX04U'
    'MUT-RFIX05-RETRY' = 'RFIX05K'; 'MUT-RFIX05-RESTORE' = 'RFIX05C'; 'MUT-RFIX05-ASYNC' = 'RFIX05A'; 'MUT-RFIX05-SAVE-CLEANUP' = 'RFIX05S'
    'MUT-RFIX04-CANCEL' = 'RFIX04V'
    'MUT-RFIX09-RESUME' = 'RFIX09R'; 'MUT-KBD-WAV-BUDGET' = 'KBD-WAV-BUDGET'
    'MUT-RFIX12-WEAK' = 'RFIX12W'; 'MUT-RFIX12-SILENT' = 'RFIX12S'
    'MUT-RFIX12-LONG' = 'RFIX12L'
    'MUT-RFIX13-DISPLAY' = 'RFIX13D'; 'MUT-RFIX13-RELEASE' = 'RFIX13U'
    'MUT-RFIX13-OVERLAP' = 'RFIX13M'; 'MUT-RFIX13-RESET' = 'RFIX13C'
    'MUT-RFIX13-LATE' = 'RFIX13L'; 'MUT-RFIX13-SEEK' = 'RFIX13S'; 'MUT-RFIX13-CHECKPOINT' = 'RFIX13P'
    'MUT-RFIX13-PULSE' = 'RFIX13K'
    'MUT-RFIX13-ZERO' = 'RFIX13Z'
    'MUT-KS-TONE' = 'KS-TONE'
    'MUT-KS-LEVEL' = 'KS-LEVEL'
    'MUT-KS-VOLUME-GAIN' = 'KS-VOLUME-BOOST'
    'MUT-KS-VOLUME-CACHE' = 'KS-VOLUME-PREVIEW'
    'MUT-KS-VOLUME-CONFIG' = 'KS-CONFIG'
    'MUT-RK-VOLUME-LIVE' = 'RK-VOLUME-LIVE'
    'MUT-RK-VOLUME-TAIL' = 'RK-VOLUME-TAIL'
    'MUT-RK-VOLUME-GAIN' = 'AR42'
    'MUT-RK-VOLUME-EXPORT' = 'AR28'
    'MUT-RK-VOLUME-CONFIG' = 'KS-CONFIG'
    'MUT-RK-VOLUME-PREFS' = '⑴a'
    'MUT-RK-VOLUME-RESET' = 'AR21'
    'MUT-KS-FORCE' = 'KS-FORCE'
    'MUT-KS-FORCE-LINEAR' = 'KS-FORCE-LINEAR'
    'MUT-UI-RF-WINDOW-LIVE' = 'UI-WINDOW-LIVE'
    'MUT-KS-RECOVERY-MS' = 'KS-RECOVERY-MS'
    'MUT-KS-SAVE-MS' = 'KS-CONFIG'
    'MUT-KS-PROFILE-MS' = 'KS-PROFILE'
    'MUT-KS-STANDALONE' = 'KS-STANDALONE'
    'MUT-KS-SPEED' = 'RFIX-SPEED'
    'MUT-KS-RELEASE' = 'KS-RELEASE'
    'MUT-KS-PREVIEW' = 'KS-PREVIEW'
    'MUT-KS-ROUTE' = 'KS-ROUTE'
    'MUT-KS-EXPORT' = 'KS-EXPORT'
    'MUT-KS-QUEUE' = 'KS-QUEUE'
    'MUT-KS-MUX' = 'KS-MUX'
    'MUT-KS-RECOVERY' = 'KS-RECOVERY'
    'MUT-KS-TRACK-SAVE' = 'KS-CONFIG'
    'MUT-KS-LIVE' = 'KS-LIVE'
    'MUT-KS-CONFIG' = 'KS-CONFIG'
    'MUT-KS-WAV' = 'KS-WAV'
    'MUT-KS-ANCHOR' = 'KS-ANCHOR'
    'MUT-KS-CHORD' = 'KS-CHORD'
    'MUT-KS-IMPORT' = 'KS-IMPORT'
    'MUT-KS-PROFILE' = 'KS-PROFILE'
    'MUT-KS-FOLDER' = 'KS-FOLDER'
    'MUT-KS-PROTECT' = 'KS-PROTECT'
    'MUT-KS-ROLLBACK' = 'KS-ROLLBACK'
    'MUT-KS-INVALID' = 'KS-INVALID'
    'MUT-KS-PAIR' = 'KS-PAIR'
    'MUT-KS-CANCEL' = 'KS-CANCEL'
    'MUT-KS-SPLIT' = 'KS-SPLIT'
    'MUT-KS-TAIL' = 'KS-TAIL'
    'MUT-KS-MIC' = 'KS-MIC'
    'MUT-KS-MX' = 'KS-MX'
    'MUT-KS-OFFSET' = 'KS-OFFSET'
    'MUT-KS-DELAY' = 'KS-DELAY'
    'MUT-KS-OFFSET-SAVE' = 'KS-CONFIG'
    'MUT-KS-DRAG' = 'KS-DRAG'
    'MUT-KS-CUT' = 'KS-CUT'
    'MUT-KS-TAIL-CONTROL' = 'KS-TAIL-CONTROL'
    'MUT-AUDIOTRACK1' = 'AUDIO-CTOR-CLEANUP'; 'MUT-AR36' = 'AR36'; 'MUT-AR37' = 'AR37'; 'MUT-AR38' = 'AR38'
    'MUT-TOOLING-I18NROOT' = 'TOOL-I18N-ROOT'; 'MUT-TOOLING-DUPREGEX' = 'TOOL-DUPREGEX'
    'MUT-TOOLING-EMPTYFILTER' = 'TOOL-EMPTYFILTER'; 'MUT-TOOLING-DEPLOYROOT' = 'TOOL-DEPLOYROOT'
    'MUT-TOOLING-STEAMNAMES' = 'TOOL-STEAMNAMES'
    'MUT-VCONVERTENUM' = 'RO24'; 'MUT-VCONVERTUI' = 'RO25'; 'MUT-VOUTPUTDIR' = 'RO21|RO22'
    'MUT-API-BLOCK-GENERATION' = 'F10|AUDIT-API'
    'MUT-RECORD-FAIL-CLOSED' = 'RH01'; 'MUT-AUDIO-FAULT-POLL' = 'AR39'
    'MUT-AUDIO-FAULT-KEEP' = 'AR40|AR41'; 'MUT-AUDIO-FAULT-TAIL' = 'AR39'
    'MUT-FLC01' = 'LC02'; 'MUT-FLC02' = 'LC03'; 'MUT-FLC03' = 'LC04|RC25'
    'MUT-FLC04' = 'LC01|LC04'; 'MUT-FLC05' = 'LC11|LC12|RC22|RC24'; 'MUT-FLC06' = 'RC23'
    'MUT-FLC07' = 'LC15'; 'MUT-FLC08' = 'LC17|LC18'; 'MUT-FLC09' = 'LC17'
    'MUT-FLC10' = 'LC21'; 'MUT-FLC11' = 'LC24'; 'MUT-FLC12' = 'LC23'
    'MUT-FLC13' = 'LC05|RC18'; 'MUT-FLC14' = 'LC08'; 'MUT-FLC15' = 'LC04'
    'MUT-FBG01' = 'OF20'; 'MUT-FBG02' = 'OF21'; 'MUT-FBG03' = 'OF22'
    'MUT-FBG04' = 'OF23'; 'MUT-FBG05' = 'OF24'; 'MUT-FBG06' = 'OF25'; 'MUT-FBG07' = 'OF22'
    'MUT-FBG08' = 'OF26|OF27'; 'MUT-FBG09' = 'OF28'; 'MUT-FBG10' = 'OF29'
    'MUT-FBG11' = 'OF30'; 'MUT-FBG12' = 'OF30'; 'MUT-FBG13' = 'OF31'; 'MUT-RANGE1' = 'OF21'
    'MUT-RANGE2' = 'OF32'; 'MUT-RANGE3' = 'OF33'
    'MUT-FPR01' = 'RP15'; 'MUT-FPR02' = 'RP13'; 'MUT-FPR03' = 'RP13'; 'MUT-FPR04' = 'RP14'
    'MUT-FPR05' = 'RP12'; 'MUT-FPR06' = 'RP17'; 'MUT-FPR07' = 'RP13'; 'MUT-FPR08' = 'RP13'
    'MUT-FRO01' = 'RO13'; 'MUT-FRO02' = 'RO13'; 'MUT-FRO03' = 'RO12'; 'MUT-FRO04' = 'RO12'
    'MUT-FRO05' = 'RO08'; 'MUT-ROU1' = 'RO14'; 'MUT-ROU2' = 'RO15'; 'MUT-RPS1' = 'F32'
    'MUT-ROU3' = 'RO16'; 'MUT-ROU4' = 'RO17'; 'MUT-ROU5' = 'RO17'; 'MUT-ROU6' = 'RO17'
    'MUT-ROU7' = 'RO18'; 'MUT-ROU8' = 'RO18'; 'MUT-ROU9' = 'RO19'
    'MUT-ROU10' = 'RO20'; 'MUT-ROU11' = 'RO20'; 'MUT-ROU12' = 'RO20'; 'MUT-ROU13' = 'RO18'
    'MUT-LDR1-UMM' = 'LDR03'; 'MUT-LDR2-MELON' = 'LDR04'; 'MUT-LDR3-INFO' = 'LDR01'
    'MUT-LDR4-CORE' = 'LDR02'; 'MUT-LDR5-SETTINGS' = 'LDR05'; 'MUT-LDR6-DISCOVERY' = 'LDR06'
    'MUT-LDR7-UNITY' = 'LDR04'; 'MUT-LDR8-FRAMEWORK' = 'LDR02'
    'MUT-LDR9-RELEASE-PATHS' = 'LDR07'; 'MUT-LDR10-MIGRATION' = 'LDR08'
    'MUT-LDR11-MELON-UNREGISTER' = 'LDR09'
    'MUT-LDR12-SAVE-GUARD-FAILURE' = 'LDR10|LDR13'
    'MUT-LDR13-FORCED-HANDOFF' = 'LDR11|LDR12'
    'MUT-LDR14-UNCONFIRMED-GUARD' = 'LDR14'
    'MUT-LDR15-ROLLBACK' = 'LDR15'
    'MUT-LDR16-RETRY' = 'LDR16'
    'MUT-LDR17-UNLOAD-RETRY' = 'LDR17'
    'MUT-LDR18-CONFIG' = 'LDR18'
    'MUT-LDR19-MOVE' = 'LDR19'
    'MUT-LDR20-WORKSPACE' = 'LDR20'
    'MUT-LDR21-RECOVERY' = 'LDR21'
    'MUT-LDR22-AMBIGUOUS-TRACK' = 'LDR22'
    'MUT-LDR23-PREFERENCE' = 'LDR23'
    'MUT-LDR24-SCENE' = 'LDR24'
    'MUT-LDR25-PARTIAL-GUARD' = 'LDR25'
    'MUT-LDR26-LINKED-ROOT' = 'LDR26'
    'MUT-LDR27-UNPATCH-TRACKING' = 'LDR27'
    'MUT-LDR28-CLEANUP-STATUS' = 'LDR28'
    'MUT-LDR29-MELON-CLEANUP-RETRY' = 'LDR29'
    'MUT-LDR30-MANUAL-REPLACE' = 'LDR30'
    'MUT-LDR31-LINKED-ENTRY' = 'LDR26'
    'MUT-SG08' = 'SG07'; 'MUT-UIR10' = 'UT12'
    'MUT-EF2' = 'R25'; 'MUT-RV19' = 'R19'; 'MUT-OF12' = 'OF12'
    'MUT-DPH1' = 'DPH01|DPH02'; 'MUT-DPH2' = 'DPH04'; 'MUT-DPH3' = 'DPH05'
    'MUT-DPH4' = 'DPH03'; 'MUT-DPH5' = 'DPH06'
    'MUT-DPH6' = 'DPH07'; 'MUT-DPH7' = 'DPH08'; 'MUT-DPH8' = 'DPH09|DPH10'
    'MUT-DPH9' = 'DPH09|DPH11'; 'MUT-DPH10' = 'DPH11'; 'MUT-DPH11' = 'DPH12'
    'MUT-DPH12' = 'DPH09'
    'MUT-DPH13' = 'DPH13|DPH14'; 'MUT-DPH14' = 'DPH15'; 'MUT-DPH15' = 'DPH16'
    'MUT-RWC1' = 'RWC01'; 'MUT-RWC2' = 'RWC02'; 'MUT-RWC3' = 'RWC03'
    'MUT-RWC4' = 'RWC04'; 'MUT-RWC5' = 'RWC05'
    'MUT-AP01' = 'AP01'; 'MUT-AP02' = 'AP02'; 'MUT-AP03' = 'AP03'; 'MUT-AP04' = 'AP04'
    'MUT-AP05' = 'AP05'; 'MUT-AP06' = 'AP06'; 'MUT-AP07' = 'AP07'; 'MUT-AP08' = 'AP08'
    'MUT-AP09' = 'AP08'
    'MUT-AP10' = 'AP10'; 'MUT-AP11' = 'AP11'; 'MUT-AP12' = 'AP12'; 'MUT-AP13' = 'AP13'
    'MUT-AP14' = 'AP04'
    'MUT-AP15' = 'AP15'; 'MUT-AP16' = 'AP10'
    'MUT-AP17' = 'AP12'
    'MUT-RB09' = 'RB09'; 'MUT-RB10' = 'RB10'; 'MUT-RB11' = 'RB11'
    'MUT-U6' = 'UI-FOLDER-SAVE'; 'MUT-U7' = 'UI-FOLDER-OUTPUT'
    'MUT-U6S' = '④ 阻塞式目录选择框不许画在控件方法体里'
    'MUT-RRR11' = 'RRB11'; 'MUT-RRR34' = 'RRB34'
    'MUT-LC32' = 'LC32'; 'MUT-LC32-SELECT' = 'LC32'; 'MUT-LC33' = 'LC33'
    'MUT-UI-RF-FOLDER-UFB' = 'UI-FOLDER-SAVE|UI-FOLDER-OUTPUT'
    'MUT-UI-RF-FOLDER-START' = 'UI-FOLDER-SAVE|UI-FOLDER-OUTPUT'
    'MUT-UI-RF-FOLDER-STALE' = 'UI-FOLDER-STALE'
    'MUT-UI-RF-FOLDER-CANCEL' = 'UI-FOLDER-CANCEL'
    'MUT-UI-RF-FOLDER-FILE' = 'UI-FOLDER-FILE'
    'MUT-UI-RF-FOLDER-MODE' = 'UI-FOLDER-MODE'
    'MUT-UI-RF-FOLDER-OTHER' = 'UI-FOLDER-OTHER'
    'MUT-UI-RF-RENDER' = 'UI-RF-RENDER'; 'MUT-UI-RF-RENDER-PAINT' = 'UI-RF-RENDER'
    'MUT-UI-RF-SECTION' = 'UI-RENDER-SECTIONS'
    'MUT-UI-RF-TYPING' = 'UI-RF-TYPING'
    'MUT-UI-RF-RECOVERY' = 'UI-RECOVERY-PROBE'
    'MUT-QUEUE-RELOAD' = 'QUEUE-RELOAD'
    'MUT-QUEUE-SOURCE' = '回放解码工作线程失败'
    'MUT-UI-RF-HOTKEY' = 'UI-RF-HOTKEY'; 'MUT-UI-RF-FOCUS' = 'UI-RF-FOCUS'
    'MUT-UI-RF-HOTKEY-CAPTURE' = 'UI-RF-HOTKEY-CAPTURE'
    'MUT-UI-RF-MENU-HOVER' = 'UI-MENU-HOVER-ROUND'
    'MUT-UI-RF-ROW-GLASS' = 'UI-ROW-GLASS'
    'MUT-UI-RF-DROPDOWN-ANCHOR' = 'UI-DROPDOWN-ANCHOR'
    'MUT-UI-RF-WINDOW-GRIP' = 'UI-WINDOW-GRIP'
    'MUT-UI-RF-WINDOW-CLOSE' = 'UI-WINDOW-CLOSE'
    'MUT-UI-RF-WINDOW-VERSION' = 'UI-WINDOW-VERSION'
    'MUT-UI-RF-WINDOW-VERSION-FALLBACK' = 'UI-WINDOW-VERSION-FALLBACK'
    'MUT-UI-RF-TEXT-SHADOW' = 'UI-TEXT-SHADOW'
    'MUT-UI-RF-TEXT-SHADOW-STYLE' = 'UI-TEXT-SHADOW-STYLE'
    'MUT-UI-RF-MENU-KEYS' = 'UI-MENU-KEYS'
    'MUT-UI-RF-MENU-FOOTER' = 'UI-MENU-FOOTER'
    'MUT-UI-RF-REPLAY-PERF' = 'UI-REPLAY-LIST-PERF'
    'MUT-UI-RF-INK' = 'UI-RF-INK'; 'MUT-UI-RF-SCROLL' = 'UI-RF-SCROLL'
    'MUT-UI-RF-OPEN' = 'UI-WINDOW-STEP'; 'MUT-UI-RF-CLOSE' = 'SU25'
    'MUT-UI-RF-DRAFT' = 'UI-RF-DRAFT'; 'MUT-UI-RF-SLIDER' = 'UI-RF-SLIDER'
    'MUT-UI-RF-REOPEN' = 'UI-RF-REOPEN'; 'MUT-UI-RF-DISCLOSURE' = 'UI-RF-DISCLOSURE'
    'MUT-UI-RF-WINDOW-BOUNDS' = 'UI-WINDOW-BOUNDS'; 'MUT-UI-RF-WINDOW-GESTURE' = 'UI-WINDOW-GESTURE'
    'MUT-UI-RF-WINDOW-BLOCK' = 'UI-WINDOW-BLOCK'
    'MUT-UI-RF-WINDOW-POINTER' = 'UI-WINDOW-POINTER'; 'MUT-UI-RF-WINDOW-CALLBACK' = 'UI-WINDOW-INPUT-CAPTURE'
    'MUT-UI-RF-WINDOW-LAYOUT' = 'UI-WINDOW-LAYOUT'
    'MUT-UI-RF-WINDOW-LAYOUT-CAPTURE' = 'UI-WINDOW-INPUT-CAPTURE'
    'MUT-UI-RF-WINDOW-INPUT-CAPTURE' = 'UI-WINDOW-INPUT-CAPTURE'
    'MUT-UI-RF-WINDOW-FINAL-DELTA' = 'UI-WINDOW-INPUT-CAPTURE'
    'MUT-UI-RF-WINDOW-CAPTURE' = 'UI-WINDOW-CAPTURE'; 'MUT-UI-RF-WINDOW-GLASS' = 'UI-WINDOW-GLASS'
    'MUT-UI-RF-WINDOW-CROP' = 'UI-WINDOW-GLASS'; 'MUT-UI-RF-WINDOW-RELEASE' = 'UI-WINDOW-GLASS-RELEASE'
    'MUT-UI-RF-WINDOW-SHADOW' = 'UI-WINDOW-SHADOW'
    'MUT-UI-RF-TOAST-SHADOW' = 'UI-TOAST-SHADOW'
    'MUT-SW01' = 'SWR01'; 'MUT-SW02' = 'SRR01'; 'MUT-SW03' = 'SRR02'
    'MUT-SW04' = 'SRR03'; 'MUT-SW05' = 'SRR04'; 'MUT-SW06' = 'LU01'
    'MUT-SW07' = 'LU02'; 'MUT-SW08' = 'LU03'; 'MUT-SW09' = 'LU04'; 'MUT-SW10' = 'LU05'
    'MUT-SW11' = 'TOOL-MUT-COMPLETION'; 'MUT-SW12' = 'TOOL-CLOUD-CLEANUP'; 'MUT-SW13' = 'TOOL-LOC-CORE'
    'MUT-SW14' = 'TOOL-MUT-COMPLETION'
}
if ($followupExpected.ContainsKey($Which)) {
    $expectedGroup = switch -Regex ($Which) {
        '^MUT-RJB-' { 'lifecycle'; break }
        '^MUT-RWC' { 'all'; break }
        '^MUT-DPH' { 'all'; break }
        '^MUT-AP(I)?[0-9]+$' { 'all'; break }
        '^MUT-(AUDIT-|V6$)' { 'all'; break }
        '^MUT-(SFIX16|U74|U117|ASR[0-9]+|SRR8|SHR1[124])$' { 'all'; break }
        '^MUT-PRACTICE-' { 'all'; break }
        '^MUT-CLOUD-CANCEL-' { 'all'; break }
        '^MUT-UI-RF-' { 'all'; break }
        '^MUT-QUEUE-' { 'all'; break }
        '^MUT-RB' { 'all'; break }
        '^MUT-RANGE[123]$' { 'all'; break }
        '^MUT-V(CONVERT|OUTPUT)' { 'output'; break }
        '^MUT-(TOOLING|RECORD|AUDIO-FAULT|API-BLOCK)' { 'all'; break }
        '^MUT-RK-VOLUME-' { 'all'; break }
        '^MUT-SW' { 'all'; break }
        '^MUT-(TIMING1|TIMING2|TIMING3|CLOUD1|CLOUD2|CLOUD3|CLOUD4|WAVRATE1|ATOMIC1|CURSOR1|RIBRIDGE1|ASYNCFIELD1|INJECTTAKEOVER1|ASYNCFALLBACK1|ASYNCQUEUE1|ASYNCRELEASE1|ASYNCRELEASE2|ASYNCREALINPUT1|ASYNCEDGE1|ASYNCINFLIGHT1|ASYNCINJECTEX1|KEYSAMPLEFAIL1|UNITYEVENTLOCK1|ASYNCENABLED1|ISUP1|ISUP2|ISUP3|NOSOUND1|LDR32|MAINTHREAD1|MAINTHREAD2|AUDIOTRACK1)$' { 'all'; break }
        '^MUT-FLC' { 'lifecycle'; break }
        '^MUT-FBG' { 'bga'; break }
        '^MUT-FPR' { 'presets'; break }
        '^MUT-FRO' { 'output'; break }
        '^MUT-CF15$' { 'all'; break }
        '^MUT-ROU' { 'output'; break }
        '^MUT-LDR' { 'all'; break }
        '^MUT-(CURSOR-LEGACY|KEY-TIME)$' { 'all'; break }
        '^MUT-(SG08|UIR10|BD22|U6|U6S|U7|U36|U37|U39|RRR11|RRR34|KBD-WAV-BUDGET)$' { 'all'; break }
        default { 'compat' }
    }
    if ($PSBoundParameters.ContainsKey('RenderGroup') -and $RenderGroup -ne $expectedGroup) {
        throw ('Follow-up mutation requires group ' + $expectedGroup + ': ' + $Which)
    }
    $RenderGroup = $expectedGroup
    Write-Host ('TARGET-GROUP=' + $RenderGroup + '; EXPECTED-FAILURE=' + $followupExpected[$Which])
}

try {
switch ($Which) {
    'MUT-RJB-TOAST' {
        Backup 'Ui/Toast.cs'
        ReplaceExact 'Ui/Toast.cs' 'if (Features.VideoRender.VideoRender.CaptureInProgress && Features.VideoRender.VideoRender.CapturesWholeScreen) return;' ''
    }
    'MUT-RJB-TIMELINE' {
        Backup 'Ui/Timeline/TimelineOverlay.cs'
        ReplaceExact 'Ui/Timeline/TimelineOverlay.cs' '!SpectreReplay.Features.VideoRender.VideoRender.ReplayInputInUse' '!SpectreReplay.Features.VideoRender.VideoRender.Active'
    }
    'MUT-AUDIT-HIT-FRAME' {
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceAfter 'Features/Replay/Patches/Patch_Playback.cs' 'int drainedThisFrame = 0;' 'drainedThisFrame++;' @'
                drainedThisFrame++;
                if (Features.VideoRender.VideoRender.Active && angle > hc.CurrAngle)
                {
                    var conductor = ADOBase.conductor;
                    double speed = __instance.playerOne.planetarySystem.speed;
                    Features.VideoRender.VideoRender.PinnedSongPosition = conductor.songposition_minusi
                        - (angle - hc.CurrAngle) * conductor.crotchetAtStart / (Math.PI * Math.Abs(speed));
                }
'@
    }
    'MUT-AUDIT-FOCUS-DELAY' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '(long)ev.GetTimeInTicks() >= _inputGapTicks' '(long)ev.GetTimeInTicks() <= _inputGapTicks'
    }
    'MUT-AUDIT-FOCUS-PENDING' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'bool focused = leavingFocus || Application.isFocused;' 'bool focused = Application.isFocused;'
    }
    'MUT-UI-RF-INITIAL-WARM' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'if (!_prepared) PrepareFirstLayout();' ''
    }
    'MUT-UI-RF-INITIAL-SKIN' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'finally { if (GUI.skin != host) GUI.skin = host; }' 'finally { }'
    }
    'MUT-RJB-RESET' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'Features.VideoRender.VideoRender.Job?.OnPlaybackStopped(naturalEnd);' ''
    }
    'MUT-RJB-REASON' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'AbortOnPlaybackInterruption(restarted: false);' 'AbortOnPlaybackInterruption(restarted: true);'
    }
    'MUT-RJB-STOP' {
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' 'if (VideoRender.ReplayInputInUse) VideoRender.CancelRender();' ''
    }
    'MUT-RJB-OWNER' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'private void ReleaseGameControl()' 'if (ReferenceEquals(SpectreState.data, sourceReplay))' 'if (true)'
    }
    'MUT-RJB-END' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'if (naturalEnd || (controller != null' 'if ((controller != null'
    }
    'MUT-RJB-RANGE' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'endFrame = frameIndex;' 'endFrame = frameIndex + tailFrames;'
    }
    'MUT-RJB-PRESSURE' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'backpressureTiming.Waiting && StopRequestedByHotkey()' '!backpressureTiming.Waiting && StopRequestedByHotkey()'
    }
    'MUT-RJB-SCREEN' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'CapturesWholeScreen => ControlsGame &&' 'CapturesWholeScreen =>'
    }
    'MUT-RJB-QUARTZ' {
        Backup 'Features/Replay/Runtime/QuartzLiveBridge.cs'
        ReplaceExact 'Features/Replay/Runtime/QuartzLiveBridge.cs' 'if (Features.VideoRender.VideoRender.ControlsGame) return;' 'if (Features.VideoRender.VideoRender.Active) return;'
    }
    'MUT-AUDIT-OPEN-RECOVERY' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'try { SceneManager.LoadScene("scnCLS"); }' 'try { }'
    }
    'MUT-AUDIT-OPEN-REJECT' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'loaded && !pendingGame.PlayRejected' 'loaded'
    }
    'MUT-AUDIT-OPEN-QUICK' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'GCS.editorQuickPitchedPlaying = false;' ''
    }
    'MUT-AUDIT-OPEN-HIDDEN' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'if ((editor.playMode || editor.levelEditorCanvas == null || !editor.levelEditorCanvas.isActiveAndEnabled)' 'if (editor == null'
    }
    'MUT-AUDIT-RESTORE-HISTORY' {
        Backup 'Features/EffectRemover/EffectEditorRestoreState.cs'
        ReplaceExact 'Features/EffectRemover/EffectEditorRestoreState.cs' 'if (selectionHistory.Count > 0) RebindSelectionHistory(byIdentity);' ''
    }
    'MUT-AUDIT-RESTORE-PARTICLE' {
        Backup 'Features/EffectRemover/EffectRemover.cs'
        ReplaceExact 'Features/EffectRemover/EffectRemover.cs' 'levelData.decorations?.RemoveAll(item => item?.eventType == LevelEventType.AddParticle);' ''
    }
    'MUT-AUDIT-HANDOFF-MENU' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'if (edge.Ticks >= handoff.SampleStarted || (handoff.Before[edge.Key] & 0x80) != 0)' 'if (true)'
    }
    'MUT-AUDIT-PORTAL-SAMPLE' {
        Backup 'Features/Replay/Patches/Patch_Recording.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Recording.cs' 'if (Application.isFocused) Record_kbdstate();' ''
    }
    'MUT-AUDIT-WON-SAMPLE' {
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceAfter 'Features/Replay/Patches/Patch_Playback.cs' 'class Patch_Won_Update' 'Record_kbdstate();' 'Record_kbdstate(forceSync: true);'
    }
    'MUT-AUDIT-BACKGROUND-KEY' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'Application.focusChanged += OnFocusChanged;' ''
    }
    'MUT-AUDIT-SYNC-FOCUS' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'if (_hasBackgroundKeys && focused && conductor != null)' 'if (_hasBackgroundKeys && focused && conductor != null && UseAsyncInput)'
    }
    'MUT-AUDIT-HOOK-SUSPENDED' {
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' 'bool pollingFallback = UseAsyncInput && !AsyncInputManager.isActive;' 'bool pollingFallback = false;'
    }
    'MUT-AUDIT-LOAD-LOCAL' {
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' 'if (previous?.RecordingGeneration != generation) yield break;' ''
    }
    'MUT-AUDIT-LOAD-REMOTE' {
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' '|| previous?.RecordingGeneration != generation' ''
    }
    'MUT-AUDIT-CLOUD-SINGLE' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (operation.IsCanceled) { error = "cloud_off"; return false; }' ''
    }
    'MUT-AUDIT-CLOUD-BATCH' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'else if (error == "cloud_off")' 'else if (false)'
    }
    'MUT-AUDIT-CLOUD-WAV' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (wavBytes == null || !BytesEqual(existingWav, wavBytes))' 'if (wavBytes == null)'
    }
    'MUT-AUDIT-CLOUD-EXISTS' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (!SteamCloud.Exists(remoteReplay, throwOnError: true)) return true;' 'if (!SteamCloud.Exists(remoteReplay)) return true;'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (!SteamCloud.Exists(remoteReplay, throwOnError: true))' 'if (!SteamCloud.Exists(remoteReplay))'
    }
    'MUT-UI-RF-CLOUD-END' {
        Backup 'Pages/CloudPanel.cs'
        ReplaceExact 'Pages/CloudPanel.cs' 'MainThread.StartCoroutine(routine) == null && !reported' 'MainThread.StartCoroutine(routine) == null'
    }
    'MUT-JRP-CALL-PIXEL' {
        Backup 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs' 'height.Name == "FinalSizeY"' 'height.Name == "SkipFinishedRain"'
    }
    'MUT-JRP-CALL-ORIGIN' {
        Backup 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs' 'UnscaledDeltaPin.Installed ? UnscaledDeltaPin.Elapsed : 0d' 'UnscaledDeltaPin.CurrentUnscaledD'
    }
    'MUT-JRP-CALL-COUNTDOWN' {
        Backup 'Features/Replay/Runtime/ReplayPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayPlayer.cs' 'if (displayChanged && !injected)' 'if (sourceChanged && displayChanged && !injected)'
    }
    'MUT-JRP-CALL-PITCH' {
        Backup 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs' 'double age = (position - edge.Position) / pitch;' 'double age = position - edge.Position;'
    }
    'MUT-JRP-CALL-RECORDED' {
        Backup 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs' 'if (originalAge >= 0 && originalAge <= 2) age = originalAge;' ''
    }
    'MUT-JRP-CALL-ORDER' {
        Backup 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs' 'if (jrpKeys.TryGetValue(edge.Key, out var previous)) stamp = Math.Max(previous.Ticks, stamp);' ''
    }
    'MUT-JRP-CALL-FOCUS' {
        Backup 'Features/Replay/Runtime/ReplayPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayPlayer.cs' 'if (displayChanged && !injected)' 'if (displayChanged && !injected && !sourceChanged)'
    }
    'MUT-JRP-CALL-STOP' {
        Backup 'Features/Replay/Runtime/ReplayPlayer.cs'
        ReplaceAfter 'Features/Replay/Runtime/ReplayPlayer.cs' 'internal static void Stop(bool naturalEnd' 'Features.VideoRender.RenderOverlayCapture.ResetJrpKeys();' ''
    }
    'MUT-JRP-CALL-ROLLBACK' {
        Backup 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs' 'private static void InstallClockPatch()' 'UninstallClockPatch();' 'clockTarget = null;'
    }
    'MUT-RB-CT-CLOCK' {
        Backup 'Features/Replay/Runtime/CheryToolsKvBridge.cs'
        ReplaceExact 'Features/Replay/Runtime/CheryToolsKvBridge.cs' '____frame = Time.frameCount;' ''
    }
    'MUT-AUDIT-PAUSE-FOCUS-UP' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '            while (Pending.TryDequeue(out SkyHookEvent edge))
                if (edge.Type == SkyHook.EventType.KeyReleased && edge.Key < SuppressedPauseKeys.Length)
                    ObserveRelease(edge.Key, (long)edge.GetTimeInTicks());' '            DiscardPending();'
    }
    'MUT-AUDIT-PAUSE-SYNC-REPRESS' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '                if (PauseIntervals.Count != 0 && keyEvent.Type == SkyHook.EventType.KeyReleased && keyEvent.Key < SyncReleaseTicks.Length)
                    SyncReleaseTicks[keyEvent.Key] = Math.Max(SyncReleaseTicks[keyEvent.Key], eventTicks);' ''
    }
    'MUT-AUDIT-PAUSE-LATE-MENU' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '                    ObserveRelease(key, sampleStarted);' '                    if (SuppressedPauseKeys[key] <= sampleStarted) SuppressedPauseKeys[key] = 0;'
    }
    'MUT-AUDIT-PAUSE-RAW-ORDER' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '        if (UseAsyncInput && AsyncInputManager.isActive)
        {
            FlushFrame(force: true);
            return;
        }' ''
    }
    'MUT-AUDIT-PAUSE-FOCUS-DRAIN' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'bool focused = leavingFocus || Application.isFocused;' 'bool focused = force || Application.isFocused;'
    }
    'MUT-AUDIT-PAUSE-STOP-POLL' {
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' '            if (!UseAsyncInput || !AsyncInputManager.isActive) AsyncKeyRecorder.SampleGameplayPause();' ''
    }
    'MUT-AUDIT-PAUSE-STALE-UP' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '&& (long)ev.GetTimeInTicks() < SynchronousPressTicks[ev.Key]' '&& (long)ev.GetTimeInTicks() > SynchronousPressTicks[ev.Key]'
    }
    'MUT-AUDIT-PAUSE-INACTIVE-STOP' {
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' '            if (!UseAsyncInput || !AsyncInputManager.isActive) AsyncKeyRecorder.SampleGameplayPause();' '            if (!UseAsyncInput) AsyncKeyRecorder.SampleGameplayPause();'
    }
    'MUT-UI-RF-STARTUP-TIMING' {
        Backup 'Ui/UiStartupTiming.cs'
        ReplaceExact 'Ui/UiStartupTiming.cs' 'if (++opening > 2) return;' 'if (++opening > 3) return;'
    }
    'MUT-AUDIT-PAUSE-FOCUS-SAMPLE' {
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' '        if (!Application.isFocused) return false;' ''
    }
    'MUT-AUDIT-EDITOR-HIDDEN-ORDINAL' {
        $file = 'Features/EffectRemover/EffectRemover.cs'
        Backup $file
        ReplaceExact $file '        } while (editor.playMode || !editor.inStrictlyEditingMode);

        RestoreOriginalLevelData();' '        } while (editor.playMode || !editor.inStrictlyEditingMode);

        var stale = editor.levelEventsPanel.selectedEvent;
        RestoreOriginalLevelData();
        if (stale != null && editor.selectedFloors.Count == 1)
        {
            var oldEvents = editor.GetFloorEvents(stale.floor, stale.eventType);
            string identity = GDMiniJSON.Json.Serialize(stale.Encode());
            int index = oldEvents.FindIndex(item => GDMiniJSON.Json.Serialize(item.Encode()) == identity);
            if (index > 0) editor.levelEventsPanel.ShowPanel(editor.levelEventsPanel.selectedEventType, index);
        }'
    }
    'MUT-AUDIT-EDITOR-QUEUE' {
        $file = 'Features/EffectRemover/EffectRemover.cs'
        Backup $file
        ReplaceExact $file '&& SceneManager.GetActiveScene().name == "scnEditor" && editor.playMode)' '&& SceneManager.GetActiveScene().name == "scnEditor" && editor.playMode && !editor.pausedInPlayMode)'
    }
    'MUT-AUDIT-EDITOR-PENDING' {
        $file = 'Features/EffectRemover/EffectRemover.cs'
        Backup $file
        ReplaceExact $file '            if (editor == null || !ReferenceEquals(editor, scnEditor.instance) || editor.customLevel == null
                || !ReferenceEquals(editor.customLevel.levelData, data) || SceneManager.GetActiveScene().name != "scnEditor"
                || !Safety.TryGet(data, out var current) || !ReferenceEquals(current, snapshot) || Enabled) yield break;' '            if (editor == null || editor.customLevel == null) yield break;'
    }
    'MUT-AUDIT-EDITOR-GUARD-CLEAN' {
        $file = 'Features/EffectRemover/EffectRemover.cs'
        Backup $file
        ReplaceExact $file '        if (ModDisabled && !HasProtectedEditorData()) DisabledEffectSaveGuard.Release();' ''
    }
    'MUT-AUDIT-EDITOR-GUARD-HISTORY' {
        $file = 'Features/EffectRemover/EffectRemover.cs'
        Backup $file
        ReplaceExact $file 'if (ModDisabled && !HasProtectedEditorData()) DisabledEffectSaveGuard.Release();' 'if (ModDisabled) DisabledEffectSaveGuard.Release();'
    }
    'MUT-AUDIT-CONDITION-SPLIT' {
        $file = 'Features/EffectRemover/EffectRemover.cs'
        Backup $file
        ReplaceExact $file 'conditionalEventTags.Contains((action.floor, action.GetString("eventTag")))' 'Array.Exists((action.GetString("eventTag") ?? "").Split('' ''), token => conditionalEventTags.Contains((action.floor, token)))'
    }
    'MUT-AUDIT-CONDITION-NONE' {
        $file = 'Features/EffectRemover/EffectRemover.cs'
        Backup $file
        ReplaceExact $file 'tag != null && !tag.IsNoneConditionalTag()' 'tag != null && tag != "None" && tag != "없음"'
    }
    'MUT-AUDIT-CONDITION-FLOOR' {
        $file = 'Features/EffectRemover/EffectRemover.cs'
        Backup $file
        ReplaceExact $file 'tags.Add((condition.floor, tag));' 'tags.Add((0, tag));'
        ReplaceExact $file 'conditionalEventTags.Contains((action.floor, action.GetString("eventTag")))' 'conditionalEventTags.Contains((0, action.GetString("eventTag")))'
    }
    'MUT-AUDIT-CONDITION-ACTIVE' {
        $file = 'Features/EffectRemover/EffectRemover.cs'
        Backup $file
        ReplaceExact $file ' || !condition.active) continue;' ') continue;'
        ReplaceExact $file '=> action.active && conditionalEventTags.Contains' '=> conditionalEventTags.Contains'
    }
    'MUT-AUDIT-CONDITION-FALLBACK' {
        $file = 'Features/EffectRemover/EffectRemover.cs'
        Backup $file
        ReplaceExact $file '            Add(condition.GetString("lossTag"));' '            Add(condition.GetString("hitTag"));
            Add(condition.GetString("barelyTag"));
            Add(condition.GetString("missTag"));
            Add(condition.GetString("lossTag"));'
    }
    'MUT-AUDIT-DECORATION-TAGS' {
        $file = 'Features/EffectRemover/EffectRemover.cs'
        Backup $file
        ReplaceExact $file 'if (tags == null) yield break;' 'if (string.IsNullOrWhiteSpace(tags)) yield break;'
        ReplaceExact $file 'foreach (string tag in split) yield return tag;' 'foreach (string tag in split) if (!string.IsNullOrWhiteSpace(tag)) yield return tag;'
    }
    'MUT-AUDIT-TAIL-PENDING' {
        # TryTake 已出队，切场时最后一帧只在 pendingPixels，旧排空会漏掉。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'while ((frames.InFlight > 0 || pendingPixels != null) && !cancelRequested)' 'while (frames.InFlight > 0 && !cancelRequested)'
    }
    'MUT-AUDIT-MUX-ANGLE' {
        # 作业仍在合成时继续阻断新一局角度修正。
        Backup 'Features/VideoRender/Patches/VideoRenderPatches.cs'
        ReplaceExact 'Features/VideoRender/Patches/VideoRenderPatches.cs' '        => !VideoRender.ControlsGame;' '        => !VideoRender.Active;'
    }
    'MUT-AUDIT-MUX-HITTEXT' {
        # 纯净相机归还后仍因后台作业存活而屏蔽判定文字。
        Backup 'Features/VideoRender/Patches/VideoRenderPatches.cs'
        ReplaceExact 'Features/VideoRender/Patches/VideoRenderPatches.cs' '        => !(VideoRender.ControlsGame && VideoRender.CurrentSurface == VideoSurface.CleanCamera);' '        => !(VideoRender.Active && VideoRender.CurrentSurface == VideoSurface.CleanCamera);'
    }
    'MUT-AUDIT-JRP-PRECISION' {
        # 两端分别转为单精度后再求差，长时间运行后相邻帧得到同一时刻。
        Backup 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs' '(UnscaledDeltaPin.CurrentUnscaledD - anchorVirtualSeconds) * TimeSpan.TicksPerSecond' '((float)UnscaledDeltaPin.CurrentUnscaledD - (float)anchorVirtualSeconds) * 10_000_000L'
    }
    'MUT-PRACTICE-SAVE' {
        $file = 'Features/Replay/Codec/ReplayDecoder.cs'
        Backup $file
        ReplaceExact $file 'replay.PracticeLength = replayData.PracticeLength;' 'replay.PracticeLength = replayData.EndTile - replayData.StartTile;'
    }
    'MUT-PRACTICE-LOAD' {
        $file = 'Features/Replay/Codec/ReplayDecoder.cs'
        Backup $file
        ReplaceExact $file 'replayData.PracticeLength = replay.PracticeLength;' 'replayData.PracticeLength = replay.PracticeLength ?? 0;'
    }
    'MUT-PRACTICE-RESET' {
        $file = 'Features/Replay/Data/ReplayData.cs'
        Backup $file
        ReplaceExact $file '        PracticeLength = null;' ''
    }
    'MUT-PRACTICE-ZERO' {
        $file = 'Features/Replay/Codec/ReplayEncoder.cs'
        Backup $file
        ReplaceExact $file 'if (replay.PracticeLength is int length)' 'if (replay.PracticeLength is int length && length > 0)'
    }
    'MUT-PRACTICE-VERSION' {
        $file = 'Features/Replay/Codec/ReplayEncoder.cs'
        Backup $file
        ReplaceExact $file 'writer.Write(ReplayConstants.PracticeLengthVersion);' 'writer.Write(ReplayConstants.FormatVersion);'
    }
    'MUT-PRACTICE-SPARSE' {
        $file = 'Features/Replay/Codec/ReplayDecoder.cs'
        Backup $file
        ReplaceExact $file 'replay.PracticeLength = ReadPracticeLengthIfPresent(r, replay.Metadata.StartTile);' 'if (replay.CheckpointsUsed.HasValue) replay.PracticeLength = ReadPracticeLengthIfPresent(r, replay.Metadata.StartTile);'
    }
    'MUT-PRACTICE-FUTURE' {
        $file = 'Features/Replay/Codec/ReplayDecoder.cs'
        Backup $file
        ReplaceExact $file 'r.ReadInt32() != ReplayConstants.PracticeLengthVersion' 'r.ReadInt32() < ReplayConstants.PracticeLengthVersion'
    }
    'MUT-PRACTICE-PREFS' {
        $file = 'Features/Replay/Codec/ReplayEncoder.cs'
        Backup $file
        ReplaceExact $file '        if (tail.Count > 0) writer.Write(tail.Array, tail.Offset, tail.Count);' ''
    }
    'MUT-PRACTICE-NEGATIVE' {
        $file = 'Features/Replay/Data/Replay.cs'
        Backup $file
        ReplaceExact $file 'length < 0 || (long)startTile + length > int.MaxValue' '(long)startTile + length > int.MaxValue'
    }
    'MUT-PRACTICE-OVERFLOW' {
        $file = 'Features/Replay/Data/Replay.cs'
        Backup $file
        ReplaceExact $file 'length < 0 || (long)startTile + length > int.MaxValue' 'length < 0'
    }
    'MUT-PRACTICE-INITIAL-SAVE' {
        $file = 'Features/Replay/Codec/ReplayDecoder.cs'
        Backup $file
        ReplaceExact $file 'replay.StartCheckpointsUsed = replayData.StartCheckpointsUsed;' 'replay.StartCheckpointsUsed = replayData.CheckpointsUsed;'
    }
    'MUT-PRACTICE-INITIAL-LEGACY' {
        $file = 'Features/Replay/Codec/ReplayDecoder.cs'
        Backup $file
        ReplaceExact $file 'replayData.StartCheckpointsUsed = replay.StartCheckpointsUsed;' 'replayData.StartCheckpointsUsed = replay.StartCheckpointsUsed ?? replay.CheckpointsUsed;'
    }
    'MUT-PRACTICE-INITIAL-RESET' {
        $file = 'Features/Replay/Data/ReplayData.cs'
        Backup $file
        ReplaceExact $file '        StartCheckpointsUsed = null;' ''
    }
    'MUT-PRACTICE-INITIAL-VERSION' {
        $file = 'Features/Replay/Codec/ReplayDecoder.cs'
        Backup $file
        ReplaceExact $file 'r.ReadInt32() != ReplayConstants.StartCheckpointsUsedVersion' 'r.ReadInt32() < ReplayConstants.StartCheckpointsUsedVersion'
    }
    'MUT-PRACTICE-INITIAL-NEGATIVE' {
        $file = 'Features/Replay/Codec/ReplayDecoder.cs'
        Backup $file
        ReplaceExact $file '        Replay.ValidateStartCheckpointsUsed(count);' ''
    }
    'MUT-AUDIT-OPEN-COUNT' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'data.StartCheckpointsUsed ?? data.CheckpointsUsed' 'data.CheckpointsUsed'
    }
    'MUT-AUDIT-OPEN-INITIAL' {
        Backup 'Features/Replay/Patches/Patch_Lifecycle.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Lifecycle.cs' 'data.StartCheckpointsUsed = Math.Max(0, scrController.checkpointsUsed);' ''
    }
    'MUT-AUDIT-OPEN-PITCH' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '            if (speed != 1f) ADOBase.conductor.SetupConductorWithLevelData(game.levelData);' ''
    }
    'MUT-AUDIT-OPEN-RETRY' {
        Backup 'Features/Replay/Patches/Patch_Lifecycle.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Lifecycle.cs' 'OpenReplayLevel.FinishGameLoad(__instance, __result, __exception);' ''
    }
    'MUT-AUDIT-OPEN-DISABLED' {
        Backup 'Features/Replay/Patches/Patch_Lifecycle.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Lifecycle.cs' '"SaveAndQuit", PatchType.Prefix)]' '"SaveAndQuit", PatchType.Prefix, Feature = FeatureKeys.Replay)]'
    }
    'MUT-AUDIT-OPEN-MISSING' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '|| !SpectrePatchHub.IsApplied(typeof(Patch_ReplayEditorSave))' '|| false'
    }
    'MUT-AUDIT-OPEN-SPEED' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '            GCS.nextSpeedRun = speed;' ''
    }
    'MUT-AUDIT-OPEN-PRACTICE' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'data.PracticeLength.HasValue ? data.PracticeLength > 0 : scaled && startTile > 0' 'scaled && startTile > 0'
    }
    'MUT-AUDIT-OPEN-RECORD' {
        Backup 'Features/Replay/Patches/Patch_Lifecycle.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Lifecycle.cs' 'data.PracticeLength = GCS.practiceMode ? GCS.practiceLength : 0;' 'data.PracticeLength = 0;'
    }
    'MUT-AUDIT-OPEN-LEGACY' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'data.PracticeLength ?? int.MaxValue, count - 1 - startTile' 'data.PracticeLength ?? (data.EndTile ?? int.MaxValue) - startTile, count - 1 - startTile'
    }
    'MUT-AUDIT-OPEN-SAVE' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'ReferenceEquals(editor, Patch_ReplayEditorSave.Saving)' 'false'
    }
    'MUT-AUDIT-OPEN-UNSAVED' {
        # 保存未完成而跳转被取消时，不能提示正在切关。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '"playback.openlevel.unsaved"' '"playback.openlevel.busy"'
    }
    'MUT-AUDIT-OPEN-ERROR' {
        # 载入器抛异常必须提示打开失败。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '"playback.openlevel.failed"' '"playback.openlevel.busy"'
    }
    'MUT-AUDIT-OPEN-START' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'seqID = GCS.checkpointNum = startTile;' 'GCS.checkpointNum = startTile;'
    }
    'MUT-AUDIT-OPEN-BOUNDS' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'if (startTile >= count)' 'if (startTile > count)'
    }
    'MUT-AUDIT-OPEN-GENERATION' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'pendingGame.Generation == data.RecordingGeneration' 'true'
    }
    'MUT-AUDIT-OPEN-PROGRESS' {
        Backup 'Features/Replay/Patches/Patch_Lifecycle.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Lifecycle.cs' '=> !OpenReplayLevel.ConsumeOfficialRequest();' '=> true;'
    }
    'MUT-AUDIT-OPEN-PROMPT' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'editor.CheckUnsavedChanges(Continue);' 'Continue();'
    }
    'MUT-AUDIT-OPEN-FLOOR' {
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'ReplayAnalyzer.PathsEqual(levelPath, editor.customLevel.levelPath)' 'true'
    }
    'MUT-AUDIT-CURSOR-SKIP-VALIDATION' {
        Backup 'Features/Replay/Codec/ReplayDecoder.cs'
        ReplaceExact 'Features/Replay/Codec/ReplayDecoder.cs' '            float y = r.ReadSingle();
            if (double.IsNaN(songPosition) || double.IsInfinity(songPosition)' '            float y = r.ReadSingle();
            if (i != CursorSample.SourceIndex(track.Count, count, kept)) continue;
            if (double.IsNaN(songPosition) || double.IsInfinity(songPosition)'
    }
    'MUT-AUDIT-EDITOR-PLAYTEST' {
        $file = 'Features/EffectRemover/EffectEditorRestoreState.cs'
        Backup $file
        ReplaceExact $file '                rememberedFloorField.SetValue(editor,
                    floorIndex >= 0 && floorIndex < editor.floors.Count ? editor.floors[floorIndex] : null);' '                rememberedFloorField.GetValue(editor);'
    }
    'MUT-AUDIT-EDITOR-LINEAR' {
        $file = 'Features/EffectRemover/EffectEditorRestoreState.cs'
        Backup $file
        ReplaceExact $file '            foreach (LevelEvent decoration in MatchDecorations(decorations))
                editor.SelectDecoration(decoration, jumpToDecoration: false, showPanel: false, ignoreDeselection: true);' '            foreach (var selection in decorations)
            {
                int occurrence = 0;
                foreach (LevelEvent decoration in editor.levelData.decorations)
                {
                    if (DecorationIdentity(decoration) != selection.Identity) continue;
                    if (occurrence++ != selection.Occurrence) continue;
                    editor.SelectDecoration(decoration, jumpToDecoration: false, showPanel: false, ignoreDeselection: true);
                    break;
                }
            }'
    }
    'MUT-AUDIT-DECORATION-OCCURRENCE' {
        $file = 'Features/EffectRemover/EffectEditorRestoreState.cs'
        Backup $file
        $before = @(
            '        var byIdentity = new Dictionary<string, List<LevelEvent>>();'
            '        foreach (LevelEvent decoration in editor.levelData.decorations)'
            '        {'
            '            string identity = DecorationIdentity(decoration);'
            '            if (!byIdentity.TryGetValue(identity, out var matches))'
            '                byIdentity.Add(identity, matches = new List<LevelEvent>());'
            '            matches.Add(decoration);'
            '        }'
            '        foreach (var selection in identities)'
            '            if (byIdentity.TryGetValue(selection.Identity, out var matches) && selection.Occurrence < matches.Count)'
            '                result.Add(matches[selection.Occurrence]);'
        ) -join [Environment]::NewLine
        $after = @(
            '        var byIdentity = new Dictionary<string, Queue<LevelEvent>>();'
            '        foreach (LevelEvent decoration in editor.levelData.decorations)'
            '        {'
            '            string identity = DecorationIdentity(decoration);'
            '            if (!byIdentity.TryGetValue(identity, out var matches))'
            '                byIdentity.Add(identity, matches = new Queue<LevelEvent>());'
            '            matches.Enqueue(decoration);'
            '        }'
            '        foreach (var selection in identities)'
            '            if (byIdentity.TryGetValue(selection.Identity, out var matches) && matches.Count > 0)'
            '                result.Add(matches.Dequeue());'
        ) -join [Environment]::NewLine
        ReplaceExact $file $before $after
    }
    'MUT-AUDIT-FLOOR-IDENTITY' {
        Backup 'Features/EffectRemover/EffectEditorRestoreState.cs'
        ReplaceExact 'Features/EffectRemover/EffectEditorRestoreState.cs' 'editor.levelEventsPanel.ShowPanel(floorEventType, RestoredFloorEventIndex(floorEventIndex));' 'editor.levelEventsPanel.ShowPanel(floorEventType, floorEventIndex);'
    }
    'MUT-AUDIT-FLOOR-OCCURRENCE' {
        Backup 'Features/EffectRemover/EffectEditorRestoreState.cs'
        ReplaceExact 'Features/EffectRemover/EffectEditorRestoreState.cs' '                    floorEventOccurrence++;' '                    floorEventOccurrence += 0;'
    }
    'MUT-AUDIT-FLOOR-PLAYTEST' {
        $file = 'Features/EffectRemover/EffectEditorRestoreState.cs'
        Backup $file
        ReplaceExact $file 'if (floorEventIdentity != null)' 'if (floorEventIdentity != null && floorEventIndex > 0)'
    }
    'MUT-AUDIT-FLOOR-PLAYTYPE' {
        $file = 'Features/EffectRemover/EffectEditorRestoreState.cs'
        Backup $file
        ReplaceExact $file 'floorEventType = editor.levelEventsPanel.selectedEventType;' 'floorEventType = rememberedEventType;'
    }
    'MUT-AUDIT-FLOOR-TYPE-CACHE' {
        $file = 'Features/EffectRemover/EffectEditorRestoreState.cs'
        Backup $file
        ReplaceExact $file '            rememberedEventTypeField?.SetValue(null, rememberedEventType);' ''
    }
    'MUT-AUDIT-PAUSE-SAMPLE' {
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' 'double samplePosition = AsyncKeyRecorder.FilterSynchronousPauseSample(conductor.songposition_minusi, sampleStarted);' 'double samplePosition = conductor.songposition_minusi;'
    }
    'MUT-AUDIT-PAUSE-HANDOFF' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'if (TryGetPausePosition(edge.Ticks, out double pausePosition, out bool duringPause))' 'if (TryGetPausePosition(edge.Ticks, out double pausePosition, out bool duringPause) && !duringPause)'
    }
    'MUT-AUDIT-PAUSE-OLD-UP' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'if (eventTicks >= SuppressedPauseKeys[key]) SuppressedPauseKeys[key] = 0;' 'SuppressedPauseKeys[key] = 0;'
    }
    'MUT-AUDIT-PAUSE-BATCH-RELEASE' {
        # 将本批末尾的松开提前到入队时生效，导致前面的菜单重复被录入。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '            Pending.Enqueue(keyEvent);' '            if (keyEvent.Type == SkyHook.EventType.KeyReleased && keyEvent.Key < LatestReleaseTicks.Length)
                ObserveRelease(keyEvent.Key, eventTicks);
            Pending.Enqueue(keyEvent);'
    }
    'MUT-AUDIT-PAUSE-BATCH-HANDOFF' {
        # 重放旧交接历史时，当前物理松开状态不能覆盖当时的菜单按下。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'menuHeld.Contains(edge.Key) || IsSuppressedPausePress(edge.Key, edge.Ticks)' 'IsSuppressedPausePress(edge.Key, edge.Ticks)'
    }
    'MUT-AUDIT-PAUSE-MENU-IDENTITY' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '                    ObservePausePress(ev.Key, (long)ev.GetTimeInTicks(), HeldAtLastEdge[ev.Key]);' ''
    }
    'MUT-AUDIT-PAUSE-QUEUED-REPEAT' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '            if (pressed && IsSuppressedPausePress(ev.Key, (long)ev.GetTimeInTicks())) continue;' ''
    }
    'MUT-AUDIT-PAUSE-NEGATIVE-CLOCK' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'double position = data.KeyEvents.Count == 0 ? double.NegativeInfinity : data.KeyEvents[data.KeyEvents.Count - 1].SongPosition;' 'double position = data.KeyEvents.Count == 0 ? 0 : data.KeyEvents[data.KeyEvents.Count - 1].SongPosition;'
    }
    'MUT-AUDIT-PAUSE-SYNC-EDGES' {
        # RIR09 同步模式忽略暂停期间的原始边沿。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'if (!_captureAsync && (!TryGetPausePosition(eventTicks, out _, out bool duringPause) || !duringPause))' 'if (!_captureAsync)'
    }
    'MUT-AUDIT-PAUSE-CURSOR' {
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' 'if (!paused) RecordCursor();' 'RecordCursor();'
    }
    'MUT-AUDIT-CLOSED-CAPTURE' {
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'lock (EventGate) _captureAsync = true;' 'lock (EventGate) _accepting = _captureAsync = true;'
    }
    'MUT-AUDIT-PAUSE-SYNC-POLL' {
        Backup 'Features/Replay/Patches/Patch_Lifecycle.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Lifecycle.cs' 'internal static void ConductorUpdatePostfix() => AsyncKeyRecorder.SampleGameplayPause();' 'internal static void ConductorUpdatePostfix() { }'
    }
    'MUT-AUDIT-PARTICLE-LIFECYCLE' {
        $file = 'Features/EffectRemover/EffectEditorRestoreState.cs'
        Backup $file
        $before = @'
            if (editor.particleEditor != null && editor.particleEditor.gameObject.activeInHierarchy
                && editor.particleEditor.SelectedEvent != null)
            {
                // Hidden/closing windows retain SelectedEvent in the game. Only a
                // rebuilt particle inspector can supply a valid current target,
                // including its fake event and realEvents for a multi-selection.
                var particle = editor.levelEventsPanel.selectedEvent;
                if (particle?.eventType == LevelEventType.AddParticle) editor.particleEditor.SetEvent(particle);
                else editor.HideParticleEditor();
            }
'@
        $after = @'
            if (editor.particleEditor != null && editor.particleEditor.SelectedEvent != null)
            {
                if (editor.selectedDecorations.Count == 0) editor.HideParticleEditor();
                else editor.particleEditor.SetEvent(editor.selectedDecorations[editor.selectedDecorations.Count - 1]);
            }
'@
        ReplaceExact $file $before $after
    }
    'MUT-AUDIT-PLAYTEST-NEXT-ORDINAL' {
        $file = 'Features/EffectRemover/EffectEditorRestoreState.cs'
        Backup $file
        ReplaceExact $file '                    editor.levelEventsPanel.ShowPanel(floorEventType, RestoredFloorEventIndex(floorEventIndex));' '                {
                    editor.cacheSelectedEventIndex = RestoredFloorEventIndex(floorEventIndex);
                    editor.levelEventsPanel.ShowPanel(floorEventType);
                    editor.cacheSelectedEventIndex = 0;
                }'
    }
    'MUT-AUDIT-PARTICLE-ACTIVE-REBIND' {
        Backup 'Features/EffectRemover/EffectEditorRestoreState.cs'
        ReplaceExact 'Features/EffectRemover/EffectEditorRestoreState.cs' 'editor.particleEditor.SetEvent(particle);' '{ }'
    }
    'MUT-AUDIT-PARTICLE-CLOSE-EMPTY' {
        Backup 'Features/EffectRemover/EffectEditorRestoreState.cs'
        ReplaceExact 'Features/EffectRemover/EffectEditorRestoreState.cs' 'else editor.HideParticleEditor();' 'else { }'
    }
    'MUT-AUDIT-IDLE-TYPE-CACHE' {
        $file = 'Features/EffectRemover/EffectEditorRestoreState.cs'
        Backup $file
        ReplaceExact $file '            rememberedEventTypeField?.SetValue(null, rememberedEventType);' '            rememberedEventTypeField?.SetValue(null, floorEventType);'
    }
    'MUT-AUDIT-CAPTURE-CANCEL-DRIVER' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            if ((cancelRequested || controlReleased) && !finalizingReplay)
            {
                NotifyCanceled();
                break;
            }' ''
    }
    'MUT-AUDIT-CAPTURE-CANCEL-EOF' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            if (cancelRequested || stopCapture || controlReleased) break;' ''
    }
    'MUT-AUDIT-CAPTURE-CLOSED' {
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' '        if (targetsRestored || disposed) return;' ''
    }
    'MUT-AUDIT-CAPTURE-SOURCE-DRAIN' {
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' '            if (disposed) return;
            byte[] pixels = null;' '            if (disposed || targetsRestored) return;
            byte[] pixels = null;'
    }
    'MUT-AUDIT-CAPTURE-NORMAL-DRAIN' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            if ((cancelRequested || controlReleased) && !finalizingReplay)' '            if (cancelRequested || controlReleased)'
    }
    'MUT-CLOUD-CANCEL-OWNED' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '                    snapshot.Dispose();' ''
    }
    'MUT-CLOUD-CANCEL-LATE' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '                if (task == null) return;' '                if (task == null || !task.IsCompleted) return;'
    }
    'MUT-CLOUD-CANCEL-UI' {
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' '            finally { FinishFileOperation(routine); }' '            finally { }'
    }
    'MUT-CLOUD-CANCEL-UNLOAD' {
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' '            try { Pages.Pages.CancelCloudDownload(); } catch (Exception ex) { CleanupError(ex); }' ''
    }
    'MUT-CLOUD-CANCEL-OWNER' {
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' '            if (!ReferenceEquals(_activeFileOperation, routine)) return;' ''
    }
    'MUT-CLOUD-CANCEL-BUSY' {
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' '            _activeFileOperation = null;' ''
    }
    'MUT-CLOUD-CANCEL-UPLOAD' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'using var snapshot = await ReplayReadOperation.ReadSnapshot(path, MaxWavBytes).ConfigureAwait(false);' 'var snapshot = await ReplayReadOperation.ReadSnapshot(path, MaxWavBytes).ConfigureAwait(false);'
    }
    'MUT-CLOUD-CANCEL-BATCH' {
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' '            CloudReplay.CancelUploads();' ''
    }
    'MUT-CLOUD-CANCEL-RESTART' {
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' '            FinishFileOperation(_activeFileOperation);' '            if (_activeDownload != null) FinishFileOperation(_activeFileOperation);'
    }
    'MUT-CLOUD-CANCEL-STALE' {
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' 'while (ReferenceEquals(_activeFileOperation, routine) && routine.MoveNext())' 'while (routine.MoveNext())'
        ReplaceExact 'Pages/PlaybackPage.cs' 'try { (routine as IDisposable)?.Dispose(); }' 'try { }'
    }
    'MUT-CLOUD-CANCEL-CHANGED' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '                        if (operation.BodyWritten) return false;' ''
    }
    'MUT-CLOUD-CANCEL-CACHE' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '                if (BodyWritten)
                {
                    Pages.Pages.InvalidateReplayList();
                    InvalidateStats();
                }' ''
    }
    'MUT-CLOUD-CANCEL-GATE' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '            if (operation.IsDisposed) { error = "canceled"; return false; }' ''
    }
    'MUT-CLOUD-CANCEL-HASH' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'localWav, replay.KeybdSoundHash' 'operation.LocalWavSnapshot.Raw, replay.KeybdSoundHash'
    }
    'MUT-TOOLING-DEPLOY-COPY' {
        # 源码目录带方括号时，通配符复制会跳过真实产物。
        Backup 'repo:tools/deploy.ps1'
        ReplaceExact 'repo:tools/deploy.ps1' 'Copy-Item -LiteralPath $dll -Destination' 'Copy-Item -Path $dll -Destination'
    }
    'MUT-TOOLING-DEPLOY-CACHE' {
        # 缓存枚举必须在指定的目录中执行。
        Backup 'repo:tools/deploy.ps1'
        ReplaceExact 'repo:tools/deploy.ps1' 'Get-ChildItem -LiteralPath $assemblyDir' 'Get-ChildItem -Path $assemblyDir'
    }
    'MUT-TOOLING-DEPLOY-REMOVE' {
        # 删除枚举得到的文件时也不能把方括号解析成邻居路径。
        Backup 'repo:tools/deploy.ps1'
        ReplaceExact 'repo:tools/deploy.ps1' 'Remove-Item -LiteralPath $_.FullName' 'Remove-Item -Path $_.FullName'
    }
    'MUT-TOOLING-DEPLOY-LIST' {
        # Melon 的清单必须列出实际写入的数据目录。
        Backup 'repo:tools/deploy.ps1'
        ReplaceExact 'repo:tools/deploy.ps1' 'Get-ChildItem -LiteralPath $modDir' 'Get-ChildItem -Path $modDir'
    }
    'MUT-TOOLING-REGRESSION-LITERAL' {
        # 变异入口所在目录带方括号时仍能定位脚本。
        Backup 'repo:tools/mutate-regression.ps1'
        ReplaceExact 'repo:tools/mutate-regression.ps1' 'Test-Path -LiteralPath $mut -PathType Leaf' 'Test-Path $mut'
    }
    'MUT-TOOLING-MUT-RECEIPT' {
        # 保留中文旧回执的拒绝语义，避免夹具异常冒充检出。
        Backup 'repo:tools/mutate.ps1'
        ReplaceExact 'repo:tools/mutate.ps1' ('fixture failed:|' + '真实回放输入修复无法执行|') 'fixture failed:|'
    }
    'MUT-TOOLING-DEPLOY-REL-UMM' {
        # 进程目录可能与调用 PowerShell 的当前位置不同。
        Backup 'repo:tools/deploy.ps1'
        ReplaceExact 'repo:tools/deploy.ps1' '$explicitRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ModsRoot)' '$explicitRoot = [System.IO.Path]::GetFullPath($ModsRoot)'
    }
    'MUT-TOOLING-DEPLOY-REL-MELON' {
        # Melon 的显式参数和环境变量共用一个解析点。
        Backup 'repo:tools/deploy.ps1'
        ReplaceExact 'repo:tools/deploy.ps1' 'Root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($modsRoot)' 'Root = [System.IO.Path]::GetFullPath($modsRoot)'
    }
    'MUT-TOOLING-API-ROUTE' {
        # 原来的宽前缀会把 API1/2/3 分派到只验证渲染的入口。
        Backup 'repo:tools/mutate.ps1'
        ReplaceExact 'repo:tools/mutate.ps1' ('^MUT-AP' + '[0-9]+$') '^MUT-AP'
    }
    'MUT-AUDIT-OPEN-CUSTOM' {
        # 返回旧的单谱跳转路径，让上一关的名称和索引影响选关。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '                GCS.internalLevelName = null;
                GCS.customLevelIndex = 0;' ''
    }
    'MUT-AUDIT-TOAST-DURATION' {
        # 设置允许一秒，卡片层曾二次抬高下限。
        Backup 'Ui/Toast.cs'
        ReplaceExact 'Ui/Toast.cs' 'Mathf.Max(1f, seconds > 0f ? seconds : Life)' 'Mathf.Max(2f, seconds > 0f ? seconds : Life)'
    }
    'MUT-AUDIT-SAVE-SOUND' {
        # 将正常无声局和请求了录音却丢失音轨的局混为一谈。
        $save = 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        Backup $save
        ReplaceExact $save 'withSound && audioExpected && !data.KeybdAudio.HasData && WavPath == null' 'withSound && !data.KeybdAudio.HasData'
    }
    'MUT-AUDIT-START-REQUEST' {
        # 设备启动前遗漏请求，失败后没有时间戳可供保存判断。
        $file = 'Features/Replay/Patches/Patch_Playback.cs'
        Backup $file
        ReplaceExact $file 'if (keybdWanted) data.KeybdSoundRequested = true;' ''
    }
    'MUT-AUDIT-START-MISSING' {
        # 只认已经生成的音频元数据，短局起录失败会静默。
        $file = 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        Backup $file
        ReplaceExact $file 'data.KeybdSoundRequested || data.KeybdSoundStop != null' 'data.KeybdSoundStop != null'
    }
    'MUT-AUDIT-START-RESET' {
        # 上一局请求过音轨，下一局已关闭录音。
        $file = 'Features/Replay/Data/ReplayData.cs'
        Backup $file
        ReplaceExact $file 'KeybdSoundRequested = false;' ''
    }
    'MUT-AUDIT-START-DISABLE' {
        # 主动关闭时要撤销本局的请求标记。
        Backup 'State/AudioRecorder.cs'
        ReplaceExact 'State/AudioRecorder.cs' 'if (owner != null) owner.KeybdSoundRequested = false;' ''
    }
    'MUT-AUDIT-GETDATA-FALSE' {
        # 只处理反射异常会把 GetData 的失败返回当成成功采样。
        Backup 'State/AudioRecorder.cs'
        ReplaceExact 'State/AudioRecorder.cs' '                if (!(_getDataMethod.Invoke(clip, _getDataArgs) is bool readSucceeded) || !readSucceeded)
                    throw new IOException("AudioClip.GetData failed while reading microphone samples");' '                _getDataMethod.Invoke(clip, _getDataArgs);'
    }
    'MUT-AUDIT-COUNT-KEYS' {
        # 仅检查判定会放过超过解码器上限的按键列表。
        Backup $ENC
        ReplaceExact $ENC 'replay.KeyEvents.Count > ReplayConstants.MaxRecords || ' ''
    }
    'MUT-AUDIT-COUNT-HITS' {
        # 仅检查按键会放过超过解码器上限的判定列表。
        Backup $ENC
        ReplaceExact $ENC ' || replay.HitSnapshots.Count > ReplayConstants.MaxRecords' ''
    }
    'MUT-AUDIT-RECORD-BUDGET' {
        # 用单段条数代替总字节预算，恢复三个合法段合计超标的旧问题。
        Backup $ENC
        ReplaceExact $ENC 'if (excess > 0)' 'if (count > ReplayConstants.MaxRecords)'
    }
    'MUT-AUDIT-CURSOR-LIMIT' {
        # 旧写入器逐条输出，导致旧版读取器拒绝保存成功的长录制。
        Backup $ENC
        ReplaceExact $ENC 'int count = Math.Min(replay.CursorTrack.Count, ReplayConstants.MaxRecords);' 'int count = replay.CursorTrack.Count;'
    }
    'MUT-AUDIT-CURSOR-LEGACY' {
        # 修复前已经写出的完整超限轨迹仍需有界读取。
        Backup $DEC
        ReplaceExact $DEC 'ReadCount(r, MinCursorSampleBytes, maxStored)' 'ReadCount(r, MinCursorSampleBytes)'
    }
    'MUT-AUDIT-EVENT-REBIND' {
        # Decode 后遗留原检查器引用，编辑丢失。
        Backup 'Features/EffectRemover/EffectRemover.cs'
        ReplaceExact 'Features/EffectRemover/EffectRemover.cs' '                editorState?.Rebind();' ''
    }
    'MUT-AUDIT-CHECKPOINT-TAG' {
        $file = 'Features/EffectRemover/EffectRemover.cs'
        Backup $file
        ReplaceExact $file '            Add(condition.GetString("onCheckpointTag"));' ''
    }
    'MUT-AUDIT-START-RANGE' {
        # 将全程标记刷新推迟至区间校验之后。
        $lifecycle = 'Features/Replay/Patches/Patch_Lifecycle.cs'
        Backup $lifecycle
        $block = '            IsFullRun = data != null && data.StartTile.HasValue && data.EndTile.HasValue
                && data.StartTile == 0
                && fullRunTotal > 0
                && data.EndTile == fullRunTotal - 1;'
        ReplaceExact $lifecycle $block ''
        $anchor = '            SyncEditorNoFailButton();'
        ReplaceExact $lifecycle $anchor ($anchor + [Environment]::NewLine + $block)
    }
    'MUT-AUDIT-ASYNC-PAUSE' {
        # 旧暂停路径不记录时钟冻结边界。
        Backup 'Features/Replay/Patches/Patch_Lifecycle.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Lifecycle.cs' 'if (value) AsyncKeyRecorder.SetGameplayPaused(true);' ''
    }
    'MUT-AUDIT-KEYVIEWER-TAP' {
        # 轮询只看持键及预备阶段短按时会漏掉玩法短按。
        Backup 'Features/Replay/Runtime/KeyViewerBridge.cs'
        ReplaceExact 'Features/Replay/Runtime/KeyViewerBridge.cs' 'ManagedInput.IsHeldVk(index) || ManagedInput.WasPressedThisFrame(index)' 'ManagedInput.IsHeldVk(index) || ManagedInput.Countdown.WasPressed(index)'
    }
    'MUT-AUDIT-JRP-ANCHOR' {
        # 普通关捕获就绪时漏取锚点，雨滴退回墙钟。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        RenderOverlayCapture.PrimeAnchor();' ''
    }
    'MUT-AUDIT-RT-SNAPSHOT' {
        # 夺回相机时遗忘游戏新建的 RenderTexture。
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' '        restoreTarget = camera.targetTexture;' ''
    }
    'MUT-AUDIT-RT-OWNERSHIP' {
        # 最后一帧后游戏已重绑目标，收尾时仍覆盖它。
        $frameSource = 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        Backup $frameSource
        foreach ($camera in @('camStatic', 'camBackground', 'camMain')) {
            ReplaceExact $frameSource "if ($camera != null && $camera.targetTexture == texture)" "if ($camera != null)"
        }
    }
    # Keep the original selector names for existing regression jobs. Unity binds the
    # target before onPreCull, so these now exercise the preview's LateUpdate.
    'MUT-AUDIT-RT-PRECULL' {
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' 'if (IsCapturing) Source.ReclaimTargets();' ''
    }
    'MUT-AUDIT-RT-PRECULL-RELEASE' {
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' 'Object.Destroy(previewHost);' ''
    }
    'MUT-AUDIT-RT-PRECULL-GUARD' {
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' 'Source != null && !Source.targetsRestored && !Source.disposed' 'Source != null'
    }
    'MUT-AUDIT-RT-PRECULL-ISOLATION' {
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' 'CaptureTarget(camMain, ref oldMain);' 'CaptureTarget(scrCamera.instance.camobj, ref oldMain);'
    }
    # SWR01 / SRR01-SRR04: restore each recorded render/replay defect.
    'MUT-SW01' {
        Backup 'Features\VideoRender\Pipeline\VideoConverter.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoConverter.cs' '.Where(p => !RenderOutputCommit.IsStagingPath(p))' ''
    }
    'MUT-SW02' {
        Backup 'Features\Replay\Runtime\ReplayRecorder.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayRecorder.cs' 'var last = track[^1];' ("var last = track[^1];`n            if (Math.Abs(nx - last.X) < 1e-4f && Math.Abs(ny - last.Y) < 1e-4f)`n                return;")
    }
    'MUT-SW03' {
        Backup 'Pages\PlaybackPage.cs'
        ReplaceExact 'Pages\PlaybackPage.cs' 'KeySoundPlayer.ReplayVolumePercent(data, KeySoundPlayer.UseSynth),' '(data.KeybdPrefs.HasVolume ? Mathf.Clamp(data.KeybdPrefs.Volume, 0, 20) : Mathf.Clamp(KeybdSoundVolume, 0, 20)) * 10f,'
    }
    'MUT-SW04' {
        Backup 'Features\Replay\Runtime\ReplayManager.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayManager.cs' 'for (long i = 1; File.Exists(target); i++)' 'for (int i = 2; File.Exists(target) && i < 1000; i++)'
    }
    'MUT-SW05' {
        Backup 'Features\Replay\Runtime\ReplayAnalyzer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayAnalyzer.cs' 'if (GameCompat.AngleBoundary(GCS.difficulty, bpmTimesSpeed, pitch, marginScale,' 'if (GameCompat.AngleBoundary(GCS.difficulty, bpmTimesSpeed, pitch, 1.0,'
    }
    # LU01-LU05: unknown features, the game animation key, and three pointer paths.
    'MUT-SW06' {
        Backup 'Patch\Shared\SpectrePatchHub.cs'
        $guard = "            if (string.IsNullOrEmpty(feature) || !_specs.Any(s => s.FeatureParts != null`n                    && s.FeatureParts.Contains(feature)))`n                return false;"
        ReplaceExact 'Patch\Shared\SpectrePatchHub.cs' $guard ''
    }
    'MUT-SW07' {
        Backup 'Features\EffectRemover\EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\EffectRemover.cs' 'levelData.trackSettings["trackAnimation"] = TrackAnimationType.Fade;' 'levelData.trackSettings["trackAppearAnimation"] = TrackAnimationType.Fade;'
    }
    'MUT-SW08' {
        Backup 'Ui\Timeline\TimelineOverlay.cs'
        ReplaceExact 'Ui\Timeline\TimelineOverlay.cs' 'Vector2 delta = PointerDelta(_root.parent as RectTransform, _lastMouse, mouse);' 'Vector2 delta = mouse - _lastMouse;'
    }
    'MUT-SW09' {
        Backup 'Ui\Timeline\TimelineOverlay.cs'
        ReplaceExact 'Ui\Timeline\TimelineOverlay.cs' 'Vector2 rdelta = PointerDelta(_root.parent as RectTransform, _lastMouse, mouse);' 'Vector2 rdelta = mouse - _lastMouse;'
    }
    'MUT-SW10' {
        Backup 'Ui\Timeline\TimelineOverlay.cs'
        ReplaceExact 'Ui\Timeline\TimelineOverlay.cs' 'Vector2 delta = PointerDelta(_track, _lastMouse, mouse);' 'Vector2 delta = mouse - _lastMouse;'
    }
    'MUT-SW11' {
        Backup 'repo:tools\mutate.ps1'
        # TOOL-MUT-COMPLETION: former ExpectGreen accepted no red lines after a crash.
        ReplaceExact 'repo:tools\mutate.ps1' ('return $complete -and $reportedExit -eq $RunExit' + ' -and $exitMatchesAssertions -and -not $executionFailed') 'return $bad.Count -eq 0'
    }
    'MUT-SW12' {
        Backup 'repo:tools\SteamCloudProbe\Program.cs'
        ReplaceExact 'repo:tools\SteamCloudProbe\Program.cs' 'return failed == 0 ? 0 : 1;' 'return 0;'
    }
    'MUT-SW13' {
        Backup 'repo:tools\UiPreview\LocLanguageCheck.cs'
        ReplaceExact 'repo:tools\UiPreview\LocLanguageCheck.cs' 'if (!File.Exists(dll)) dll = legacy;' 'dll = legacy;'
    }
    'MUT-SW14' {
        Backup 'repo:tools\mutate.ps1'
        # TOOL-MUT-COMPLETION: restore the old BOM-less mutation writer.
        ReplaceAfter 'repo:tools\mutate.ps1' ('function Write' + 'LinesTo(') '$writeEncoding)' '$utf8)'
    }
    'MUT-TOOLING-I18NROOT' {
        Backup 'repo:tools\i18n\gen-locdata.py'
        ReplaceExact 'repo:tools\i18n\gen-locdata.py' 'ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), os.pardir, os.pardir))' 'ROOT = r"D:\Projects\SpectreReplay"'
    }
    'MUT-TOOLING-DUPREGEX' {
        Backup 'repo:tools\mutate.ps1'
        ReplaceExact 'repo:tools\mutate.ps1' '$__labels = @([regex]::Matches($__swBody, "''(MUT-[A-Za-z0-9-]+)''\s*\{") |' '$__labels = @([regex]::Matches($__swBody, "''(MUT-[A-Za-z0-9]+)''\s*\{") |'
    }
    'MUT-TOOLING-EMPTYFILTER' {
        Backup 'repo:tools\mutate-regression.ps1'
        ReplaceExact 'repo:tools\mutate-regression.ps1' 'if (@($all).Count -eq 0) {' 'if ($false) {'
    }
    'MUT-TOOLING-DEPLOYROOT' {
        Backup 'repo:tools\deploy.ps1'
        ReplaceExact 'repo:tools\deploy.ps1' '} elseif (-not [string]::IsNullOrWhiteSpace($ModsRoot)) {' '} elseif ($false) {'
    }
    'MUT-TOOLING-STEAMNAMES' {
        Backup 'repo:tools\SteamCloudProbe\Program.cs'
        ReplaceExact 'repo:tools\SteamCloudProbe\Program.cs' 'SteamAPI_Shutdown();
        return fail == 0 ? 0 : 1;
    }

    private static int CheckCloudState()' 'SteamAPI_Shutdown();
        return 0;
    }

    private static int CheckCloudState()'
    }
    'MUT-API-BLOCK-GENERATION' {
        Backup 'State\SpectreAPI.cs'
        ReplaceExact 'State\SpectreAPI.cs' 'if (generation != _playbackGeneration) return;' 'if (generation == _playbackGeneration) return;'
    }
    'MUT-VCONVERTENUM' {
        Backup 'Features\VideoRender\Pipeline\VideoConverter.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoConverter.cs' '        string[] files = Directory.EnumerateFiles(dir)
            .Where(p => VideoExtensions.Contains(Path.GetExtension(p).ToLowerInvariant()))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();' '        string[] files;
        try
        {
            files = Directory.EnumerateFiles(dir)
                .Where(p => VideoExtensions.Contains(Path.GetExtension(p).ToLowerInvariant()))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch { return; }'
    }
    'MUT-VCONVERTUI' {
        Backup 'Pages\RenderPage.cs'
        ReplaceExact 'Pages\RenderPage.cs' 'string summary = st.Error != null
                        ? st.Error.Message
                        : Loc.F("convert.done", st.Converted, st.Skipped, st.Failed);' 'string summary = Loc.F("convert.done", st.Converted, st.Skipped, st.Failed);'
    }
    'MUT-VOUTPUTDIR' {
        Backup 'Features\VideoRender\Pipeline\RenderOutputCommit.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderOutputCommit.cs' '    internal static bool PathOccupied(string path) => File.Exists(path) || Directory.Exists(path);' '    internal static bool PathOccupied(string path) => File.Exists(path);'
    }
    'MUT-RECORD-FAIL-CLOSED' {
        Backup 'Features\Replay\Patches\Patch_Recording.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Recording.cs' 'Debug.LogException(ex);
            // A recorder failure must not cancel the gameplay hit that entered this
            // prefix. Stop recording, then let the game''s original Hit run.
            return true;' 'Debug.LogException(ex);
            return false;'
    }
    'MUT-AUDIO-FAULT-POLL' {
        Backup 'State\AudioRecorder.cs'
        ReplaceExact 'State\AudioRecorder.cs' 'if (isRecording && !processingFailed) CaptureMicrophonePosition(force: false);' 'if (isRecording) CaptureMicrophonePosition(force: false);'
    }
    'MUT-AUDIO-FAULT-KEEP' {
        Backup 'State\AudioRecorder.cs'
        ReplaceExact 'State\AudioRecorder.cs' 'if (processingFailed)' 'if (false)'
    }
    'MUT-AUDIO-FAULT-TAIL' {
        Backup 'State\AudioRecorder.cs'
        ReplaceExact 'State\AudioRecorder.cs' 'if (!processingFailed)' 'if (true)'
    }
    'MUT-CF1' {
        # AC09：恢复 check-then-overwrite，发布瞬间出现的主体/WAV 被覆盖。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (AtomicFile.WriteNewAllBytes(path, bytes)) result.Restored++;' 'AtomicFile.WriteAllBytes(path, bytes); result.Restored++;'
    }
    'MUT-CF2' {
        # AC10：单份主体发布恢复覆盖写入，存在性检查之后出现的文件被替换。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'wrote = AtomicFile.WriteNewAllBytes(operation.LocalPath, operation.Body);' 'AtomicFile.WriteAllBytes(operation.LocalPath, operation.Body); wrote = true;'
    }
    'MUT-CF3' {
        # AC11：单份旁挂 WAV 恢复覆盖写入，竞态音频不能保全。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'else wavFetched = AtomicFile.WriteNewAllBytes(operation.LocalWavPath, operation.Wav);' 'else { AtomicFile.WriteAllBytes(operation.LocalWavPath, operation.Wav); wavFetched = true; }'
    }
    'MUT-CF4' {
        # F35：同步回填恢复覆盖语义，发布冲突不再返回 exists。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (!AtomicFile.WriteNewAllBytes(localPath, data))' 'AtomicFile.WriteAllBytes(localPath, data); if (!File.Exists(localPath))'
    }
    'MUT-CF5' {
        # F33/F34：上传按改名后的主体 basename 猜 WAV，而非共享元数据解析。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceAfter 'Features/Cloud/CloudReplay.cs' 'internal static bool CompleteUploadOne(' 'string wavName = SidecarWavFileName(replay);' 'string wavName = Path.GetFileNameWithoutExtension(localPath) + ".wav";'
    }
    'MUT-CF6' {
        # F38：云端删除按主体 basename 猜 WAV，漏删元数据指定音频并可能误删别份音频。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceAfter 'Features/Cloud/CloudReplay.cs' 'internal static bool CompleteDeleteOne(' 'string wavName = SidecarWavFileName(replay);' 'string wavName = Path.GetFileNameWithoutExtension(operation.Name) + ".wav";'
    }
    'MUT-CF7' {
        # AC12/AC13：单份下载恢复猜名，嵌入回放也会多取无关音频。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceAfter 'Features/Cloud/CloudReplay.cs' 'internal static bool CompleteDownloadOne(' 'operation.WavName = SidecarWavFileName(replay);' 'operation.WavName = Path.GetFileNameWithoutExtension(operation.LocalPath) + ".wav";'
    }
    'MUT-CF8' {
        # F36/F37：去特效预设恢复覆盖保存，已有文件及竞态新文件都被替换。
        Backup 'Features/EffectRemover/PresetFile.cs'
        ReplaceExact 'Features/EffectRemover/PresetFile.cs' 'if (File.Exists(path)) return false;' ''
        ReplaceExact 'Features/EffectRemover/PresetFile.cs' 'Write(path, data, overwrite: false);' 'Write(path, data, overwrite: true);'
    }
    'MUT-CF9' {
        # F30/R44：装载/卸载只取消捕获，等待起跑和待重试作业仍消费新回放。
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        Backup 'State/SpectreState.cs'
        ReplaceAfter 'Features/Replay/Runtime/ReplayManager.cs' 'internal static bool LoadReplay(out ReplayData replayData' 'VideoRender.ReplayInputInUse)' 'VideoRender.CaptureInProgress)'
        ReplaceAfter 'Features/Replay/Runtime/ReplayManager.cs' 'internal static bool LoadReplayFromMemory(out ReplayData replayData' 'VideoRender.ReplayInputInUse)' 'VideoRender.CaptureInProgress)'
        ReplaceExact 'State/SpectreState.cs' 'if (Features.VideoRender.VideoRender.ReplayInputInUse)' 'if (Features.VideoRender.VideoRender.CaptureInProgress)'
    }
    'MUT-CF10' {
        # AC14：本地回放在校验后消失时仍报告已存在，阻止用户从云端重新取回。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (operation.BodyExisted && !File.Exists(operation.LocalPath))' 'if (false)'
    }
    'MUT-CF11' {
        # F39：解码快照 A 后改读路径上的 B 上传，使校验元数据与云端主体错配。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceAfter 'Features/Cloud/CloudReplay.cs' 'internal static bool CompleteUploadOne(' 'SteamCloud.Upload(RemoteNameOf(remoteName), replayBytes, out error)' 'SteamCloud.UploadFile(RemoteNameOf(remoteName), localPath, out error)'
    }
    'MUT-CF12' {
        # F40：使用开始阶段的云端存在快照，异步等待期间被删除后不补传。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceAfter 'Features/Cloud/CloudReplay.cs' 'internal static bool CompleteUploadOne(' 'if (!SteamCloud.Exists(RemoteNameOf(remoteName)))' 'if (!operation.BodyAlreadyThere)'
    }
    'MUT-CF13' {
        # F41：不再确认当前云端本体仍等于解码时校验的版本，可能删掉另一份新回放。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceAfter 'Features/Cloud/CloudReplay.cs' 'internal static bool CompleteDeleteOne(' 'if (!BytesEqual(operation.Body, currentBody))' 'if (false)'
    }
    'MUT-CF14' {
        # F42：损坏云回放恢复为禁止删除，用户无法清理不可用条目。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceAfter 'Features/Cloud/CloudReplay.cs' 'internal static bool CompleteDeleteOne(' 'string wavName = replay == null ? null : SidecarWavFileName(replay);' 'string wavName = replay == null ? null : SidecarWavFileName(replay); if (replay == null) { error = "decode_failed"; return false; }'
    }
    'MUT-CF15' {
        # SU31：启动失败后遗留单文件操作所有权，后续删除、上传和载入均被拦截。
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' 'if (!started) FinishFileOperation(routine);' ''
    }
    'MUT-LC31' {
        # LC31：等待循环丢掉对象身份闸，新回放一旦起跑就被旧作业接管。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'if (!ReferenceEquals(sourceReplay, SpectreState.data))' 'if (sourceReplay == null)'
    }
    'MUT-LC32' {
        # 无选区时回退到第 0 砖，区间回放会在校验时被拒播。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'int first = Math.Max(0, replay?.StartTile ?? 0);' 'int first = 0;'
    }
    'MUT-LC32-SELECT' {
        # 即使选中了录制范围内的砖，也错误地强制跳回录像起点。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'if (selected >= first && selected <= last) return selected;' 'return first;'
    }
    'MUT-LC33' {
        # 把校验拒播也误报成等待超时。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'NotifyFailed(playbackRejectReason ?? (' 'NotifyFailed(('
    }
    'MUT-RWC1' {
        # RWC01: accepted manual starts must close the native window.
        Backup 'Pages/RenderPage.cs'
        ReplaceExact 'Pages/RenderPage.cs' '                if (Features.VideoRender.VideoRender.TryStartRender(
                        Features.VideoRender.VideoRender.RenderRange.FromTimeline()))
                    ModernSettingsWindow.CloseForRender();' '                Features.VideoRender.VideoRender.StartRender();'
    }
    'MUT-RWC2' {
        # RWC02: a refused start must not enqueue a close.
        Backup 'Pages/RenderPage.cs'
        ReplaceExact 'Pages/RenderPage.cs' "                if (Features.VideoRender.VideoRender.TryStartRender(`n                        Features.VideoRender.VideoRender.RenderRange.FromTimeline()))" "                Features.VideoRender.VideoRender.TryStartRender(`n                        Features.VideoRender.VideoRender.RenderRange.FromTimeline());"
    }
    'MUT-RWC3' {
        # RWC03: do not close synchronously inside the IMGUI callback.
        Backup 'Pages/RenderPage.cs'
        ReplaceExact 'Pages/RenderPage.cs' 'ModernSettingsWindow.CloseForRender();' 'ModernSettingsWindow.Close();'
    }
    'MUT-RWC4' {
        # RWC04: keep startup exceptions inside the settings callback.
        Backup 'Pages/RenderPage.cs'
        ReplaceExact 'Pages/RenderPage.cs' '                Debug.LogError("[SpectreReplay] 启动渲染失败：" + ex);' '                throw new InvalidOperationException("render UI escaped", ex);'
    }
    'MUT-RWC5' {
        # RWC05: keep the selected timeline range instead of silently rendering all.
        Backup 'Pages/RenderPage.cs'
        ReplaceExact 'Pages/RenderPage.cs' '                        Features.VideoRender.VideoRender.RenderRange.FromTimeline()))' '                        default))'
    }
    'MUT-DPH1' {
        # DPH01/DPH02: remove the hide after successful playback, including the death restart.
        Backup 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs'
        ReplaceExact 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs' '        scrDecorationManager.instance.ShowEmptyDecorations(false);' '        scrDecorationManager.instance.ShowEmptyDecorations(true);'
    }
    'MUT-DPH2' {
        # DPH04: rejected playback must not hide the editing placeholders.
        Backup 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs'
        ReplaceExact 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs' '        if (!__result || !(ADOBase.isLevelEditor || ADOBase.isScnGame)) return;' '        if (!(ADOBase.isLevelEditor || ADOBase.isScnGame)) return;'
    }
    'MUT-DPH3' {
        # DPH05: the compatibility fix must not affect unrelated scenes.
        Backup 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs'
        ReplaceExact 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs' '        if (!__result || !(ADOBase.isLevelEditor || ADOBase.isScnGame)) return;' '        if (!__result) return;'
    }
    'MUT-DPH4' {
        # DPH03: clearing every image would destroy real sprites and the error placeholder too.
        Backup 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs'
        ReplaceExact 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs' '        scrDecorationManager.instance.ShowEmptyDecorations(false);' '        foreach (scrDecoration decoration in scrDecorationManager.instance.allDecorations) { if (decoration is scrVisualDecoration visual) visual.spriteRenderer.sprite = null; }'
    }
    'MUT-DPH5' {
        # DPH06: a prefix would hide before the final native decoration reset overwrites it.
        Backup 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs'
        ReplaceExact 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs' '[SpectrePatch(typeof(scnGame), "Play", PatchType.Postfix, Feature = FeatureKeys.DecorationPlaceholders)]' '[SpectrePatch(typeof(scnGame), "Play", PatchType.Prefix, Feature = FeatureKeys.DecorationPlaceholders)]'
    }
    'MUT-DPH6' {
        # DPH07: preserve the previously enabled behavior for new/old configurations.
        Backup 'State/Settings.cs'
        ReplaceExact 'State/Settings.cs' 'public static bool FixEditorDecorationPlaceholders = true;' 'public static bool FixEditorDecorationPlaceholders = false;'
    }
    'MUT-DPH7' {
        # DPH08: the compatibility fix must not depend on the replay master switch.
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' '() => Settings.FixEditorDecorationPlaceholders);' '() => Settings.ReplayOn && Settings.FixEditorDecorationPlaceholders);'
    }
    'MUT-DPH8' {
        # DPH09/DPH10: changing the field alone does not save or refresh the patch hub.
        Backup 'Pages/AboutPage.cs'
        ReplaceExact 'Pages/AboutPage.cs' 'v => { Settings.FixEditorDecorationPlaceholders = v; Commit(); });' 'v => { Settings.FixEditorDecorationPlaceholders = v; });'
    }
    'MUT-DPH9' {
        # DPH09/DPH11: off must remain off after persistence.
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' 'FixEditorDecorationPlaceholders = Settings.FixEditorDecorationPlaceholders,' 'FixEditorDecorationPlaceholders = true,'
    }
    'MUT-DPH10' {
        # DPH11: the load mapping must apply the stored value.
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' 'Settings.FixEditorDecorationPlaceholders = sets.Value<bool?>("FixEditorDecorationPlaceholders") ?? Settings.FixEditorDecorationPlaceholders;' 'Settings.FixEditorDecorationPlaceholders = Settings.FixEditorDecorationPlaceholders;'
    }
    'MUT-DPH11' {
        # DPH12: a missing key must not override the existing default.
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' 'Settings.FixEditorDecorationPlaceholders = sets.Value<bool?>("FixEditorDecorationPlaceholders") ?? Settings.FixEditorDecorationPlaceholders;' 'Settings.FixEditorDecorationPlaceholders = sets.Value<bool?>("FixEditorDecorationPlaceholders") ?? false;'
    }
    'MUT-DPH12' {
        # DPH09: restore the old always-on behavior to prove the off switch is enforced.
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' '() => Settings.FixEditorDecorationPlaceholders);' '() => true);'
    }
    'MUT-DPH13' {
        # DPH13/DPH14: restore the editor-only guard, excluding standalone first Play/restart.
        Backup 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs'
        ReplaceExact 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs' '        if (!__result || !(ADOBase.isLevelEditor || ADOBase.isScnGame)) return;' '        if (!__result || !ADOBase.isLevelEditor) return;'
    }
    'MUT-DPH14' {
        # DPH15: accidentally apply the rejected-Play check only to the editor.
        Backup 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs'
        ReplaceExact 'Features/Compat/Patches/Patch_DecorationPlaceholders.cs' '        if (!__result || !(ADOBase.isLevelEditor || ADOBase.isScnGame)) return;' '        if ((!__result && ADOBase.isLevelEditor) || !(ADOBase.isLevelEditor || ADOBase.isScnGame)) return;'
    }
    'MUT-DPH15' {
        # DPH16: standalone playback must not bypass the saved compatibility switch.
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' '() => Settings.FixEditorDecorationPlaceholders);' '() => ADOBase.isScnGame || Settings.FixEditorDecorationPlaceholders);'
    }
    # 无操作对照：只把一行注释改个说法，语义完全不变。它用来证明这套
    # 流程本身不会"无论如何都红"——如果连它都红，说明闸门或变异器件坏了，
    # 那 P1~P4 的红也不能当作证据。
    'MUT-P0' {
        Backup 'Ui/Loc.cs'
        ReplaceExact 'Ui/Loc.cs' '    /// 界面文案。14 种语言，按游戏语言自动选。' '    /// 界面文案。14 种语言，随游戏语言自动选择。'
    }
    # Loc.cs / LocalizationManager.cs 在主检查里整文件豁免，所以藏在这两个文件里的
    # 界面中文必须有独立判据。这条变异把修复退回旧样子：Hint 从文案表键改回中文常量。
    'MUT-P5' {
        Backup $LOC
        ReplaceExact $LOC 'internal static string Hint => T("ui.hint");' 'internal const string Hint = "F9 开关界面 · ESC 关闭";'
    }
    # 运行时文案键检查（LocRuntimeCheck）的自证：删掉**某一个语言**里的一条键。
    # 选中德语那一条，因为它是文件里最后一份，DeleteLine 只删这一行不会误伤别处。
    # 这类缺陷在中文/英文环境下永远看不见（只有把游戏切成德语的玩家会看到原始键名），
    # 正是最该由闸门兜住、而旧闸门完全没覆盖的一类。
    'MUT-P6' {
        Backup $LMMGR
        ReplaceExact $LMMGR '["rendervideo.disabled"] = "Die Videoaufnahme ist in den Einstellungen deaktiviert",' '["rendervideo.disabled_REMOVED"] = "Die Videoaufnahme ist in den Einstellungen deaktiviert",'
    }
    # 表对账的自证：只删中文表里的一条键（英文表留着）。
    # 这模拟的是“改中文文案时手滑删了一行”“新键只加到了英文表”这类真实漂移。
    'MUT-P7' {
        # **锚点必须选一个"全文件只出现一次"的字面量。**
        # 2026-10-19 文案表搬进 LocData.cs（14 语言 × N 键的字典字面量）之后，
        # 原先那句 `{ "render.progress", "进度" },` 的形态已经不存在了——现在长这样：
        # `["page.record"] = "录制",`，而且**同名键在 14 个语言块里各出现一次**。
        # 拿通用键做锚点会让 ReplaceExact 的"命中必须恰好 1 次"直接抛，
        # 变异体连跑都跑不起来，那会被误判成"变异没被检出"、冤枉判据。
        #
        # 所以锚在**中文块第一条键**上：`["page.record"] = "录制",` 里的中文值
        # 只出现在 zh 块（繁中写「錄製」、日文写「録画」），全文件唯一。
        Backup $LOC
        ReplaceExact $LOC '["page.record"] = "录制",' '["page.record_REMOVED"] = "录制",'
    }
    'MUT-P1' {
        Backup $ENC
        $ls = Lines $ENC
        $o1 = $ls | Select-String -SimpleMatch 'WriteStr(w, m.SongName);' | Select-Object -First 1
        $o2 = $ls | Select-String -SimpleMatch 'WriteStr(w, m.ArtistName);' | Select-Object -First 1
        if (-not $o1 -or -not $o2) { throw 'MUT-P1：找不到 SongName/ArtistName 写入' }
        $i1 = $o1.LineNumber - 1; $i2 = $o2.LineNumber - 1
        $tmp = $ls[$i1]
        $ls[$i1] = $ls[$i2]
        $ls[$i2] = $tmp
        SetLines $ENC $ls
    }
    'MUT-P2' {
        Backup $DEC
        ReplaceExact $DEC '        if (raw > maxByStream)' '        if (false && raw > maxByStream)'
    }
    'MUT-P3' {
        Backup $LOC
        ReplaceExact $LOC '{ "ui.nokey", "Not bound" },' '{ "ui.noKey", "Not bound" },'
    }
    'MUT-P4' {
        Backup $ONGUI
        ReplaceExact $ONGUI 'GUILayout.Label(text, Gui.NoteStyle, GUILayout.ExpandWidth(true));' 'GUILayout.Label("渲染中", Gui.NoteStyle, GUILayout.ExpandWidth(true));'
    }
    # ── 移植完整性（PortedCompletenessCheck）的自证 ──────────────────────
    #
    # 这一组把三个真缺口逐个退回"未接上"的旧样子。它们都是同一类形态：
    # 数据类搬过来了、喂它的代码没搬 —— 编译通过、闸门（在加这组断言之前）全绿，
    # 而功能对玩家等于不存在。
    'MUT-P9' {
        # ③：只删 Analyzer 的调用点，保留补丁 —— 证明判据盯的是调用点而非声明。
        # 只数**代码行**：方法名在注释里也出现（"为什么要在这里动手"那段），
        # 按裸文本匹配会命中 2 次，而第二处是注释，删不到真正的调用。
        Backup 'Pages\Pages.cs'
        $ls = Lines 'Pages\Pages.cs'
        $n = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            $t = $ls[$i].TrimStart()
            if ($t.StartsWith('//') -or $t.StartsWith('*')) { continue }
            if ($ls[$i] -match 'ReplayAnalyzer\.Analyze') { $ls[$i] = '                rep = null;'; $n++ }
        }
        if ($n -ne 1) { throw "MUT-P9：代码行里 Analyze 命中 $n 次（应为 1）" }
        SetLines 'Pages\Pages.cs' $ls
    }
    'MUT-P10' {
        # ④：只删 DescribeEncoder 的调用点 —— NVENC 降级回到"界面上看不见"。
        # 同 P9：只数代码行（注释里也提了这个方法名）。
        Backup 'Pages\Pages.cs'
        $ls = Lines 'Pages\Pages.cs'
        $n = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            $t = $ls[$i].TrimStart()
            if ($t.StartsWith('//') -or $t.StartsWith('*')) { continue }
            if ($ls[$i] -match 'VideoEncoder\.DescribeEncoder') { $ls[$i] = '                name = "";'; $n++ }
        }
        if ($n -ne 1) { throw "MUT-P10：代码行里 DescribeEncoder 命中 $n 次（应为 1）" }
        SetLines 'Pages\Pages.cs' $ls
    }
    'MUT-P11' {
        # ⑤：装弹后不告诉玩家"要重开才会播" —— 本轮修的第二个真 bug。
        #    点「回放」只把 PlayMode 置真，真正启动要等 Start_Rewind（重开/进关），
        #    而原来只弹一句 status.loaded（"已载入"），读起来像已经开始了。
        #    退回旧样子：把 playback.ready 的引用换成一个与状态无关的键。
        Backup 'Pages\Pages.cs'
        $ls = Lines 'Pages\Pages.cs'
        $n = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            $t = $ls[$i].TrimStart()
            if ($t.StartsWith('//') -or $t.StartsWith('*')) { continue }
            if ($ls[$i] -match 'Loc\.F\("playback\.ready"') { $ls[$i] = $ls[$i] -replace 'playback\.ready', 'playback.idle'; $n++ }
        }
        if ($n -ne 1) { throw "MUT-P11：代码行里 playback.ready 命中 $n 次（应为 1）" }
        SetLines 'Pages\Pages.cs' $ls
    }
    'MUT-P12' {
        # ⑪b：把"更改保存目录"的控件删掉，退回**只读展示**。
        #    这是本行的原始形态：界面**看着有这一项**（有一行 Gui.KeyValue 把路径
        #    摆出来），却没有任何控件能改它。Must 判据是 Loc 键出现在代码行里，
        #    所以要把 Modern/Legacy 双分支的两处键全换成别的键才真正复现"控件不再存在"
        #    （只改一处的话，另一处会让判据假绿）。
        #    注意不能改成 record.savedir（那是标签自己的键，仍然合法存在），
        #    否则判据看着有键、实际是标签的——那就成了同义反复。
        Backup 'Pages\Pages.cs'
        $ls = Lines 'Pages\Pages.cs'
        $n = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            $t = $ls[$i].TrimStart()
            if ($t.StartsWith('//') -or $t.StartsWith('*')) { continue }
            if ($ls[$i] -match 'record\.changedir') {
                $ls[$i] = $ls[$i] -replace 'record\.changedir', 'record.savedir.pick'
                $n++
            }
        }
        if ($n -ne 2) { throw "MUT-P12：代码行里 record.changedir 命中 $n 次（应为 2）" }
        SetLines 'Pages\Pages.cs' $ls
    }
    'MUT-P13' {
        # ⑪：把 SavePath 的真消费方改掉（SpectreState 不再按它写回放），
        #     于是保存目录变成"有字段、有界面、但写到哪里都不影响"。
        #     复现的是 ⑪ 判据里"有真消费方"那一半。
        #    **必须把全部消费点一起改掉**：判据是"符号在该文件里出现过"，只改一处
        #    的话其余几处（tmp.wav 的写入与改名、备份 wav 的取源路径）还留着
        #    Settings.SavePath，断言照样绿——那这条变异就证明不了判据。
        #    计数随消费点增长：原为 3 处，加了"备份目录也要带同名 wav"后是 4 处。
        #    **新增一处消费点就要把这里的期望数一起加**，否则变异会以"锚点命中
        #    次数不符"自毁（exit=2），回归里表现为"变异自身失效"而不是"假绿"。
        Backup 'State\SpectreState.cs'
        $ls = Lines 'State\SpectreState.cs'
        $n = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            $t = $ls[$i].TrimStart()
            if ($t.StartsWith('//') -or $t.StartsWith('*')) { continue }
            if ($ls[$i] -match 'Settings\.SavePath') {
                $ls[$i] = $ls[$i] -replace 'Settings\.SavePath', 'Main.Loader.Path'
                $n++
            }
        }
        if ($n -ne 4) { throw "MUT-P13：代码行里 Settings.SavePath 命中 $n 次（应为 4）" }
        SetLines 'State\SpectreState.cs' $ls
    }
    'MUT-U6' {
        # ④：在 IMGUI 同步弹出回放目录选择框。
        Backup 'Pages/RecordPage.cs'
        ReplaceExact 'Pages/RecordPage.cs' 'MainThread.Defer(() => PickSaveDirDeferred(version));' 'PickSaveDirDeferred(version);'
    }
    'MUT-U6S' {
        Backup 'Pages/KeySoundsPage.cs'
        ReplaceExact 'Pages/KeySoundsPage.cs' 'MainThread.Defer(() => PickSoundFolderDeferred(version));' 'PickSoundFolderDeferred(version);'
    }
    'MUT-U7' {
        # ④b：渲染输出目录的入口同样需要延迟到 Update。
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' 'MainThread.Defer(() => PickOutDirDeferred(version));' 'PickOutDirDeferred(version);'
    }
    'MUT-U8' {
        # ⑤：把输入框底色改回**比卡片更暗**——就是 2026-10-12 用户报「键控还是黑的」
        #     的真实原因。控件确实是自绘的（占位文案都画得出来），错的是颜色：
        #     凹槽不比平面亮，看着仍是个黑洞。
        #     这一条能成立是因为该缺陷**在算术上可判**（Rec.709 亮度比较），
        #     所以判据 ⑤ 必须因此变红。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' 'internal static readonly Color FieldBg = new Color(0.21f, 0.24f, 0.30f, 1f);' 'internal static readonly Color FieldBg = new Color(0.07f, 0.08f, 0.11f, 1f);'
    }
    'MUT-U9' {
        # ⑥c：把按钮的自定义样式**去掉**，退回吃内建皮肤（= 用户看到的"原生控件"）。
        #    注意这**不是**"改用 GUILayout.Button"——参考实现 ADOFAIMacro 也在用
        #    内建 Button，只是传了带圆角贴图的 GUIStyle（UIUtils.cs:326/674）。
        #    所以缺陷形态是"没传样式"，变异体也必须照这个形状注入。
        #    **按钮调用跨行且 ButtonW 也传了 Gui.ButtonStyle**：ButtonsUseCustomStyle
        #    会从 GUILayout.Button( 起往后扫 3 行找 Gui.*Style，若只改按钮参数行而不改
        #    紧随其后的 Gui.ButtonW(..., Gui.ButtonStyle, ...) 测量行，判据仍会被第二行
        #    骗过（假绿）。用 recStopLabel 这一唯一按钮组的两处精确锚点一并改为 GUIStyle.none。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' '                if (GUILayout.Button(recStopLabel, Gui.ButtonStyle,' '                if (GUILayout.Button(recStopLabel, GUIStyle.none,'
        ReplaceExact 'Pages\Pages.cs' '                        GUILayout.Width(Gui.ButtonW(recStopLabel, Gui.ButtonStyle, 140f)),' '                        GUILayout.Width(Gui.ButtonW(recStopLabel, GUIStyle.none, 140f)),'
    }
    'MUT-U10' {
        # ⑥b：滑条退回内建 HorizontalSlider（轨道/滑块贴图来自内建皮肤，
        #      UMM 只改它的 fixedHeight/border/padding/margin、从不换贴图）。
        Backup 'Ui\OnGui.cs'
        ReplaceExact 'Ui\OnGui.cs' '            float now = Gui.Slider(track, value, min, max);' '            float now = GUILayout.HorizontalSlider(value, min, max, GUILayout.Width(Gui.CtrlW));'
    }
    'MUT-U11' {
        # ⑥d：把圆角贴图的缓存命中判据改成**永假**（每帧重建贴图）。
        #     Unity 贴图不受 GC 管理，控件每帧重画 ⇒ 持续泄漏显存。
        #
        #    两个约束（都是本项目踩过的）：
        #      ① ReplaceExact 是**逐行** .Contains，锚点必须是单行——
        #         写成多行字符串永远命中 0 次、脚本自己 throw。
        #      ② 条件不能写成字面 `false`：那会让 `return hit;` 成为不可达代码
        #         （CS0162），若开了 warnings-as-errors 就变成"编译不过"而非
        #         "被断言抓到"。用编译器证明不了的永假条件，语义等价又干净。
        #      `hit` 是 out 参数，无论条件真假都被赋值，不会有未赋值错误。
        Backup 'Ui\RoundedTex.cs'
        ReplaceExact 'Ui\RoundedTex.cs' `
            '            if (Cache.TryGetValue(key, out Texture2D hit) && hit != null)' `
            '            if (key.W == -1)'
    }
    'MUT-U12' {
        # ⑩：滑条右侧退回**只读显示**——正是用户 2026-10-17 要求改掉的那个形态。
        #     做法：把自绘输入的 Draw 换成 GUILayout.Label（只读），同时保留
        #     后面的提交逻辑不管（判据只看 RowSlider 体内还有没有 .Draw）。
        #     **为什么这条是本条的"正确变异形状"**：缺陷是"数值不可编辑"，
        #     而"不可编辑"最朴素的复现就是把控件换回 Label——不是删掉整段。
        Backup 'Ui\OnGui.cs'
        ReplaceExact 'Ui\OnGui.cs' `
            '            bool commit = st.Draw(field, Gui.LabelStyle, "", out canceled);' `
            '            GUILayout.Label(st.Text, Gui.LabelStyle, GUILayout.Width(FieldW)); bool commit = false; canceled = false;'
    }
    'MUT-U13' {
        # ⑪：滑条丢掉 hover 判定（把 hot 写死 false）。
        #     形态对准判据：判据要求 RowSlider/Slider 体内**同时**有 Hover( 与
        #     hover 色。这条只干掉"判鼠标位置"那一半——留下的 hover 色恒不生效。
        #     **不能只删颜色**：那样判据也红，但红的原因不是"没做 hover"，
        #     而是"没做完 hover"，两种形态要各有一条变异才分得清。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' `
            '                bool hot = !IsDim && (Hover(track) || GUIUtility.hotControl == id);' `
            '                bool hot = false;'
    }
    'MUT-U14' {
        # ⑪b：开关丢掉 hover（只留非悬停色）。同 U13，钉的是"判了没换色"
        #      的另一半。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' `
            '            bool hot = !IsDim && Hover(track);' `
            '            bool hot = false;'
    }
    'MUT-U24' {
        # ⑫h：异步输入开关不读游戏侧状态（退回'有开关但没效果'的形态）。
        #      做法：把游戏侧判据换成读我们自己的设置值——编译照样过、
        #      提示照样画，但游戏侧没开时玩家永远不知道为什么。
        #      用唯一行做锚：RDC.useAsyncInput 在 Pages.cs 只出现一次。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' '                gameOn = RDC.useAsyncInput;' '                gameOn = GetDataFromAsyncInput;'
    }
    'MUT-U32' {
        # (4) 滑条那行不再登记说明(只删一处：其余四处仍在，整文件搜 Tip( 的假判据会绿)。
        # **两行一起删**：这条调用跨两行，只删首行会留下孤立的续行，括号深度
        # 从此错位，HardTextCheck 的 Debug.Log 记账跟着失效，误报两条不存在的
        # 硬编码中文(实测)。也不能写成 Gui.Tip2(...)：那是编译错误，证明的是
        # '编译不过'而不是'被判据抓到'。
        Backup 'Ui\OnGui.cs'
        $ls = Lines 'Ui\OnGui.cs'
        $n = 0
        $out2 = New-Object 'Collections.Generic.List[string]'
        $skip = 0
        foreach ($ln in $ls) {
            if ($skip -gt 0) { $skip--; $n++; continue }
            if ($ln.Contains('Gui.Tip(new Rect(track.x - LabelW, track.y,')) { $skip = 1; $n++; continue }
            $out2.Add($ln)
        }
        if ($n -ne 2) { throw ('MUT-U32 unexpected count=' + $n) }
        SetLines 'Ui\OnGui.cs' $out2.ToArray()
    }
    'MUT-U33' {
        # ⑬f：仅删 RowHotkey 经典布局的行距，其余行助手仍保留。
        # 捕获逻辑已拆到 CaptureKey，不能再依赖它紧邻 RowGap 的旧双锚。
        Backup 'Ui\OnGui.cs'
        ReplaceAfter 'Ui\OnGui.cs' 'internal static void RowHotkey(' 'RowGap();' ''
    }
    'MUT-U34' {
        # ⑯：去特效总开关退回上游的默认开。
        #      判据必须因此变红——它改的是**关卡内容本身**，默认开意味着
        #      "只想录一局"的人一进关就看到被摘干净的谱面。
        #      **注意这条变异的形态**：只把 false 改回 true，行首那截
        #      `public static bool EffectRemoverOn` 一个字节都没动。
        #      所以判"EffectRemoverOn 出现过"的假判据在它面前照样绿，
        #      必须判等号右边的值。
        Backup 'State\Settings.cs'
        ReplaceExact 'State\Settings.cs' 'public static bool EffectRemoverOn = false;' 'public static bool EffectRemoverOn = true;'
    }
    'MUT-U35' {
        # ⑰：把关卡文案改回「允许覆盖存档」（就是用户报的那句原文）。
        #      判据必须因此变红。同样，键名 effects.enablesave 没动，
        #      只有中文值变——判键名存在与否的假判据抓不到。
        Backup 'Ui\Loc.cs'
        ReplaceExact 'Ui\Loc.cs' '{ "effects.enablesave", "允许覆盖关卡" },' '{ "effects.enablesave", "允许覆盖存档" },'
    }
    'MUT-U36' {
        # ⑱b：只把去特效**其中一个**子分组的收尾实参删掉（退回"不挂总开关"）。
        #      判据必须因此变红。
        #      **这条变异特意只改六组里的一组**：若判据写成"全文件出现过
        #      }, EffectRemoverOn);"，另外五份会让它照样绿——那正是本变异
        #      要暴露的假判据形态。
        Backup 'Pages\Pages.cs'
        # **锚不接受多行**（ReplaceExact 是逐行 Contains），而这一行在文件里
        # 出现 6 次。所以用 Lines 定位：找 effects.decor.note 的下一行。
        $ls = Lines 'Pages\Pages.cs'
        $hit = -1
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i].Trim() -eq 'OnGui.Note("effects.decor.note");') { $hit = $i + 1; break }
        }
        if ($hit -lt 0) { throw 'MUT-U36 unexpected count=-1（找不到 effects.decor.note）' }
        if ($ls[$hit].Trim() -ne '}, EffectRemoverOn);') { throw ('MUT-U36 anchor mismatch: ' + $ls[$hit].Trim()) }
        $ls[$hit] = '            });'
        SetLines 'Pages\Pages.cs' $ls
    }
    'MUT-U37' {
        # ⑱c：录制页某一行保存策略的末参删掉（只删一行，其余八行仍在）。
        #      同样只动一行，专门暴露"数出现过"的假判据。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'OnGui.Row("record.failsave", FailSave, v => { FailSave = v; Commit(); }, ReplayOn);' 'OnGui.Row("record.failsave", FailSave, v => { FailSave = v; Commit(); });'
    }
    'MUT-U38' {
        # ⑱d：渲染参数整块的 Dim 去掉（退回"总开关关了照样能调"）。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' '            Gui.Dim(!RenderOn, DrawRenderOptions);' '            DrawRenderOptions();'
    }
    'MUT-U39' {
        # ⑱e 让音量滑块始终启用，偏移仍挂录音开关。跳过回调内的多行调用。
        Backup 'Pages/RecordPage.cs'
        ReplaceAfter 'Pages/RecordPage.cs' 'OnGui.RowSlider("record.keybd.volume"' 'KeybdSoundRecordActive);' 'true);'
    }
    'MUT-U26' {
        # (1)(2)只留 1 个都算没做。删掉某条 .tip 中文表项。
        Backup 'Ui\Loc.cs'
        ReplaceExact 'Ui\Loc.cs' ('{ "render.fps.tip", "成片帧率。越高越流畅，渲染耗时按比例增长。" },') ('')
    }
    'MUT-U27' {
        # (2) 只删英文表项(中英漂移)。
        Backup 'Ui\Loc.cs'
        ReplaceExact 'Ui\Loc.cs' ('{ "render.fps.tip", "Output framerate. Higher means smoother, and render time grows proportionally." },') ('')
    }
    'MUT-U28' {
        # (3) 删掉整段说明框绘制(内容齐但接线断)。
        Backup 'Ui\OnGui.cs'
        ReplaceExact 'Ui\OnGui.cs' ('            Gui.DrawTooltip();') ('')
    }
    'MUT-U29' {
        # (3) 把清空挪到页末(等价于没清空：本帧登记完好清掉)。
        Backup 'Ui\OnGui.cs'
        ReplaceExact 'Ui\OnGui.cs' ('            Gui.ResetTips();') ('')
    }
    'MUT-U30' {
        # (1) 开关不再登记说明。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' ('            Tip(RowHit(track, LabelW), labelKey);') ('')
    }
    'MUT-U31' {
        # (5) 说明框改成 Layout 趟也画。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' ('            if (Event.current.type != EventType.Repaint)') ('            if (false)')
    }
    'MUT-U48' {
        # ㊱：_label 退回继承 UMM 的 Overflow——长文字重新开始往矩形外画，
        #     被同排后画的控件盖住（2026-10-29 用户截图的根因）。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' ('_label = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip };') ('_label = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft };')
    }
    'MUT-U49' {
        # ㊲：顶栏状态徽章退回写死 122×20——长状态句从胶囊两边溢出。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' ('Rect b = new Rect(r.x + r.width - bw - 10f, r.y + 13f, bw, 20f);') ('Rect b = new Rect(r.x + r.width - 132f, r.y + 13f, 122f, 20f);')
    }
    'MUT-U50' {
        # ㊳：Delete 按钮宽度退回写死 56——英文下词被折成两行，22px 高的
        #     按钮装不下，字被拦腰裁断（2026-10-30 用户截图）。
        Backup 'Ui\OnGui.cs'
        ReplaceExact 'Ui\OnGui.cs' ('                    GUILayout.Width(Gui.ButtonW(deleteLabel, Gui.QuietButtonStyle, 56f)),') ('                    GUILayout.Width(56f),')
    }
    'MUT-U51' {
        # ⑪c：镜像门退回无条件互斥——异步开着时镜像整个没效果
        #     （2026-10-30 用户反馈的原缺陷），且「抑制补丁挂载」退路消失。
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayPlayer.cs' ('        bool sendInput = ManagedInput.Mirror && (!asyncInject || suppressorArmed);') ('        bool sendInput = ManagedInput.Mirror && !asyncInject;')
    }
    'MUT-U52' {
        # ⑪c/㊵b：隔离前缀不吞事件——return false 换成 return true，
        #     物理键盘（镜像回声 / kv 再注入 / 实键）照旧直达判定，
        #     概率性多判定回归（2026-10-31 用户实测的第二版原缺陷）。
        Backup 'Features\Replay\Patches\Patch_MirrorEchoSuppressor.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_MirrorEchoSuppressor.cs' ('        return false;') ('        return true;')
    }
    'MUT-U53' {
        # ㊴a：纯净相机不再启用第三方画布 opt-in——SpectreAPI 登记的画布
        #     进不了纯净相机成片。
        Backup 'Features\VideoRender\Pipeline\VideoFrameSource.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoFrameSource.cs' ('            RenderOverlayCapture.InstallCameraCapture(cam.camobj);') ('')
    }
    'MUT-U54' {
        # ㊴a：帧源不再调雨滴时钟换轨——「游戏画面」成片里雨速全错
        #     （0.1.6 用户反馈的原缺陷）。
        Backup 'Features\VideoRender\Pipeline\VideoFrameSource.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoFrameSource.cs' '            RenderOverlayCapture.InstallClockOverride(overlayExcludeTypes);' ''
    }
    'MUT-U55' {
        # ㊴c：雨滴时钟不再换轨虚拟钟——画布进片了，雨滴仍吃墙钟，
        #     慢放视频里全是快放废片。
        Backup 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs' ('            PatchManager.RegisterManualPrefix(clockTarget, clockPrefix);') ('')
    }
    'MUT-U56' {
        # ㊵：SpectreAPI 门面只加方法不转发——其它 mod 登记了画布也进不了片
        #     （「有开关、没实现」的 API 版）。
        Backup 'State\SpectreAPI.cs'
        ReplaceExact 'State\SpectreAPI.cs' ('        => Features.VideoRender.RenderOverlayCapture.RegisterExternal(canvas);') ('        => Features.VideoRender.RenderOverlayCapture.RegisterExternal(null);')
    }
    'MUT-U57' {
        # ㊵b：Esc 例外被拆——全吞设计的唯一放行键悄悄消失，回放期
        #     暂停失灵（玩家只能 Alt+F4）。
        Backup 'Features\Replay\Patches\Patch_MirrorEchoSuppressor.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_MirrorEchoSuppressor.cs' ('        if (!SpectreReplay.SpectreState.is_playing || ev.Key == PauseKey)') ('        if (!SpectreReplay.SpectreState.is_playing || ev.Key == 999)')
    }
    'MUT-U58' {
        # ㊶：data_empty 的 Warning 类型被摘——错误提示重新顶着绿色
        #     对勾出场（2026-10-31 用户实测的原缺陷）。两处同文本仅缩进
        #     不同，Contains 锚点必命中 2 行，ReplaceExact 的唯一性约束
        #     过不去——这里用 Lines/SetLines 一并退化（断言钉的就是 2 处）。
        Backup 'Features\Replay\Patches\Patch_Playback.cs'
        $ls = Lines 'Features\Replay\Patches\Patch_Playback.cs'
        $hit = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i].Contains('GetLocalizedText("note.data_empty"), type: NotifType.Warning)')) {
                $ls[$i] = $ls[$i].Replace(', type: NotifType.Warning)', ')')
                $hit++
            }
        }
        if ($hit -ne 2) { throw ('MUT-U58 预期命中 2 处，实际 ' + $hit) }
        SetLines 'Features\Replay\Patches\Patch_Playback.cs' $ls
    }
    'MUT-U59' {
        # ㊷：录制诊断被掏空——玩家不匹配门的现场日志换成长度相仿的
        #     无信息串，坏回放再出现时日志里没有可判定的嫌疑人。
        Backup 'Features\Replay\Patches\Patch_Recording.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Recording.cs' ('Debug.Log("[SpectreReplay] 录制诊断：命中被跳过——命中玩家 #"') ('Debug.Log("[SpectreReplay] X"')
    }
    'MUT-U60' {
        # ㊸a：录制前核对被拆——JALib 摘掉 Hit 前缀时无人补挂，
        #     HitSnapshots=0 的坏回放整批复发。调用跨三行，逐行拆除。
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' ('            SpectrePatchHub.EnsureApplied("before-record",') ('')
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' ('                typeof(Patch_Hit), typeof(Patch_UpdateInputConsumeAsync),') ('')
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' ('                typeof(Patch_PlayerControlUpdate), typeof(Patch_Won_Update));') ('')
    }
    'MUT-U61' {
        # ㊸b：核对变成永远「在列」——账面缺失也视而不见，补挂路径成死码。
        Backup 'Patch\Shared\SpectrePatchHub.cs'
        ReplaceExact 'Patch\Shared\SpectrePatchHub.cs' ('bool present = InfoContains(info, s.Attr.PatchType, s.PatchMethod);') ('bool present = true;')
    }
    'MUT-U62' {
        # ㊹：录制启动不再戳 StartTime/SpVersion——「录制开始」「游戏版本」
        #     整列退回 (无)/空（2026-11-01 用户两张截图的原缺陷）。
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' ('            data.StartTime = DateTimeOffset.UtcNow;') ('')
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' ('            data.SpVersion = SpectrePatchHub.Release > 0 ? "r" + SpectrePatchHub.Release : "";') ('')
    }
    'MUT-U63' {
        # ⑺/㊹：FromReplayData 不再搬运 StartTime——录制侧戳了也进不了文件，
        #     往返测试当场红。
        Backup 'Features\Replay\Codec\ReplayDecoder.cs'
        ReplaceExact 'Features\Replay\Codec\ReplayDecoder.cs' ('        m.StartTime = replayData.StartTime;') ('')
    }
    'MUT-U64' {
        # ㊺a：录制不再算结构校验——新回放整批没有字段，事件表改动重新盲区。
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' ('            data.StructureHash = ComputeFloorStructureHash();') ('')
    }
    'MUT-U65' {
        # ㊺b：播放不再比对结构校验——字段在也当没看见，照播错位谱面。
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' ('                if (data.StructureHash.HasValue)') ('                if (false)')
    }
    'MUT-U66' {
        # ⑻：编码器不再写结构校验段——录制侧算了个寂寞，文件里没有。
        Backup 'Features\Replay\Codec\ReplayEncoder.cs'
        ReplaceExact 'Features/Replay/Codec/ReplayEncoder.cs' 'WriteStructureHash(writer, replay.StructureHash);' ''
    }
    'MUT-U67' {
        # ㊻a：退役文案键回潮——14 语言死文案又回来一条。
        Backup 'State\LocalizationManager.cs'
        ReplaceExact 'State\LocalizationManager.cs' ('            ["note.play_error5"] = "数据异常,无法播放。飙速倍数应为:",') ('            ["note.play_error6"] = "数据异常,无法播放。编辑器内飙速模式与外部飙速模式算法不同,请从录制时的位置打开!",')
    }
    'MUT-U68' {
        # ㊸b：回放前心跳被拆——JAPatcher 摘掉判定输入链的补丁时无人补挂，
        #     回放表现为「不对劲」而不是报错。
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' ('                typeof(Patch_MirrorEchoSuppressor), typeof(Patch_Hit),') ('                typeof(Patch_Hit),')
    }
    'MUT-U69' {
        # ㊸d：JALib 探测变成永静——两态日志都没了，「没探测」与「不在场」
        #     在日志里无法区分。
        Backup 'Patch\Shared\SpectrePatchHub.cs'
        ReplaceExact 'Patch\Shared\SpectrePatchHub.cs' ('        ReportJalibPresence();') ('')
    }
    'MUT-U70' {
        # ㊸e：桥接世界核对被拆——退回只查 0Harmony_UMM 账本，桥环境下
        #     每次录制/回放启动都误判缺失，经 ProxyPatch 重复挂载（前缀
        #     追加 N 份、每帧执行 N 遍，快照消费加倍）。
        Backup 'Patch\Shared\SpectrePatchHub.cs'
        ReplaceExact 'Patch\Shared\SpectrePatchHub.cs' ('                        bool present = BridgeContains(target, s.PatchMethod, s.Attr.PatchType);') ('                        bool present = false;')
    }
    'MUT-U71' {
        # ㊸f：挂载返回 null 被当成功——ProxyPatch 失败（HarmonyX 拒绝）
        #     时 Applied 照样翻真，核对永远等不到补上。
        Backup 'Patch\Shared\SpectrePatchHub.cs'
        ReplaceExact 'Patch\Shared\SpectrePatchHub.cs' ('            if (replacement == null)') ('            if (false)')
    }
    'MUT-U72' {
        # ㊸：行为验证被跳过——退回盲选第一个 0Harmony，类型布局一变
        #     就静默落空（2026-11-01 net35 实测）。
        Backup 'Patch\Shared\SpectrePatchHub.cs'
        ReplaceExact 'Patch\Shared\SpectrePatchHub.cs' ('                if (!ReaderCanSeeOurWrite(a, m)) continue;') ('')
    }
    'MUT-U108' {
        # ㊸g：同账跳过被删——没装 MelonLoader 的环境里，候选命中我们自己
        #     绑定的 0Harmony，「双 Harmony 桥」告警照打，玩家被误导去排查
        #     不存在的加载器（2026-11-12 实测误诊的根因）。同账没有信息增量，
        #     必须跳过；告警文案也不得写死 MelonLoader 来历。
        Backup 'Patch\Shared\SpectrePatchHub.cs'
        ReplaceExact 'Patch\Shared\SpectrePatchHub.cs' ('                if (ReferenceEquals(a, ourHarmony)) continue;') ('')
    }
    'MUT-U73' {
        # ㊼a：起锚混入 songposition_minusi——倒计时里它是压缩时间轴值，
        #     锚被污染，0.408s 恒偏回潮（单行锚点保持可编译，值变错）。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' ('        double audioAnchor = (AudioSettings.dspTime - conductor.dspTimeSong') ('        double audioAnchor = conductor.songposition_minusi - (AudioSettings.dspTime - conductor.dspTimeSong')
    }
    'MUT-U74' {
        # ㊾b：绝对条数上限被拆——比例校验独木撑天，大密文体量的 GB 级
        #     对象图放大回潮。
        Backup 'Features\Replay\Codec\ReplayDecoder.cs'
        ReplaceExact 'Features\Replay\Codec\ReplayDecoder.cs' ('        if (raw > maxRecords)') ('        if (false)')
    }
    'MUT-U75' {
        # ㊿a：录制入口的可用性门被拆——核心补丁挂不上时照录不误，产出的
        #     回放整份是坏的。变异声明行（录制门独有的局部变量判据）。
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' ('bool replayPatchesUsable = SpectrePatchHub.IsAvailable(FeatureKeys.Replay);') ('bool replayPatchesUsable = true;')
    }
    'MUT-U76' {
        # ㊿b：播放入口的可用性门被拆——核心补丁挂不上时照播不误，播到一半
        #     断链。播放门此刻是全文件唯一的共享文本出现处，可直接替换。
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' ('                if (!SpectrePatchHub.IsAvailable(FeatureKeys.Replay))') ('                if (false)')
    }
    'MUT-U77' {
        # 51a：录制不再存检查点次数、不再乘惩罚——检查点回放的 xacc 重新
        #     偏高（2026-11-02 审计 D-F8 的原缺陷）。
        Backup 'Features\Replay\Runtime\ReplayRecorder.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayRecorder.cs' ('        data.CheckpointsUsed = Math.Max(0, scrController.checkpointsUsed);') ('        data.CheckpointsUsed = 0;')
        ReplaceExact 'Features\Replay\Runtime\ReplayRecorder.cs' ('            data.PercentXacc *= System.Math.Pow(0.9875, data.CheckpointsUsed.Value);') ('            data.PercentXacc *= 1.0;')
    }
    'MUT-U78' {
        # 51b：信息页重算不再乘惩罚——有次数也当不知道，显示偏高回潮。
        Backup 'Features\Replay\Data\ReplayFileInfo.cs'
        ReplaceExact 'Features\Replay\Data\ReplayFileInfo.cs' ('            recomputed *= System.Math.Pow(0.9875, used);') ('            recomputed *= 1.0;')
    }
    'MUT-TL1' {
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' 'TimelineController.RefreshCurrentLevel();' ''
    }
    'MUT-TL2' {
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayPlayer.cs' 'FastForward(targetFloor);' 'FastForward(0);'
    }
    'MUT-TL3' {
        Backup 'Ui\Timeline\TimelineOverlay.cs'
        ReplaceExact 'Ui\Timeline\TimelineOverlay.cs' 'TimelineController.SetInputCaptured(true);' ''
    }
    'MUT-TL4' {
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'job.renderRange = range;' ''
    }
    'MUT-TL5' {
        Backup 'Features\VideoRender\Pipeline\VideoRender.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRender.cs' 'StartRender(RenderRange.FromTimeline());' 'StartRender(RenderRange.Full);'
    }
    'MUT-TL7' {
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'replayEndSong = replayEndSongPosition;' ''
    }
    'MUT-TL9' {
        # 普通速度回放不能沿用未启用的旧倍率。
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceExact 'Features/Replay/Timeline/TimelineController.cs' 'double speed = speedTrialMode ? replay.SpeedTrail ?? 1.0 : 1.0;' 'double speed = replay.SpeedTrail ?? 1.0;'
    }
    'MUT-TL10' {
        # 编辑器 Play 重写 Ctrl 倍速后，RemakePath 前必须恢复回放倍率。
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceExact 'Features/Replay/Timeline/TimelineController.cs' 'editor.playbackSpeed = (float)speed;' 'editor.playbackSpeed = 1f;'
    }
    'MUT-TL11' {
        # 结算后回放已停止，编辑器仍在试玩，跳转要能从选中砖重开。
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceExact 'Features/Replay/Timeline/TimelineController.cs' 'bool restart = SpectreState.is_playing || editor != null && editor.playMode;' 'bool restart = SpectreState.is_playing;'
    }
    'MUT-TL12' {
        # 编辑模式仅写 checkpointNum，下一次 Play 会按原选区覆盖它。
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceExact 'Features/Replay/Timeline/TimelineController.cs' 'editor.SelectFloor(editor.floors[floor], cameraJump: false);' 'if (restart) editor.SelectFloor(editor.floors[floor], cameraJump: false); else GCS.checkpointNum = floor;'
    }
    'MUT-TL13' {
        # 被拒的开局在回调里遗留请求，时间轴继续忽略 Tick。
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceAfter 'Features/Replay/Timeline/TimelineController.cs' 'onSongScheduled = () =>' 'if (pendingSeek == request) pendingSeek = null;' 'if (pendingSeek == request && SpectreState.is_playing) pendingSeek = null;'
    }
    'MUT-TL14' {
        # 只核对回放对象，不检查本次实际起点与目标所在砖。
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceExact 'Features/Replay/Timeline/TimelineController.cs' 'if (floor != request.Floor || floor != ReplayPlayer.FindFloorAtTime(target))' 'if (floor < 0 || floor >= ADOBase.lm.listFloors.Count)'
    }
    'MUT-TL15' {
        # 前一次音乐回调尚未到达，同一请求被下一次开局重复接管。
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceExact 'Features/Replay/Timeline/TimelineController.cs' 'if (request.Scheduled || !SpectreState.PlayMode || VideoRender.VideoRender.ReplayInputInUse)' 'if (!SpectreState.PlayMode || VideoRender.VideoRender.ReplayInputInUse)'
    }
    'MUT-TL16' {
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceExact 'Features/Replay/Timeline/TimelineController.cs' 'GCS.speedTrialMode = speedTrialMode && !GCS.practiceMode;' 'GCS.speedTrialMode = speedTrialMode;'
    }
    'MUT-TL17' {
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceExact 'Features/Replay/Timeline/TimelineController.cs' 'GCS.checkpointNum = request.Floor;' '// mutant: leave the reset speed-trial checkpoint'
    }
    'MUT-TL18' {
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceExact 'Features/Replay/Timeline/TimelineController.cs' 'using (new SaveStateScope(editor, skipSaving: true))' ''
    }
    'MUT-TL19' {
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceExact 'Features/Replay/Timeline/TimelineController.cs' 'conductor.PlayHitTimes();' ''
    }
    'MUT-TL20' {
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceExact 'Features/Replay/Timeline/TimelineController.cs' 'request.RestartLevelPath != game.levelPath || ' ''
    }
    'MUT-TL21' {
        # AH30：回放重开时，旧跳转已完成，仍需在重建音乐前恢复倍速。
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceExact 'Features/Replay/Timeline/TimelineController.cs' 'bool quickPitched = replay.QuickPitched == true;' 'if (pendingSeek == null) return; bool quickPitched = replay.QuickPitched == true;'
    }
    'MUT-TL22' {
        # AH31：在编辑器里换谱后不能沿用上一首的回放倍速。
        Backup 'Features/Replay/Timeline/TimelineController.cs'
        ReplaceExact 'Features/Replay/Timeline/TimelineController.cs' '|| !ReplayAnalyzer.PathsEqual(replay.LevelPath, editor.customLevel.levelPath)' ''
    }
    'MUT-TL8' {
        Backup 'Features\Replay\Timeline\TimelineController.cs'
        # 退回只切模式、不写回本次练习和下一次飙速所需倍率的重启路径。
        ReplaceExact 'Features\Replay\Timeline\TimelineController.cs' 'GCS.currentSpeedTrial = recordedSpeed;' '// mutant: preserve reset multiplier'
        ReplaceExact 'Features\Replay\Timeline\TimelineController.cs' 'GCS.nextSpeedRun = recordedSpeed;' '// mutant: keep the pre-restart multiplier'
    }

    'MUT-TL6' {
        Backup 'Features\Replay\Patches\Patch_InputInjection.cs'
        $ls = Lines 'Features\Replay\Patches\Patch_InputInjection.cs'
        $n = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i] -match 'internal static void GetMain_Postfix') {
                for ($j = $i; $j -lt [Math]::Min($i + 12, $ls.Count); $j++) {
                    if ($ls[$j] -match 'TimelineController\.InputCaptured') { $ls[$j] = '// mutated'; $n++; break }
                }
                break
            }
        }
        if ($n -ne 1) { throw ('MUT-TL6 unexpected count=' + $n) }
        SetLines 'Features\Replay\Patches\Patch_InputInjection.cs' $ls
    }

    'MUT-U79' {
        # 52a：NVENC 探测不再排空管道——输出超缓冲即死锁，有硬件被判无 NVENC。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' ('                probe.BeginErrorReadLine();') ('')
    }
    'MUT-U80' {
        # 52b：stderr 上限被拆——失控进程刷屏变成无界内存。
        Backup 'Features\VideoRender\Pipeline\CancellableProcessRunner.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\CancellableProcessRunner.cs' ('                    if (stderr.Length > 8192)') ('                    if (false)')
    }
    'MUT-U81' {
        # 52c：渲染启动门不再验能力——坏 ffmpeg 到劫持相机后才暴露。
        Backup 'Features\VideoRender\Pipeline\VideoRender.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRender.cs' ('        if (readiness != VideoEncoder.EncoderReadiness.Ready)') ('        if (false)')
    }
    'MUT-U82' {
        # ⑬c2：圆角卡底退回方角贴图——现代 IMGUI 的圆角判据必须变红。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' ('_pad.normal.background = RoundedTex.Get(20, 20, 10, CardBg);') ('_pad.normal.background = RoundedTex.Get(2, 2, 0, CardBg);')
    }
    'MUT-U83' {
        # ⑬c5：独立窗口改成复制另一套页面绘制入口——复用判据必须变红。
        Backup 'Ui\ModernSettingsWindow.cs'
        ReplaceExact 'Ui\ModernSettingsWindow.cs' 'OnGui.DrawPanel(false, fixedSubTabs: true)' 'OnGui.DrawPanel(true, fixedSubTabs: true)'
    }
    'MUT-U84' {
        # ⑬c3：把全屏设置退回固定高度的浮窗。
        Backup 'Ui\ModernSettingsWindow.cs'
        ReplaceExact 'Ui\ModernSettingsWindow.cs' 'Screen.width / scale, Screen.height / scale)' 'Screen.width / scale, 590f)'
    }
    'MUT-U85' {
        # ⑬c6：说明退回裁剪样式——GUILayout 动态行高判据必须变红。
        Backup 'Ui\OnGui.cs'
        ReplaceExact 'Ui\OnGui.cs' 'GUILayout.Label(desc, Gui.ModernDescStyle, GUILayout.ExpandWidth(true));' 'GUILayout.Label(desc, Gui.LabelStyle, GUILayout.ExpandWidth(true));'
    }
    'MUT-U86' {
        # ⑬c7：现代模式重新画 Section 标题——重复标题判据必须变红。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' 'if (!ModernMode)' 'if (true)'
    }
    'MUT-U87' {
        # ⑬c8：窗口焦点态退回原皮肤——选中发亮判据必须变红。
        Backup 'Ui\ModernSettingsWindow.cs'
        ReplaceExact 'Ui\ModernSettingsWindow.cs' 'DrawFadingWindow, GUIContent.none, GUIStyle.none)' 'DrawFadingWindow, GUIContent.none, GUI.skin.window)'
    }
    'MUT-U88' {
        # ⑬c5：现代页签过滤层外又画一遍页面——重叠显示判据必须变红。
        Backup 'Ui\OnGui.cs'
        ReplaceExact 'Ui\OnGui.cs' 'Pages.Pages.FlushPending();' 'DrawPage(); Pages.Pages.FlushPending();'
    }
    'MUT-U89' {
        # ⑬c10 去掉反向半纹素采样使背景偏移。
        Backup 'Ui/LiveBackdrop.cs'
        ReplaceExact 'Ui/LiveBackdrop.cs' 'Graphics.Blit(scratch, target, Vector2.one, -halfTexel);' 'Graphics.Blit(scratch, target, Vector2.one, halfTexel);'
    }
    'MUT-U90' {
        # ⑬c4：一级页签下划线瞬移——滑动动画判据必须变红。
        Backup 'Ui\ModernSettingsWindow.cs'
        ReplaceExact 'Ui\ModernSettingsWindow.cs' '(1f - _pageT) * 6f' '0f'
    }
    'MUT-U91' {
        # 5d：缓存构建里的 Menu 兜底去掉探测——先探测 SkyHook 判据必须变红
        #     （2026-11-13 起兜底集中在 CachedNativeVk 构建处）。
        Backup 'Features\Replay\Runtime\KeyViewerBridge.cs'
        ReplaceExact 'Features\Replay\Runtime\KeyViewerBridge.cs' ('if (k == KeyCode.Menu && SkyHook.SkyHookKeyMapper.UnityKeyToSkyHookKey(k)') ('if (k == KeyCode.Menu && true')
    }
    'MUT-U92' {
        # 5e：托管输入侧加回本地无条件 Menu 覆盖——历史上「无条件覆盖」的原
        #     缺陷形状（兜底已集中进共享缓存，本地任何 Menu 分支都是回归）。
        Backup 'Features\Replay\Runtime\ManagedInput.cs'
        ReplaceExact 'Features\Replay\Runtime\ManagedInput.cs' ('int vk = KeyViewerBridge.CachedNativeVk(k);') ('if (k == KeyCode.Menu) return 93; int vk = KeyViewerBridge.CachedNativeVk(k);')
    }
    'MUT-U93' {
        # ⑬c11：关闭动画期间重新铺输入挡板——热键关窗后鼠标失效判据必须变红。
        Backup 'Ui\ModernSettingsWindow.cs'
        ReplaceExact 'Ui\ModernSettingsWindow.cs' 'if (_open) BlockScreen();' 'BlockScreen();'
    }
    'MUT-U94' {
        # ⑬c12：删掉 Toast 的左下锚点——新增位置判据必须变红。
        Backup 'Ui\Toast.cs'
        ReplaceExact 'Ui\Toast.cs' ('                    case 5: x = 20f; ty = sh - 18f - th; dir = -1f; enter = new Vector2(-24f, 0f); break;') ('                    // mutated')
    }
    'MUT-U95' {
        # ⑬c13：正文背景改成全不透明——半透明深色底判据必须变红。
        Backup 'Ui\ModernSettingsWindow.cs'
        ReplaceExact 'Ui\ModernSettingsWindow.cs' 'Gui.Theme(AppearanceColor.Panel)' 'Color.black'
    }
    'MUT-U96' {
        # ⑬c13：把正文背景恢复成直角。
        Backup 'Ui\ModernSettingsWindow.cs'
        ReplaceExact 'Ui\ModernSettingsWindow.cs' 'Gui.FillRounded(body, Panel, Gui.PanelRadius);' 'Gui.Fill(body, Panel);'
    }
    'MUT-U97' {
        # ⑬c14：长标题退回单行 CalcSize——Toast 文本截断判据必须变红。
        Backup 'Ui\Toast.cs'
        ReplaceExact 'Ui\Toast.cs' ('_title.CalcHeight(new GUIContent(titleText), textW)') ('_title.CalcSize(new GUIContent(titleText)).y')
    }
    'MUT-U98' {
        # ⑬c15：配置默认位置退回右上——左上默认判据必须变红。
        Backup 'State\Settings.cs'
        ReplaceExact 'State\Settings.cs' ('public static int NotificationPos = 3;') ('public static int NotificationPos = 0;')
    }
    'MUT-U99' {
        # ⑬c16：绘制默认位置退回右上——Toast 默认同步判据必须变红。
        Backup 'Ui\Toast.cs'
        ReplaceExact 'Ui\Toast.cs' ('internal static int Pos = 3;') ('internal static int Pos = 0;')
    }
    'MUT-U100' {
        # ⑬c17：已载入分类图标，却绘制白色占位贴图。
        Backup 'Ui\ModernSettingsWindow.cs'
        ReplaceExact 'Ui\ModernSettingsWindow.cs' 'icon, ScaleMode.ScaleToFit)' 'Texture2D.whiteTexture, ScaleMode.ScaleToFit)'
    }
    'MUT-U101' {
        # ⑬c18：玻璃裁剪 Y 轴回退非镜像——实测会上下颠倒。
        Backup 'Ui\ModernSettingsWindow.cs'
        ReplaceExact 'Ui\ModernSettingsWindow.cs' `
            'new Vector2(1f, flip ? -1f : 1f)' `
            'new Vector2(1f, 1f)'
    }
    'MUT-U104' {
        # ㊷b：每局录制起点漏掉去重状态重置——上一局的 CurrentHitFloor 会压住
        # 新一局第一个 hit，走 RemoveAt(-1) 后整局 HitSnapshots=0。
        Backup 'Features\Replay\Runtime\ReplayRecorder.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayRecorder.cs' `
            '            CurrentHitFloor = null;' `
            '            // mutated: CurrentHitFloor = null;'
    }
    'MUT-U105' {
        # ㊷c：去重分支退化为不看列表长度——Count=0 时 RemoveAt(-1) 必炸。
        Backup 'Features\Replay\Patches\Patch_Recording.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Recording.cs' `
            '            else if (data.HitSnapshots.Count > 0)' `
            '            else'
    }
    'MUT-U106' {
        # ㊹：编辑器退出试玩的 LateSave 落盘分支被整段拆掉——回到 2026-11-07
        #     用户实测的缺口：试玩过关后 LateSaveMode 挂着却没有任何落盘出口，
        #     StopAll 把本局录制直接丢掉，只剩手动保存热键能救。
        #     锚点必须钉在 SwitchToEditMode 那一处：`if (LateSaveMode)` 在
        #     TryStartRecording（重新录制兜底）里还有一处同款，单换
        #     ReplaceExact 会因命中 2 次而抛错，所以按行索引定位带
        #     CancelForSceneExit 上文的那段（注释行隔在中间，得回看几行，
        #     不能只看紧邻前一行）。
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        $ls = Lines 'Features\Replay\Patches\Patch_Lifecycle.cs'
        $n = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i].Trim() -eq 'if (LateSaveMode)' -and
                ($ls[[Math]::Max(0, $i - 5)..$i] -join "`n").Contains('CancelForSceneExit')) {
                $ls[$i] = $ls[$i].Replace('if (LateSaveMode)', 'if (false)')
                $n++
            }
        }
        if ($n -ne 1) { throw ('MUT-U106 unexpected count=' + $n) }
        SetLines 'Features\Replay\Patches\Patch_Lifecycle.cs' $ls
    }
    'MUT-U107' {
        # ⑬c18 布局时截图拿不到当前合成帧。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'if (Event.current.type == EventType.Repaint) _glass = LiveBackdrop.Capture();' 'if (Event.current.type == EventType.Layout) _glass = LiveBackdrop.Capture();'
    }
    'MUT-U109' {
        # 回读顶替回归（2026-11-12 他人日志的根因形态）：TryTake 不再把成功帧
        # 交接给保留位（heldFrame 恒 null）——顶替永久走黑帧，成片回到「每隔
        # 几十帧一个黑帧」的一闪一闪。UiLogicShapeCheck「引用保留上一帧」钉的形状。
        Backup 'Features\VideoRender\Pipeline\FrameBufferOwnership.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\FrameBufferOwnership.cs' ('            heldFrame = pixels;') ('            heldFrame = null;')
    }
    'MUT-U110' {
        # 回读顶替回归：泵写完保留帧后照常回池——保留帧被 Rent 复用覆盖，
        # 顶替读到的已是新画面（顶替语义静默破坏，玩家看到画面跳变）。
        Backup 'Features\VideoRender\Pipeline\VideoFrameSource.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoFrameSource.cs' ('        buffers.RecycleOrHold(pixels);') ('        buffers.Recycle(pixels);')
    }
    'MUT-U111' {
        # 性能回归：成功帧回收退回裸 Recycle——保留帧被提前回池复用覆盖，
        # 与 U110 同害，但缺陷位置在作业端的提交口（改动时漏改的第二处）。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'pendingRecycle = frames.RecycleOrHold;' 'pendingRecycle = frames.Recycle;'
    }
    'MUT-U112' {
        # 性能回归：混音静音日志退回逐条打（孤立静音不限流）——240fps 下
        # 每帧 ~1.6KB 音频、1/5 帧 0 样本，实测刷 3956 条日志（每条带堆栈
        # 捕获与 IO）。UiLogicShapeCheck「混音静音日志限流」钉的形状。
        Backup 'Features\VideoRender\Pipeline\VideoAudioTrack.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoAudioTrack.cs' ('        bool isolated = silentFrames == 1;') ('        bool isolated = false;')
    }
    'MUT-U113' {
        # 性能回归：WAV 写缓冲退回默认 4KB——240fps 下几乎每帧一次内核写。
        Backup 'Features\VideoRender\Pipeline\VideoAudioTrack.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoAudioTrack.cs' 'FileShare.Read, 65536' 'FileShare.Read'
    }
    'MUT-U114' {
        # 性能回归（2026-11-13 回放热路径审查）：ManagedInput.ToNativeVk 不再走
        # 静态缓存——每帧 30-100 次 SkyHook P/Invoke（240fps 渲染 ×4）原样回来。
        # CrossPlatformInputCheck ⑭b 钉的形状。
        Backup 'Features\Replay\Runtime\ManagedInput.cs'
        ReplaceExact 'Features\Replay\Runtime\ManagedInput.cs' 'int vk = KeyViewerBridge.CachedNativeVk(k);' 'int vk = -1;'
    }
    'MUT-U115' {
        # 性能回归（同上轮）：缓存构建丢掉 Menu→93 特判——Menu 键按 Unknown
        # 处理，键位显示与 ManagedInput 的 Menu 查询全部落空（VK_APPS=93 的
        # 录制数据对不上）。CrossPlatformInputCheck ⑭a 钉的形状。
        Backup 'Features\Replay\Runtime\KeyViewerBridge.cs'
        ReplaceExact 'Features\Replay\Runtime\KeyViewerBridge.cs' 'table[ci] = 93;' '_ = ci;'
    }
    'MUT-U116' {
        # 性能回归（同上轮）：Count 的空闲段早退丢失——无按键帧照旧全表扫描
        # 256 项。**只许删 Count 这条**（Append 的带花括号，锚点互不污染）。
        # CrossPlatformInputCheck ⑮ 钉的形状。
        Backup 'Features\Replay\Runtime\ManagedInput.cs'
        ReplaceExact 'Features\Replay\Runtime\ManagedInput.cs' 'if (state == ButtonState.IsDown && _heldCount == 0 && _nativeTickContext == long.MinValue) return 0;' ''
    }
    'MUT-U117' {
        # 判定飘字隐藏被拆——前缀恒放行，纯净相机成片里全是判定文本
        # （2026-11-14 用户报的原缺陷）。UiLogicShapeCheck「判定飘字」第 1 条钉的形状。
        Backup 'Features\VideoRender\Patches\VideoRenderPatches.cs'
        ReplaceExact 'Features\VideoRender\Patches\VideoRenderPatches.cs' '        => !(VideoRender.ControlsGame && VideoRender.CurrentSurface == VideoSurface.CleanCamera);' '        => true;'
    }
    'MUT-U118' {
        # 判定飘字门失去输入——帧源不再上报捕获面，CurrentSurface 恒 null，
        # 飘字前缀永远放行（与 U117 同症状，断的是另一段接线）。
        Backup 'Features\VideoRender\Pipeline\VideoFrameSource.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoFrameSource.cs' ('        VideoRender.CurrentSurface = surface;') ('')
    }
    'MUT-U120' {
        # 跨口径展示范围回归：HasXPerfect 门被拆——3.3.1 本机也会显示 3.4.0
        # 口径（用户裁定明确不展示的方向）。跨口径② 钉的形状。
        Backup 'Features\Results\Patch_CrossEraAccuracy.cs'
        ReplaceExact 'Features\Results\Patch_CrossEraAccuracy.cs' ('        if (!SpectreReplay.Features.Compat.HitMarginCompat.HasXPerfect)') ('')
    }
    'MUT-U121' {
        # 跨口径展示回归：回放摘要不再赋值 CrossXacc——面板画成 0.00% 而不是
        # 真实 3.3.1 口径值（「看起来在算，其实是死的」）。跨口径③ 钉的形状。
        Backup 'Features\Replay\Data\ReplayFileInfo.cs'
        ReplaceExact 'Features\Replay\Data\ReplayFileInfo.cs' ('            info.CrossXacc = crossX;') ('            _ = crossX;')
    }
    'MUT-U122' {
        # 跨口径展示回归：面板跨口径行拆掉一半——Accuracy 列消失，只剩 X-ACC。
        # 跨口径④ 钉的形状。
        Backup 'Pages\ReplayInfoPanel.cs'
        ReplaceExact 'Pages\ReplayInfoPanel.cs' ('                Gui.KeyValueNarrow(CrossAccKey(), AccText(info.CrossAccuracy), Gui.TextCol);') ('')
    }
    'MUT-U127' {
        # 结算跨口径行显示回归：中段插入被拆——行不再进入 GenerateResults 的
        # 返回块（2026-11-14 实测：末尾追加会落到 TMP 可见区外，等于没显示；
        # 玩家报「结算界面里没看到 3.3.1 的准度」）。跨口径② 钉的形状。
        Backup 'Features\Results\Patch_CrossEraAccuracy.cs'
        ReplaceExact 'Features\Results\Patch_CrossEraAccuracy.cs' ('        text = text.Insert(pct + 1, " (3.3.1: " + value + ")");') ('        _ = pct;')
    }
    'MUT-U128' {
        # 跨口径开关接线回归：Main 的 FeatureToggle 注册被拆——开关行拨了也
        # 不再挂/卸补丁（「画了行但没接线」）。UiLogicShapeCheck
        # 「跨口径开关必须注册 FeatureToggle」钉的形状。
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' ('                    () => Settings.CrossEraAccuracy);') ('                    () => false);')
    }
    'MUT-U129' {
        # 跨口径开关接线回归：回放页的设置行被拆——开关整个消失，玩家无法
        # 控制显示。UiLogicShapeCheck「跨口径开关必须有设置行」钉的形状。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' ('                OnGui.Row("replay.crosseraacc", Settings.CrossEraAccuracy,') ('                OnGui.Row("replay.crosseraacc", false,')
    }
    'MUT-U131' {
        # 星球读值被加回「提前一帧」：v4/v5 的形态，同曲同段 A/B 实测星球恒定
        # 前冲一个可视步长、观感上就是飘移。判据「星球读值必须等于钉扎原值」。
        Backup 'Features\VideoRender\Pipeline\VideoRender.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRender.cs' ('    // —— 渲染期倍速钉扎 ——') ('    internal static double PlanetSongPosition(scrConductor conductor)
    {
        return conductor.songposition_minusi + 0.0167;
    }

    // —— 渲染期倍速钉扎 ——')
    }
    'MUT-U132' {
        # 星球专用时间源（PlanetSongPosition 桥）被加回：星球补丁链路复活第一步。
        # 判据「星球时钟补丁必须保持删除」。
        Backup 'Features\VideoRender\Pipeline\VideoRender.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRender.cs' ('    // —— 渲染期倍速钉扎 ——') ('    internal static double PlanetSongPosition(scrConductor conductor)
    {
        return conductor.songposition_minusi;
    }

    // —— 渲染期倍速钉扎 ——')
    }
    'MUT-U133' {
        # 判定钳制点接线被加回（按抬起钳制的错误形态）：星球链路复活第一步，
        # 每次松键让星球停一帧。判据「星球时钟补丁必须保持删除」。
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayPlayer.cs' ('    private static void PumpInput(double songPosition, scrConductor conductor)') ('    internal static bool TryPeekNextHitTime(out double tick)
    {
        tick = 0.0;
        tick = data.KeyEvents[KeyEventIndex].SongPosition;
        return !data.KeyEvents[KeyEventIndex].IsPressed;
    }

    private static void PumpInput(double songPosition, scrConductor conductor)')
    }
    'MUT-U134' {
        # 命中判定回退直读星球角度字段：字段是上一帧刷新的旧值（角度刷新跑在
        # controller 之后），命中固定晚一帧——越界帧先把旧轨道「冲过砖块」渲染
        # 出去、下一帧才命中弹回录制角度，快歌成片里就是「新球飘移」——命中固定晚一帧所致。
        # CrossPlatformInputCheck ⑬ 的「禁字段直读 / 必须现算」两条判据钉的形状。
        Backup 'Features\Replay\Patches\Patch_Playback.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Playback.cs' ('float angle = GetAngleThisFrame(__instance);') ('float angle = GetAngle(__instance);')
        ReplaceExact 'Features\Replay\Patches\Patch_Playback.cs' ('                angle = GetAngleThisFrame(__instance);') ('                angle = GetAngle(__instance);')
    }
    'MUT-U130' {
        # 渲染钉扎被加上相位偏移：等步长被破坏（这正是两版补偿的形态，
        # 第二版还形成了「扣残差→事件推迟→残差更大」的反馈回路，把回放整体
        # 推迟一帧）。UiLogicShapeCheck「渲染钉扎必须纯等步长」钉的形状。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' ('                    VideoRender.PinnedSongPosition = anchorSongPosition + (elapsed - pinnedElapsed) * pitch;') ('                    VideoRender.PinnedSongPosition = anchorSongPosition + (elapsed - pinnedElapsed) * pitch - 0.02;')
    }
    'MUT-U119' {
        # Legacy 口径公式 r148 校正回归：FailedFloor 重复计数泄漏进旧分母——
        # r148 分母 = hitMargins.Count + deadTiles（deadTiles 不是判定档、
        # 无法从分布重建，旧口径没有这一项）。UiLogicShapeCheck
        # 「Legacy 口径 r148 校正」钉的形状。
        Backup 'Features\Compat\HitMarginCompat.cs'
        ReplaceExact 'Features\Compat\HitMarginCompat.cs' ('        return HasXPerfect ? sum + SumSet(counts, FailedFloorFamily) : sum;') ('        return sum + SumSet(counts, FailedFloorFamily);')
    }
    'MUT-U123' {
        # 跨版本分布重排：SpVersion 判据失效——恒判 Modern，Legacy 布局的
        # 旧文件不再重排，升级游戏后判定分布/重算精准度/跨口径行全错位
        # （2026-11-14 用户追问发现的原缺陷）。UiLogicShapeCheck
        # 「跨版本分布重排」① 钉的形状。
        Backup 'Features\Compat\HitMarginCompat.cs'
        ReplaceExact 'Features\Compat\HitMarginCompat.cs' ('                return build >= XPerfectSinceBuild ? AccEra.Modern : AccEra.Legacy;') ('                return AccEra.Modern;')
    }
    'MUT-U124' {
        # 跨版本分布重排：回放摘要不再重排——分布按录制版布局直接喂给
        # 当前枚举的解析（与 U123 同症状，断的是另一段接线）。同上 ② 钉的形状。
        Backup 'Features\Replay\Data\ReplayFileInfo.cs'
        ReplaceExact 'Features\Replay\Data\ReplayFileInfo.cs' ('        info.JudgmentCounts = SpectreReplay.Features.Compat.HitMarginCompat.RemapJudgments(ParseJudgments(data.JudgmentList ?? ""), data.SpVersion);') ('        info.JudgmentCounts = ParseJudgments(data.JudgmentList ?? "");')
    }
    'MUT-U125' {
        # 分布重排中旋裁定回归：modern 文件落旧枚举时 Midspin 不再并回
        # Perfect——「3.3.1 把中旋记成 Perfect」的用户裁定被拆（r148 源码：
        # scrPlanet 两处 `if (player.midspinInfiniteMargin)
        # hitMargin2 = HitMargin.Perfect`）。重排① 钉的形状。
        Backup 'Features\Compat\HitMarginCompat.cs'
        ReplaceExact 'Features\Compat\HitMarginCompat.cs' ('        Add(1.0, "XPerfect", "PerfectMinus", "Perfect", "PerfectPlus", "Auto", "Midspin");') ('        Add(1.0, "XPerfect", "PerfectMinus", "Perfect", "PerfectPlus", "Auto");')
        ReplaceExact 'Features\Compat\HitMarginCompat.cs' ('            if (target == Absent && (name == "PerfectMinus" || name == "XPerfect" || name == "PerfectPlus" || name == "Midspin"))') ('            if (target == Absent && (name == "PerfectMinus" || name == "XPerfect" || name == "PerfectPlus"))')
    }
    'MUT-U126' {
        # Legacy 口径公式 r148 校正回归：Multipress 退出旧分母——r148 分母按
        # 全部判定条数（hitMargins.Count）把多压算进去（无分子权重）。
        # UiLogicShapeCheck「Legacy 口径 r148 校正」钉的形状。
        Backup 'Features\Compat\HitMarginCompat.cs'
        ReplaceExact 'Features\Compat\HitMarginCompat.cs' ('        Add(0.0, "Multipress");') ('')
    }
    'MUT-U142' {
        # 分布图缓存退回「同一份 data + 同样条数」：换难度/倍速后误差与窗口都变了，
        # 图却一直画旧的——设置页看起来"数据不会变"。ReplayTimingContextCheck ⑨ 钉的形状。
        Backup 'Ui\HitScatter.cs'
        ReplaceExact 'Ui\HitScatter.cs' ('                && _builtFingerprint == fingerprint)') ('                )')
    }
    'MUT-U143' {
        # ⑬c19：退回只在 Load 创建监听；禁用销毁后再启用，热键无人轮询。
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' '                Ui.ModernSettingsWindow.Ensure();' ''
        ReplaceExact 'Main.cs' '                WavLoader.reset();' ('                WavLoader.reset();' + "`n" + '                Ui.ModernSettingsWindow.Ensure();')
    }
    'MUT-U145' {
        # 起录持续失败须满 2 秒才提示：阈值退回 0，线程刚退出的瞬时失败也会立刻弹警告。
        # LifecycleRegressionCheck LC23 的「满 2 秒前不提示」守住这一点。
        Backup 'Features\Replay\Patches\Patch_Playback.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Playback.cs' 'keybdStartFailClock.ElapsedMilliseconds < 2000' 'keybdStartFailClock.ElapsedMilliseconds < 0'
    }
    'MUT-U146' {
        # 同一段失败只提示一次的位被翻成 false：持续失败时每 2 秒重复弹一次。LC23 的「只提示一次」守住这一点。
        Backup 'Features\Replay\Patches\Patch_Playback.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Playback.cs' 'keybdStartFailNotified = true;' 'keybdStartFailNotified = false;'
    }
    'MUT-U147' {
        # 线程卡住（清理未完）时不再计入起录失败，退回原先「静默跳过、没有任何提示」的形态。LC23 的 A 段守住这一点。
        Backup 'Features\Replay\Patches\Patch_Playback.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Playback.cs' 'NoteKeybdStartFailure(); // 线程收尾中' '// 线程收尾中'
    }
    'MUT-U144' {
        # ⑬c20：退回延迟 OnDestroy 无条件清理共享输入挡板，快速重开会误伤新窗口。
        Backup 'Ui\ModernSettingsWindow.cs'
        ReplaceExact 'Ui\ModernSettingsWindow.cs' '            if (_instance == this) ResetWindowState();' ('            if (_instance == this) ResetWindowState();' + "`n" + '            UiInputBlock.Destroy();')
    }
    'MUT-U136' {
        # 回放推进兜底退化成"从不收角度"：重判拒绝的那一击照样不推进砖块，
        # 泵的条件「当前砖 == 快照砖」再也不成立 → 回放永久卡死（2026-11-19
        # Atohs Strict 实测）。HitAdvanceGuardCheck ② 钉的形状。
        Backup 'Features\Replay\Runtime\HitAdvanceGuard.cs'
        ReplaceExact 'Features\Replay\Runtime\HitAdvanceGuard.cs' ('        return Math.Abs(currAngleRad) * RadToDeg >= boundaryDeg;') ('        return false;')
    }
    'MUT-U137' {
        # 兜底算出来的角度没交给 ReplayHit（算完丢掉）：接线断了，卡死照旧，
        # 而纯算术断言仍然全绿——只有接线判据抓得到。CrossPlatformInputCheck ⑬b 钉的形状。
        Backup 'Features\Replay\Patches\Patch_Playback.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Playback.cs' ('                    ReplayPlayer.AdvanceClampAngle(__instance.playerOne, hc, nextAdvances));') ('                    (double?)null);')
    }
    'MUT-U138' {
        # 档位窗口塌成 Counted：PerfectsOnly / PurePerfectOnly 的收角度门限被放宽到
        # "计入"档，擦边命中会被冠上不该有的判定。HitAdvanceGuardCheck ① 钉的形状。
        Backup 'Features\Replay\Runtime\HitAdvanceGuard.cs'
        ReplaceExact 'Features\Replay\Runtime\HitAdvanceGuard.cs' ('            1 => perfectDeg,') ('            1 => countedDeg,')
    }
    'MUT-U139' {
        # 兜底没有排除自由漫游段（2026-11-19 复核）：gameworld=false 时 SwitchChosen
        # 走落点选择分支，角度只用来 snap 选砖、不参与判定；收角度会把行星挪到别的
        # 方向、落点选错。CrossPlatformInputCheck ⑬b 的自由漫游断言必须变红。
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayPlayer.cs' ('        if (controller == null || !controller.gameworld) return null;') ('        if (controller == null) return null;')
    }
    'MUT-U135' {
        # Legacy X-Acc 分母回归：OverPress 退出旧分母——r148 的 X-Acc 分母是
        # hitMargins.Count（全部判定条数），无权重档位必须只进分母。
        # UiLogicShapeCheck「X-Acc 分母必须含无权重判定档」钉的形状。
        Backup 'Features\Compat\HitMarginCompat.cs'
        ReplaceExact 'Features\Compat\HitMarginCompat.cs' ('        Add(0.0, "OverPress");') ('')
    }
    'MUT-U25' {
        # ⑫i：把已删除的「界面语言跟随游戏」开关加回来（防回归变异）。
        #      用单引号字符串拼出双引号，避免在 here-string 外层写转义。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' ('                DrawAsyncInputRow();') ('                DrawAsyncInputRow(); OnGui.Row(' + [char]34 + 'record.followlang' + [char]34 + ', true, v => { });')
    }
    'MUT-U22' {
        # ⑫e：卸载顺序颠倒——把 UnLoadReplay 与 SwitchToRecordMode 对调。
        #      形态：State 已清空却还把 PlayMode 翻回去之后才换 data，
        #      中间态里 PlayMode/RecordMode 与 data 不一致（回放中却读到空 data）。
        #      **必须按行索引改**：这两行各自唯一，但要'对调'而不是'替换成别的文本'，
        #      ReplaceExact 表达不了（它是逐行 Contains，多行锚点命中 0 次——本轮实测）。
        Backup 'State\SpectreState.cs'
        $ls = Lines 'State\SpectreState.cs'
        $n = 0
        for ($i = 0; $i -lt $ls.Count - 1; $i++) {
            if ($ls[$i] -match 'UnLoadReplay\(out data\)' -and $ls[$i+1] -match 'SwitchToRecordMode') {
                $tmp = $ls[$i]
                $ls[$i] = $ls[$i+1]
                $ls[$i+1] = $tmp
                $n++
            }
        }
        if ($n -ne 1) { throw ('MUT-U22 unexpected count=' + $n) }
        SetLines 'State\SpectreState.cs' $ls
    }
    'MUT-U23' {
        # ⑫g：砍掉空闲态那处的卸载入口（'刚载入就又卸不掉'）。
        #      **必须按行号改**：DrawUnloadButton 出现 2 次。
        Backup 'Pages\Pages.cs'
        $ls = Lines 'Pages\Pages.cs'
        $n = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i] -match 'PlayMode && data != null') {
                $ls[$i] = $ls[$i] -replace 'PlayMode && data != null', 'false'
                $n++
            }
        }
        if ($n -ne 1) { throw ('MUT-U23 unexpected count=' + $n) }
        SetLines 'Pages\Pages.cs' $ls
    }
    'MUT-U20' {
        # ⑫c：官方关卡跳转**不清 customLevelPaths**。
        #      形态：internalLevelName 写了、场景也重载了，但上一关的自制谱路径还留着。
        #      scnGame.Update 里是 internalLevelName ?? customLevelPaths[index] 二选一，
        #      残留值会把关卡抢走 —— 现象是'点开这一关，跳进了别的关'。
        Backup 'State\SpectreState.cs'
        ReplaceExact 'State\SpectreState.cs' 'GCS.customLevelPaths = null;' 'GCS.customLevelPaths = GCS.customLevelPaths;'
    }
    'MUT-U21' {
        # ⑫d：官方关卡那颗按钮退回纯提示文字（就是用户报'不能直接打开'的原样）。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'OpenReplayLevel.GoOfficial();' 'Noop();'
    }
    'MUT-U19' {
        # ⑮f：确定性装配被拆掉（InstallDsp 缺席）。
        #      2026-11-08 重构后确定性的权威是 dspTime getter 钉扎（不依赖开关），
        #      装配必须无条件存在。它一旦缺席，游戏时钟退回 Unity 原生行为，
        #      歌曲时间轴与成片帧号脱锁——雨滴/画面脱钩的一类根因。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'UnscaledDeltaPin.InstallDsp();' '/* MUT-U19: dsp pin removed */'
    }
    'MUT-U15' {
        # ⑪c：输入框丢掉 hover。
        #     把它替换成一个语义等价但不含 Hover( 的写法——注意**不能留未使用变量**
        #     （会让变异体"编译不过"而不是"被断言抓到"，证明力归零）。
        Backup 'Ui\TextField.cs'
        ReplaceExact 'Ui\TextField.cs' `
            '            bool hot = !Gui.IsDim && Gui.Hover(box);' `
            '            bool hot = false;'
    }
    # ── 界面控制流 / 接线（UiLogicShapeCheck）─────────────────────
    'MUT-U1' {
        # ① 退回旧样子：停止录制按钮改回借用「取消保存」文案。
        #    这是本轮修掉的第三个真 bug——两个动作不同，点它想停录会连本局
        #    待存数据一起丢掉，玩家以为只是暂停了录制。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'Loc.T("record.stop")' 'Loc.T("record.cancelsavekey")'
    }
    'MUT-U2' {
        # ② 退回**旧样子**：整行改回内建的 GUILayout.TextField，宽度写死 360。
        #    这一条同时复现两个缺陷，正是 2026-10-12 用户截图报的那个：
        #      (a) 内建输入框吃 ADOFAI 自己的深色皮肤（UMM 只重设
        #          label/button/slider/toggle，从不碰 GUI.skin.textField）
        #          ⇒ 深色卡片上是一条黑框；
        #      (b) 宽度写死 360，与别的行的控件列（CtrlW=240）不对齐，
        #          且整页包在 ScrollView 里，窄窗口下 LabelW+360 先溢出。
        #    **必须定位到那一行**：'_outDir.Draw' 在代码里只出现一次，
        #    而 'GUILayout.Width(Gui.CtrlW)' 合法出现 5 次，整文件替换会命中 5 次。
        # 替换行必须**自己撑得住编译**：Take 掉的那一句同时声明了 commit 并给
        # canceled 赋值，所以要一起补上，否则变异体是"编译不过"而不是"被断言抓到"。
        Backup 'Ui\OnGui.cs'
        ReplaceExact 'Ui\OnGui.cs' `
            '            bool commit = _outDir.Draw(box, Gui.LabelStyle, Loc.T("render.outdir.empty"), out canceled);' `
            '            _outDir.Text = GUILayout.TextField(_outDir.Text ?? "", GUILayout.Width(360f)); bool commit = false; canceled = false;'
    }
    'MUT-U4' {
        # ② 只复现**皮肤来源**那一半（宽度仍走 Gui.CtrlW，保持合法）：
        #    把自绘调用换成内建 GUILayout.TextField。UMM 从不重设
        #    GUI.skin.textField，它会沿用 ADOFAI 的深色皮肤 ⇒ 深色卡片上一条黑框。
        #    单独造这一条，是为了证明 ② 的"不许用内建输入框"那一句**自己也活着**
        #    ——U2 同时改了两处，看不出是哪一句在拦。
        Backup 'Ui\OnGui.cs'
        ReplaceExact 'Ui\OnGui.cs' `
            '            bool commit = _outDir.Draw(box, Gui.LabelStyle, Loc.T("render.outdir.empty"), out canceled);' `
            '            _outDir.Text = GUILayout.TextField(_outDir.Text ?? "", GUILayout.Width(Gui.CtrlW)); bool commit = false; canceled = false;'
    }
    'MUT-U5' {
        # ② 只复现**宽度**那一半（仍是自绘输入框，皮肤来源合法）：
        #    把取矩形时的宽度改回写死 360。它与别的行的控件列（CtrlW=240）不对齐，
        #    整页包在 ScrollView 里时窄窗口下先溢出。同 U4：单独造一条才分得清
        #    是 ② 的哪一句在拦。
        Backup 'Ui\OnGui.cs'
        ReplaceExact 'Ui\OnGui.cs' `
            '            Rect box = GUILayoutUtility.GetRect(Gui.CtrlW, 24f,' `
            '            Rect box = GUILayoutUtility.GetRect(360f, 24f,'
    }
    'MUT-U3' {
        # ③ 退回旧样子：分组边框改用 GetLastRect()。它返回的是"最后一个控件的
        #    矩形"而非组的矩形，描边会画在最后一个子控件上（卡片矮一截）；
        #    紧跟 Begin* 调用它还会直接抛异常。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' 'bottom = GUILayoutUtility.GetRect(1f, 1f, GUILayout.ExpandWidth(true)).yMax;' 'bottom = GUILayoutUtility.GetLastRect().yMax;'
    }
    'MUT-K1' {
        # 运行时文案键存在性：把 14 张语言表里的 note.play_error2 全部改名。
        #   只删中文那一处不够——本断言判的是"键在运行时表里有没有定义"，
        #   逐语言对账归 LocRuntimeCheck 管（那边专治"只有中文看得见"）。
        #   这里要复现的是"键根本不存在"，14 处必须一起改。
        # note.play_error2 = 谱面/哈希不匹配，只在异常路径上被引用
        # （正常玩一整局走不到），漏了在中英文环境都发现不了；
        # GetLocalizedText 查不到时 return key，玩家会看到 "note.play_error2" 本身。
        Backup 'State\LocalizationManager.cs'
        $ls = Lines 'State\LocalizationManager.cs'
        $n = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i] -match '\["note\.play_error2"\]') {
                $ls[$i] = $ls[$i] -replace '\["note\.play_error2"\]', '["note.play_error2_REMOVED"]'
                $n++
            }
        }
        if ($n -ne 14) { throw "MUT-K1：note.play_error2 命中 $n 次（应为 14 = 语言数）" }
        SetLines 'State\LocalizationManager.cs' $ls
    }
    'MUT-A1' {
        # 键盘音起始时间戳：退回旧样子——起录块内导体判空后 return。
        # 这会让 KeybdSoundStartTick 永久缺失 ⇒ 回放侧静默 return ⇒
        # **整段键盘音消失且没有任何提示**（HasKeybdSound 仍为 true）。
        # 同时那一帧的 Record_kbdstate 也被跳过（按键少采一帧）。
        Backup 'Features\Replay\Patches\Patch_Playback.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Playback.cs' 'data.KeybdSoundStartTick = double.NaN;' 'if (ADOBase.conductor == null) { return; }'
    }
    'MUT-A2' {
        # 键盘音起始时间戳：删掉"缺 tick 就补真值"的分支（把补记那一段判成恒假）。
        # 起录帧拿不到导体时 tick 会停在 NaN 占位，之后再也补不上来。
        Backup 'Features\Replay\Patches\Patch_Playback.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Playback.cs' '&& double.IsNaN(pendingTick))' '&& false)'
    }
    'MUT-A3' {
        # 键盘音起始时间戳：回放侧又把**真实 0.0 基准**当"没有基准"。
        # 录制恰从歌曲 0 秒起时 tick 就是 0.0，这类回放会被整段静音，
        # 而导出端走 AudioListener 实时混音仍有声 —— 正是本轮要修的那类缺陷。
        Backup 'Features\Replay\Patches\Patch_Playback.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Playback.cs' '|| double.IsNaN(keybdStartTick))' '|| double.IsNaN(keybdStartTick) || keybdStartTick == 0.0)'
    }
    'MUT-A4' {
        # 键盘音起始时间戳：回放侧把**负基准**也当无效。
        # 起录帧常落在倒计时里（实测 -0.57），这类回放会被整段静音而导出端仍有声。
        # 单独造一条，是为了证明 ③ 里"不许出现 < 0.0"那句自己也活着——
        # A3 只改 0 那一半，看不出负数判据有没有被删。
        Backup 'Features\Replay\Patches\Patch_Playback.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Playback.cs' '|| double.IsNaN(keybdStartTick))' '|| double.IsNaN(keybdStartTick) || keybdStartTick < 0.0)'
    }
    'MUT-A5' {
        # 键盘音起始时间戳："没有基准"又写回 0（而不是 NaN）。
        # 这样真实 0.0 基准与缺字段在文件里彻底撞车——解码侧再也不敢信 0，
        # 于是要么真实 0 基准被静音，要么缺基准的被对齐到歌曲开头，二选一。
        # 抓它的是 KeybdSoundTickCheck 的 ⑹/⑺（真实编解码往返），不是形状判据。
        Backup 'Features\Replay\Codec\ReplayDecoder.cs'
        ReplaceExact 'Features\Replay\Codec\ReplayDecoder.cs' 'm.KeybdSoundStartTick = replayData.KeybdSoundStartTick ?? double.NaN;' 'm.KeybdSoundStartTick = replayData.KeybdSoundStartTick ?? 0.0;'
    }
    'MUT-A6' {
        # 键盘音起始时间戳：去掉旧 v2 文件里"0 是哨兵"的迁移。
        # 旧回放（录制侧补不上导体就写 0）会被当成真实 0.0 基准，
        # 键盘声被对齐到歌曲开头——现象是"回放里键盘音乱响/提前跑完"，
        # 而导出端仍有声，与原始缺陷同一族。抓它的是 ⑻。
        Backup 'Features\Replay\Codec\ReplayDecoder.cs'
        ReplaceExact 'Features\Replay\Codec\ReplayDecoder.cs' 'if (ver < 3 && m.KeybdSoundStartTick == 0.0)' 'if (false)'
    }
    'MUT-C1' {
        # 旧配置迁移：把 LoadConfigs 里的迁移调用删掉 = 回到"旧文件被静默按默认值读"。
        # 旧结构（顶层 PascalCase）与读取侧要的 Sets/Ints/Sets 分区名不同，
        # 不迁移时玩家原来的选择（如 Surface=1 整屏取帧）会被静默改回默认。
        Backup 'State\ConfigManager.cs'
        ReplaceExact 'State\ConfigManager.cs' 'MigrateLegacyConfig(json);' '// migrated'
    }
    'MUT-C2' {
        # 旧配置迁移：把"排除新版文件"的判据删掉。它防的是误判——
        # 没有它，一次正常保存后的新版文件会被再迁移一次。
        Backup 'State\ConfigManager.cs'
        ReplaceExact 'State\ConfigManager.cs' 'if (json["Sets"] != null || json["Ints"] != null || json["Strings"] != null)' 'if (false)'
    }
    'MUT-C3' {
        # 旧配置迁移：映射表漏一个键（AutoSave 不搬）。这正是本轮第一版真漏的两个之一，
        # 由"旧键全部有归属"那条判据抓到。
        Backup 'State\ConfigManager.cs'
        ReplaceExact 'State\ConfigManager.cs' 'MigrateBool(json, sets, "AutoSave", "AutoSave", Settings.AutoSave);' '// dropped'
    }
    'MUT-C5' {
        # Steam 云退出接线（_RE 工程编辑器退出实测崩进程）：把 OnQuitting 里的
        # 失能调用删掉 = 退出路径拿着悬空的 RemoteStorage 句柄上传。游戏自己的
        # SteamClient.Shutdown（scrController.OnApplicationQuit）跑在
        # Application.quitting 之前，此时句柄已死，FileWrite 是原生访问违例，
        # try/catch 拦不住。CloudLifecycleCheck ① 的顺序判据必须因此变红。
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'Features.Cloud.CloudReplay.PrepareForExit();' '// exited'
    }
    'MUT-C6' {
        # Steam 云失能的持久性：Disable 退化成「只清指针」。Ensure 的 1 秒重试
        # 会从「半销毁」的 steam_api 里把句柄重新探回来，失能就地复活、
        # Ready 复真、随后的原生调用照崩。CloudLifecycleCheck ③ 必须因此变红。
        Backup 'Features\Cloud\SteamCloud.cs'
        ReplaceExact 'Features\Cloud\SteamCloud.cs' '_disabled = true;' '_iface = IntPtr.Zero;'
    }
    'MUT-C7' {
        # Steam 云探测重置：把装配时的 ResetProbe 删掉 = 编辑器 Play 会话之间
        # 悬空的 _iface 跨会话残留（模组域不重载），下一次 Play 直接拿旧句柄
        # 开路。CloudLifecycleCheck ② 必须因此变红。
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'Features.Cloud.SteamCloud.ResetProbe();' '// stale probe'
    }
    'MUT-C8' {
        # 调试开关曾经只搬读取点、没搬开关（五个字段恒为 false）。把装配时的
        # DebugMode 赋值删掉 = 回到那个状态：编辑器里跳过不了校验、关不掉提示条。
        # DebugSwitchCheck ① 必须因此变红。
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'SpectreState.DebugMode = UnityEngine.Debug.isDebugBuild;' '// no debug mode'
    }
    'MUT-C9' {
        # 双重门控退化成单重：只留 DebugMode，等于所有调试构建的玩家都能看见
        # 这几个会把回放存成不加密文件的开关。DebugSwitchCheck ③ 必须因此变红。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'if (DebugMode && ShowDebugSection)' 'if (DebugMode)'
    }
    'MUT-C10' {
        # 调试分区内部误调 Commit() = 把这些开关写进配置。那正是需求明确排除的
        # 行为（「回放播不了 / 提示不弹」会持久留在玩家机器上）。
        # DebugSwitchCheck ⑤ 必须因此变红。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'OnGui.Note("about.debug.note");' 'OnGui.Note("about.debug.note"); Commit();'
    }
    'MUT-T1' {
        # 补丁目标预检的覆盖率自证：把 nameof(...) 的解析能力去掉。
        # 那会让三条补丁重新变成"未校验"——而它们正是偏差 21「钉时间轴
        # 从未生效」的修复所在（songposition_minusi 读写两端 + AdjustAngle）。
        # 覆盖率判据（解析条数 vs 源码声明数）必须因此变红。
        Backup 'repo:tools\UiPreview\PatchTargetCheck.cs'
        ReplaceExact 'repo:tools\UiPreview\PatchTargetCheck.cs' 'if (string.IsNullOrEmpty(s.MethodName))' 'if (false)'
    }
    'MUT-R1' {
        # 运行期反射目标：把 SetupNotification 的形参形状改掉 = 生产代码按旧签名调。
        # TriggerMessage 每弹一次提示就跑这一句，取不到就抛 MissingMethodException，
        # 现象是"提示根本不弹"而根因只有一行异常（探针不报这类按名字取的调用）。
        Backup 'State\SpectreState.cs'
        ReplaceExact 'State\SpectreState.cs' '[typeof(float), typeof(float), typeof(bool)]' '[typeof(float), typeof(float), typeof(bool), typeof(int)]'
    }
    'MUT-L1' {
        # 关卡探测判据：把移植后的判据退回 gameworld 布尔量。
        # 那正是错了三次的那条路——"表示在关卡里的布尔量"其实描述的是"玩到哪一步"，
        # 全都晚于"进关"这个时刻（第三版 gameworld 只在首次命中后置 true，整局都不录）。
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' 'if (PlayMode)' 'if (PlayMode && ADOBase.controller.gameworld)'
    }
    'MUT-L2' {
        # 孤儿检查的自证：把 LevelProbeCheck 从 Driver 里摘掉。
        # 这正是它此前的真实状态——存在、写得好、一次都没跑，而闸门只会更绿。
        Backup 'repo:tools\UiPreview\Driver.cs'
        $ls = Lines 'repo:tools\UiPreview\Driver.cs'
        $n = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i] -match 'LevelProbeCheck\.Run\(\)') { $ls[$i] = '            int levelFail = 0;'; $n++ }
        }
        if ($n -ne 1) { throw "MUT-L2：LevelProbeCheck.Run() 命中 $n 次（应为 1）" }
        SetLines 'repo:tools\UiPreview\Driver.cs' $ls
    }
    'MUT-V1' {
        # 批量转格式入口：退回"零调用点"的旧样子。
        # VideoConverter 搬了过来但一直没接线（Spectre 在 uGUI 页调），
        # 玩家完全看不到这个功能。删掉调用即回到那个状态。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' '_convertState = VideoConverter.Start(dir,' '_convertState = null; // mutated'
    }
    'MUT-V2' {
        # 转换目标容器**写死**（不看 Settings.ConvertTarget）。
        # 这类错法界面完全看不出——文件确实生成了，只是格式不是玩家选的那个。
        #
        # **2026-10-12 随判据 ⑦ 一起改**：方案 B 把转换格式与渲染格式解耦，
        # 转换处现在读 ConvertTarget 而不是 RenderOutputFormat，锚点必须跟着换。
        # 否则锚点命中 0 次、脚本自己 throw（exit 2，闸门不红）——本项目踩过。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' '(VideoEncoder.OutContainer)Mathf.Clamp(ConvertTarget, 0, 3), ff);' 'VideoEncoder.OutContainer.Mp4, ff);'
    }
    'MUT-V3' {
        # 转换目标**退回只读展示**（= 用户 2026-10-12 截图报的那个状态）。
        # 这一条盯的是"有界面但改不了"那一族缺陷的第 4 例：界面上有一行、
        # 看着像能选，实际只显示不可改。
        #    **变异体必须自己编译得过**（本项目踩过：删掉变量声明会变成
        #    "编译不过"而非"被断言抓到"，证明力归零）。所以不是简单删行，
        #    而是把可编辑的下拉换成等价的只读 Gui.KeyValue——两行一起换。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' `
            '                OnGui.RowDropdown("convert.target", new[] { "mp4", "mkv", "webm", "mov" },' `
            '                Gui.KeyValue("convert.target", "mp4", Gui.DimCol);'
        ReplaceExact 'Pages\Pages.cs' `
            '                    ConvertTarget, i => { ConvertTarget = i; Commit(); });' `
            '                // removed'
    }
    'MUT-V4' {
        # 转换目标**不落盘**：把 Settings.ConvertTarget 的持久化读回去掉。
        # 后果：界面上能选、当场生效，但重启后变回默认——正是本项目
        # 缺陷①「设置存不下来」那一族的形态（选了但记不住）。
        Backup 'State\ConfigManager.cs'
        ReplaceExact 'State\ConfigManager.cs' 'Settings.ConvertTarget = Mathf.Clamp(ints.Value<int?>("convert_target") ?? Settings.RenderOutputFormat, 0, 3);' '// dropped'
    }
    'MUT-V5' {
        # ⑫b：把「打开这一关」那颗**按钮**的文案换掉（= 入口不再是打开关卡）。
        #     这是 2026-10-12 用户报「为什么缺少打开定位关卡的按钮」的那个缺口。
        #
        #     **变异体必须编译得过**（本项目踩过）：不能把 if 条件删掉、
        #     留下后面两行悬空的实参。只换按钮内部的文案键即可——
        #     语法完整，而那一行不再出现 playback.openlevel。
        #     注意判据 ⑫b 要求"同一行同时出现 Button 与 playback.openlevel"，
        #     所以必须动 Button 那一行；只改 .official/.missing 那两条提示
        #     （它们是 Label）是证明不了判据的。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' `
            'string openLabel = Loc.T(editorReplay ? "playback.openlevel.editor" : "playback.openlevel");' `
            'string openLabel = Loc.T(editorReplay ? "playback.idle" : "playback.idle");'
    }
    'MUT-V6' {
        # ⑬：编辑器跳转**不等场景就绪**就定位起始砖。
        #     后果：谱面还没加载完就 SelectFloor，要么无效要么抛——
        #     而界面看不出异常，只是"编辑器打开的位置不对"。
        Backup 'State\SpectreState.cs'
        ReplaceExact 'State\SpectreState.cs' '!ReferenceEquals(editor, previous) && !editor.isLoading' '!ReferenceEquals(editor, previous)'
    }
    'MUT-V7' {
        # ⑬：编辑器定位把 cameraJump 写成 false（照搬离线渲染那一套）。
        #     离线渲染里镜头由回放接管所以用 false；交互式定位必须 true，
        #     否则打开关卡后镜头不跟到起始砖——玩家看到"打开了但视角在别处"。
        Backup 'State\SpectreState.cs'
        ReplaceExact 'State\SpectreState.cs' 'editor.SelectFloor(editor.floors[floor], cameraJump: true);' 'editor.SelectFloor(editor.floors[floor], cameraJump: false);'
    }
    'MUT-V8' {
        # ⑭：命中分布图去掉缓存（每帧重建贴图）。
        #     Unity 贴图不受 GC 管理，而图每帧都画 ⇒ 持续泄漏显存。
        #     条件不能写成字面 false（会让后续代码变不可达）；用编译器
        #     证明不了的永假条件。`_tex`/`_builtCount` 都是字段，无未赋值问题。
        Backup 'Ui\HitScatter.cs'
        ReplaceExact 'Ui\HitScatter.cs' '            if (_tex != null && ReferenceEquals(_builtFrom, source)' '            if (_builtCount == int.MinValue && ReferenceEquals(_builtFrom, source)'
    }
    'MUT-V9' {
        # ⑦：把"已被别的 mod 接管"的探测判据改坏，让 takeover 识别失效。
        #    这是 2026-10-12 用户日志里那条误导性失败的原始形态：真因是
        #    Spectre 的同类 transpiler 先占了 scrConductor.Update，而文案把
        #    排查方向带到"游戏改了 Update"上去。判据 ⑦ 要求三件套齐
        #    （先物化 + 探测 + 文案不再断言 game changed），这里动第二件。
        #    ReplaceExact 是逐行 Contains，锚点必须是单行。
        Backup 'Features\VideoRender\Patches\VideoRenderClockPatches.cs'
        ReplaceExact 'Features\VideoRender\Patches\VideoRenderClockPatches.cs' '                && (mi.DeclaringType?.Name == "RenderClockSource"))' '                && (mi.DeclaringType?.Name == "NopeNope"))'
    }
    'MUT-V10' {
        # ⑦：让"已被接管"的探测**永假**（探测失效，但结构看着原样）。
        #
        #    **为什么这个变异换过三次**：最贴近的形态是"把探测搬到 yield 迭代
        #    之后"，但 ReplaceExact 只能逐行替换，表达不了"搬移代码"。前两版
        #    （改物化行 / 改 AddRange 行）都因为另一行还在而被判据放过——
        #    那是**变异写不出来**，不是判据假。诚实记在这里，免得下轮重复试。
        #    现在改用可表达的等价缺陷：给探测条件再加一个恒假合取项，
        #    于是"已被接管"这条路再也进不去，行为与探测失效完全一致。
        Backup 'Features\VideoRender\Patches\VideoRenderClockPatches.cs'
        ReplaceExact 'Features\VideoRender\Patches\VideoRenderClockPatches.cs' '                && (mi.DeclaringType?.Name == "RenderClockSource"))' '                && (mi.DeclaringType?.Name == "RenderClockSource") && mi.Name == "NeverMatches"))'
    }
    'MUT-V11' {
        # ⑧：把 RenderBuffer 的原生容器退回 4096 对齐的分桶（上游 c36e7b3 的形态）。
        #    Unity 按传入数组的长度推进采集环形缓冲的读指针：长度大于实际样本会把
        #    读指针推过写指针，此后 GetSampleCountForCaptureFrame() 恒为 0、
        #    dspTime 冻结，于是走"静默→重启"、每次 Start() 只换来一个缓冲又立刻
        #    归零，三次预算用尽即判死。而"退回精确尺寸"的兜底分支从不触发，
        #    因为 Render 返回的是 true。
        #    2026-10-16 上游实测确认（第 1 帧 perChannel=256 正常、第 2 帧起恒 0）。
        #    锚点单行且全仓唯一；变异体用内联算式保持语法完整（不引用不存在的变量，
        #    否则会变成"编译不过"而不是"被断言抓到"，证明力归零）。
        Backup 'Features\VideoRender\Pipeline\VideoAudioTrack.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoAudioTrack.cs' '        _render = new NativeArray<float>(floats, Allocator.Persistent, NativeArrayOptions.ClearMemory);' '        _render = new NativeArray<float>(((floats + 4095) / 4096) * 4096, Allocator.Persistent, NativeArrayOptions.ClearMemory); // bucketed'
    }
    'MUT-V12' {
        # ⑨：把卡片底色退回"白底 + GUI.backgroundColor 乘算"（2026-10-16 修复前的形态）。
        #    这是**乘算**：卡片里圆角按钮烘好的底色会被再乘一遍卡片色，
        #    hover 与 normal 的色差从 20/23/26 被压成 3/3/5（≈1%，肉眼不可辨）。
        #    现象是"按钮没有 hover"，真因是"hover 被乘没了"。
        #    同项目里页签当初正因这条改成独立样式，而 Section 内按钮漏了——所以
        #    判据钉的是形态（Gui.cs 不许再出现 backgroundColor 赋值），不是那一颗按钮。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' '            _pad.normal.background = RoundedTex.Get(2, 2, 0, CardBg);' '            _pad.normal.background = Texture2D.whiteTexture;'
    }
    'MUT-V13' {
        # ⑨ 的第二半：底图对了，但又在 Section 里设回 backgroundColor（乘算还有效）。
        #    只钉"底图是卡色贴图"会漏掉这种形态：底色看着对，按钮 hover 照样被抹平。
        #    锚点单行且全仓唯一（整个 Gui.cs 里只有这一处把 CardBg 赋给 backgroundColor）。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' '            float top = GUILayoutUtility.GetRect(1f, 1f, GUILayout.ExpandWidth(true)).y;' '            GUI.backgroundColor = CardBg; float top = GUILayoutUtility.GetRect(1f, 1f, GUILayout.ExpandWidth(true)).y;'
    }
    'MUT-V14' {
        # ㉖d：把「交还游戏控制」挪到「启动后台收尾」**之后**。
        #
        #    **这条复现的是 2026-10-19 真机踩到的回归**（用户报「渲染结束后
        #    星球直接停住」）：渲染期三个虚拟时钟的推进全在捕获循环里，捕获一停
        #    它们就冻住。原先收尾同步阻塞主线程，游戏没机会跑；收尾搬到后台后，
        #    主线程空出来带着冻结时钟继续跑游戏循环 ⇒ 星球不动。
        #
        #    **必须用「换序」而不是「删掉调用」来表达**：删掉会让 ㉖c（TearDown
        #    必须调用它）一起变红，那就证明不了 ㉖d 抓的是顺序。换序之后 ㉖c
        #    照样满足，只有 ㉖d 会红——这才是这条判据存在的意义。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        $ls = Lines 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        $call = -1
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i].Trim() -eq 'ReleaseGameControl();') { $call = $i; break }
        }
        if ($call -lt 0) { throw 'MUT-V14 找不到 ReleaseGameControl(); 调用行' }
        $start = -1
        for ($i = $call; $i -lt $ls.Count; $i++) {
            if ($ls[$i].Trim() -eq 'StartFinalizeOnWorker();') { $start = $i; break }
        }
        if ($start -lt 0) { throw 'MUT-V14 找不到 StartFinalizeOnWorker(); 调用行' }
        # 把调用行从原位删掉，插到 StartFinalizeOnWorker 之后
        $lines = New-Object System.Collections.ArrayList
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($i -eq $call) { continue }
            [void]$lines.Add($ls[$i])
            if ($i -eq $start) { [void]$lines.Add('        ReleaseGameControl();') }
        }
        SetLines 'Features\VideoRender\Pipeline\VideoRenderJob.cs' $lines.ToArray()
    }
    'MUT-V15' {
        # ⑰b 把 LimitKey 从**末态赋值**里摘掉，退回只在中间态用它的旧写法。
        #
        #    这正是上游那版的缺陷形状：表外的键无论限制与否都填成恒等映射，
        #    开关拨不拨末态逐字节相同。现象是「勾了没反应」，而界面上完全看不出。
        Backup 'State\Settings.cs'
        ReplaceExact 'State\Settings.cs' 'key_code_convert[num] = LimitKey ? (ushort)0 : num;' 'key_code_convert[num] = num;'
    }
    'MUT-V16' {
        # ⑰f 把兜底循环加回 check()：映射表刚建好就被逐项改回恒等。
        #
        #    这是 LimitKey 历史上失效的**另一半**根因（BuildKeyCodeConvertTable
        #    内部那道已经删了，这一道在启动路径上）。只改一处不够——两道只要
        #    活着一道，限制模式就会被整个盖掉。
        Backup 'State\Settings.cs'
        ReplaceExact 'State\Settings.cs' '        BuildKeyCodeConvertTable();' '        BuildKeyCodeConvertTable();`n        for (ushort num = 0; num < 256; num++)`n        {`n            if (key_code_convert[num] == 0xFFFF)`n                key_code_convert[num] = num;`n        }'
    }
    'MUT-AUDIO1' {
        # ⑧b：零样本帧漏掉 Render。Unity 要求 0 样本帧也必须 Render 一次
        #      （传零长度缓冲），否则 AudioRenderer 停止产出样本。240fps 下
        #      每帧 200 样本 < dspBuffer 256，0 样本帧是常态，漏掉就是日志里
        #      “mixdown 恒静音”的根因。
        Backup 'Features\VideoRender\Pipeline\VideoAudioTrack.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoAudioTrack.cs' 'bool zeroRendered = AudioRenderer.Render(zeroRenderBuffer);' 'bool zeroRendered = true;'
    }
    'MUT-PIN1' {
        # ① 撤销失败时把 detour 一起丢掉（原实现的形状）。
        #
        #    复现的是 2026-10-19 用户报的「取消渲染后下一次时钟全炸」的**第一半**：
        #    Dispose 抛异常被吞、detours.Clear() 照样执行，那个 detour 仍然挂在
        #    Time.unscaledDeltaTime 上，而我们已经不知道它存在。
        #
        #    判据必须落在**控制流**上：只查"文件里出现过 detours.Add(d)"是假判据，
        #    因为把它删掉、或者挪到 Clear 之前，结果都是坏的但子串还在。
        #    这里就是把 Add 删掉——最直接的坏形态。
        Backup 'Features\VideoRender\Patches\VideoRenderPatches.cs'
        ReplaceExact 'Features\VideoRender\Patches\VideoRenderPatches.cs' '            detours.Add(d);' '            /* 变异：撤不掉的直接丢掉（原实现的缺陷） */'
    }
    'MUT-PIN2' {
        # ③ 钉扎位移退回用 Time.captureFramerate 做除数。
        #
        #    这是「取消后时钟全炸」的**第二半**，也是真正把画面变成 NaN 的那一步：
        #    收尾时 RestoreGlobalState 把 captureFramerate 还原成 0，
        #    而残留 detour 还在算 1f / 0 = Infinity ⇒ 星球位置 NaN。
        #
        #    只改 PinnedDelta 一处：TickFrame 与 CurrentDelta 是另外两条独立路径，
        #    全部改掉会分不清判据抓的是哪一个。
        Backup 'Features\VideoRender\Patches\VideoRenderPatches.cs'
        ReplaceExact 'Features\VideoRender\Patches\VideoRenderPatches.cs' 'private static float PinnedDelta() => CurrentDelta;' 'private static float PinnedDelta() => 1f / Time.captureFramerate;'
    }
    'MUT-LANG1' {
        # ⑲b：把 Loc.cs 里某语言的枚举映射改掉，而 LocalizationManager.langlist 不动。
        #
        #    复现的是「两套映射各写各的」这个真实形态：面板语言与运行时通知
        #    的语言代码来源不同，玩家把游戏设成日语时面板日语、通知英语，
        #    不报错、不抛异常，只在特定语言组合下暴露。
        #
        #    **必须改「枚举 → 语言代码」的值，而不是删一项**：删一项会让
        #    两边的语言数量都变少，而那可能被别处的数量判据顺手抓到，
        #    证明不了 ⑲b 真的在比对值。
        Backup 'Ui\Loc.cs'
        ReplaceExact 'Ui\Loc.cs' '{ SystemLanguage.Japanese, "ja" },' '{ SystemLanguage.Japanese, "ko" },'
    }
    'MUT-LANG2' {
        # ⑲c：LocData.cs 少一种语言表。
        #
        #    复现的是「生成脚本漏了一种语言」：Loc.cs 照样 TryGetValue 失败
        #    并静默回落到英文——玩家看到英文界面，没有任何报错。
        #
        #    删整块而不是删一条键：删一条键会被「各语言键集合一致」那条抓到，
        #    与「整种语言缺失」是两种不同的失效，必须分开证明。
        Backup 'Ui\LocData.cs'
        $ls = Lines 'Ui\LocData.cs'
        $drop = New-Object System.Collections.ArrayList
        $skipping = $false
        $depth = 0
        foreach ($line in $ls) {
            if (-not $skipping -and $line.Trim() -eq '["vi"] = new System.Collections.Generic.Dictionary<string, string>') {
                $skipping = $true
                $depth = 0
                continue
            }
            if ($skipping) {
                $depth += ([regex]::Matches($line, '\{')).Count
                $depth -= ([regex]::Matches($line, '\}')).Count
                if ($depth -le 0 -and $line.Trim() -eq '},') { $skipping = $false }
                continue
            }
            [void]$drop.Add($line)
        }
        if ($drop.Count -eq $ls.Count) { throw 'MUT-I2 没删掉任何行（锚点没命中）' }
        SetLines 'Ui\LocData.cs' $drop.ToArray()
    }
    'MUT-LANG3' {
        # ⑲d：把 Loc.T 里的语言同步挪回「面板打开时」——这次缺陷史的原状。
        #
        #    RefreshLanguage 只剩 OnGui 的面板开/关两个调用点后，全程不开面板的
        #    会话里 CurrentLanguage 恒为启动默认 "en"：游戏内提示（Status.Say /
        #    TriggerMessage 走 T 取词）全部英文，而同一条提示里走
        #    LocalizationManager 的行照常中文——中英混排（2026-10-28 实测）。
        #    LocLanguageCheck ④ 的「T 方法体里必须调 RefreshLanguage」必须因此变红。
        #
        #    锚点带注释行以保唯一：RefreshLanguage() 在 OnGui 里还有两处合法调用，
        #    只写方法名会命中 3 次。变异删的是 T 里的那一次调用（连同它头上的
        #    说明注释一起退回）。
        Backup 'Ui\Loc.cs'
        $ls = Lines 'Ui\Loc.cs'
        $out = New-Object System.Collections.ArrayList
        $skipping = $false
        foreach ($line in $ls) {
            if (-not $skipping -and $line.Trim() -eq '// **每次取词都同步游戏语言**，与 LocalizationManager.GetLocalizedText') {
                $skipping = $true
                continue
            }
            if ($skipping) {
                if ($line.Trim() -eq 'RefreshLanguage();') { $skipping = $false }
                continue
            }
            [void]$out.Add($line)
        }
        if ($out.Count -eq $ls.Count) { throw 'MUT-LANG3 没删掉任何行（锚点没命中）' }
        SetLines 'Ui\Loc.cs' $out.ToArray()
    }
    'MUT-X1' {
        # 跨线程可见性：把泵线程写、主线程读的 pumpFailure 退回普通字段。
        # 这类缺陷编译通过、跑起来也基本正常（x86 弱内存模型下常常碰巧看到新值），
        # 只在真机 JIT 重排时表现为"偶发卡住/状态不更新"——典型的"看着在工作"。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'private volatile Exception pumpFailure;' 'private Exception pumpFailure;'
    }
    'MUT-X2' {
        # 跨线程可见性：采集线程的停止标志退回普通字段。
        Backup 'State\AudioRecorder.cs'
        ReplaceExact 'State\AudioRecorder.cs' 'private volatile bool isRecording = false;' 'private bool isRecording = false;'
    }
    'MUT-E1' {
        # 回放列表退回只 glob 默认扩展名（.sprp）。LoadReplayAuto 三种格式全能读，
        # 只列一种的后果是另外两种文件"磁盘上有、界面上没有"——不报错、日志无异常。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'Features.Replay.ReplayManager.ReadableExtensions' 'new[] { Features.Replay.ReplayConstants.Extension }'
    }
    'MUT-N1' {
        # 持久化枚举护栏：把 HitMarginLimit 的 IsDefined 校验删掉 = 回到旧样子。
        # `Enum.TryParse("99")` 会成功并给出 (HitMarginLimit)99，然后被**直接赋给
        # GCS.hitMarginLimit**——scrFloor.LightUp 与判定路径都读它。回放文件是
        # 玩家可编辑的文本，这一项比 ReplayAnalyzer 那处更敏感。
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' '&& Enum.IsDefined(typeof(HitMarginLimit), result))' ')'
    }
    'MUT-N2' {
        # 同族：ReplayAnalyzer 的 difficulty 护栏删掉。影响面小一些（只算错
        # 窗口显示宽度），但同属"数字串被当成合法枚举值"。
        Backup 'Features\Replay\Runtime\ReplayAnalyzer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayAnalyzer.cs' '&& Enum.IsDefined(typeof(Difficulty), recorded))' ')'
    }
    'MUT-D1' {
        # UMM 入口启动行必须留在共享核心初始化之前。
        Backup 'repo:SpectreReplay.Loader.UMM/UmmEntry.cs'
        ReplaceExact 'repo:SpectreReplay.Loader.UMM/UmmEntry.cs' '            UnityEngine.Debug.Log("[SpectreReplay] UMM Load() 进入");' ''
    }
    'MUT-F1' {
        # 文案回退链：从**英文表**里注释掉一个键 = 回到"英文缺键"状态。
        # 这正是 LocFallbackCheck 存在的理由：LocCheck 只验"最终有没有露键名"，
        # 而英文缺键会走③静默降级到中文、不露键名 ⇒ 原本全绿。
        # 玩家切到英文看到中文，而中文环境下永远发现不了。
        Backup 'Ui\Loc.cs'
        $ls = Lines 'Ui\Loc.cs'
        $n = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            # 注意：正则写在单引号里，双引号**不要**写成 ""。PowerShell 单引号串中的
        # 双引号就是普通字符；写 "" 会变成两个引号、匹配不上（第一版就这么失败）。
        if ($ls[$i] -match '\{\s*"page\.record",\s*"Recording"\s*,?\s*\}') { $ls[$i] = '// ' + $ls[$i].Trim(); $n++ }
        }
        if ($n -ne 1) { throw "MUT-F1：英文 page.record 条目命中 $n 次（应为 1）" }
        SetLines 'Ui\Loc.cs' $ls
    }
    'MUT-I1' {
        # 补丁形参注入：把修好的 `conductor` 退回 `__instance`（Spectre 的原样）。
        # AsyncInputUtils.GetSongPosition 是**静态方法**，而 Harmony 的 __instance
        # 只在目标非静态时注入（内部是合成形参 MethodBodyReader+ThisParameter，
        # 不是按名匹配）⇒ 恒为 null ⇒ 走 `__result = 0.0` 分支 ⇒ 恒返回 0。
        # 编译零警告、运行零异常，是"静默拿到空值"那类。
        Backup 'Features\VideoRender\Patches\VideoRenderClockPatches.cs'
        ReplaceExact 'Features\VideoRender\Patches\VideoRenderClockPatches.cs' 'internal static bool Prefix(scrConductor conductor, ref double __result)' 'internal static bool Prefix(scrConductor __instance, ref double __result)'
    }
    'MUT-G1' {
        # 日志前缀：把一处 [SpectreReplay] 退回 [Spectre] = 回到移植时的原样。
        # 真实环境里 Spectre 模组确实装着并会跑（Player.log 第 127 行），
        # 两边都打 [Spectre] 时：日志无法区分来源，且铁律⑤要找的
        # `[SpectreReplay] Load() 进入` 会被 `[Spectre] ...` 混淆。
        Backup 'State\MainThread.cs'
        ReplaceExact 'State\MainThread.cs' '"[SpectreReplay] 主线程队列积压 ' '"[Spectre] 主线程队列积压 '
    }
    'MUT-W1' {
        # WAV 写侧契约：把 PCM 格式标签从 1 改成 6（非 PCM）。
        # 这正是 round 44 审出"读侧比写侧健壮、但其宽容从未被检验"后补的断言。
        # 写侧这么改 ⇒ 产出的文件读侧会以"不支持的音频格式"拒掉，
        # 键盘音整段失效而日志只有一行 error。
        Backup 'State\AudioRecorder.cs'
        ReplaceExact 'State\AudioRecorder.cs' 'BitConverter.GetBytes((short)1).CopyTo(header, 20);' 'BitConverter.GetBytes((short)6).CopyTo(header, 20);'
    }
    'MUT-W2' {
        # ⑥（2026-10-19）：写侧退回"按 sampleCount 逐样本落盘"——即不下混。
        # 头部仍声明 channels=1（① 那样才绿），而 GetData 拿到的是交错数据：
        # 立体声设备下产出"头单声道、数据双声道"的文件，播放时长减半、音调升高。
        # ①/② 都拦不住这条：头部本身完全合法，错的是**落盘字节数**。
        # 只改帧数折算那一行（保留 channels 参数与均值，确保是"少了下混"
        # 而不是"整个方法被删"）。
        Backup 'State\AudioRecorder.cs'
        ReplaceExact 'State\AudioRecorder.cs' 'int frames = sampleCount / channels;' 'int frames = sampleCount;'
    }
    'MUT-K2' {
        # ⑨b：把键盘音的界面入口**整段**删掉 = 退回 round 49 之前的原样。
        # 那一态里三项设置有定义、有落盘、Patch_Playback 有四处消费，但玩家
        # 在界面上**一行都改不了**——MicrophoneOffset 是校准值，键盘声偏早/偏晚
        # 时它是唯一修正手段，没界面等于没这个功能。
        # **必须整段删（Gui.Section("record.keybd" … 配对的 });）**：
        # 第一版只删含键名的那些行，把 {、注释、}); 留在原处 ⇒ 花括号失配，
        # 于是 HardTextCheck 报出 6 条「[SpectreReplay] 硬编码」——那是判据被
        # 畸形代码带偏，不是这条变异真抓到了 6 个缺陷（"多条断言同时红"的老病症）。
        Backup 'Pages\Pages.cs'
        $ls = Lines 'Pages\Pages.cs'
        $start = -1
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i] -match 'Gui\.Section\("record\.keybd"') { $start = $i; break }
        }
        if ($start -lt 0) { throw "MUT-K2：找不到 Gui.Section 里 record.keybd 的起点" }
        $end = -1
        for ($j = $start; $j -lt $ls.Count -and $j -lt $start + 60; $j++) {
            if ($ls[$j].Trim() -eq '});') { $end = $j; break }
        }
        if ($end -lt 0) { throw "MUT-K2：找不到该段收尾（起点行 $($start+1)）" }
        $out2 = New-Object System.Collections.Generic.List[string]
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($i -ge $start -and $i -le $end) { continue }
            $out2.Add($ls[$i])
        }
        SetLines 'Pages\Pages.cs' ($out2.ToArray())
    }
    'MUT-K4' {
        # ⑲a：把「已最新」的判据从 checkedOnce 改回 newest != null。
        #
        # 这正是**第一版实现的真实缺陷**，不是为凑变异硬造的：反编译 IL 证明
        # ParseRepository 只在 current < release 时才 stfld NewestVersion，
        # 版本相等时它保持 null。所以挂 newest != null 会让「已最新」永远不亮，
        # 玩家刚查完界面仍停在「未检查」——功能做了却看不见。
        # 判据 ⑲a 要求 else if 的条件必须是 checkedOnce。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'else if (checkedOnce)' 'else if (newest != null)'
    }
    'MUT-K4b' {
        # ⑲a2：取不到 UMM 参数后，「已最新」永远不显示。
        Backup 'repo:SpectreReplay.Loader.UMM/UmmEntry.cs'
        ReplaceExact 'repo:SpectreReplay.Loader.UMM/UmmEntry.cs' 'GetProperty("Params",' 'GetProperty("MissingParams",'
    }
    'MUT-K5' {
        # ⑲b：版本比较方向写反。`newest > current` 才是"有新版"，
        # 改成 `<` 之后这一支永远不亮——功能看着接好了、从不响，
        # 而玩家只会以为自己一直是最新。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'newest > current' 'newest < current'
    }
    'MUT-K6' {
        # ⑲c：当前版本改读 Info.Version（string）再 new Version(...)。
        # 编译得过（Version 构造器接受 string），但版本串不合规时会抛，
        # 而 OnGUI 抛异常的后果是整个设置面板被 UMM 收掉。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'return Main.Loader?.UpdateStatus?.Current;' 'return Main.Loader?.UpdateStatus?.Latest;'
    }
    'MUT-K7' {
        # ⑲d：把 info.json 的 Repository 清空。UMM 那边 IsNullOrEmpty 直接
        # 跳过 ⇒ 它根本不去下载版本清单 ⇒ NewestVersion 永远 null，
        # 而"字段还在"会让只判存在的弱判据照样绿——所以判据必须判非空。
        Backup 'info.json'
        ReplaceExact 'info.json' '"Repository": "https://raw.githubusercontent.com/adofaiex/SpectreReplay/master/repo.json"' '"Repository": ""'
    }
    'MUT-K3' {
        # LocRuntimeCheck 反向判据（表里不许有没人取的键）的自证。
        # 做法是给中文表加一条运行时永远取不到的键，而不是删一条：反向判据要抓的
        # 正是「表比代码多」，删键只会让正向那条（每语言都齐）变红，两个方向各须
        # 一条变异，否则分不清是哪一半在守。
        Backup $LMMGR
        $ls = Lines $LMMGR
        $at = -1
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i].Contains('["note.cancel_save"] = ')) { $at = $i; break }
        }
        if ($at -lt 0) { throw 'MUT-K3: cannot find note.cancel_save line' }
        $out3 = New-Object System.Collections.Generic.List[string]
        for ($i = 0; $i -lt $ls.Count; $i++) {
            $out3.Add($ls[$i])
            if ($i -eq $at) { $out3.Add('            ["note.dead_probe_key"] = "who fetches this?",') }
        }
        SetLines $LMMGR ($out3.ToArray())
    }
    'MUT-D2' {
        # （2026-10-22 随「模拟按键」开关一同删除。）
        #
        # 原变异测试：把回放页的 playback.drive 段整段删掉，验证 ⑩b 判据会变红。
        # 那个开关现已从产品中移除——它关掉后并非「只播不注入」，而是让长条判定
        # 失效、键位显示变暗，属于「关掉就坏」的假开关。
        #
        # 判据本身保留（见 PortedCompletenessCheck ⑩ 的三条 CheckAbsent），
        # 防的是「哪天有人又把它加回来」；而这个变异没有对应的"必须变红"对象了。
        Write-Output "MUT-D2: skipped（播放驱动开关已删除，判据转为防退回）"
    }
    # ── 2026-10-18 保存按钮实时刷新(用户报：拨「允许覆盖关卡」不实时生效)──
    'MUT-U40' {
        # ⑳a：把「允许覆盖关卡」拨动后的刷新删掉 = 退回用户报的那个样子。
        #      只删这一处：总开关那段里的 Restore/Refresh 仍在，整文件搜
        #      RefreshEditorSaveButtons 的假判据会绿。
        Backup 'Pages\Pages.cs'
        $ls = Lines 'Pages\Pages.cs'
        $n = 0
        $out2 = New-Object 'Collections.Generic.List[string]'
        foreach ($l in $ls) {
            if ($l.Trim() -eq 'EffectRemover.RefreshEditorSaveButtons();' -and $n -lt 2) {
                $n++
                # 第一处是「允许覆盖关卡」那行(总开关那处带缩进在 else 里)
                if ($n -eq 1) { continue }
            }
            $out2.Add($l)
        }
        if ($n -ne 2) { throw ('MUT-U40 unexpected count=' + $n) }
        SetLines 'Pages\Pages.cs' $out2.ToArray()
    }
    'MUT-U41' {
        # ⑳b：总开关只留「关掉→恢复」那一半(打开那半删掉)= 修复前的原样。
        #      这正是那条判据要抓的形态：只判出现过 RestoreEditorSaveButtons 会绿。
        Backup 'Pages\Pages.cs'
        $ls = Lines 'Pages\Pages.cs'
        $n = 0
        $out2 = New-Object 'Collections.Generic.List[string]'
        $skip = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($skip -gt 0) { $skip--; continue }
            # **不要写成跨行 if**：Windows PowerShell 在行尾是字符串字面量时不续行，
            # 下一行的 -and 会被当成新语句起始（实测整份 mutate.ps1 因此解析失败）。
            # 先取值再单行判断。
            $isElse = $ls[$i].Trim() -eq 'else'
            $isBrace = ($i + 1) -lt $ls.Count -and $ls[$i + 1].Trim() -eq '{'
            $isCall = ($i + 2) -lt $ls.Count -and $ls[$i + 2].Trim() -eq 'EffectRemover.RefreshEditorSaveButtons();'
            if ($isElse -and $isBrace -and $isCall) {
                $skip = 2; $n++
                if (($i + 3) -lt $ls.Count -and $ls[$i + 3].Trim() -eq '}') { $skip = 3 }
                continue
            }
            $out2.Add($ls[$i])
        }
        if ($n -ne 1) { throw ('MUT-U41 unexpected count=' + $n) }
        SetLines 'Pages\Pages.cs' $out2.ToArray()
    }
    'MUT-U42' {
        # ㉑a：把**异步侧整段**的 Feature 摘掉 = 只挂轮询一条(静默半残)。
        #      这正是这条判据要抓的形态：只数「出现过 FeatureKeys.SpecialKeys」
        #      的假判据会绿(键盘侧还有一处)。
        #
        #      **锚点按补丁类切段，不按「第 N 处」。** 异步侧因 r150 把
        #      GetSpecialInput 改成 void + 形参，拆成 PostfixOld/PostfixNew 两条
        #      版本分叉补丁，共 2 处绑定。还按序号删第 2 处的话只剩 PostfixNew
        #      挂着 ⇒ 异步这条路径仍算「挂上了」，判据照绿、变异存活（实测）。
        #      要模拟的失败是「异步这条输入路径整个没接」，所以删该段内**全部**绑定。
        Backup 'Features\Replay\Patches\Patch_SpecialKeys.cs'
        $ls = Lines 'Features\Replay\Patches\Patch_SpecialKeys.cs'
        $inAsync = $false
        $n = 0
        $removed = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i].Contains('class Patch_AsyncSpecialKeys')) { $inAsync = $true }
            if ($inAsync -and $ls[$i].Contains('Feature = FeatureKeys.SpecialKeys')) {
                $n++
                # **锚点必须与判据同源。** 第一版写的是 -replace ', Feature = ...'，
                # 而实际代码里 Feature 前面是换行不是逗号 ⇒ 一次都没替换到；
                # 计数却用 Contains(另一个条件) ⇒ 不 throw、变异静默没改文件，
                # 闸门全绿被误判成"判据是假的"(实测)。现在按同一子串替换并
                # 用替换后的差异做自检。
                $before = $ls[$i]
                # **必须整段删掉，不能加后缀。** 加 _DISABLED 的话原串仍是
                # 前缀，任何子串计数判据都会照样命中（实测 MUT-U42 第一次
                # 就是这么假绿的）。这里保留行尾的逗号/右括号，语法仍然完整。
                $ls[$i] = $ls[$i].Replace('Feature = FeatureKeys.SpecialKeys, ', '')
                $ls[$i] = $ls[$i].Replace('Feature = FeatureKeys.SpecialKeys)', ')')
                if ($ls[$i] -ne $before) { $removed++ }
            }
        }
        # 异步侧当前是 PostfixOld + PostfixNew 两条（版本分叉），两条都要摘。
        if ($n -ne 2) { throw ('MUT-U42 unexpected count=' + $n) }
        if ($removed -ne $n) { throw ('MUT-U42 有条绑定没改动任何字节(n=' + $n + ' removed=' + $removed + ')') }
        SetLines 'Features\Replay\Patches\Patch_SpecialKeys.cs' $ls
    }
    'MUT-U43' {
        # ㉑b：把 Main 里 SpecialKeys 的注册删掉 = 回到「未注册按关闭处理」。
        Backup 'Main.cs'
        $ls = Lines 'Main.cs'
        $n = 0
        $out2 = New-Object 'Collections.Generic.List[string]'
        $skip = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($skip -gt 0) { $skip--; continue }
            if ($ls[$i].Contains('FeatureKeys.SpecialKeys,')) {
                $n++
                # 整条调用跨多行：从这里扫到以 ');' 结尾那行一起删
                for ($j = $i; $j -lt $ls.Count; $j++) {
                    if ($ls[$j].TrimEnd().EndsWith(');')) { $skip = $j - $i; break }
                }
                continue
            }
            $out2.Add($ls[$i])
        }
        if ($n -ne 1) { throw ('MUT-U43 unexpected count=' + $n) }
        SetLines 'Main.cs' $out2.ToArray()
    }
    'MUT-U44' {
        # ㉑c：把键盘侧的 Escape 守卫删掉 = 允许放开取消键。
        #      判据要抓的是「存在 Escape 护栏」而不是「文件里提过 Escape」。
        Backup 'Features\Replay\Patches\Patch_SpecialKeys.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_SpecialKeys.cs' 'if (code == KeyCode.Escape || code == KeyCode.None)' 'if (code == KeyCode.None)'
    }
    'MUT-U45' {
        # ⑧c：把旧格式扩展名塞回可读清单 = 列表又开始列已删除的格式。
        #      判据要抓的是「清单里不许有旧扩展名」;塞在注释里不算(HasCodeUse 剥注释)。
        #      故意**保留原句**(只在其后追加一项)，这样才暴露子串判据。
        Backup 'Features\Replay\Runtime\ReplayManager.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayManager.cs' '        ReplayConstants.Extension,           // .sprp  加密（默认）' '        ReplayConstants.Extension,           // .sprp  加密（默认） ".crpl2", ".crpl",'
    }
    'MUT-U46' {
        # ⑧b：把 `.psprp`(不解密变体)从可读清单删掉 = 少列一种格式。
        #      那种文件磁盘上有、列表里没有，玩家点不了也找不到。
        Backup 'Features\Replay\Runtime\ReplayManager.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayManager.cs' '        ReplayConstants.ExtensionNoEncrypt,  // .psprp 不解密' ''
    }
    'MUT-U47' {
        # ⑳c（2026-10-24 审计 D-F2）：给保存拦截挂回 Feature = 让它随总开关卸载。
        #      这正是判据要抓的形态：玩家开去特效进关（内存里的谱面已就地改写）之后
        #      关掉开关，补丁随之下线，Ctrl+S 就把剥过的数据写回原文件，原谱没了。
        #      **只改这一条**：LoadGameScene 那条仍是常开，只数「文件里有没有 Feature」
        #      的假判据会绿。
        Backup 'Features\EffectRemover\Patch_EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\Patch_EffectRemover.cs' '[SpectrePatch(typeof(scnEditor), "SaveLevel", PatchType.Prefix, TryingCatch = false)]' '[SpectrePatch(typeof(scnEditor), "SaveLevel", PatchType.Prefix, TryingCatch = false, Feature = FeatureKeys.EffectRemover)]'
    }
    'MUT-CR1' {
        # ③ 确定性回归：把 salt 与 IV 两个随机源都固定 = 退回旧格式那个缺陷。
        #      必须**两个都固定**才表达得了这条缺陷：只固定 IV 时 salt 仍随机、
        #      密钥仍每次不同，密文照样不同(第一版就是这么"没变红"的)。
        Backup 'Features\Replay\Codec\ReplayCrypto.cs'
        ReplaceExact 'Features\Replay\Codec\ReplayCrypto.cs' 'rng.GetBytes(salt);' 'for (int i = 0; i < salt.Length; i++) salt[i] = 0x5A;'
        ReplaceExact 'Features\Replay\Codec\ReplayCrypto.cs' 'rng.GetBytes(iv);' 'for (int i = 0; i < iv.Length; i++) iv[i] = 0x33;'
    }
    'MUT-CR2' {
        # ④⑤ 完整性回归：删掉 MAC 比对 = 篡改不再被拒。
        #      CBC 的性质是"改首块只毁首块、padding 完好"，所以只有 MAC 能拦。
        Backup 'Features\Replay\Codec\ReplayCrypto.cs'
        ReplaceExact 'Features\Replay\Codec\ReplayCrypto.cs' 'if (!ConstantTimeEquals(expected, mac))' 'if (false)'
    }
    'MUT-CR4' {
        # ⑧ 格式升级回归：v2 回落迭代次数写错 = 2026-10-18~19 保存的存量回放
        #      在升级当天集体打不开，而玩家只会看到「文件损坏」。
        #      换成 1000 而不是随便一个数：它仍在合法区间内，能走到 MAC 校验，
        #      失败原因就是"密钥不对"——正是这条断言要抓的形态。
        Backup 'Features\Replay\Codec\ReplayCrypto.cs'
        ReplaceExact 'Features\Replay\Codec\ReplayCrypto.cs' 'private const int IterationsV2 = 60000;' 'private const int IterationsV2 = 1000;'
    }
    'MUT-CR3' {
        # ⑤ MAC 覆盖范围回归：不再把 IV 纳入 HMAC。
        Backup 'Features\Replay\Codec\ReplayCrypto.cs'
        ReplaceExact 'Features\Replay\Codec\ReplayCrypto.cs' 'Buffer.BlockCopy(iv, 0, buf, p, IVLen); p += IVLen;' 'p += IVLen;'
    }
    'MUT-D11' {
        # ② 抽稀回归：退回「每格取第一个」——1499 击只画 500 根，
        #      统计里的 -166.4ms 恰好不在所在格首位，图上就找不到它。
        Backup 'Ui\HitScatterMath.cs'
        ReplaceExact 'Ui\HitScatterMath.cs' '                float a = Math.Abs(samples[i]);' '                float a = -1f;'
    }
    'MUT-D12' {
        # ① 着色回归：退回「Perfect 恒宽于 Pure」的错误假设——
        #      用 original 的顺序比较，让中间那档永远不可达。
        Backup 'Ui\HitScatterMath.cs'
        ReplaceExact 'Ui\HitScatterMath.cs' '            if (absMs <= tightMs) return Band.Best;' '            if (absMs <= wideMs) return Band.Best;'
    }    'MUT-D7' {
        # ㉓a 入口回归：文件名退回普通 Label，点不开详情。
        Backup 'Pages\Pages.cs'
        $lines = Lines 'Pages\Pages.cs'
        $hit = 0
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Contains('Gui.ClickableLabel(Path.GetFileNameWithoutExtension(path),')) {
                $lines[$i] = $lines[$i].Replace('Gui.ClickableLabel(Path.GetFileNameWithoutExtension(path),', 'GUILayout.Label(Path.GetFileNameWithoutExtension(path),')
                $hit++
            }
        }
        if ($hit -ne 1) { throw "MUT-D7 命中 $hit 次" }
        SetLines 'Pages\Pages.cs' $lines
    }
    'MUT-D13' {
        # ⑬g 边界回归：说明框退回用 Screen 判越界（窗口窄于屏幕时永远不翻折，
        #      框子直接画出面板右缘被裁——2026-10-18 用户截图报的就是它）。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' 'Rect view = Viewport();' 'Rect view = new Rect(0f, 0f, Screen.width, Screen.height);'
    }
    'MUT-D15' {
        # ⑬g 锚点回归：说明框退回锚控件矩形而不是鼠标（鼠标在一行里移动框不动；
        #      UMM 的 ScrollView 让控件矩形与可视区不同系，滚动后框被夹到视口顶部
        #      ——现象是「说明永远出现在模组名称那一行」，2026-10-18 用户报的第二次）。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' 'Vector2 mouse = Event.current.mousePosition;' 'Vector2 mouse = new Vector2(0f, 0f);'
    }
    'MUT-D16' {
        # ㉕ 详情面板回归：删掉 Accuracy 那一行（只剩 X-Accuracy）。
        #      2026-10-18 用户截图报「有X-ACC少了ACC」。
        Backup 'Pages\ReplayInfoPanel.cs'
        ReplaceExact 'Pages\ReplayInfoPanel.cs' 'Gui.KeyValueNarrow("playback.info.acc", AccText(info), Gui.TextCol);' ''
    }
    'MUT-D17' {
        # ⑱g 镜头缩放回归：滑条退回只挂总开关 = 拖动永远不生效
        #      （EffectRemover.RemoveCameras 一进来就判 EffectRemoverSetCameraZoom，
        #      关着直接 return）。用户报的正是「滑条在但不生效」。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'EffectRemoverOn && EffectRemoverCameras && EffectRemoverSetCameraZoom);' 'EffectRemoverOn);'
    }
    'MUT-D18' {
        # ⑱f 全选按钮回归：行星组那个按钮不再挂总开关
        #      （总开关关着时按下去毫无反应，玩家会以为功能坏了）。
        #      只改最后一处：三颗分别在 visual / track / planet，判据若只认「第一处命中」照样绿。
        Backup 'Pages\Pages.cs'
        $ls = Lines 'Pages\Pages.cs'
        $hit = -1; $n = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i].Trim() -eq '}, false, EffectRemoverOn));') { $n++; $hit = $i }
        }
        if ($n -ne 3) { throw ('MUT-D18 unexpected count=' + $n) }
        $ls[$hit] = $ls[$hit].Replace('}, false, EffectRemoverOn));', '}, false));')
        SetLines 'Pages\Pages.cs' $ls
    }
    'MUT-D19' {
        # ⑱f 分区口径回归：把 visual 组那颗「全选本组」整段搬到 audio 组。
        #      按钮总数仍是 3、门控也都还在，所以「个数加末参」那一半照样绿，
        #      只有「哪个 Section 里有」这一半会红——这是唯一能证明分区判断
        #      不是摆设的形状：只判调用点数量的实现会放过它。
        Backup 'Pages\Pages.cs'
        $ls = Lines 'Pages\Pages.cs'
        $start = -1
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i].Contains('OnGui.Button("effects.toggleall"')) { $start = $i; break }
        }
        if ($start -lt 0) { throw 'MUT-D19: cannot find visual toggleall' }
        $end = -1
        for ($j = $start; $j -lt $ls.Count; $j++) {
            if ($ls[$j].Trim() -eq '}, false, EffectRemoverOn));') { $end = $j; break }
        }
        if ($end -lt 0) { throw 'MUT-D19: cannot find end of visual toggleall' }
        $kept = New-Object System.Collections.Generic.List[string]
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($i -lt $start -or $i -gt $end) { $kept.Add($ls[$i]) }
        }
        $audio = -1
        for ($i = 0; $i -lt $kept.Count; $i++) {
            if ($kept[$i].Contains('Gui.Section("effects.audio"')) { $audio = $i; break }
        }
        if ($audio -lt 0) { throw 'MUT-D19: cannot find audio section' }
        $kept.Insert($audio + 1, '                Gui.Dim(!EffectRemoverOn, () => OnGui.Button("effects.toggleall", () => {')
        $kept.Insert($audio + 2, '                    bool on = !(EffectRemoverHitSounds || EffectRemoverHoldSounds);')
        $kept.Insert($audio + 3, '                    EffectRemoverHitSounds = on;')
        $kept.Insert($audio + 4, '                    EffectRemoverHoldSounds = on;')
        $kept.Insert($audio + 5, '                    Commit();')
        $kept.Insert($audio + 6, '                }, false, EffectRemoverOn));')
        SetLines 'Pages\Pages.cs' $kept.ToArray()
        # 自检：按钮仍是三颗（搬走一颗、插进一颗），否则说明锚点没对上。
        $after = Lines 'Pages\Pages.cs'
        $n = 0
        for ($i = 0; $i -lt $after.Count; $i++) {
            if ($after[$i].Contains('OnGui.Button("effects.toggleall"')) { $n++ }
        }
        if ($n -ne 3) { throw ('MUT-D19 unexpected button count=' + $n) }
    }
    'MUT-D20' {
        # ⑱f2 双向回归：第一颗「全选本组」退回单向打开。
        #      true 或非后短路，行为与单向等于 true 完全一样，
        #      但文本里不再有 bool on = !( ——判据必须因此变红。
        #      只改第一颗：判据若只查第一处命中，另外两颗的单向化会漏检。
        Backup 'Pages\Pages.cs'
        $ls = Lines 'Pages\Pages.cs'
        $hit = 0
        for ($i = 0; $i -lt $ls.Count; $i++) {
            if ($ls[$i].Contains('bool on = !(')) {
                $ls[$i] = $ls[$i].Replace('bool on = !(', 'bool on = true || !(')
                $hit++
                break
            }
        }
        if ($hit -ne 1) { throw 'MUT-D20: cannot find bool on' }
        SetLines 'Pages\Pages.cs' $ls
    }
    'MUT-D21' {
        # ⑱i 父项门控回归：「移除全部装饰」退回只挂总开关。
        #      它是「移除装饰物」的清除口径，父项关着时拨它不改变任何字节，
        #      不压暗就是「拨得动、没反应」。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'EffectRemoverOn && EffectRemoverDecorations);' 'EffectRemoverOn);'
    }

    'MUT-D22' {
        # ㉘ 等待预算回归：把「按真实秒数等」改回「按帧数等」。
        #      等待期 Time.captureFramerate / vSyncCount / targetFrameRate 早已设好，
        #      帧循环每帧只花亚毫秒级，600 帧不到一秒就跑完；而进 PlayerControl 的
        #      判决走真实 AudioSettings.dspTime（buffer 0.5s + 4 拍 ≈ 2.1s）
        #      ⇒ 倒计时没走完就误报「等待回放开始超时」（2026-10-20 现场）。
        #      两处一起改回帧计数：只删 Stopwatch 会编译不过，只改循环条件
        #      则 waitClock 空转、行为不变。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'System.Diagnostics.Stopwatch waitClock = System.Diagnostics.Stopwatch.StartNew();' 'int limit = Math.Max(30, Settings.RenderFps * 10); int loop = 0;'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'while (waitClock.Elapsed.TotalSeconds < WaitBudgetSeconds)' 'while (loop++ < limit)'
    }
    'MUT-D23' {
        # ㉙ 倒计时放行回归：把「state==Countdown 就放行」改成「state==Checkpoint」。
        #      行为上等于回到「倒计时不放行」，成片会整段缺 GET READY / 3 2 1 / GO
        #      与那 4 声提示音（2026-10-20 现场）。判据㉙ 认的就是这个状态字面量，
        #      改成任何一个别的 States 值都必须让它变红。
        #      只改这一行：保留 PlayerControl 那道闸，才证明判据不是「见到 Countdown 就行」。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'bool counting = controller != null && controller.state == States.Countdown;' 'bool counting = controller != null && controller.state == States.Checkpoint;'
    }
    'MUT-D24' {
        # ㉙ 倒计时窗口必须按谱面派生：把拍数写成常数 4，等于假设所有谱都是
        # 4 拍 145 BPM——慢歌长倒计时（或短倒计时）又会把开头切掉/多录。
        # 只改这一行：判据要能看出「没有从 conductor 读数」。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'int countdownTickCount = Mathf.Max(1, conductor.countdownTicks);' 'int countdownTickCount = 4;'
    }

    'MUT-D25' {
        # ㉙ 倒计时放行不许再写死绝对秒数窗口：把 -2.0 s 下界加回去，慢歌 / 大
        # offset 的谱面就会晚放行、切掉 GET READY 段（2026-10-20 用户指出的那类回归）。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'if (conductor != null && counting)' 'if (conductor != null && counting && songNow >= -2.0)'
    }

    'MUT-D26' {
        # ㉚ 鼠标指针开关回归：界面上有这一行、但它写的不是 RenderCursorOn
        # （改成写别的字段），等于界面和字段之间断线——典型「有控件没实现」。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'RenderCursorOn = v;' 'RenderStopOn = v;'
    }

    'MUT-D27' {
        # ㉛ 开关没有通到画帧的地方：渲染作业不再把设置交给画面源，改成恒 true。
        # 这时界面上关掉指针，成片里照样有——开关是假的。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'frames.DrawCursor = options.Cursor && !tenBit && !hdr10;' 'frames.DrawCursor = true;'
    }

    'MUT-D28' {
        # ㉜ 无鼠标设备时的护栏：去掉 Input.mousePresent 判断，指针会被画在 (0,0)。
        # 这条守的是「没有鼠标就别画」，与位置采样时机是两件事。
        Backup 'Features\VideoRender\Pipeline\VideoFrameSource.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoFrameSource.cs' 'if (DrawCursor && Input.mousePresent)' 'if (DrawCursor)'
    }

    'MUT-D29' {
        # ⑯b 指针叠加的默认值回归：把 Settings.RenderCursorOn 改回 true。
        # 这一项是「往画面里加东西」，默认开等于所有成片都多出一个本不存在的指针，
        # 而且玩家不会想到是新装的模组干的（同 ⑯ 去特效总开关那条的理由）。
        Backup 'State\Settings.cs'
        ReplaceExact 'State\Settings.cs' 'public static bool RenderCursorOn = false;' 'public static bool RenderCursorOn = true;'
    }

    # ══════════════════════════════════════════════════════════════════
    # 跨平台回放输入（2026-10-22 用户报「跨平台的按键模拟就是屁用没有」）
    # ══════════════════════════════════════════════════════════════════
    'MUT-CI1' {
        # ① 只补 GetMain，不补 GetStateKeys（RDInput 的三入口缺一）。
        #    MUT-CI1 守第一条判据。
        # 这是最容易犯的"部分修复"：mainPressCount 有数了、keyTimes 也灌了，
        # 看起来回车就能动，但 holdKeys 依旧空 ⇒ 长按地板照样被判松手。
        # 单独摘掉一条才能证明三条判据各自独立生效，而不是一条命中就全绿。
        Backup 'Features\Replay\Patches\Patch_InputInjection.cs'
        $ls = Lines 'Features\Replay\Patches\Patch_InputInjection.cs'
        $out = New-Object System.Collections.Generic.List[string]
        foreach ($l in $ls) { if ($l -notmatch 'GetStateKeys') { $out.Add($l) } }
        SetLines 'Features\Replay\Patches\Patch_InputInjection.cs' $out.ToArray()
    }
    'MUT-CI2' {
        # ③ 去重条件回归：Active 绑上窗口聚焦这个**能力探针**。
        # 后果是失焦时托管注入整个关掉，而玩家看到的只是「回放不动」，
        # 没有任何线索指向判断条件——这是本项目反复踩过的那类坑。
        # （原变异针对 Settings.LegacyEngine，该开关已删除，改打同一判据的下一个软条件。）
        Backup 'Features\Replay\Runtime\ManagedInput.cs'
        ReplaceExact 'Features\Replay\Runtime\ManagedInput.cs' 'internal static bool Active => is_playing;' 'internal static bool Active => is_playing && Application.isFocused;'
    }
    'MUT-CI8' {
        # ③b Active 绑上「SendInput 是否可用」这类能力判断。
        # 一旦平台探针判错，回放输入会整个关掉，而玩家只看到「回放不动」。
        # （原变异针对 Settings.LegacyEngine，该开关已删除。）
        Backup 'Features\Replay\Runtime\ManagedInput.cs'
        ReplaceExact 'Features\Replay\Runtime\ManagedInput.cs' 'internal static bool Active => is_playing;' 'internal static bool Active => is_playing && !KeyboardSimulation.Broken;'
    }
    'MUT-CI3' {
        # ④ 退回 AnyKeyCode(null) 占位：这不是注入按键，只是骗过 CheckPreHoldFail。
        # 占位项会被 ValidInputWasReleased 静默 RemoveAt，holdKeys 里从来没有真实键。
        Backup 'Features\Replay\Patches\Patch_InputInjection.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_InputInjection.cs' 'ManagedInput.Append(keys, ButtonState.IsDown);' 'keys.Add(new AnyKeyCode(null));'
    }
    'MUT-CI4' {
        # ⑤ **注入时机回归（用户 2026-10-22 实测「仍然没用」的真因之一）**：
        # 把记账从 PlayerControl_Update 的 Prefix 退回 Won_Update 的 Postfix。
        # 游戏在 PlayerControl_Update 内部就调 Simulated_PlayerControl_Update 读输入
        # （scrController.cs:552，读取点在 scrPlayer.cs:417/430/433/434），
        # 记在它之后 = 每帧先读后写，事件永远晚一帧，现象就是"注入了但游戏没反应"。
        # 只删 Prefix 的那两行（方法体只剩调用 PumpInput），保留 UpdateInput 那条。
        Backup 'Features\Replay\Patches\Patch_InputInjection.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_InputInjection.cs' 'typeof(scrController), "PlayerControl_Update", PatchType.Prefix' 'typeof(scrController), "PlayerControl_Update", PatchType.Postfix'
        ReplaceExact 'Features\Replay\Patches\Patch_InputInjection.cs' 'typeof(scrController), "UpdateInput", PatchType.Prefix' 'typeof(scrController), "UpdateInput", PatchType.Postfix'
    }
    'MUT-CI9' {
        # ⑤b 帧戳语义回归：WentDown 从"帧戳相等"退回"集合里有这个键"。
        # 按下集合靠清空实现时，无待办事件的那一帧走不到清空，按下会一直挂着，
        # mainPressCount 每帧都为真——连续命中段会被灌入多余的 keyTimes。
        Backup 'Features\Replay\Runtime\ManagedInput.cs'
        ReplaceExact 'Features\Replay\Runtime\ManagedInput.cs' 'case ButtonState.WentDown: return PressedFrame[vk] == frame;' 'case ButtonState.WentDown: return Held[vk];'
    }
    'MUT-CI5' {
        # ⑦ 平台守卫失效：SendInputs 在非 Windows 上不再提前返回。
        # user32 不存在时这里是 DllNotFoundException（不是 return 0），而调用点
        # 在回放每帧的路径上——一次异常就打断整帧的输入与命中推进。
        #
        # 锚点是 _dllMissing 闩锁，不是历史上那个 Available 属性（ba92948 清理
        # 叙述性注释时把 Available/Broken 一并删了，旧锚点从此 0 命中、变异失效）。
        Backup 'Features\Replay\Runtime\KeyboardSimulation.cs'
        ReplaceExact 'Features\Replay\Runtime\KeyboardSimulation.cs' 'if (_dllMissing) return;' ''
    }
    'MUT-CI7' {
        # ⑧ 注入层下沉回归：把 GetMain 的补丁从 RDInput 静态入口挪到 RDInputType 层。
        # 同步模式照常能跑，异步模式整条不动——AsyncInputManager 在玩家操作期间
        # 把 keyboardInput.isActive 置 false，那一层根本不参与汇总。
        Backup 'Features\Replay\Patches\Patch_InputInjection.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_InputInjection.cs' '[SpectrePatch(typeof(RDInput), "GetMain"' '[SpectrePatch(typeof(RDInputType), "GetMain"'
    }
    'MUT-CI6' {
        # ⑦b 录制侧绕过平台探针：直接调 user32 的 GetKeyboardState。
        # 非 Windows 上录制一开局就每帧抛异常，回放文件里一个按键事件都没有。
        Backup 'Features\Replay\Runtime\ReplayRecorder.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayRecorder.cs' 'KeyboardSimulation.SampleKeyState(CurrKeyState);' 'KeyboardSimulation.GetKeyboardState(CurrKeyState);'
    }
    'MUT-KM1' {
        # ⑪d 键位重映射界面回归：删掉对照表绘制入口，只留总开关。
        # 后果是玩家能拨开关、却一行对照都加不了——「有开关但改不了」，
        # 正是 settings-ui-audit 那条「无界面但被消费」的翻版。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' '                DrawKeyRemapList();' ''
    }
    'MUT-KM2' {
        # ⑪e 写回只序列化、不重建运行时表。
        # 界面显示改了、JSON 也写了，但本次会话内 key_code_convert 仍是旧值——
        # 现象是「改完当场不生效，重启才生效」，玩家会以为是自己没保存。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' '            Settings.BuildKeyCodeConvertTable();   // 这一步不能省：只写 JSON 不重建表，本次会话内映射仍是旧的' '            // （变异：故意不重建运行时映射表）'
    }
    'MUT-KM3' {
        # ⑰g 把显示层改回「再过一次正向映射表」——历史上的真实写法。
        #
        #    后果：映射 R→Space 时，问 R 得到 map[82]=32、Held[32] 为真 ⇒ **R 亮**；
        #    开 LimitKey 后表外全填 0，Space 不亮、只剩 R 亮，看起来像映射没生效。
        #    2026-10-23 用户报「我把它映射为空格了，为什么回放反而是 R 键」。
        Backup 'Features\Replay\Runtime\KeyViewerBridge.cs'
        ReplaceExact 'Features\Replay\Runtime\KeyViewerBridge.cs' '            return SkyHook.SkyHookKeyMapper.KeyLabelToNativeKeyCode(label);' '            return Settings.key_code_convert[SkyHook.SkyHookKeyMapper.KeyLabelToNativeKeyCode(label)];'
    }
    'MUT-KM4' {
        # ⑰h 判定层把 KeyCode 直接当下标（不换算成原生 VK）。
        #
        #    字母/方向键全错位：KeyCode.Q=113 而事件存在 81，LeftArrow=276 直接越界。
        #    只有 Space/Esc/Enter 因两套编码同值才碰巧正常——这正是它长期没暴露的原因。
        Backup 'Features\Replay\Runtime\ManagedInput.cs'
        ReplaceExact 'Features\Replay\Runtime\ManagedInput.cs' '        int index = ToNativeVk(vk);' '        int index = (int)vk;'
    }
    'MUT-CI10' {
        # ⑪b 广播判据回归：asyncInject 从 Injectable 退回 Usable。
        #
        # Usable 要求 asyncKeyboard.isActive，而那个值只在 PlayerControl 为真
        # （AsyncInputManager.cs:156）。退回去的后果是：非 PlayerControl 状态下
        # Inject 根本不被调用、KeyUpdated.Invoke 不发生 —— 直接订阅 SkyHook 事件流的
        # 键位显示模组（JipperResourcePack 的 KeyViewer.cs:2216）整段失明，
        # 而游戏判定与 RDInput 系模组都还正常，极难定位。
        #
        # 锚点必须带 `bool asyncInject = ` 前缀：Injectable 在 ReplayPlayer 里出现
        # 两次（另一处是 Stop 的 ReleaseLeakedKey 守卫），只写成员名会命中 2 次、
        # 变异失效（exit 2）。
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayPlayer.cs' 'bool asyncInject = AsyncInputInjector.Injectable' 'bool asyncInject = AsyncInputInjector.Usable'
    }

    'MUT-CI11' {
        # Save legacy warning regression: report the first failed attempt even though
        # SaveFile immediately retries with a safe filename. The user then sees two
        # unrelated outcomes for one save action.
        Backup 'State\SpectreState.cs'
        ReplaceExact 'State\SpectreState.cs' 'if (notify && (success || retry)) TriggerMessage(message);' 'if (notify) TriggerMessage(message);'
    }

    'MUT-CI12' {
        # Manual-save hotkey fan-out regression: two Harmony postfixes on the
        # same Update both observe GetKeyDown and start a save for one key press.
        Backup 'Features\Replay\Patches\Patch_Misc.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Misc.cs' 'if (!ManualSaveHotkey.TryConsume()) return;' 'if (false) return;'
    }

    'MUT-CI13' {
        # Quartz rain-clock regression: keep the reflection surface but stop
        # entering its external driver, so rain follows the wall clock again.
        Backup 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs' 'quartzBegin.Invoke(null, new object[] { quartzClock });' '// quartzBegin.Invoke(null, new object[] { quartzClock });'
    }

    'MUT-CI14' {
        # Quartz replay-input regression: its driver queue receives only the
        # clock and no replay edges, leaving highlights/rains blind during render.
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        # The same call also appears in RebuildHeldInputs. Mutate only the private
        # PumpInput overload so this case stays about live edge delivery.
        $lines = Lines 'Features\Replay\Runtime\ReplayPlayer.cs'
        $start = -1
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Contains('private static void PumpInput(double songPosition')) { $start = $i; break }
        }
        if ($start -lt 0) { throw 'MUT-CI14 PumpInput 锚点未找到' }
        $end = -1
        for ($i = $start + 1; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Contains('internal static bool ReplayHitOld')) { $end = $i; break }
        }
        if ($end -lt 0) { throw 'MUT-CI14 方法收尾未找到' }
        $hit = 0
        for ($i = $start + 1; $i -lt $end; $i++) {
            if ($lines[$i].Contains('Features.VideoRender.RenderOverlayCapture.QuartzKey(aggregateVk, ev.IsPressed);')) {
                $lines[$i] = '// mutated'
                $hit++
            }
        }
        if ($hit -ne 1) { throw "MUT-CI14 命中 $hit 次（应为 1）" }
        SetLines 'Features\Replay\Runtime\ReplayPlayer.cs' $lines
    }

    'MUT-CI15' {
        # Quartz seek regression: stale Quartz-held keys survive a timeline jump
        # because the viewer's external state is not reset before rebuilding.
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        # SyncQuartzHeld intentionally calls the same reset method; limit this
        # mutation to the shared prefix rebuild used by seek paths.
        $lines = Lines 'Features\Replay\Runtime\ReplayPlayer.cs'
        $start = -1
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Contains('private static void RebuildHeldInputs(int restoreFrom = 0)')) { $start = $i; break }
        }
        if ($start -lt 0) { throw 'MUT-CI15 RebuildHeldInputs 锚点未找到' }
        $end = -1
        for ($i = $start + 1; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Contains('internal static void SyncQuartzHeld()')) { $end = $i; break }
        }
        if ($end -lt 0) { throw 'MUT-CI15 方法收尾未找到' }
        $hit = 0
        for ($i = $start + 1; $i -lt $end; $i++) {
            if ($lines[$i].Contains('Features.VideoRender.RenderOverlayCapture.ResetQuartzKeys();')) {
                $lines[$i] = '// mutated'
                $hit++
            }
        }
        if ($hit -ne 1) { throw "MUT-CI15 命中 $hit 次（应为 1）" }
        SetLines 'Features\Replay\Runtime\ReplayPlayer.cs' $lines
    }

    'MUT-CI16' {
        # First-frame regression: Quartz priming itself may discard the input
        # queued while VideoFrameSource installed its external driver.
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'if (frameIndex == 0)' 'if (false)'
    }

    'MUT-CI17' {
        # Construction failure regression: leave the virtual clock and camera
        # capture installed when VideoFrameSource throws before the caller gets a
        # reference to dispose.
        Backup 'Features\VideoRender\Pipeline\VideoFrameSource.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoFrameSource.cs' 'CleanupOnConstructionFailure();' '// mutated'
    }

    'MUT-CI18' {
        # Seek regression: KeyEventIndex moves, but ManagedInput and Quartz are
        # rebuilt from different code paths and disagree after the jump.
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        $lines = Lines 'Features\Replay\Runtime\ReplayPlayer.cs'
        $start = -1
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Contains('internal static bool SeekToTime(double targetSongPosition)')) { $start = $i; break }
        }
        if ($start -lt 0) { throw 'MUT-CI18 SeekToTime 锚点未找到' }
        $end = -1
        for ($i = $start + 1; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Contains('private static void RebuildHeldInputs(int restoreFrom = 0)')) { $end = $i; break }
        }
        if ($end -lt 0) { throw 'MUT-CI18 方法收尾未找到' }
        $hit = 0
        for ($i = $start + 1; $i -lt $end; $i++) {
            if ($lines[$i].Contains('RebuildHeldInputs();')) {
                $lines[$i] = '// mutated'
                $hit++
            }
        }
        if ($hit -ne 1) { throw "MUT-CI18 命中 $hit 次（应为 1）" }
        SetLines 'Features\Replay\Runtime\ReplayPlayer.cs' $lines
    }

    'MUT-CI19' {
        # Empty-replay regression (2026-11-07): the pump must re-verify the
        # recording patches mid-run; the before-record check alone loses the
        # race against JAPatcher rewrites that land after it.
        Backup 'Features\Replay\Patches\Patch_InputInjection.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_InputInjection.cs' 'try { RecordPatchWatchdog(); }' 'try { }'
    }

    'MUT-CI20' {
        # Empty-replay regression (2026-11-07): a replay that progressed tiles
        # with zero hits must stay blocked at save time; muting the guard
        # resurrects the silent unplayable-file mystery.
        Backup 'State\SpectreState.cs'
        ReplaceExact 'State\SpectreState.cs' 'data.HitSnapshots.Count == 0 && (data.EndTile ?? 0) > (data.StartTile ?? 0)' 'data.HitSnapshots.Count < 0 && (data.EndTile ?? 0) > (data.StartTile ?? 0)'
    }

    'MUT-CI21' {
        # Ledger-present-but-dead regression (2026-11-07): when the HarmonyX
        # ledger still lists the Hit prefix but it no longer executes, only the
        # forced unpatch+repatch rebuilds the detour; dropping the probe call
        # resurrects the all-session empty-replay mystery.
        Backup 'Features\Replay\Patches\Patch_InputInjection.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_InputInjection.cs' 'SpectrePatchHub.ForceRebuild(typeof(Patch_Hit));' '// mutated'
    }

    'MUT-D30' {
        # Cloud list parity regression (2026-11-07): the cloud row's replay
        # button must switch to unload once that entry is loaded; reverting the
        # label to a constant leaves it permanently reading "replay".
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'cloudReplayLabel = Loc.T(loaded ? "playback.unload" : "playback.replay")' 'cloudReplayLabel = Loc.T("playback.replay")'
    }

    'MUT-D31' {
        # Row-height regression (2026-11-07): the single-line label styles must
        # disable wordWrap explicitly; inheriting it from the runtime skin wraps
        # long filenames onto two lines and breaks the button column alignment.
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' '_bold = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, fontStyle = FontStyle.Bold, clipping = TextClipping.Clip, wordWrap = false };' '_bold = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, fontStyle = FontStyle.Bold, clipping = TextClipping.Clip };'
    }

    'MUT-D32' {
        # Freeze-diagnosis regression (2026-11-07): the render start chain must
        # log stage timings; dropping the level-start observation blinds every
        # future freeze report.
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'LogTiming("level-start");' '// mutated'
    }

    'MUT-D33' {
        # Render-stutter regression (2026-11-07): the NVENC probe must outlive
        # the ~5s ffmpeg spawn cost; a 5s timeout kills NVENC before it starts
        # and every render falls back to CPU x264.
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'if (!probe.WaitForExit(15000))' 'if (!probe.WaitForExit(5000))'
    }

    'MUT-D34' {
        # Badge desync regression (2026-11-07): a successful render unloads the
        # replay; the replay list must drop its loaded badge in step or it keeps
        # showing/unloading an already-unloaded file.
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'SpectreReplay.Pages.Pages.NotifyReplayUnloaded();' '// mutated'
    }

    'MUT-D35' {
        # Horizontal-scrollbar regression (2026-11-07): ScrollArea must not
        # force a horizontal bar; with alwaysShowHorizontal the default-skin
        # bar leaks into the custom UI on every list.
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' 'BeginScrollView(pos, false, false, height)' 'BeginScrollView(pos, false, true, height)'
    }

    'MUT-D36' {
        # Hash-gate removal regression (2026-11-07 user ruling): the floor/
        # speed/time hashes must stay out of the playback gate; re-adding the
        # speed reject resurrects the editor-workflow false rejections.
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' '// 2026-11-07 用户裁定：楼层/速度/时间三个哈希不再参与播放门。' 'if (data.SpeedHashS.HasValue && data.SpeedHashS.Value != 0) { Reject(LocalizationManager.GetLocalizedText("note.play_error2")); return; }'
    }

    'MUT-D37' {
        # Early-keys diagnosis regression (2026-11-07): the first-key deviation
        # log is the only quantified evidence for early/late key reports;
        # dropping it blinds every future timing investigation.
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayPlayer.cs' 'Debug.Log("[SpectreReplay] 回放首键注入：键时间 "' 'Debug.Log("mutated"'
    }

    'MUT-D38' {
        # Mid-start key timing regression (2026-11-07): the checkpoint lead-in
        # (States.Checkpoint) must pump too; without it the first injected key
        # lands ~345ms after the judgment opens and the replay desyncs at once.
        Backup 'Features\Replay\Patches\Patch_InputInjection.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_InputInjection.cs' '[SpectrePatch(typeof(scrController), "Checkpoint_Update", PatchType.Prefix, Feature = FeatureKeys.Replay)]' '// mutated'
    }

    'MUT-D39' {
        # Mid-start cursor anchor regression (2026-11-07): the key cursor must
        # anchor at entryTimeAfterExtraBeats (the judgment-open point); anchoring
        # at entryTime makes pre-judgment presses the "first key" and the replay
        # injects them 345ms late.
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayPlayer.cs' 'double targetTime = ADOBase.lm.listFloors[targetFloor].entryTimeAfterExtraBeats;' 'double targetTime = ADOBase.lm.listFloors[targetFloor].entryTime;'
    }

    'MUT-D40' {
        # Equal-start skip regression (2026-11-07): replaying from the replay's
        # own start floor must still align the cursor (the lead-in contains
        # pre-judgment presses); skipping the alignment injects them ~350ms late.
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        $lines = Lines 'Features\Replay\Patches\Patch_Lifecycle.cs'
        $hit = 0
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Trim() -eq 'if (is_playing)' -and $i + 1 -lt $lines.Count -and $lines[$i + 1].Trim() -eq 'ReplayPlayer.FastForward(GCS.checkpointNum, runStartAlignment: true);') {
                $lines[$i] = '            if (is_playing && GCS.checkpointNum != data.StartTile)'
                $hit++
            }
        }
        if ($hit -ne 1) { throw "MUT-D40 命中 $hit 次（应为 1）" }
        SetLines 'Features\Replay\Patches\Patch_Lifecycle.cs' $lines
    }

    'MUT-D41' {
        # Horizontal-scrollbar skin regression (2026-11-07): ScrollArea must
        # restyle the horizontal scrollbar with the custom track/thumb; swapping
        # back the saved default leaks the native grey bar into the custom UI.
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' 'skin.horizontalScrollbar = _barH;' 'skin.horizontalScrollbar = _skin.horizontalScrollbar;'
    }

    'MUT-D42' {
        # Key-sound warning regression (2026-11-07): the record-keybd section
        # must carry the yellow "may be imperfect" warning; dropping it leaves
        # players recording keyboard music without knowing the caveat.
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'OnGui.Note("record.keybd.warn", Gui.WarnCol);' '// mutated'
    }

    'MUT-D43' {
        # Mirror-key release regression (2026-11-07): Stop must capture the
        # mirror-release decision BEFORE flipping is_playing. ManagedInput.Mirror
        # contains is_playing, so gating the release block on it afterwards makes
        # it dead and OS-level keys stick until the player physically re-presses.
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayPlayer.cs' 'bool releaseMirrorKeys = _mirrorUsedThisPlayback;' 'bool releaseMirrorKeys = PlayMode && ManagedInput.Mirror;'
    }

    'MUT-D44' {
        # Quartz live-bridge regression (2026-11-07): the rebuild must seed the
        # NET held set, not replay historical edges — feeding every past down
        # spawns a burst of fake rain at every (re)start ("keys pressed at
        # playback start", user-reported). Dropping SeedHeld reverts to that.
        # 突变形状对准真实退化：开局/跳转重建丢掉净态播种，石英 KV 回到
        # 「按键不显示/开局假雨」的旧病。接线判据必须红。
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        $lines = Lines 'Features\Replay\Runtime\ReplayPlayer.cs'
        $hit = 0
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Trim() -eq 'QuartzLiveBridge.SeedHeld();') {
                $lines[$i] = '                // mutated'
                $hit++
            }
        }
        if ($hit -ne 1) { throw "MUT-D44 命中 $hit 次（应为 1）" }
        SetLines 'Features\Replay\Runtime\ReplayPlayer.cs' $lines
    }

    'MUT-D45' {
        # Run-start rebuild regression (2026-11-07): at run-start alignment the
        # countdown prefix must NOT be restored as held state — judgment was
        # closed then, and restoring it lights Q/2/=/Back/Del up from the first
        # frame ("keys pressed at playback start"; user-reported on Nostalgia:
        # 118 countdown events, 5 keys net-held at 0.000). Reverting to a full
        # prefix restore must turn the new gate red.
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayPlayer.cs' 'int restoreFrom = runStartAlignment ? KeyEventIndex : 0;' 'int restoreFrom = 0;'
    }

    'MUT-D46' {
        # Results max-used-keys regression (2026-11-08): the game hides this row
        # unless >10 keys were used at once. If the threshold rewrite is dropped,
        # the setting still exists but every ordinary run silently hides the row.
        Backup 'Features\Results\Patch_AlwaysShowMaxUsedKeys.cs'
        ReplaceExact 'Features\Results\Patch_AlwaysShowMaxUsedKeys.cs' 'list[i + 1].operand = (sbyte)-1;' 'list[i + 1].operand = (sbyte)10;'
    }

    'MUT-D47' {
        # CheryTools KV regression (2026-11-08): CT's Update early-returns when
        # no physical key is down and _hasTrackedPressed is false, so during
        # replay (physical input isolated) PollInputStates never runs at all.
        # Dropping the gate-opening prefix makes the whole bridge a no-op —
        # exactly the "CT KV shows nothing during replay" user report.
        Backup 'Features\Replay\Runtime\CheryToolsKvBridge.cs'
        ReplaceExact 'Features\Replay\Runtime\CheryToolsKvBridge.cs' '_hasTrackedPressed.SetValue(__instance, true);' '_hasTrackedPressed.SetValue(__instance, false);'
    }

    'MUT-D48' {
        # 开启时滑块仍停在左端。
        Backup 'Ui\Gui.cs'
        ReplaceExact 'Ui\Gui.cs' 'Mathf.Lerp(track.x + inset, track.xMax - inset - diameter, k)' 'track.x + inset'
    }

    'MUT-D49' {
        # Effect-preset whitelist regression (2026-11-08): every presettable
        # toggle must be mapped. Dropping the Cameras mapping makes imports
        # silently skip that category while the toast still reports success.
        Backup 'Features\EffectRemover\EffectPresets.cs'
        ReplaceExact 'Features\EffectRemover\EffectPresets.cs' 'case "EffectRemoverCameras":' 'case "MUT_CamerasLost":'
    }

    'MUT-D50' {
        # Effect-preset import path regression (2026-11-08): the "open presets
        # folder" button is the only import entry point for external .json
        # files. Mutating it away must turn the page-wiring gate red.
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' '() => EffectPresets.OpenFolder()' '() => { }'
    }

    'MUT-D51' {
        # Effect-preset sub-tab regression (2026-11-08 user report): the modern
        # window filters sections by "section key == sub-tab key", so an
        # unregistered presets section is completely invisible ("找不到 UI
        # 配置设置"). Dropping the registration must turn the gate red.
        Backup 'Ui\OnGui.cs'
        ReplaceExact 'Ui\OnGui.cs' '"effects.master", "effects.presets",' '"effects.master",'
    }

    'MUT-D52' {
        # JRP rain-clock regression (2026-11-08 user report): JRP 1.6 marks
        # KeyViewer.get_CurrentTicks as aggressiveinlining, so patching the getter
        # alone can be bypassed by JIT-inlined copies inside RainManager.Update —
        # rain then follows the wall clock and looks several times too fast in
        # rendered video. Dropping the RainManager call-site replacement must
        # turn the gate red.
        Backup 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs' 'if (rain != null) patched += InstallCallSitePatch(rain, "Update");' '// mutated'
    }

    'MUT-D53' {
        # Robustness regression (2026-11-08, another user's render log): game
        # clock stuck at start → 4 re-anchors burned → render kept producing a
        # frozen black-frame video. The re-anchor loop abort must exist.
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'if (reAnchors >= 4)' 'if (reAnchors < 0)'
    }

    'MUT-D54' {
        # Countdown-loss regression (2026-11-08, user log): the 1.3s frame-source
        # cold start ran the game in real time and burned the remaining countdown
        # (takeover at songposition=-1.266s, capture-ready anchor already +0.03s).
        # Disarming the deferral puts StartMusic back on the real-time clock during
        # the cold-start window: the countdown burns before capture and the schedule
        # domain desyncs from the pinned clock.
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'Patch_VideoDeferStartMusic.Arm();' '/* MUT-D54: deferral disarmed */'
    }

    'MUT-D14' {
        # ㉔ BPM 回归：官方关卡退回硬写 0（详情面板重新显示成问号）。
        Backup 'Features\Replay\Patches\Patch_Lifecycle.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Lifecycle.cs' 'data.Bpm = CurrentBpm();' 'data.Bpm = 0.0;'
    }
    'MUT-D8' {
        # ㉓b 副作用回归：读详情改用会碰键盘音的 LoadReplay。
        Backup 'Features\Replay\Data\ReplayFileInfo.cs'
        ReplaceExact 'Features\Replay\Data\ReplayFileInfo.cs' 'if (!ReplayManager.ReadReplayData(out data, path))' 'if (!ReplayManager.LoadReplay(out data, path))'
    }
    'MUT-D9' {
        # ㉓c 收起回归：删文件后不再收起展开位（下一帧去读不存在的路径）。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'ReplayInfoPanel.Forget(path);' ''
    }
    'MUT-D10' {
        # ㉓d 字面量回归：把判定文案键的**字面量数组整个拿掉**，只留动态拼接。
        #      这正是该判据拦的形态——键不再是字面量，Loc 反向判据会把
        #      那 16 个 key 判成死键（或者有人为了让判据过而把死键留在表里）。
        #      注意不能只改取值那一行：数组还在，字面量计数照样达标（假阴性）。
        Backup 'Features\Replay\Data\ReplayFileInfo.cs'
        $lines = Lines 'Features\Replay\Data\ReplayFileInfo.cs'
        $start = -1
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Contains('string[] JudgmentLocaleKeys')) { $start = $i; break }
        }
        if ($start -lt 0) { throw 'MUT-D10 锚点未找到' }
        $end = -1
        for ($i = $start + 1; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Trim() -eq '};') { $end = $i; break }
        }
        if ($end -lt 0) { throw 'MUT-D10 收尾未找到' }
        $out = @()
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($i -gt $start -and $i -lt $end) { continue }
            $out += $lines[$i]
        }
        SetLines 'Features\Replay\Data\ReplayFileInfo.cs' $out
    }    'MUT-D3' {
        # ㉒b 两段式回归：把「第一次点击只进入待确认」那道早退去掉，
        #      第一次点击就直接删 —— 手滑一次那局回放就没了。
        #      锚点用 _pendingDelete = path;（if (!pending) 在云端下载/云端
        #      配置两处同文，2026-11-07 曾因命中 3 次而失效）。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' '_pendingDelete = path;' '// mutated'
    }
    'MUT-D4' {
        # ㉒c 连带卸载回归：删掉当前载入的那份后不清 _loadedPath，
        #      界面会一直写着「已载入」一个不存在的文件。
        Backup 'Pages\Pages.cs'
        $lines = Lines 'Pages\Pages.cs'
        $start = -1
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Contains('private static void AfterReplayDeleted')) { $start = $i; break }
        }
        if ($start -lt 0) { throw 'MUT-D4 锚点未找到' }
        $hit = 0
        for ($i = $start; $i -lt [Math]::Min($start + 40, $lines.Count); $i++) {
            if ($lines[$i].Contains('_loadedPath = "";')) {
                $lines[$i] = $lines[$i].Replace('_loadedPath = "";', '// mutated')
                $hit++
            }
        }
        if ($hit -ne 1) { throw "MUT-D4 命中 $hit 次" }
        SetLines 'Pages\Pages.cs' $lines
    }
    'MUT-D5' {
        # ㉒d 列表缓存回归：删完不刷缓存，被删的那行还会挂 1 秒，
        #      玩家再点一下就是删一个不存在的路径。
        Backup 'Pages\Pages.cs'
        $lines = Lines 'Pages\Pages.cs'
        $start = -1
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i].Contains('private static void AfterReplayDeleted')) { $start = $i; break }
        }
        if ($start -lt 0) { throw 'MUT-D5 锚点未找到' }
        $hit = 0
        for ($i = $start; $i -lt [Math]::Min($start + 40, $lines.Count); $i++) {
            if ($lines[$i].Contains('_replayCache = null;')) {
                $lines[$i] = $lines[$i].Replace('_replayCache = null;', '// mutated')
                $hit++
            }
        }
        if ($hit -ne 1) { throw "MUT-D5 命中 $hit 次" }
        SetLines 'Pages\Pages.cs' $lines
    }
    'MUT-D6' {
        # ㉒a 入口回归：列表行里不再画删除按钮（功能整个消失）。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'DrawDeleteFileButton(captured);' ''
    }
    'MUT-MUX1' {
        # 音画偏移回归：正偏移分支失效。实机滞后不再
        # 生效——用户校准（inputOffset=120ms）原样烧进成片，音频比画面提前。
        # MuxOffsetCheck ②b/③b/④ 钉的就是这个形态：命令行退回无偏移。
        Backup 'Features\VideoRender\Pipeline\RenderMuxPolicy.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderMuxPolicy.cs' '(offset > 0 ? "-itsoffset " + number + " " : "") + "-i " + Quote(path)' '"-i " + Quote(path)'
    }
    'MUT-MUX2' {
        # 音画偏移回归：跟随分支读成 0。全新会话的第一次渲染拿不到校准，
        # 偏移恒 0，玩家以为跟随模式在工作、实际是死的。MuxOffsetCheck ⑤ 钉的形态。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' '? (double)scrConductor.calibration_i' '? 0.0'
    }
    'MUT-MUX3' {
        # 成片完整性回归：移除音频补齐。音频采集短于视频时，-shortest 会直接
        # 截掉视频结尾，但收尾仍报 Completed。RenderOutputCheck RO04-RO06 钉住 apad。
        Backup 'Features\VideoRender\Pipeline\RenderMuxPolicy.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderMuxPolicy.cs' 'string audioFilter = gainDb == 0 ? "apad" : "volume=" + gainDb.ToString(CultureInfo.InvariantCulture) + "dB,apad";' 'string audioFilter = gainDb == 0 ? "" : "volume=" + gainDb.ToString(CultureInfo.InvariantCulture) + "dB";'
    }
    'MUT-AH1' {
        Backup 'Patch\Shared\SpectrePatchHub.cs'
        ReplaceExact 'Patch\Shared\SpectrePatchHub.cs' 'if (!failed) spec.Applied = false;' 'spec.Applied = false;'
    }
    'MUT-AH15' {
        Backup 'Patch\Shared\SpectrePatchHub.cs'
        ReplaceExact 'Patch\Shared\SpectrePatchHub.cs' 'if (!failed) spec.Applied = false;' 'if (!failed) spec.Applied = true;'
    }
    'MUT-AH16' {
        Backup 'Features\Replay\Timeline\TimelineController.cs'
        ReplaceExact 'Features\Replay\Timeline\TimelineController.cs' 'player.lastHit = floors[floor].entryTime;' 'player.lastHit = target;'
        ReplaceExact 'Features\Replay\Timeline\TimelineController.cs' 'player.planetarySystem.ScrubToFloorNumber(floor);' '// mutant: retain countdown geometry'
    }
    'MUT-AH2' {
        Backup 'Ui\UiInputBlock.cs'
        ReplaceExact 'Ui\UiInputBlock.cs' 'if (_root != null && _image != null) return;' 'if (_root != null) return;'
        ReplaceExact 'Ui\UiInputBlock.cs' '                Destroy();' '                // mutant: retain broken root'
    }
    'MUT-AH3' {
        Backup 'Features\Replay\Codec\BoundedFile.cs'
        ReplaceExact 'Features\Replay\Codec\BoundedFile.cs' 'length > maxBytes' 'length > int.MaxValue'
    }
    'MUT-AH4' {
        Backup 'Features\Replay\Codec\BoundedFile.cs'
        ReplaceExact 'Features\Replay\Codec\BoundedFile.cs' 'if (count == 0) throw new EndOfStreamException("Input shrank during bounded read");' 'if (count == 0) break;'
    }
    'MUT-AH5' {
        Backup 'Features\Replay\Codec\BoundedFile.cs'
        ReplaceExact 'Features\Replay\Codec\BoundedFile.cs' 'if (stream.ReadByte() != -1)' 'if (false)'
    }
    'MUT-AH6' {
        Backup 'Features\Replay\Codec\BoundedFile.cs'
        ReplaceExact 'Features\Replay\Codec\BoundedFile.cs' 'return data;' 'return new byte[data.Length];'
    }
    'MUT-AH7' {
        Backup 'Features\VideoRender\Pipeline\VideoAudioTrack.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoAudioTrack.cs' 'currentRate != SampleRate || currentChannels != Channels' 'false'
    }
    'MUT-AH8' {
        # Async render clock must include the game's calibration_i term.
        Backup 'Features\VideoRender\Patches\VideoRenderClockPatches.cs'
        ReplaceExact 'Features\VideoRender\Patches\VideoRenderClockPatches.cs' '(double)scrConductor.calibration_i)' '0.0)'
    }
    'MUT-AH9' {
        # UI replay decode must not run PBKDF2/codec work on its caller thread.
        Backup 'Features\Replay\Runtime\ReplayReadOperation.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayReadOperation.cs' '=> Task.Run(operation);' '=> Task.FromResult(operation());'
    }
    'MUT-AH10' {
        Backup 'Features\VideoRender\Patches\VideoRenderPatches.cs'
        ReplaceExact 'Features\VideoRender\Patches\VideoRenderPatches.cs' 'if (scheduledCleanupGeneration == generation) return;' 'if (false) return;'
    }
    'MUT-AH11' {
        Backup 'Features\VideoRender\Patches\VideoRenderPatches.cs'
        ReplaceExact 'Features\VideoRender\Patches\VideoRenderPatches.cs' 'double nextAttempt = 0.5;' 'double nextAttempt = double.PositiveInfinity;'
    }
    'MUT-AH12' {
        Backup 'Features\VideoRender\Patches\VideoRenderPatches.cs'
        ReplaceExact 'Features\VideoRender\Patches\VideoRenderPatches.cs' 'while (watch.Elapsed.TotalSeconds < 30.0 && generation == cleanupGeneration)' 'while (watch.Elapsed.TotalSeconds < 30.0)'
        ReplaceExact 'Features\VideoRender\Patches\VideoRenderPatches.cs' 'if (generation != cleanupGeneration) yield break;' 'if (false) yield break;'
    }
    'MUT-AH13' {
        Backup 'Features\Replay\Timeline\TimelineController.cs'
        ReplaceExact 'Features\Replay\Timeline\TimelineController.cs' 'SongPosition = target,' 'SongPosition = 0,'
    }
    'MUT-AM1' {
        Backup 'Ui\Timeline\TimelineOverlay.cs'
        ReplaceExact 'Ui\Timeline\TimelineOverlay.cs' 'keys[i] < end ||' 'keys[i] <= end ||'
    }
    'MUT-AH14' {
        Backup 'Features\Replay\Timeline\TimelineController.cs'
        ReplaceExact 'Features\Replay\Timeline\TimelineController.cs' 'if (!ReferenceEquals(request.Replay, SpectreState.data)) return;' ''
    }
    'MUT-AM2' {
        Backup 'Features\Replay\Timeline\ReplayTimeline.cs'
        ReplaceExact 'Features\Replay\Timeline\ReplayTimeline.cs' 'FindSortedKeyIndexAtOrAfter(double time) => LowerBound(_keyTimes, time);' 'FindSortedKeyIndexAtOrAfter(double time) => LowerBound(_keyTimes, Clamp(time));'
    }
    'MUT-AM3' {
        Backup 'Ui\Timeline\TimelineOverlay.cs'
        ReplaceExact 'Ui\Timeline\TimelineOverlay.cs' 'int buckets = maxM;' 'int buckets = maxM; GC.KeepAlive(new int[buckets]);'
    }
    'MUT-AC1' {
        Backup 'Features\Cloud\CloudReplay.cs'
        ReplaceExact 'Features\Cloud\CloudReplay.cs' 'if (!isWav)' 'if (false)'
    }
    'MUT-AC2' {
        Backup 'Features\Cloud\CloudReplay.cs'
        ReplaceExact 'Features\Cloud\CloudReplay.cs' 'if (result.Data == null) { error = "decode_failed"; return false; }' 'if (false) { error = "decode_failed"; return false; }'
        ReplaceExact 'Features\Cloud\CloudReplay.cs' 'if (validation.GetAwaiter().GetResult().Data == null)' 'if (false)'
    }
    'MUT-AC3' {
        Backup 'Features\Cloud\CloudReplay.cs'
        ReplaceExact 'Features\Cloud\CloudReplay.cs' "while (!validation.IsCompleted) yield return null;`n                        if (canContinue != null && !canContinue()) yield break;" "while (!validation.IsCompleted) yield return null;`n                        if (false) yield break;"
    }
    'MUT-AC4' {
        Backup 'Features\Cloud\CloudReplay.cs'
        ReplaceExact 'Features\Cloud\CloudReplay.cs' "if (File.Exists(path)) continue;`n                    try" "if (false) continue;`n                    try"
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (AtomicFile.WriteNewAllBytes(path, bytes)) result.Restored++;' 'AtomicFile.WriteAllBytes(path, bytes); result.Restored++;'
    }
    'MUT-AC5' {
        Backup 'Features\Cloud\CloudReplay.cs'
        ReplaceExact 'Features\Cloud\CloudReplay.cs' 'if (bytes.Length > maxBytes)' 'if (false)'
    }
    'MUT-AC6' {
        Backup 'Features\Cloud\CloudReplay.cs'
        ReplaceExact 'Features\Cloud\CloudReplay.cs' 'if (File.Exists(operation.LocalPath)) operation.BodyExisted = true;' 'if (false) operation.BodyExisted = true;'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'wrote = AtomicFile.WriteNewAllBytes(operation.LocalPath, operation.Body);' 'AtomicFile.WriteAllBytes(operation.LocalPath, operation.Body); wrote = true;'
    }
    'MUT-AC7' {
        Backup 'Features\Cloud\CloudReplay.cs'
        ReplaceExact 'Features\Cloud\CloudReplay.cs' 'if (wrote || wavFetched)' 'if (wrote)'
    }
    'MUT-API1' {
        # 回放按键 API 回归：Note 不再发 ReplayKeyChanged。事件是外部键位显示
        # 订阅方唯一的推信号，删一行就断，而判定链毫无异常——典型的
        # 「无异常失效」。ApiSurfaceCheck ③ 钉的形态。
        Backup 'Features\Replay\Runtime\ManagedInput.cs'
        ReplaceExact 'Features\Replay\Runtime\ManagedInput.cs' 'API.SpectreAPI.RaiseReplayKeyChanged(aggregateVk, aggregatePressed);' '{ }'
    }
    'MUT-API2' {
        # 回放按键 API 回归：GetHeldReplayKeys 无回放分支返回 null。XML 注释
        # 承诺「不返回 null」，调用方 foreach 不判 null——NullReference 全在
        # 别人进程里炸。ApiSurfaceCheck ④ 钉的形态。
        Backup 'State\SpectreAPI.cs'
        ReplaceExact 'State\SpectreAPI.cs' 'if (!SpectreState.is_playing) return new ushort[0];' 'if (!SpectreState.is_playing) return null;'
    }
    'MUT-API3' {
        # 回放按键 API 回归：事件成员从对外面里删除。软依赖 mod 靠反射订阅，
        # 成员被删=订阅方静默失能，本模组无任何告警。ApiSurfaceCheck ② 钉的形态；
        # 同时证明 ① 的 Contains 型成员判据真的会咬。
        Backup 'State\SpectreAPI.cs'
        ReplaceExact 'State\SpectreAPI.cs' 'public static event Action<ushort, bool> ReplayKeyChanged;' ''
    }
    'MUT-RI1' {
        # ReplayInput 推桥回归：PumpInput 不再喂边沿。这类 KV 受控模式只认
        # 显式 ReplayInput 调用（RainingKeys 0.5.0 反编译实证），断喂=回放期间
        # 键位显示全程不亮，判定链毫无异常。ReplayInputBridgeCheck ③ 钉的形态。
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayPlayer.cs' 'ReplayInputBridge.Edge(aggregateVk, ev.IsPressed);' ''
    }
    'MUT-RI2' {
        # ReplayInput 推桥回归：Stop 不再发 OnEndInputs。回放结束后这类 KV
        # 卡死在受控模式——物理轮询已停（Key.Update 见 controlled 直接 return），
        # 画面永远停在最后一次按键。ReplayInputBridgeCheck ② 钉的形态。
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayPlayer.cs' 'ReplayInputBridge.Shutdown();' ''
    }
    'MUT-RI3' {
        # ReplayInput 推桥回归：接管日志不再收集目标名（started 列表恒空，
        # 整条「已接管」日志消失）。2026-11-12 用户实测的误诊源头是它的近亲
        # ——只打第一个目标名，读起来像第二个 KV 没被接管。
        # ReplayInputBridgeCheck ⑦ 钉的形态。
        Backup 'Features\Replay\Runtime\ReplayInputBridge.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayInputBridge.cs' 'started.Add(t.Origin);' ''
    }
    'MUT-ENC1' {
        # 视频编码矩阵回归：H.265 分支被改回 H.264。玩家选了 H.265，
        # 成片仍是 H.264，界面只显示实际编码器（DescribeEncoder 同理会变），
        # 但导出逻辑静默降级。EncoderMatrixCheck ① 钉的形态。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' '"-c:v libx265 -preset "' '"-c:v libx264 -preset "'
    }
    'MUT-ENC2' {
        # 码率模式回归：CBR 被退回 VBR。恒定码率需求（直播/硬件兼容）
        # 静默失效，ffmpeg 仍能跑，成片也正常，只有码率分布不对。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' '"-rc cbr -b:v "' '"-rc vbr -b:v "'
    }
    'MUT-ENC3' {
        # 编码参数持久化回归：视频编码不落盘。玩家选 H.265 后重启游戏
        # 回到 H.264；ConfigManager 的 JObject 写侧缺字段，EncoderMatrixCheck ④ 钉的形态。
        Backup 'State\ConfigManager.cs'
        ReplaceExact 'State\ConfigManager.cs' 'render_video_codec = Settings.RenderVideoCodec,' ''
    }
    'MUT-ENC4' {
        # VP9 CQP 回归：CQP 被直接送进 BuildRateControl，产出 -qp N。
        # libvpx-vp9 没有 -qp 私有选项，ffmpeg 会报错退出，渲染作业失败。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'rc = BuildAbrRateControl(false);' 'rc = BuildRateControl(false);'
    }
    'MUT-AV1-1' {
        # 2A-3 回归：AV1 软件编码不再优先 SVT，直接落到 libaom（慢）。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'if (EncoderCatalog.Supports(exe, "libsvtav1")) return Codec.SvtAv1;' 'if (false) return Codec.SvtAv1;'
    }
    'MUT-AV1-2' {
        # 2A-3 回归：AV1 NVENC 命令被写成 hevc_nvenc，选了 AV1 出 H.265。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' '-c:v av1_nvenc' '-c:v hevc_nvenc'
    }
    'MUT-AV1-3' {
        # 2A-3 回归：AV1 候选链分支失效，AV1 落到 H.264/H.265 候选。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceAfter 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'private static Codec[] Candidates(' 'if (videoCodec == VideoCodec.Av1)' 'if (videoCodec == VideoCodec.H264)'
    }
    'MUT-AV1-4' {
        # 2A-3 回归：MOV + AV1 不再回退 H.265。
        # ffmpeg mov muxer 拒绝 AV1，整场渲染后收尾合成才失败。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'if (container == OutContainer.Mov && videoCodec == VideoCodec.Av1)' 'if (false)'
    }
    'MUT-AV1-5' {
        # 2A-3 回归：SVT ABR 又带上 -maxrate。libsvtav1 不接受，起手 exit -22。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'return "-b:v " + target + "M";' 'return "-b:v " + target + "M -maxrate " + target + "M";'
    }
    'MUT-AV1-6' {
        # 2A-3 回归：render_video_codec clamp 回到 0..1，已存 AV1 重启变 H.265。
        Backup 'State\ConfigManager.cs'
        ReplaceExact 'State\ConfigManager.cs' 'Settings.RenderVideoCodec = Mathf.Clamp(ints.Value<int?>("render_video_codec") ?? Settings.RenderVideoCodec, 0, 2);' 'Settings.RenderVideoCodec = Mathf.Clamp(ints.Value<int?>("render_video_codec") ?? Settings.RenderVideoCodec, 0, 1);'
    }
    'MUT-AV1-7' {
        # 2A-3 回归：界面下拉去掉 AV1，玩家无法选 AV1。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' '"H264", "H265", "AV1"' '"H264", "H265"'
    }
    'MUT-AV1-8' {
        # 2A-4 回归：硬件后端下拉消失，玩家无法强制/回退 NVENC/QSV/AMF/CPU。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'OnGui.RowDropdown("render.hardware"' 'OnGui.RowDropdown("render.codec"'
    }
    'MUT-AV1-9' {
        # 2A-4 回归：MOV + AV1 回退原因不再显示，玩家只看到 libx265。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'OnGui.Note("render.codec.mov_av1_fallback");' ''
    }
    'MUT-HW1' {
        # 2A-1 迁移幂等回归：去掉「没有 render_hardware 键」判断。
        # 玩家已选 NVENC，旧 render_encoder=3 仍会被改回 CPU。
        Backup 'State\ConfigManager.cs'
        ReplaceExact 'State\ConfigManager.cs' 'if (rawHardware == null && rawEncoder == 3)' 'if (rawEncoder == 3)'
    }
    'MUT-HW2' {
        # 2A-1 迁移语义回归：旧 render_encoder=3 不映射成 CPU 后端，
        # 玩家「纯 CPU」意图静默丢失。
        Backup 'State\ConfigManager.cs'
        ReplaceExact 'State\ConfigManager.cs' 'Settings.RenderHardware = 4;' 'Settings.RenderHardware = 0;'
    }
    'MUT-HW3' {
        # 2A-2 回归：QSV 的 -global_quality 被换成 -crf。
        # QSV 不认 -crf，选了 QSV + CRF/CQP 时 ffmpeg 直接退出。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'return "-global_quality " + crf;' 'return "-crf " + crf;'
    }
    'MUT-HW4' {
        # 2A-1 回归：非法 render_hardware 被回退成 CPU，而不是 Auto。
        # 手改配置写 9 时渲染速度掉一个数量级且无声。
        Backup 'State\ConfigManager.cs'
        ReplaceExact 'State\ConfigManager.cs' 'hardwareValue = 0;' 'hardwareValue = 4;'
    }
    'MUT-HW5' {
        # 2A-2 回归：EncoderStateFor 不再检查目录是否加载。
        # 目录未就绪时会直接进入 Supports，首次渲染可能误判硬件不可用。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceAfter 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'private static int EncoderStateFor(' 'if (!EncoderCatalog.IsLoaded(exe))' 'if (false)'
    }
    'MUT-HW6' {
        # 2A-2 回归：Supports 不再按清单匹配，任何编码器都被认为可用。
        # 硬件 preflight 会对不存在的编码器起进程，Auto 链选错后端。
        Backup 'Features\VideoRender\Pipeline\EncoderCatalog.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\EncoderCatalog.cs' 'return set.Contains(encoderName);' 'return true;'
    }
    'MUT-EF1' {
        # 去特效应答安全回归：有快照但还原时不重新 Decode。关闭功能后
        # 内存里仍是剥过的谱面，保存按钮恢复可用 -> 原谱被覆盖。
        Backup 'Features\EffectRemover\EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\EffectRemover.cs' '                data.Decode(dict, out LoadResult status);' '                throw new InvalidOperationException("mutated restore");'
    }
    'MUT-EF2' {
        # 关闭模组时不还原去特效谱面。玩家退出模组再保存，写回的是剥过特效的版本。
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' '            if (!Features.EffectRemover.EffectRemover.TryPrepareForDisable())' '            if (Features.EffectRemover.EffectRemover.TryPrepareForDisable())'
    }
    'MUT-WS1' {
        # 写入安全回归：配置保存退回直接 WriteAllText。崩溃/断电会留下
        # 截断的 Configs.json，玩家看到的是「设置全丢了」。
        Backup 'State\ConfigManager.cs'
        ReplaceExact 'State\ConfigManager.cs' 'AtomicFile.WriteAllText(filePath, contents);' 'File.WriteAllText(filePath, contents);'
    }
    'MUT-WS2' {
        # 生命周期回归：收尾不卸载补丁。启用失败后残留半套补丁，游戏行为
        # 取决于失败发生在哪一步，极难排查。
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'SpectrePatchHub.UnpatchAll();' ''
    }
    'MUT-WS3' {
        # 原子写入回归：退回 File.Copy 覆盖。写入中途崩溃会留下截断目标。
        Backup 'State\AtomicFile.cs'
        ReplaceExact 'State\AtomicFile.cs' 'File.Replace(tmp, path, bak);' 'File.Copy(tmp, path, true);'
    }
    'MUT-CPU1' {
        # 2A-5 回归：NotifyFailed 不再触发 CPU 重跑。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'encoder.IsBackendFailure()' 'false'
    }
    'MUT-CPU2' {
        # 2A-5 回归：TearDown 不再启动 CPU 重跑。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'VideoRender.StartCpuRetry(retryRange, retryReason);' ''
    }
    'MUT-CPU3' {
        # 2A-5 回归：作业不再捕获 ForceCpuNextRun，重跑仍会用硬件。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'job.hardware = VideoRender.ForceCpuNextRun' 'job.hardware = VideoEncoder.HardwareBackend.Cpu'
    }
    'MUT-CPU4' {
        # 2A-5 回归：重跑原因不再显示在阶段下。
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'if (!string.IsNullOrEmpty(s.Detail))' 'if (false)'
    }
    'MUT-CPU5' {
        # 2A-5 回归：从后端失败特征表里删掉 Could not open encoder。
        # 真·编码器拒绝（svt/aom 参数问题）不再触发 CPU 重跑。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' '"Could not open encoder"' '"Could not open encoderX"'
    }
    'MUT-CI22' {
        # 2A-6 回归：CI ffmpeg 能力断言漏掉 libx265。
        # 发布包升级后即使没有 libx265，MOV/AV1 回退与 H.265 路径也会静默失效。
        Backup 'repo:tools\ffmpeg-capability.ps1'
        ReplaceExact 'repo:tools\ffmpeg-capability.ps1' "'libx265'" "'libx265X'"
    }
    'MUT-HDR1' {
        # 2B-0 回归：探针格式退回 ARGB32（UNorm 钳到 1.0），再也测不到超白。
        Backup 'Features\VideoRender\Diagnostics\HdrProbe.cs'
        ReplaceExact 'Features\VideoRender\Diagnostics\HdrProbe.cs' 'RenderTextureFormat.ARGBHalf' 'RenderTextureFormat.ARGB32'
    }
    'MUT-HDR2' {
        # 2B-0 回归：Main 不再启动探针，探针永远不跑。
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'Features.VideoRender.HdrProbe.TryStart();' ''
    }
    'MUT-HDR3' {
        # 2B-0 回归：探针不再等歌曲真正在播，选曲界面就会抓到暗帧。
        Backup 'Features\VideoRender\Diagnostics\HdrProbe.cs'
        ReplaceExact 'Features\VideoRender\Diagnostics\HdrProbe.cs' '&& conductor.song != null && conductor.song.isPlaying' '&& conductor.song != null'
    }
    'MUT-HDR4' {
        # 2B-0 回归：不再检查 ARGBHalf RT 创建，失败会被写成 status=ok。
        Backup 'Features\VideoRender\Diagnostics\HdrProbe.cs'
        ReplaceExact 'Features\VideoRender\Diagnostics\HdrProbe.cs' 'if (!rt.Create())' 'if (false)'
    }
    'MUT-HDR5' {
        # 2B-0 回归：启动器在探针失败时仍 exit 0，失败变成静默通过。
        Backup 'repo:tools\hdr-probe.ps1'
        ReplaceExact 'repo:tools\hdr-probe.ps1' 'exit 1' 'exit 0'
    }
    'MUT-HDR6' {
        # 2B-0 回归：探针不再报告色彩空间，PQ 前置判据静默消失。
        Backup 'Features\VideoRender\Diagnostics\HdrProbe.cs'
        ReplaceExact 'Features\VideoRender\Diagnostics\HdrProbe.cs' '"\ncolorspace=" + (int)QualitySettings.activeColorSpace' '"\ncolorspace=-1"'
    }
    'MUT-HDR7' {
        # 2B-1 回归：A/B 对拍退回单格式，banding 证据链失效。
        Backup 'Features\VideoRender\Diagnostics\HdrProbe.cs'
        ReplaceExact 'Features\VideoRender\Diagnostics\HdrProbe.cs' 'RenderTextureFormat.ARGB64' 'RenderTextureFormat.ARGB32'
    }
    'MUT-10B1' {
        # 2B-1 回归：10-bit 输出被改回 8-bit yuv420p。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'bytesPerPixel == 8 ? "yuv420p10le" : "yuv420p"' '"yuv420p"'
    }
    'MUT-10B2' {
        # 2B-1 回归：帧字节固定 4，8 字节缓冲会被截断/写坏。
        Backup 'Features\VideoRender\Pipeline\VideoFrameSource.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoFrameSource.cs' 'bytesPerPixel = (tenBit || hdr10) ? 8 : 4;' 'bytesPerPixel = 4;'
    }
    'MUT-10B3' {
        # 2B-1 回归：采集纹理退回 ARGB32，10-bit 链路失效。
        Backup 'Features\VideoRender\Pipeline\VideoFrameSource.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoFrameSource.cs' 'RenderTextureFormat.ARGB64' 'RenderTextureFormat.ARGB32'
    }
    'MUT-10B4' {
        # 2B-1/2C 回归：10-bit H.264 硬件整排跳过守卫整个消失，
        # qsv 静默 auto-select nv12、nvenc/amf 静默降 8-bit。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'if (tenBit && h264Hw)' 'if (false)'
    }
    'MUT-10B5' {
        # 2B-1 回归：MaxInFlight 不再对 10-bit 减档，8-bit 路径被放宽/10-bit 内存上抬。
        Backup 'Features\VideoRender\Pipeline\RenderPipelineBudget.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderPipelineBudget.cs' 'if (bytesPerPixel == 8) limit = Math.Max(2, limit - 1);' 'if (false) limit = limit;'
    }
    'MUT-CI23' {
        # 2A-6/2B-1 回归：CI 能力断言不再检查 libx265 的 10-bit 像素格式。
        Backup 'repo:tools\ffmpeg-capability.ps1'
        ReplaceExact 'repo:tools\ffmpeg-capability.ps1' "'yuv420p10le'" "'yuv420p'"
    }
    'MUT-HDR10-1' {
        # 2B-2 回归：HDR10 去掉 zscale 转换链，SDR 直接标 PQ。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'zscale=transferin=iec61966-2-1:primariesin=bt709:matrixin=bt709' 'scale=out_color_matrix=bt709'
    }
    'MUT-HDR10-2' {
        # 2B-2 回归：HDR 采集退回 ARGB64 UNorm，>1.0 被钳。
        Backup 'Features\VideoRender\Pipeline\VideoFrameSource.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoFrameSource.cs' 'RenderTextureFormat.ARGBHalf' 'RenderTextureFormat.ARGB64'
    }
    'MUT-HDR10-3' {
        # 2B-2 回归：ffmpeg 输入改回 rgba64le，half float 超白丢失。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' '"gbrpf32le"' '"rgba64le"'
    }
    'MUT-HDR10-4' {
        # 2B-2 回归：WholeScreen 跳过 HDR10 时不再打日志，静默按 SDR。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'HDR10 需要 CleanCamera、H.265 和 MP4/MKV/MOV，本次按 SDR 渲染。' ''
    }
    'MUT-OVL1' {
        # 2D 回归：IsExcluded 永远 false，排除表失效。
        Backup 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs' 'if (IsExcluded(e.Canvas))' 'if (false)'
    }
    'MUT-OVL2' {
        # 2D 回归：组件类型排除表不落盘，重启丢失。
        Backup 'State\ConfigManager.cs'
        ReplaceExact 'State\ConfigManager.cs' 'render_overlay_exclude_types = Settings.RenderOverlayExcludeTypes,' ''
    }
    'MUT-JRP1' {
        # JRP 雨滴时钟回归：ToStopwatchTicks(long) 换成无参桥，IL 栈失衡。
        Backup 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs' 'list[i].operand = callee.IsStatic ? bridgeLong : bridgeInstanceLong;' 'list[i].operand = bridge;'
    }
    'MUT-JRP-CALL-INSTANCE' {
        Backup 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs' 'list[i].operand = callee.IsStatic ? bridgeLong : bridgeInstanceLong;' 'list[i].operand = bridgeLong;'
    }
    'MUT-JRP-CALL-STATIC' {
        Backup 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs' 'list[i].operand = callee.IsStatic ? bridgeLong : bridgeInstanceLong;' 'list[i].operand = bridgeInstanceLong;'
    }
    'MUT-JRP-CALL-GETTER' {
        Backup 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs' 'list[i].operand = bridge;' 'list[i].operand = bridgeLong;'
    }
    'MUT-JRP2' {
        # JRP 雨滴时钟回归：卸载 Quartz 驱动时不清 held，下一次会话误发抬起。
        Backup 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderOverlayCapture.cs' 'ClearQuartzHeldOnUninstall();' ''
    }
    'MUT-2C1' {
        # 2C 回归：10-bit H.264 硬件跳过漏掉 AMF，amf 仍被选中静默降 8-bit。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'bool h264Hw = candidate == Codec.NvencH264 || candidate == Codec.QsvH264 || candidate == Codec.AmfH264;' 'bool h264Hw = candidate == Codec.NvencH264 || candidate == Codec.QsvH264;'
    }
    'MUT-2C2' {
        # 2C 回归：HDR10 放开硬件后端——master-display/max-cll 元数据注入只有 x265 已验证。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'if (hdr10) return Codec.X265;' 'if (hdr10 && hardware == HardwareBackend.Cpu) return Codec.X265;'
    }
    'MUT-CI24' {
        # 2C 回归：CI 能力清单丢掉 QSV 对，发布包缺 h264_qsv/hevc_qsv 不再被发现。
        Backup 'repo:tools\ffmpeg-capability.ps1'
        ReplaceExact 'repo:tools\ffmpeg-capability.ps1' "'h264_qsv', 'hevc_qsv'," "'h264_qsvX', 'hevc_qsvX',"
    }
    'MUT-WS4' {
        # P1-1 回归（2026-11-18）：回放保存退回「FileStream + FileMode.Create 直写」。
        # 旧形态：写到一半崩溃/断电/磁盘满就留下截断的 .sprp，而 File.Exists 仍为真，
        # 调用方据此告诉用户「保存成功」。WriteSafetyCheck 的两条 ⑤ 判据必须变红。
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' '            if (!AtomicFile.TryReplaceUnchanged(target, original, bytes))' '            using (var direct = new FileStream(target, FileMode.Create)) direct.Write(bytes, 0, bytes.Length);
            if (!File.Exists(target))'
    }
    'MUT-PL1' {
        # P1-2 回归（2026-11-18）：Initialize 不再复位失败账本。
        # 退回旧形态后，设置页常驻的 ui.patchfailed (N) 会跨会话残留，
        # 新出现的失败也不再弹汇总通知。PatchLedgerCheck 必须变红。
        Backup 'Patch\Shared\SpectrePatchHub.cs'
        ReplaceExact 'Patch\Shared\SpectrePatchHub.cs' '            ApplyFailures.Clear();' '            // ApplyFailures.Clear();'
    }
    'MUT-VER1' {
        # P1-4 回归（2026-11-18）：info.json 的 GameVersion 漂回旧基线。
        # UMM 按这个字段做版本匹配/提示，写错时构建与闸门全绿、只有玩家看到「版本不符」。
        # VersionBaselineCheck 必须变红。
        Backup 'repo:SpectreReplay\info.json'
        ReplaceExact 'repo:SpectreReplay\info.json' '  "GameVersion": "3.4.0",' '  "GameVersion": "3.3.1",'
    }
    'MUT-RV01' {
        # 恢复前保全副本被下一次常规保存覆盖。
        Backup 'State\AtomicFile.cs'
        ReplaceExact 'State\AtomicFile.cs' 'string bak = path + ".rolling.bak";' 'string bak = path + ".bak";'
    }
    'MUT-RV02' {
        Backup 'State\AtomicFile.cs'
        ReplaceExact 'State\AtomicFile.cs' '                File.Copy(path, bak, true);' '                try { File.Copy(path, bak, true); } catch { }'
    }
    'MUT-RV03' {
        Backup 'Features\EffectRemover\SnapshotRestoreGuard.cs'
        ReplaceExact 'Features\EffectRemover\SnapshotRestoreGuard.cs' '&& string.Equals(strippedSnapshot, current, StringComparison.Ordinal);' '&& current != null;'
    }
    'MUT-RV04' {
        Backup 'Features\Cloud\CloudReplay.cs'
        ReplaceAfter 'Features\Cloud\CloudReplay.cs' 'error = "backup_failed";' 'return false;' 'return true;'
    }
    'MUT-RV05' {
        Backup 'Features\VideoRender\Pipeline\RenderOutputPolicy.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderOutputPolicy.cs' '&& container != 2;' ';'
    }
    'MUT-RV06' {
        Backup 'Features\VideoRender\Pipeline\RenderOutputPolicy.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderOutputPolicy.cs' '=> inFlight == 0 && delivered == captured;' '=> inFlight == 0;'
    }
    'MUT-RV07' {
        Backup 'Features\VideoRender\Pipeline\RenderOutputPolicy.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderOutputPolicy.cs' '&& (start > 0.01 || end < duration - 0.01)' ''
    }
    'MUT-RV08' {
        Backup 'Features\Replay\Runtime\HitAdvanceGuard.cs'
        ReplaceExact 'Features\Replay\Runtime\HitAdvanceGuard.cs' ': endTile.HasValue && endTile.Value > currentFloor;' ': false;'
    }
    'MUT-RV09' {
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'throw new InvalidOperationException("ffmpeg encoder catalog pending");' 'return Codec.X265;'
    }
    'MUT-RV10' {
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'return "-flags +qscale -q:v " + cqp;' 'return "-global_quality " + cqp;'
    }
    'MUT-RV11' {
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceAfter 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'private string BuildSvtRateControl()' 'return cqp == 0 ? "-svtav1-params rc=0:aq-mode=0:qp=0" : "-qp " + cqp;' 'return "-crf " + cqp;'
    }
    'MUT-RV12' {
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'int qp = rateControl == RateControlMode.Cqp ? cqp : crf;' 'int qp = 23;'
    }
    'MUT-RV13' {
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' 'selectedCodec.HasValue && IsHardwareCodec(selectedCodec.Value)' 'hardware != HardwareBackend.Cpu'
    }
    'MUT-RV14' {
        # 快照退回读取可变的全局宽度。
        Backup 'Features\VideoRender\Pipeline\RenderEncodingSettings.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderEncodingSettings.cs' 'Surface, Width, Height' 'Surface, Height'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderEncodingSettings.cs' 'internal int? StartFloor;' 'internal int? StartFloor; internal int Width => Settings.RenderWidth;'
        ReplaceExact 'Features\VideoRender\Pipeline\RenderEncodingSettings.cs' '        Width = Settings.RenderWidth;' ''
    }
    'MUT-RV15' {
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' '        finalizingReplay = true;' '        finalizingReplay = true; consumeReplay = true;'
    }
    'MUT-RV16' {
        # R16/LC12：恢复错误的自动Restart，普通关卡点击渲染不再等待玩家起跑。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' '            GCS.checkpointNum = Mathf.Clamp(requestedStartFloor, 0, Math.Max(0, floorLimit));' '            GCS.checkpointNum = Mathf.Clamp(requestedStartFloor, 0, Math.Max(0, floorLimit)); scrController.instance.Restart();'
    }
    'MUT-RV17' {
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'requestedStartFloor = options.StartFloor ?? ResolveRequestedStartFloor();' 'requestedStartFloor = ResolveRequestedStartFloor();'
    }
    'MUT-RV18' {
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'if (!RenderOutputPolicy.DrainComplete(frames.InFlight, delivered, capturedFrames))' 'if (false)'
    }
    'MUT-RV19' {
        Backup 'Features\VideoRender\Pipeline\VideoRender.cs'
        ReplaceAfter 'Features\VideoRender\Pipeline\VideoRender.cs' 'internal static bool TryStartRender(RenderRange range)' 'if (Job != null || CpuRetryPending || RenderRecovery.Busy) return false;' 'if (Job != null || CpuRetryPending || RenderRecovery.Busy) { CpuRetryUsed = false; return false; }'
    }
    'MUT-RV20' {
        Backup 'Ui\OnGui.cs'
        ReplaceExact 'Ui\OnGui.cs' '            _fieldCommitters[labelKey] = onCommit;' ''
    }
    'MUT-RV21' {
        Backup 'State\SpectreState.cs'
        ReplaceExact 'State\SpectreState.cs' 'public static bool ReplayHit(scrPlayer player, HitSnapshot hitdata)' 'public static bool ReplayHitLegacy(scrPlayer player, HitSnapshot hitdata)'
    }
    'MUT-RV22' {
        Backup 'Features\Replay\Patches\Patch_Playback.cs'
        ReplaceExact 'Features\Replay\Patches\Patch_Playback.cs' '                    data.EndTile);' '                    null);'
    }
    'MUT-RV23' {
        Backup 'Pages\Pages.cs'
        ReplaceExact 'Pages\Pages.cs' 'Render10Bit || hdr10, hdr10);' 'Render10Bit, RenderHdr10);'
    }
    'MUT-RV24' {
        Backup 'State\ConfigManager.cs'
        ReplaceExact 'State\ConfigManager.cs' '                        Settings.RenderPreset = 3;' '                        Settings.RenderPreset = 0;'
    }
    'MUT-RV25' {
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' '&& encoder.UsingHardware' '&& Settings.RenderHardware != 4'
    }
    'MUT-RV26' {
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' '                message, options);' '                message, null);'
    }
    'MUT-RV27' {
        # R04：只留备份失败检查却不真正创建云恢复保全副本。
        Backup 'Features\Cloud\CloudReplay.cs'
        ReplaceAfter 'Features\Cloud\CloudReplay.cs' 'internal static bool RestoreConfigManual(' '                    File.Copy(localPath, localPath + ".bak", true);' ''
    }
    'MUT-RV28' {
        # R17：首次作业不记住选砖起点，重试读到失败后的现场。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' '        options.StartFloor = requestedStartFloor;' ''
    }
    'MUT-RV29' {
        # R18：缺尾帧虽报错但不退出，继续合成缺尾成片。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceAfter 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'if (!RenderOutputPolicy.DrainComplete(frames.InFlight, delivered, capturedFrames))' '            yield break;' ''
    }
    'MUT-RV30' {
        # R25：未还原的谱面随 Mod 卸载失去 Ctrl+S 保护。
        Backup 'Features\EffectRemover\EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\EffectRemover.cs' '            if (HasProtectedEditorData()) DisabledEffectSaveGuard.Install();' ''
    }
    'MUT-RV31' {
        # R26：独立保护只有日志，保存动作实际仍被执行。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceAfter 'Features\EffectRemover\DisabledEffectSaveGuard.cs' 'private static bool SavePrefix(' '        return EffectRemover.OnSaveLevelPrefix(__instance);' '        return true;'
    }
    'MUT-RV32' {
        # R26：Decode 失败也算作重新载入，误解除保护。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceExact 'Features\EffectRemover\DisabledEffectSaveGuard.cs' '        if (!__result) return;' ''
    }
    'MUT-RV33' {
        # R26：重载后不拆临时 owner，保存保护永久残留。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceExact 'Features\EffectRemover\DisabledEffectSaveGuard.cs' '                ReleaseFrom(harmonyType, hooks);' ''
    }
    'MUT-RV34' {
        # R28：在选硬件前强求软件 AV1，硬件专用 FFmpeg 被拒绝。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' '        bool pending = false;' '        bool pending = false; SoftwareCodec(videoCodec, exe);'
    }
    'MUT-RV35' {
        # R29：硬件 pending 被误报成缺软件 AV1，无法等待后台预探测。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' '            throw new EncoderPendingException();' '            throw new InvalidOperationException("software AV1 unavailable");'
    }
    'MUT-RV36' {
        # R29：预启动不等待硬件唯一候选，pending 直接导致本次作业失败。
        Backup 'Features\VideoRender\Pipeline\VideoEncoder.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoEncoder.cs' '        selectedCodec = WaitForCodec();' '        selectedCodec = ResolveCodec(container, videoCodec, hardware, bytesPerPixel == 8, hdr10, exePath);'
    }
    'MUT-RV37' {
        # R30：原始异常消息重新暴露在玩家提示中。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' '            NotifyFailed(SpectreReplay.Ui.Loc.T(VideoEncoder.PreStartFailureLocalizationKey(reason)));' '            NotifyFailed(_encoderPreStartError.Message);'
    }
    'MUT-RV57' {
        # R30：尺寸变化后的编码器重建异常重新暴露原始英文消息。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' '                if (failure is VideoEncoder.PreStartException)' '                if (false)'
    }
    'MUT-RV58' {
        # R30：仅在尺寸变化重建时，把已分类的异常重新包装成 Generic。
        $job = 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        Backup $job
        ReplaceExact $job 'when (ex is not VideoEncoder.PreStartException && ex is not OperationCanceledException)' 'when (ex is not OperationCanceledException)'
    }
    'MUT-RV59' {
        # R30：仅在尺寸变化重建时，未分类异常重新裸抛给 Drive。
        $job = 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        Backup $job
        ReplaceExact $job '                throw new VideoEncoder.PreStartException(' '                throw;'
        ReplaceExact $job '                    VideoEncoder.PreStartFailureReason.Generic,' ''
        ReplaceExact $job '                    "encoder prestart failed after capture resize", ex);' ''
    }
    'MUT-RV38' {
        # R27：重启 Mod 仅确认 Decode 而不是保存保护已挂好，就释放临时保护。
        Backup 'Features\EffectRemover\EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\EffectRemover.cs' 'IsApplied(typeof(Patch_EffectDataSafety))' 'IsApplied(typeof(Patch_LevelDataDecode))'
    }
    'MUT-RV39' {
        # R31：没有记录谱面的源文件，最终入口无法区分原路径和另存路径。
        Backup 'Features\EffectRemover\Patch_EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\Patch_EffectRemover.cs' '        => EffectRemover.OnLevelLoaded(__instance.levelData, levelPath, __result);' '        => EffectRemover.Safety.MarkClean(__instance.levelData);'
    }
    'MUT-RV40' {
        # R29：冷目录与硬件唯一候选累计可等 32s，作业却在 20s 提前判失败。
        Backup 'Features\VideoRender\Pipeline\VideoRenderJob.cs'
        ReplaceExact 'Features\VideoRender\Pipeline\VideoRenderJob.cs' 'prestartWait.Elapsed.TotalSeconds < VideoEncoder.PreStartWaitSeconds' 'prestartWait.Elapsed.TotalSeconds < 20.0'
    }
    'MUT-RV41' {
        # R31：只拦 Ctrl+S action，最终 SaveLevel 入口没有保护，另存为可覆盖原谱。
        Backup 'Features\EffectRemover\Patch_EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\Patch_EffectRemover.cs' '[SpectrePatch(typeof(scnEditor), "SaveLevel", PatchType.Prefix, TryingCatch = false)]' '[SpectrePatch(typeof(scnEditor), "SaveLevel_DISABLED", PatchType.Prefix, TryingCatch = false)]'
    }
    'MUT-RV42' {
        # R33：字面原路径本身也要保护，即使文件已不存在。
        Backup 'Features\EffectRemover\EffectDataSafety.cs'
        ReplaceExact 'Features\EffectRemover\EffectDataSafety.cs' '            if (string.Equals(fullTarget, snapshot.SourcePath, comparison)) return false;' ''
    }
    'MUT-RV43' {
        # R32：禁用前仍只看快照旧对象，撤销/重做切换对象会解除当前保护。
        Backup 'Features\EffectRemover\EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\EffectRemover.cs' '        LevelData data = CurrentLevelData;' '        LevelData data = null;'
    }
    'MUT-RV44' {
        # R32：对象快照复制断开，Undo/Redo 副本失去去特效标记。
        Backup 'Features\EffectRemover\Patch_EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\Patch_EffectRemover.cs' '        => EffectRemover.Safety.Copy(__instance, __result);' '        => EffectRemover.Safety.MarkClean(__result);'
    }
    'MUT-RV45' {
        # R31：最终 RDFile 写盘入口未接保护，导出/上传仍可覆盖原谱。
        Backup 'Features\EffectRemover\Patch_EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\Patch_EffectRemover.cs' '[SpectrePatch(typeof(RDFile), "WriteAllText", PatchType.Prefix, ParameterTypes = new[] { typeof(string), typeof(string), typeof(Encoding) })]' '[SpectrePatch(typeof(RDFile), "WriteAllText_DISABLED", PatchType.Prefix, ParameterTypes = new[] { typeof(string), typeof(string), typeof(Encoding) })]'
    }
    'MUT-RV46' {
        # R32：只扫描撤销栈，干净当前对象和撤销栈掩盖重做栈中的受保护副本。
        Backup 'Features\EffectRemover\EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\EffectRemover.cs' '        foreach (var state in editor.redoStates)' '        foreach (var state in editor.undoStates)'
    }
    'MUT-RV47' {
        # R35：只保护载入时的文件，不保护现在占据原路径的文件的别名。
        Backup 'Features\EffectRemover\EffectDataSafety.cs'
        ReplaceExact 'Features\EffectRemover\EffectDataSafety.cs' ' && !targetIdentity.Equals(currentSourceIdentity)' ''
    }
    'MUT-RV48' {
        # R33：还原当前对象时误清掉历史副本保护。
        Backup 'Features\EffectRemover\EffectDataSafety.cs'
        ReplaceAfter 'Features\EffectRemover\EffectDataSafety.cs' 'internal bool Restore(' '        MarkClean(data);' '        MarkClean(null);'
    }
    'MUT-RV49' {
        # R26：Mod 卸载后新建的 LevelData.Copy 历史副本丢失保存保护。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceExact 'Features\EffectRemover\DisabledEffectSaveGuard.cs' '        EffectRemover.Safety.Copy(__instance, __result);' '        EffectRemover.Safety.MarkClean(__result);'
    }
    'MUT-RV50' {
        # R34：已有目标不比对文件身份，别名再次被当作新文件。
        Backup 'Features\EffectRemover\EffectDataSafety.cs'
        ReplaceExact 'Features\EffectRemover\EffectDataSafety.cs' '            return !targetIdentity.Equals(snapshot.SourceIdentity) && !targetIdentity.Equals(currentSourceIdentity);' '            return true;'
    }
    'MUT-RV51' {
        # R27：普通历史复制补丁未挂载也释放临时保护。
        Backup 'Features\EffectRemover\EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\EffectRemover.cs' '            || !SpectreReplay.PatchShared.SpectrePatchHub.IsApplied(typeof(Patch_LevelDataCopySafety)))' '            )'
    }
    'MUT-RV52' {
        # R35：载入时不记录原谱身份，无法区分移除原路径后的硬链接和独立文件。
        Backup 'Features\EffectRemover\EffectDataSafety.cs'
        ReplaceExact 'Features\EffectRemover\EffectDataSafety.cs' '                LevelFileIdentity.TryRead(path, out snapshot.SourceIdentity);' '                LevelFileIdentity.TryRead(path, out _);'
    }
    'MUT-RV54' {
        # R37：退回只标记干净、不刷新按钮或检查释放临时 owner 的实际故障。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceExact 'Features\EffectRemover\DisabledEffectSaveGuard.cs' '        EditorStatePostfix(editor);' ''
    }
    'MUT-RV55' {
        # R38：非当前关卡成功加载也触发当前编辑器收尾，可能误清共享数据的保护。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceExact 'Features\EffectRemover\DisabledEffectSaveGuard.cs' '        if (editor == null || !ReferenceEquals(__instance, ADOBase.customLevel)) return;' '        if (editor == null) return;'
    }
    'MUT-RV56' {
        # R37：当前对象加载干净就卸载，遗漏撤销/重做里仍受保护的历史副本。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceExact 'Features\EffectRemover\DisabledEffectSaveGuard.cs' '        if (!EffectRemover.HasProtectedEditorData()) Release();' '        Release();'
    }
    'MUT-RV53' {
        # R36：目标身份探测失败按不存在放行。
        Backup 'Features\EffectRemover\EffectDataSafety.cs'
        ReplaceExact 'Features\EffectRemover\EffectDataSafety.cs' '            if (!LevelFileIdentity.TryRead(fullTarget, out var targetIdentity)) return false;' '            if (!LevelFileIdentity.TryRead(fullTarget, out var targetIdentity)) return true;'
    }
    'MUT-SG01' {
        # null 可能留下部分账目，不能仅凭实际条目存在就认定 Patch 成功。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceExact 'Features\EffectRemover\DisabledEffectSaveGuard.cs' 'if (replacement == null)' 'if (replacement == null && hook.Target == null)'
    }
    'MUT-SG02' {
        # 返回非空但没挂上实际钩子，仍必须拒绝交接。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceExact 'Features\EffectRemover\DisabledEffectSaveGuard.cs' 'if (!IsApplied(hook))' 'if (replacement == null)'
    }
    'MUT-SG03' {
        # 退回只读/拆本地 Harmony：第二本账的临时钩子会残留。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceExact 'Features\EffectRemover\DisabledEffectSaveGuard.cs' '                ReleaseFrom(harmonyType, hooks);' '                if (harmonyType == typeof(Harmony)) ReleaseFrom(harmonyType, hooks);'
    }
    'MUT-SG04' {
        # UnpatchAll 无效时仍宣告释放成功。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceExact 'Features\EffectRemover\DisabledEffectSaveGuard.cs' 'if (ContainsOwnedPatch(harmonyType, hook.Target))' 'if (hook.Target == null)'
    }
    'MUT-SG05' {
        # 卸载失败后旧加载回调仍清理新建保护。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceAfter 'Features\EffectRemover\DisabledEffectSaveGuard.cs' 'private static void LoadedPostfix(' '        if (!callbacksEnabled) return;' ''
    }
    'MUT-SG06' {
        # 释放失败也无条件忘记安装状态，后续会误认为没有残留。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceExact 'Features\EffectRemover\DisabledEffectSaveGuard.cs' '        if (failures.Count != 0)' ('        installed = false;' + "`n" + '        if (failures.Count != 0)')
    }
    'MUT-SG07' {
        # 安装失败不撤销已成功挂上的前几个钩子。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceExact 'Features\EffectRemover\DisabledEffectSaveGuard.cs' '            try { Release(); }' '            try { }'
    }
    'MUT-SG08' {
        # 独立保护漏掉直接发布入口，游戏会继续打包磁盘上的旧谱面。
        Backup 'Features\EffectRemover\DisabledEffectSaveGuard.cs'
        ReplaceExact 'Features\EffectRemover\DisabledEffectSaveGuard.cs' '        new Hook(AccessTools.Method(typeof(scnEditor), "PublishToSteam"), nameof(ExportPrefix), true),' ''
    }
    'MUT-QC1' {
        # R39：Decode 失败也进入去特效，退回旧的无状态检查。
        Backup 'Features\EffectRemover\Patch_EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\Patch_EffectRemover.cs' 'if (status != LoadResult.Successful) return;' ''
    }
    'MUT-QC2' {
        # R39：导出入口保护缺失，RDFile 末端拦截无法阻止旧文件继续打包。
        Backup 'Features\EffectRemover\Patch_EffectRemover.cs'
        ReplaceExact 'Features\EffectRemover\Patch_EffectRemover.cs' '[SpectrePatch(typeof(scnEditor), "ExportLevel", PatchType.Prefix)]' ''
    }
    'MUT-QC3' {
        # R40：恢复窗口重新回到启动泵未初始化前的隐式状态。
        Backup 'Features\Cloud\CloudReplay.cs'
        ReplaceExact 'Features\Cloud\CloudReplay.cs' '                BeginConfigRestoreWindow();' '                // mutated'
    }
    'MUT-QC4' {
        # R41：停止时重新读取当前设置，复现镜像开关中途关闭后的松键残留。
        Backup 'Features\Replay\Runtime\ReplayPlayer.cs'
        ReplaceExact 'Features\Replay\Runtime\ReplayPlayer.cs' '        bool releaseMirrorKeys = _mirrorUsedThisPlayback;' '        bool releaseMirrorKeys = PlayMode && Settings.MirrorInputToOS;'
    }
    'MUT-QC6' {
        # R43：主项目构建返回非零但没有 error CS 时被漏报。
        Backup 'repo:tools/verify.ps1'
        ReplaceExact 'repo:tools/verify.ps1' 'if ($buildExit -ne 0)' 'if ($false)'
    }
    'MUT-QC7' {
        # R43：预览器构建返回非零但没有 error CS 时被漏报。
        Backup 'repo:tools/verify.ps1'
        ReplaceExact 'repo:tools/verify.ps1' 'if ($previewBuildExit -ne 0)' 'if ($false)'
    }
    'MUT-QC8' {
        # R43：预览器打印过成功断言后异常退出被漏报。
        Backup 'repo:tools/verify.ps1'
        ReplaceExact 'repo:tools/verify.ps1' 'if ($previewRunExit -ne 0)' 'if ($false)'
    }
    'MUT-QC11' {
        # R40：在检查本地配置和云端冲突前提前落定，复现旧的上传放行竞态。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceAfter 'Features/Cloud/CloudReplay.cs' 'internal static bool RestoreConfigIfMissing()' 'string localPath = LocalConfigPath();' '_configRestoreSettled = true; string localPath = LocalConfigPath();'
    }
    'MUT-QC12' {
        # R44：卸载仍只停止回放，捕获循环会把它误当成自然耗尽并报告成功。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '            if (Features.VideoRender.VideoRender.CaptureInProgress)' '            if (false)'
    }
    'MUT-QC13' {
        # R45：按开关提前返回，稍后开启同步的会话没有启动前文件快照。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceAfter 'Features/Cloud/CloudReplay.cs' 'internal static void RestoreOnStartup()' 'BeginConfigRestoreWindow();' 'if (!Settings.CloudSyncOn || !Settings.CloudRestoreOnLoad) return; BeginConfigRestoreWindow();'
    }
    'MUT-QC14' {
        # R45：启用同步后的保存不安排恢复，上传闸门无法安全落定。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceAfter 'Features/Cloud/CloudReplay.cs' 'internal static bool OnConfigSaved(string localPath)' 'ScheduleStartupRestore();' '// mutated'
    }
    'MUT-QC15' {
        # R40：云端恢复超时后错误地解锁自动上传，覆盖尚未读取的云端备份。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '                Debug.LogWarning("[SpectreReplay] 云端配置恢复超时，自动上传继续关闭，需手动上传确认本地配置");' '                _configRestoreSettled = true; Debug.LogWarning("[SpectreReplay] 云端配置恢复超时，自动上传继续关闭，需手动上传确认本地配置");'
    }
    'MUT-SF1' {
        # KBD：移除绝对样本上限后，短小静音块可在解码时申请数百 MB 音频数组。
        Backup 'Features/Replay/Codec/KeybdAudioCodec.cs'
        ReplaceExact 'Features/Replay/Codec/KeybdAudioCodec.cs' 'if (blob.SampleCount <= 0 || blob.SampleCount > MaxSampleCount)' 'if (blob.SampleCount <= 0)'
    }
    'MUT-SF7' {
        # R48：活线程尚在读取 clip 时跳过延迟回收，直接销毁资源。
        Backup 'State/AudioRecorder.cs'
        ReplaceExact 'State/AudioRecorder.cs' 'if (WorkersRunning)' 'if (false)'
    }
    'MUT-SF8' {
        # R48：旧线程尚在收尾便开始新录音，旧线程可能复用新缓冲和 clip。
        Backup 'State/AudioRecorder.cs'
        ReplaceAfter 'State/AudioRecorder.cs' 'internal bool StartRecording(' 'if (cleanupPending)' 'if (false)'
    }
    'MUT-SF10' {
        # KBD ⒃：把输出预算套在源 WAV 帧数上，本可安全降采样的录音被错误拒绝。
        Backup 'Features/Replay/Codec/KeybdAudioCodec.cs'
        ReplaceExact 'Features/Replay/Codec/KeybdAudioCodec.cs' 'if (frames > MaxSourceSampleCount)' 'if (frames > MaxSampleCount)'
    }
    'MUT-LC1' {
        # LC01：忽略起录返回值，无条件NaN占位封死后续重试。
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Playback.cs' '            if (AudioRecorder.Instance.StartRecording(filePath, Settings.MicrophoneDeviceName))' '            if (AudioRecorder.Instance.StartRecording(filePath, Settings.MicrophoneDeviceName) || true)'
    }
    'MUT-ANALYZER-ID' {
        # AN01：忽略回放记录与当前关卡的官方/自制类型差异，跨关误差分析必须变红。
        Backup 'Features/Replay/Runtime/ReplayAnalyzer.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayAnalyzer.cs' '|| data.IsOfficialLevel.Value != currentIsOfficial)' '|| false)'
    }
    'MUT-ANALYZER-HASH' {
        # AN02：忽略当前速度方向哈希，同路径改谱必须使误差分析失效。
        Backup 'Features/Replay/Runtime/ReplayAnalyzer.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayAnalyzer.cs' '&& data.SpeedHashS.Value == ComputeSpeedHashS(currentFloors)' '&& true'
    }
    'MUT-ANALYZER-CASE' {
        # AN03：把大小写敏感平台降成不敏感路径比较，case-only 不同关卡必须被拒绝。
        Backup 'Features/Replay/Runtime/ReplayAnalyzer.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayAnalyzer.cs' ': StringComparison.Ordinal;' ': StringComparison.OrdinalIgnoreCase;'
    }
    'MUT-LC2' {
        # LC02：旧线程仍在清理时就删除tmp.wav并尝试起录。
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Playback.cs' '            && !AudioRecorder.Instance.IsCleanupPending' ''
    }
    'MUT-LC6' {
        # LC06：编辑器录制再次被检查点惩罚扣分。
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' '        if (data.SceneName != "scnEditor")' '        if (true)'
    }
    'MUT-LC7' {
        # LC07：信息页当前口径漏掉来源场景豁免。
        Backup 'Features/Replay/Data/ReplayFileInfo.cs'
        ReplaceExact 'Features/Replay/Data/ReplayFileInfo.cs' '        if (recomputed >= 0.0 && data.SceneName != "scnEditor"' '        if (recomputed >= 0.0'
    }
    'MUT-LC8' {
        # LC08：信息页跨口径仍错误扣编辑器检查点惩罚。
        Backup 'Features/Replay/Data/ReplayFileInfo.cs'
        ReplaceExact 'Features/Replay/Data/ReplayFileInfo.cs' '            if (crossX >= 0.0 && data.SceneName != "scnEditor"' '            if (crossX >= 0.0'
    }
    'MUT-LC9' {
        # LC09：恢复镜像分支漏滤热键，托管分支仍过滤，真实旧缺陷复现。
        Backup 'Features/Replay/Runtime/ReplayPlayer.cs'
        ReplaceAfter 'Features/Replay/Runtime/ReplayPlayer.cs' 'if (sendInput &&' '!ManagedInput.IsModHotkey(num)' 'true'
    }
    'MUT-LC11' {
        # LC11：设备持续失败时每帧再次删文件和起录，造成日志/初始化风暴。
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Playback.cs' '            && (keybdStartRetryClock == null || keybdStartRetryClock.ElapsedMilliseconds >= 500)' ''
    }
    'MUT-LC13' {
        # LC13：歌曲排程已挂起但回放尚未接管时就提前开始捕获。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'private IEnumerator AwaitReplayAlive()' 'if (!SpectreState.is_playing)' 'if (!SpectreState.is_playing && !Patch_VideoDeferStartMusic.Pending)'
    }
    'MUT-LC14' {
        # LC14：恢复普通关卡手动起跑时错误地连编辑器Play也删掉。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            ADOBase.editor.Play();' ''
    }
    'MUT-LC15' {
        # LC15：删去等待循环的取消出口，等待手动起跑时无法及时中止。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        $ls = Lines 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        $start = @($ls | Select-String -SimpleMatch 'private IEnumerator AwaitReplayAlive()')
        if ($start.Count -ne 1) { throw 'MUT-LC15 AwaitReplayAlive anchor mismatch' }
        $cancelLine = $start[0].LineNumber + 8
        if ($ls[$cancelLine].Trim() -ne 'if (cancelRequested)' -or $ls[$cancelLine + 1].Trim() -ne 'yield break;') { throw 'MUT-LC15 cancellation anchor mismatch' }
        $ls[$cancelLine] = ''
        $ls[$cancelLine + 1] = ''
        SetLines 'Features/VideoRender/Pipeline/VideoRenderJob.cs' $ls
    }
    'MUT-LC18' {
        # LC18：恢复普通关卡等待期的提前钉扎，预备状态绝对时钟冻结。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'private void SaveGlobalState(int fps)' 'if (ADOBase.isLevelEditor)' 'if (fps > 0)'
    }
    'MUT-LC19' {
        # LC19：准备期延后后漏掉捕获前装配，歌曲排程读不到完整渲染时钟。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'LogTiming("pool", setupSw.ElapsedMilliseconds + "ms");' 'UnscaledDeltaPin.Install(fps);' '_ = fps;'
    }
    'MUT-LC20' {
        # LC20：收尾漏卸载时钟，后续游戏仍读到渲染时间。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        Try("clock", () => UnscaledDeltaPin.Uninstall());' ''
    }
    'MUT-LC21' {
        # LC21：误认为未开始捕获就无需还原，等待期失败遗留全局帧率/音频状态。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        Try("clock", () => UnscaledDeltaPin.Uninstall());' '        if (Time.captureFramerate == 0) return; Try("clock", () => UnscaledDeltaPin.Uninstall());'
    }
    'MUT-LC22' {
        # LC22：把普通关卡延后策略错套到编辑器，破坏已确认的准备期路径。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'private void SaveGlobalState(int fps)' 'if (ADOBase.isLevelEditor)' 'if (!ADOBase.isLevelEditor)'
    }
    'MUT-BD8' {
        # BD07/11：主线程无界等封头，慢Write或Flush重新卡住停止调用方。
        Backup 'State/AudioRecorder.cs'
        ReplaceExact 'State/AudioRecorder.cs' 'if (!finalizeThread.Join(1000))' 'if (!finalizeThread.Join(Timeout.Infinite))'
    }
    'MUT-BD9' {
        # BD08：初始化积压尾块在封头前未写入，录音尾部丢失。
        Backup 'State/AudioRecorder.cs'
        ReplaceAfter 'State/AudioRecorder.cs' 'private void FinalizeRecording()' 'fileStream.Write(buffered, 0, buffered.Length);' '_ = buffered.Length;'
    }
    'MUT-BD10' {
        # BD09：音频未封头便开始保存，tmp可被移动/删除。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'if (!without_sound && audioStop != null && !audioStop.IsCompleted)' 'if (!without_sound && audioStop != null && audioStop.IsCompleted)'
    }
    'MUT-BD11' {
        # BD09：同一次录制的重复保存请求不再去重。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'audioStop.SaveQueued = true;' '_ = audioStop.SaveQueued;'
    }
    'MUT-BD12' {
        # BD10：键盘轨列表仍与下一局Reset共享。
        Backup 'Features/Replay/Data/ReplayData.cs'
        ReplaceExact 'Features/Replay/Data/ReplayData.cs' 'snapshot.KeyEvents = new List<KeyEvent>(KeyEvents);' 'snapshot.KeyEvents = KeyEvents;'
    }
    'MUT-BD13' {
        # BD10：命中轨列表仍与下一局Reset共享。
        Backup 'Features/Replay/Data/ReplayData.cs'
        ReplaceExact 'Features/Replay/Data/ReplayData.cs' 'snapshot.HitSnapshots = new List<HitSnapshot>(HitSnapshots);' 'snapshot.HitSnapshots = HitSnapshots;'
    }
    'MUT-BD14' {
        # BD10：指针轨列表仍与下一局Reset共享。
        Backup 'Features/Replay/Data/ReplayData.cs'
        ReplaceExact 'Features/Replay/Data/ReplayData.cs' 'snapshot.CursorTrack = new List<CursorSample>(CursorTrack);' 'snapshot.CursorTrack = CursorTrack;'
    }
    'MUT-BD15' {
        # BD10：等待时用户修改目录，回调错误地读取新目录。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'SaveFile(without_sound, retry, notify, snapshot, saveDirectory)' 'SaveFile(without_sound, retry, notify, snapshot, Settings.SavePath)'
    }
    'MUT-BD16' {
        # BD12：封头失败后仍保存WAV引用，指向未完成文件。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '                data.KeybdSoundFileName = null;' '                _ = data.KeybdSoundFileName;'
    }
    'MUT-BD17' {
        # BD11：等待只检查采集/初始化，漏掉仍在慢Flush的封头线程。
        Backup 'State/AudioRecorder.cs'
        ReplaceExact 'State/AudioRecorder.cs' '|| (finalizeThread != null && finalizeThread.IsAlive)' ''
    }
    'MUT-BD18' {
        # BD09：保存通知前释放清理门，下一局可抢先覆盖tmp.wav。
        Backup 'State/AudioRecorder.cs'
        ReplaceExact 'State/AudioRecorder.cs' 'try { LastStop?.Complete(finalizedHash); }' 'try { cleanupPending = false; LastStop?.Complete(finalizedHash); }'
    }
    'MUT-BD19' {
        # 封头结果字段跨线程发布不能依赖普通字段可见性。
        Backup 'State/AudioRecorder.cs'
        ReplaceExact 'State/AudioRecorder.cs' 'private volatile string finalizedHash;' 'private string finalizedHash;'
    }
    'MUT-BD20' {
        # BD13：失败重试丢掉快照/目录，错误地保存当前另一局数据。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'return SaveFile(without_sound, retry: true, notify: notify, savedData: data, saveDirectory: saveDirectory);' 'return SaveFile(without_sound, retry: true, notify: notify);'
    }
    'MUT-BD21' {
        # BD07/09：真正停止录制的调用方漏接完成凭据，无法延迟保存。
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' '            data.KeybdSoundStop = AudioRecorder.Instance.LastStop;' ''
    }
    'MUT-BD22' {
        # BD10：Reset未清上局完成凭据，新局沿用旧音频状态。
        Backup 'Features/Replay/Data/ReplayData.cs'
        ReplaceAfter 'Features/Replay/Data/ReplayData.cs' 'public void Reset()' '        KeybdSoundStop = null;' ''
    }
    'MUT-BD23' {
        # BD14：下一局尚未起录仍声称有音频，取走上局尚待通知的tmp.wav。
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' 'if (Settings.KeybdSoundRecordActive && data.KeybdSoundStartTick.HasValue)' 'if (Settings.KeybdSoundRecordActive)'
    }
    'MUT-UIR1' {
        # UI01：数值提交恢复早退并跳过 IMGUI 布局收尾。
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' 'else if (commit && TryParse(st.Text, out float typed))
                        onChange?.Invoke(Mathf.Clamp(typed, min, max));' 'else if (commit && TryParse(st.Text, out float typed))
                    {
                        onChange?.Invoke(Mathf.Clamp(typed, min, max));
                        return;
                    }'
        ReplaceExact 'Ui/OnGui.cs' '                finally
                {
                    try
                    {
                        if (horizontalOpen) GUILayout.EndHorizontal();
                    }
                    finally
                    {
                        if (rowOpen) Gui.EndModernRow();
                    }
                }' '                catch { }'
    }
    'MUT-UIR2' {
        # 移除圆角贴图缓存，模拟每次滑块重绘创建新 Texture2D。
        Backup 'Ui/RoundedTex.cs'
        ReplaceExact 'Ui/RoundedTex.cs' '            Cache[key] = tex;' ''
    }
    'MUT-UIR3' {
        # UI03：预设保存/应用均漏掉相机缩放开关。
        Backup 'Features/EffectRemover/EffectPresets.cs'
        ReplaceExact 'Features/EffectRemover/EffectPresets.cs' '                        case "EffectRemoverSetCameraZoom": Settings.EffectRemoverSetCameraZoom = (bool)prop.Value; applied++; break;
' ''
        ReplaceExact 'Features/EffectRemover/EffectPresets.cs' '                ["EffectRemoverSetCameraZoom"] = Settings.EffectRemoverSetCameraZoom,
' ''
    }
    'MUT-UIR4' {
        # UI04：独立窗口遮挡时重新允许时间轴读取全局鼠标并吃点击。
        Backup 'Ui/Timeline/TimelineOverlay.cs'
        ReplaceExact 'Ui/Timeline/TimelineOverlay.cs' '            && !ModernSettingsWindow.IsOpen && !ModernSettingsWindow.IsClosing
' ''
        ReplaceExact 'Ui/Timeline/TimelineOverlay.cs' '        // uGUI 挡板只阻止 EventSystem 射线，不阻止全局 Input.GetMouseButton*。
        // 窗口打开或关闭动画期间必须隔离时间轴原始输入，并清理旧拖拽态。
        if (ModernSettingsWindow.IsOpen || ModernSettingsWindow.IsClosing)
        {
            _dragResize = false;
            _dragPanel = false;
            _dragMode = 0;
            _inputCaptured = false;
            TimelineController.SetInputCaptured(false);
            return;
        }
' ''
    }
    'MUT-UIR5' {
        # UI05：双引号字符常量再次错误地切换到字符串态。
        Backup 'repo:tools/UiPreview/SrcUtil.cs'
        ReplaceExact 'repo:tools/UiPreview/SrcUtil.cs' 'if (!inChar && c == ''"'') { inStr = !inStr; sb.Append(c); continue; }' 'if (c == ''"'') { inStr = !inStr; sb.Append(c); continue; }'
    }
    'MUT-UIR6' {
        # UI06：注册正则拒绝含连字符的 AV1/HDR10 变异标签。
        Backup 'repo:tools/mutate-regression.ps1'
        ReplaceExact 'repo:tools/mutate-regression.ps1' 'MUT-[A-Za-z0-9-]+' 'MUT-[A-Za-z0-9]+'
    }
    'MUT-SRR1' {
        # SR01 切播放模式绕过旧回放停止。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '            StopPlaying();
            StopRecording();
            PlayMode = true;' '            StopRecording();
            PlayMode = true;'
    }
    'MUT-SRR2' {
        # SR02 切录制模式丢弃旧录制停止收尾。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '            StopRecording();
            HitLocked = false;
            PlayMode = false;' '            HitLocked = false;
            PlayMode = false;'
    }
    'MUT-SRR3' {
        # SR03 已装载判定错误接受非播放模式的数据。
        Backup 'State/SpectreAPI.cs'
        ReplaceExact 'State/SpectreAPI.cs' '        => SpectreState.PlayMode
            && !SpectreState.is_recording' '        => !SpectreState.is_recording'
    }
    'MUT-SRR4' {
        # SR04 已装载判定错误接受仍在录制中的数据。
        Backup 'State/SpectreAPI.cs'
        ReplaceExact 'State/SpectreAPI.cs' '            && !SpectreState.is_recording
' ''
    }
    'MUT-SRR5' {
        # SR06 空壳数据被判为有效已装载。
        Backup 'State/SpectreAPI.cs'
        ReplaceExact 'State/SpectreAPI.cs' '            && SpectreState.data.HasRequiredMetadata;' '            ;'
    }
    'MUT-SRR6' {
        # SR07 第一个来源抬起即松开聚合目标。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '            aggregatePressed = HeldSourceCount[aggregateVk] > 0;' '            aggregatePressed = false;'
    }
    'MUT-SRR7' {
        # SR07 同帧多个来源按下被折叠为一次。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '            PressCountFrame[aggregateVk]++;' '            PressCountFrame[aggregateVk] = 1;'
    }
    'MUT-SRR8' {
        # SR08 切回同步模式前遗漏关闭异步接纳。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '        AsyncKeyRecorder.PauseCapture();
        if (is_recording)
            AsyncKeyRecorder.FlushFrame(force: true);' '        if (is_recording)
            AsyncKeyRecorder.FlushFrame(force: true);'
    }
    'MUT-SRR9' {
        # SR09 云配置恢复遗漏异步监听同步。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '                SpectreState.SetGetKeyAsyncEnabled(Settings.ReplayOn && Settings.GetDataFromAsyncInput);' ''
    }
    'MUT-ARR1' {
        # AR01-04 导出解析器漏跳奇数 RIFF 填充。
        Backup 'Features/Replay/Codec/WavAudioTransform.cs'
        ReplaceExact 'Features/Replay/Codec/WavAudioTransform.cs' '            long paddedEnd = payloadEnd + (size & 1);' '            long paddedEnd = payloadEnd;'
    }
    'MUT-ARR2' {
        # AR05-06 导出忽略音量缩放。
        Backup 'Features/Replay/Codec/WavAudioTransform.cs'
        ReplaceExact 'Features/Replay/Codec/WavAudioTransform.cs' '        double gain = step / 10.0;' '        double gain = 1.0;'
    }
    'MUT-ARR3' {
        # AR06 正偏移不裁头。
        Backup 'Features/Replay/Codec/WavAudioTransform.cs'
        ReplaceExact 'Features/Replay/Codec/WavAudioTransform.cs' '        long sourceStart = offsetFrames > 0 ? Math.Min(offsetFrames, sourceFrames) : 0;' '        long sourceStart = 0;'
    }
    'MUT-ARR4' {
        # AR08 负偏移不补静音。
        Backup 'Features/Replay/Codec/WavAudioTransform.cs'
        ReplaceExact 'Features/Replay/Codec/WavAudioTransform.cs' '        long prependFrames = offsetFrames < 0 ? -offsetFrames : 0;' '        long prependFrames = 0;'
    }
    'MUT-ARR5' {
        # AR09-10 导出无视回放静音。
        Backup 'Features/Replay/Codec/WavAudioTransform.cs'
        ReplaceExact 'Features/Replay/Codec/WavAudioTransform.cs' '        bool silence = muted || step == 0;' '        bool silence = step == 0;'
    }
    'MUT-ARR6' {
        # AR11-14 旧名失效时仍返回旧设备名。
        Backup 'Features/Replay/Codec/MicrophoneDevicePolicy.cs'
        ReplaceExact 'Features/Replay/Codec/MicrophoneDevicePolicy.cs' '                usedFallback = true;
                return devices[i];' '                usedFallback = true;
                return preferred;'
    }
    'MUT-ARR7' {
        # AR15 无设备时谎报有可用设备。
        Backup 'Features/Replay/Codec/MicrophoneDevicePolicy.cs'
        ReplaceExact 'Features/Replay/Codec/MicrophoneDevicePolicy.cs' '        if (devices == null || devices.Length == 0)
            return null;' '        if (devices == null || devices.Length == 0)
            return "None";'
    }
    'MUT-ARR8' {
        # AR16/21 动态 clip 卸载遗漏原生销毁。
        Backup 'State/WavLoader.cs'
        ReplaceExact 'State/WavLoader.cs' '            Object.Destroy(previous);' '            { }'
    }
    'MUT-ARR9' {
        # AR17 播放中音量不再实时更新。
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Playback.cs' '            WavLoader.musicSource.volume = effectiveVolume;' '            { }'
    }
    'MUT-ARR10' {
        # AR18 Settings 校验不再解析失效麦克风名。
        Backup 'State/Settings.cs'
        ReplaceExact 'State/Settings.cs' '        string selectedMicrophone = AudioRecorder.ResolveConfiguredDevice(
            MicrophoneDeviceName, microphones, persist: false);' '        string selectedMicrophone = MicrophoneDeviceName;'
    }
    'MUT-ARR11' {
        # AR19 解码成功后不停止旧回放。
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' '        SpectreState.PlayActions.StopPlaying();
        SpectreState.PlayActions.StopRecording();
        WavLoader.ClearLoadedClip();
        TryLoadKeybdSound(filePath, loaded);' '        SpectreState.PlayActions.StopRecording();
        WavLoader.ClearLoadedClip();
        TryLoadKeybdSound(filePath, loaded);'
    }
    'MUT-ARR12' {
        # AR20 只读详情解码污染会话。
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' '    internal static bool ReadReplayData(out ReplayData replayData, byte[] raw,
        string displayName, bool no_encryption = false)
    {' '    internal static bool ReadReplayData(out ReplayData replayData, byte[] raw,
        string displayName, bool no_encryption = false)
    {
        SpectreState.PlayActions.StopPlaying();'
    }
    'MUT-ARR13' {
        # AR21 播放器解析器漏跳奇数 RIFF 填充。
        Backup 'State/WavLoader.cs'
        ReplaceExact 'State/WavLoader.cs' '            long paddedEnd = payloadEnd + (chunkSize & 1);' '            long paddedEnd = payloadEnd;'
    }
    'MUT-ARR14' {
        # AR22 导出重新写原始 WAV，忽略已完成的覆盖变换。
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' '        wav = adjustedWav;' '        _ = adjustedWav;'
    }
    'MUT-RRR1' {
        # RR01 取消复制源 pin 导致退役源提前复用。
        Backup 'Features/VideoRender/Pipeline/FrameBufferOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/FrameBufferOwnership.cs' '            substituteReaders[source] = readers + 1;' '            _ = readers;'
    }
    'MUT-RRR2' {
        # RR02 复制结束后遗失延迟回收。
        Backup 'Features/VideoRender/Pipeline/FrameBufferOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/FrameBufferOwnership.cs' '                ReturnLocked(source);' '                { }'
    }
    'MUT-RRR3' {
        # RR04 后台等待不观察取消请求。
        Backup 'Features/VideoRender/Pipeline/CancellableWait.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/CancellableWait.cs' '            if (canceled != null && canceled()) return CancellableWaitResult.Canceled;' ''
    }
    'MUT-RRR4' {
        # RR05 mux 取消后不终止进程。
        Backup 'Features/VideoRender/Pipeline/CancellableProcessRunner.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/CancellableProcessRunner.cs' '            if (!process.HasExited) process.Kill();' '            _ = process.HasExited;'
    }
    'MUT-RRR5' {
        # RR06 AV1 MOV 不执行 H.264 回退。
        Backup 'Features/VideoRender/Pipeline/MovConversionFallback.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/MovConversionFallback.cs' '        if (!string.IsNullOrEmpty(movH264FallbackArguments)
            && IsKnownAv1MovMuxFailure(error.Message))' '        if (string.IsNullOrEmpty(movH264FallbackArguments)
            && IsKnownAv1MovMuxFailure(error.Message))'
    }
    'MUT-RRR6' {
        # RR07 普通权限错误误执行视频转码回退。
        Backup 'Features/VideoRender/Pipeline/MovConversionFallback.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/MovConversionFallback.cs' '            && IsKnownAv1MovMuxFailure(error.Message))' '            )'
    }
    'MUT-ASR1' {
        # AS01 导体暂失时强制收尾也不再使用缓存时钟。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '        else if (!force || !_hasClock)' '        else if (conductor == null || conductor.song == null)'
    }
    'MUT-ASR2' {
        # AS02 缺时钟时清空待记队列。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '        else if (!force || !_hasClock)
        {' '        else if (!force || !_hasClock)
        {
            DiscardPending();'
    }
    'MUT-ASR3' {
        # AS03 新录制残留上一局来源状态。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '        Array.Clear(HeldAtLastEdge, 0, HeldAtLastEdge.Length);
        _hasClock = false;' '        _hasClock = false;'
    }
    'MUT-ASR4' {
        # AS04 Stop翻标志前不排空异步尾部。
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' '        AsyncKeyRecorder.FlushFrame(force: true, final: true);' ''
    }
    'MUT-ASR5' {
        # AS05 新录制不重置异步状态。
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' '            AsyncKeyRecorder.BeginRecording();' ''
    }
    'MUT-ASR6' {
        # AS08 关监听只重设基线、不记同步边沿，回放会缺掉跨切换的按下。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '        bool syncStateRecorded = !is_recording;
        if (is_recording)
            syncStateRecorded = ReplayRecorder.RecordKeyboardState(forceSync: true);
        else
            KeyboardSimulation.SampleKeyState(CurrKeyState);
        // If the conductor is temporarily unavailable, RecordKeyboardState deliberately
        // leaves PrevKeyState untouched. Keep that unrecorded edge visible to the next
        // synchronous poll instead of promoting the sample to a false baseline.
        if (syncStateRecorded)
            Array.Copy(CurrKeyState, PrevKeyState, CurrKeyState.Length);' '        KeyboardSimulation.SampleKeyState(CurrKeyState);
        Array.Copy(CurrKeyState, PrevKeyState, CurrKeyState.Length);'
    }
    'MUT-ASR7' {
        # SR09 云配置恢复先换设置，跳过旧会话收尾。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '                SpectreState.PlayActions.StopPlaying();
                SpectreState.PlayActions.StopRecording();
                ConfigManager.LoadConfigs(localPath);' '                ConfigManager.LoadConfigs(localPath);'
    }
    'MUT-ARR15' {
        # AR23 裁空音频仍成功输出零长度data。
        Backup 'Features/Replay/Codec/WavAudioTransform.cs'
        ReplaceExact 'Features/Replay/Codec/WavAudioTransform.cs' '        if (outputFrames <= 0 || format.BlockAlign <= 0' '        if (outputFrames < 0 || format.BlockAlign <= 0'
    }
    'MUT-ARR16' {
        # AR24 float WAV的fact沿用旧帧数。
        Backup 'Features/Replay/Codec/WavAudioTransform.cs'
        ReplaceExact 'Features/Replay/Codec/WavAudioTransform.cs' '                WriteUInt32(output, cursor + 8, (uint)outputFrames);' '                { }'
    }
    'MUT-RRR7' {
        # Dispose晚回调重新把数组塞入已关闭池。
        Backup 'Features/VideoRender/Pipeline/FrameBufferOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/FrameBufferOwnership.cs' '            if (disposed) return;
            if (pixels == heldFrame)' '            if (pixels == heldFrame)'
    }
    'MUT-RRR8' {
        # 原始A回调/B登记失去同锁串行化。
        Backup 'Features/VideoRender/Pipeline/FrameBufferOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/FrameBufferOwnership.cs' '        lock (gate)
        {
            if (disposed) return;
            if (pixels == heldFrame)' '        {
            if (disposed) return;
            if (pixels == heldFrame)'
    }
    'MUT-RRR9' {
        # MOV回退参数仍复制视频流。
        Backup 'Features/VideoRender/Pipeline/MovConversionFallback.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/MovConversionFallback.cs' ' -c:v libx264 -preset veryfast' ' -c:v copy -preset veryfast'
    }
    'MUT-RRR10' {
        # RR08 编码收尾不传取消请求。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                enc.FinishVideo(() => cancelRequested);' '                enc.FinishVideo();'
    }
    'MUT-RRR11' {
        # RR08 mux等待不传取消请求。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'enc.MuxWith(wav, audioOffset, () => cancelRequested, gainDb: options.GainDb)' 'enc.MuxWith(wav, audioOffset, gainDb: options.GainDb)'
    }
    'MUT-RRR12' {
        # RR08 主线程不销毁Unity帧源。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        try { frames?.Dispose(); } catch (Exception ex) { Debug.LogException(ex); }' ''
    }
    'MUT-UIR7' {
        # UT09 隐藏分支遗漏交互清理，关窗后延续旧拖拽。
        Backup 'Ui/Timeline/TimelineOverlay.cs'
        ReplaceExact 'Ui/Timeline/TimelineOverlay.cs' '            _dragResize = false;
            _dragPanel = false;
            _dragMode = 0;
            _overTrack = false;
            _overTitleBar = false;
            _floorFieldFocused = false;
' ''
    }
    'MUT-ASR8' {
        # AS06 最终Stop仍按临时失钟保留队列，翻标志后丢失。
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' '        AsyncKeyRecorder.FlushFrame(force: true, final: true);' '        AsyncKeyRecorder.FlushFrame(force: true);'
    }
    'MUT-ASR9' {
        # AS06 无时钟降级把所有尾部边沿压到同一时刻。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '                ? fallbackPosition + ((long)ev.GetTimeInTicks() - firstTick) / 10000000.0' '                ? fallbackPosition'
    }
    'MUT-ASR10' {
        # AS06 近似时间静默降级，玩家无法得知精度丢失。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '                Debug.LogWarning("[SpectreReplay] 停止录制从未获得歌曲时钟：尾部按键按最后记录位置（无记录为0）及1x相对间隔保全，时间为近似值");' '                { }'
    }
    'MUT-ASR11' {
        # AS06 缺时钟时尾部降级锚点从零开始，忽略已有记录。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '        double fallbackPosition = data.KeyEvents.Count == 0 ? 0
            : data.KeyEvents[data.KeyEvents.Count - 1].SongPosition;' '        double fallbackPosition = 0;'
    }
    'MUT-ASR12' {
        # AS07 最终排空没有先关闭接纳，晚到回调滞留队列。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '            lock (EventGate) _accepting = false;' ''
    }
    'MUT-ASR13' {
        # AS07 回调绕过已关闭的录制接纳门。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '            if (!_accepting) return;' ''
    }
    'MUT-ASR14' {
        # AS07 下一局未重新开放事件接纳。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '            DiscardPending();
            _accepting = true;' '            DiscardPending();'
    }
    'MUT-RRR13' {
        # 进程/泵状态退回重复字段访问且不处理释放异常的真实故障形状。
        Backup 'Features/VideoRender/Pipeline/VideoEncoder.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoEncoder.cs' '    internal bool HasActiveWorker
    {
        get
        {
            Thread activePump = pump;
            if (activePump != null)
            {
                try
                {
                    if (activePump.IsAlive) return true;
                }
                catch
                {
                    return true;
                }
            }

            Process activePipe = pipe;
            if (activePipe == null) return false;
            try
            {
                return !activePipe.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            catch
            {
                return true;
            }
        }
    }' '    internal bool HasActiveWorker => (pump != null && pump.IsAlive) || (pipe != null && !pipe.HasExited);'
    }
    'MUT-UIR8' {
        # UT10 聚焦仍无条件交给鼠标处理，捕获态被清掉。
        Backup 'Ui/Timeline/TimelineOverlay.cs'
        ReplaceExact 'Ui/Timeline/TimelineOverlay.cs' '        if (_floorFieldFocused)
        {
            _dragResize = false;
            _dragPanel = false;
            _dragMode = 0;
            _inputCaptured = true;
            TimelineController.SetInputCaptured(true);
        }
        else
        {
            HandleInput(state);
        }' '        HandleInput(state);'
    }
    'MUT-UIR9' {
        # UT11 原生接管在捕获判断之前提前放行，输入框无法隔离玩法输入。
        Backup 'Features/Replay/Patches/Patch_InputInjection.cs'
        ReplaceAfter 'Features/Replay/Patches/Patch_InputInjection.cs' 'internal static void GetMain_Postfix(' '        if (!ManagedInput.Active) return;' '        if (!ManagedInput.Active || ManagedInput.NativeTakeover) return;'
    }
    'MUT-UIR10' {
        # 退回只在创建控件时翻译，切换语言后持续显示旧标签。
        Backup 'Ui/Timeline/TimelineOverlay.cs'
        ReplaceAfter 'Ui/Timeline/TimelineOverlay.cs' 'private void Update()' '        RefreshLocalizedLabels();' ''
    }
    'MUT-ASR15' {
        # AS08 关闭异步模式时仍维持事件接纳，迟到的旧回调再次入账。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '        lock (EventGate) _captureAsync = false;' ''
    }
    'MUT-ASR16' {
        # AS08 仅在有暂停记录时检查异步准入，无暂停的关监听窗口仍接收旧回调。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'if (!_captureAsync && (!TryGetPausePosition(eventTicks, out _, out bool duringPause) || !duringPause))' 'if (!_captureAsync && PauseIntervals.Count != 0 && (!TryGetPausePosition(eventTicks, out _, out bool duringPause) || !duringPause))'
    }
    'MUT-ASR17' {
        # AS09 同步采样没导体时仍推进Prev，丢掉异步到同步交接的按下沿。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '        if (syncStateRecorded)' '        if (true)'
    }
    'MUT-ASR18' {
        # AS10 同步转异步缺导体时用未提交 Curr 播种，抑制队列里的真实按下。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '            AsyncKeyRecorder.SeedHeldState(asyncSyncStateRecorded ? CurrKeyState : PrevKeyState);' '            AsyncKeyRecorder.SeedHeldState(CurrKeyState);'
    }
    'MUT-SRR10' {
        # SR10 关闭录放总开关时不取消正在捕获的视频，误判成自然播完。
        Backup 'Pages/RecordPage.cs'
        ReplaceExact 'Pages/RecordPage.cs' '                            if (VideoRender.CaptureInProgress)
                                VideoRender.CancelRender();' ''
    }
    'MUT-SRR11' {
        # SR11 云配置恢复停播却不取消捕获，可能生成截断视频并消费旧回放。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '                if (SpectreReplay.Features.VideoRender.VideoRender.CaptureInProgress)
                    SpectreReplay.Features.VideoRender.VideoRender.CancelRender();' ''
    }
    'MUT-AR26' {
        # AR26/28/29 成功加载后不缓存云端旧 WAV，导出失去声音。
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' 'try { data.KeybdSoundMemory = (byte[])wavData.Clone(); }' 'try { data.KeybdSoundMemory = null; }'
    }
    'MUT-AR27' {
        # AR27 缓存别名指向调用方数组，后续修改会污染已加载的回放。
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' 'try { data.KeybdSoundMemory = (byte[])wavData.Clone(); }' 'try { data.KeybdSoundMemory = wavData; }'
    }
    'MUT-AR30' {
        # AR30/31 加载失败时不清除复用对象的旧旁挂 WAV，可能导出上一局声音。
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceAfter 'Features/Replay/Runtime/ReplayManager.cs' 'private static void TryLoadKeybdSoundFromMemory(ReplayData data, byte[] wavData)' 'data.KeybdSoundMemory = null;' '// Keep stale cache on failure.'
    }
    'MUT-AR32' {
        # AR32 Reset 不清理会话缓存，下一局仍持有旧 WAV。
        Backup 'Features/Replay/Data/ReplayData.cs'
        ReplaceExact 'Features/Replay/Data/ReplayData.cs' '        KeybdSoundMemory = null;' '        KeybdSoundMemory = KeybdSoundMemory;'
    }
    'MUT-RRR14' {
        # RR09 关闭后仍允许预启动线程发布 candidate。
        Backup 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs' '            if (closed || !ReferenceEquals(candidate, value)) return false;' '            if (!ReferenceEquals(candidate, value)) return false;'
    }
    'MUT-RRR15' {
        # RR09 预启动线程未退出时也允许删除作业临时目录。
        Backup 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs' '        => preStartExited && finalizeExited && encoderIdle;' '        => finalizeExited && encoderIdle;'
    }
    'MUT-RRR16' {
        # RR09 超时 candidate 未暂存给延迟清理，泵仍活跃时会丢失释放所有权。
        Backup 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs' '            deferredCandidate = value;' '            deferredCandidate = null;'
    }
    'MUT-RRR17' {
        # RR09 主线程不领取已发布 encoder，捕获期后续逻辑会把它当作缺失。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        encoderOwnership.ClaimPublished(value => encoder = value);' '        encoderOwnership.ClaimPublished(value => { });'
    }
    'MUT-RRR18' {
        # RR09 candidate 超时后不转交延迟清理，安全收尾接线失效。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                if (encoderOwnership.RetainForDeferredCleanup(candidate))' '                if (false)'
    }
    'MUT-RRR19' {
        # RR09 后台清理不领取已暂存的预启动 candidate。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                VideoEncoder preStartCandidate = encoderOwnership.TakeDeferredCleanupCandidate();' '                VideoEncoder preStartCandidate = null;'
    }
    'MUT-RRR20' {
        # RR09 Begin 尚未退出就提前把候选交给后台，可能与 Begin 并发 Dispose。
        Backup 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs' '            if (preStartActive) return null;' ''
    }
    'MUT-RRR21' {
        # RR09 收场快照忽略当时活跃的编码泵，后续探测可让目录提前删除。
        Backup 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs' '        => finalizeStillRunning || preStartStillRunning || candidatePending || encoderActiveAtSnapshot;' '        => finalizeStillRunning || preStartStillRunning || candidatePending;'
    }
    'MUT-RRR22' {
        # RR09 删除编码泵空闲门，活跃泵也可能允许删除作业目录。
        Backup 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs' '        => preStartExited && finalizeExited && encoderIdle;' '        => preStartExited && finalizeExited && true;'
    }
    'MUT-RRR23' {
        # RR09 回归第二次探测 HasActiveWorker，泵在两次探测间退出时跳过 Dispose。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            !preStartCleanupPending && !workerStillRunning);' '            !preStartCleanupPending && (closingEncoder == null || !closingEncoder.HasActiveWorker));'
    }
    'MUT-RRR24' {
        # RR09 尺寸重建在旧泵仍活跃时误认为已 Dispose，可能覆盖编码器并竞争 rawVideoPath。
        Backup 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs' '        try { return !hasActiveWorker(current); }' '        try { return true; }'
    }
    'MUT-RRR25' {
        # RR09 尺寸重建移除生产调用门控，旧编码器仍活跃也会被替换。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            if (!EncoderPreStartOwnership<VideoEncoder>.CanReplaceAfterDispose(
                    encoder, current => current.Dispose(), current => current.HasActiveWorker))' '            if (false)'
    }
    'MUT-RRR26' {
        # RR09 Dispose 后遗失待延迟释放 encoder 的强引用。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        VideoEncoder deferredEncoder = cleanupPlan.DeferredEncoder;' '        VideoEncoder deferredEncoder = null;'
    }
    'MUT-RRR27' {
        # RR09 活跃泵时没有保留 raw 临时目录交给延迟清理。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        string deferredTempDir = cleanupPlan.DeferredTempDir;' '        string deferredTempDir = null;'
    }
    'MUT-RRR28' {
        # RR09 replacement Begin 失败时作业字段尚未取得新 encoder，收场无法释放。
        Backup 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs' '        publish(replacement);
        begin(replacement);' '        begin(replacement);
        publish(replacement);'
    }
    'MUT-RRR29' {
        # RR09 延迟清理只等待泵退出却不 Dispose 被接管的 encoder。
        Backup 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs' '                    try { dispose(encoder); }' '                    try { }'
    }
    'MUT-RRR30' {
        # RR09 延迟清理完成后不删除保留的作业临时目录。
        Backup 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs' '                if (directoryExists(tempDir))
                    deleteDirectory(tempDir);' '                if (false) deleteDirectory(tempDir);'
    }
    'MUT-RRR31' {
        # RR09 忽略收场前已有的活跃工作线程，可能立刻释放 encoder/目录。
        Backup 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs' '        bool mustDefer = alreadyMustDefer;' '        bool mustDefer = false;'
    }
    'MUT-RRR32' {
        # RR09 Dispose 抛错但 worker 假报空闲时丢失唯一释放引用。
        Backup 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs' '            mustDefer = disposeError != null || active;' '            mustDefer = active;'
    }
    'MUT-RRR33' {
        # RR09 延迟清理忽略 Dispose 失败，worker 空闲时仍提前删除临时目录。
        Backup 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/EncoderPreStartOwnership.cs' '                    if (!disposeFailed && !active) break;' '                    if (!active) break;'
    }
    'MUT-RRR34' {
        # 退出新一局试玩时取消上一份仍在合成的成片。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'if (cancelRequested || finalizingReplay) return;' 'if (cancelRequested) return;'
    }
    'MUT-RB1' {
        # RR10 恢复旧行为：队列反压等待时仍向 Unity Update 提供正 deltaTime。
        Backup 'Features/VideoRender/Patches/VideoRenderPatches.cs'
        ReplaceExact 'Features/VideoRender/Patches/VideoRenderPatches.cs' '    private static float PinnedDelta() => backpressurePaused ? 0f : 1f / armedFps;' '    private static float PinnedDelta() => 1f / armedFps;'
    }
    'MUT-RB2' {
        # RR10/F17 回退为 Update 后恢复的 null 让出，帧末边界丢失。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'private WaitForEndOfFrame WaitForBackpressure(' 'return new WaitForEndOfFrame();' 'return null;'
    }
    'MUT-RB3' {
        # RR10 只钉托管 delta，没有暂停原生 scaled 时间。
        Backup 'Features/VideoRender/Patches/VideoRenderPatches.cs'
        ReplaceExact 'Features/VideoRender/Patches/VideoRenderPatches.cs' '        Time.timeScale = 0f;' '        Time.timeScale = backpressureTimeScale;'
    }
    'MUT-RB09' {
        Backup 'Features/VideoRender/Pipeline/RenderStageTiming.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderStageTiming.cs' 'waiting && !encoderQueue && now - started' 'waiting && now - started'
    }
    'MUT-RB10' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '!encoderQueue && backpressureTiming.ReadbackTimedOut(now)' 'false'
    }
    'MUT-RB11' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'private bool Flush()' 'backpressureTiming.End(System.Diagnostics.Stopwatch.GetTimestamp());' ''
    }
    'MUT-RB4' {
        # RR10 队列恢复后仍以暂停状态安排下一捕获帧。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            UnscaledDeltaPin.EndBackpressureWait();' ''
    }
    'MUT-RB5' {
        # RR10 取消/销毁时卸载时钟却遗漏反压保存的 timeScale。
        Backup 'Features/VideoRender/Patches/VideoRenderPatches.cs'
        ReplaceAfter 'Features/VideoRender/Patches/VideoRenderPatches.cs' 'internal static void Uninstall()' 'EndBackpressureWait();' ''
    }
    'MUT-RB6' {
        # RR10 GPU drain 的独立等待漏用暂停边界，不能只覆盖 Flush 队列等待。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            if (frames.InFlight > 0)
                yield return WaitForBackpressure();' '            if (frames.InFlight > 0)
                yield return null;'
    }
    'MUT-RB7' {
        # RR10 Transpiler 的增量源漏用暂停位，和原生 detour 产生分叉。
        Backup 'Features/VideoRender/Patches/VideoRenderPatches.cs'
        ReplaceExact 'Features/VideoRender/Patches/VideoRenderPatches.cs' '    internal static float CurrentDelta => backpressurePaused ? 0f : 1f / armedFps;' '    internal static float CurrentDelta => 1f / armedFps;'
    }
    'MUT-RB8' {
        # RR10 连续等待反复保存已为零的 timeScale，恢复后永久暂停。
        Backup 'Features/VideoRender/Patches/VideoRenderPatches.cs'
        ReplaceExact 'Features/VideoRender/Patches/VideoRenderPatches.cs' '        if (backpressurePaused) return;' ''
    }
    'MUT-SHC1' {
        # SC01 恢复旧缺陷：渲染开关迁到 Sets.RenderOn，实际读取端收不到关闭值。
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' '        MigrateBool(json, ints, "RenderOn", "render_on", Settings.RenderOn);' '        MigrateBool(json, sets, "RenderOn", "RenderOn", Settings.RenderOn);'
    }
    'MUT-SHC2' {
        # SC02 已误迁文件仍只写回旧分区，不发布实际读取的 render_on。
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' '                renderInts["render_on"] = legacySets["RenderOn"].DeepClone();' '                legacySets["RenderOn"] = legacySets["RenderOn"].DeepClone();'
    }
    'MUT-SHC3' {
        # SC04 恢复未知版本的必要分叉被当成正常 VersionSkipped。
        Backup 'Patch/Shared/SpectrePatchHub.cs'
        ReplaceExact 'Patch/Shared/SpectrePatchHub.cs' '            spec.VersionSkipped = false;' '            spec.VersionSkipped = true;'
    }
    'MUT-SHC4' {
        # SC05 恢复 Resolve 错误不进入失败账本的真实接线缺失。
        Backup 'Patch/Shared/SpectrePatchHub.cs'
        ReplaceExact 'Patch/Shared/SpectrePatchHub.cs' '                        _specs.Add(spec);
                        if (spec.Error != null && !spec.VersionSkipped)
                            RecordApplyFailure(spec.Id, spec.Error);' '                        _specs.Add(spec);'
    }
    'MUT-SHC5' {
        # SC06 恢复使用历史失败列表而非当前补丁状态，恢复后常驻计数仍残留。
        Backup 'Patch/Shared/SpectrePatchHub.cs'
        ReplaceExact 'Patch/Shared/SpectrePatchHub.cs' 'return _specs.Count(spec => spec.Error != null && !spec.VersionSkipped);' 'return ApplyFailures.Count;'
    }
    'MUT-SHC6' {
        # SC07 上界偏一：r149 的合法旧分叉也被跳过，已知版本正向控制必须抓住。
        Backup 'Patch/Shared/SpectrePatchHub.cs'
        ReplaceExact 'Patch/Shared/SpectrePatchHub.cs' '            if (a.MaxVersion > 0 && Release > a.MaxVersion)' '            if (a.MaxVersion > 0 && Release >= a.MaxVersion)'
    }
    'MUT-SHC7' {
        # SC03 缺失旧开关强制设为开启，不能保持当前关闭值。
        Backup 'State/ConfigManager.cs'
        ReplaceAfter 'State/ConfigManager.cs' 'private static void MigrateBool(' '        var t = json[oldKey];' '        var t = json[oldKey] ?? new JValue(true);'
    }
    'MUT-SHU1' {
        # SU16 F16-cache：恢复该交互的旧故障路径。
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' '        internal static int PatchFailures
        {
            get => PatchShared.SpectrePatchHub.ApplyFailureCount;
            set { _ = value; }
        }' '        internal static int PatchFailures { get; set; }'
    }
    'MUT-SHU2' {
        # SU22 F22-stale-drafts：恢复该交互的旧故障路径。
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' '            _outDir.Text = Settings.RenderOutputDir ?? "";
            _outDirBaseline = _outDir.Text;
            _outDir.Editing = false;
            _outDirLoaded = true;
            _fields.Clear();
            _fieldCommitters.Clear();
            _fieldValues.Clear();
            _sliderDrafts.Clear();' ''
    }
    'MUT-SHU3' {
        # SU23 F23-hidden-capture：恢复该交互的旧故障路径。
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' '        internal static void CancelPendingInteraction(bool keepRecording = false)
        {
            _capturing = 0;
            _openRow = -1;
            _pickOutDirPending = false;
            _outDirPickVersion++;
            Pages.Pages.CancelCaptures(keepRecording);
        }' '        internal static void CancelPendingInteraction(bool keepRecording = false)
        {
            _openRow = -1;
            _pickOutDirPending = false;
            _outDirPickVersion++;
        }'
    }
    'MUT-SHU4' {
        # SU24 F24-off-promise：恢复该交互的旧故障路径。
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' '            if (!Settings.ReplayOn)
            {
                Status.Warn(keybdSoundLost ? "status.loaded_disabled_nosound" : "status.loaded_disabled", name);
                return;
            }
' ''
    }
    'MUT-SHU5' {
        # SU25 F25-no-close-commit：恢复该交互的旧故障路径。
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' '            _fieldCommitters[key] = draft.Commit;
' ''
    }
    'MUT-SHU6' {
        # SU25 F25-unclamped：恢复该交互的旧故障路径。
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' '                if (TryParse(text, out float typed)) Apply(Mathf.Clamp(typed, Min, Max));' '                if (TryParse(text, out float typed)) Apply(typed);'
    }
    'MUT-SHU7' {
        # SU26 F26-short-container：恢复该交互的旧故障路径。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '                y += 32f;' '                y += 0f;'
    }
    'MUT-UI-SUBTAB-FILL' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '                bool selected = i == OnGui.CurrentSubTab;' '                bool selected = i == OnGui.CurrentSubTab;
                if (selected) Gui.Fill(tab, Gui.SelectionFace);'
    }
    'MUT-UI-SUBTAB-HOVER' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'var textStyle = GUI.enabled && Gui.Hover(tab) ? _subtabHover : _subtab;' 'var textStyle = _subtab;'
    }
    'MUT-UMM-RETURN' {
        # 再次打开 UMM 时，它会重绘上次选中的模组设置页。
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' 'if (_visible && GUILayout.Button(Loc.T("ui.windowkey"), Gui.ButtonStyle))' 'if (_visible)'
    }
    'MUT-UI-SLIDER-UNIT' {
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' 'GUILayout.Label(UnitOf(fmt(now)), Gui.LabelStyle' 'GUILayout.Label("", Gui.LabelStyle'
    }
    'MUT-UI-ESCAPE' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'if (!_escapeHeld && !consumed && !OnGui.HandleEscape())' 'if (!OnGui.HandleEscape())'
    }
    'MUT-UI-WINDOW-STEP' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'float elapsed = (float)(now - _lastFadeTime);' 'float elapsed = (float)Math.Min(now - _lastFadeTime, 1.0 / 30.0);'
    }
    'MUT-UI-WINDOW-SAVE' {
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' 'if (!onlyPending || Settings.ConfigSavePending || !File.Exists(Path.Combine(Main.Loader.Path, "Configs.json")))' 'if (true)'
    }
    'MUT-UI-RF-FOLDER-UFB' {
        Backup 'Ui/FolderPicker.cs'
        ReplaceExact 'Ui/FolderPicker.cs' '? WindowsDialog.Pick(initial, title)' '? FileBrowser.PickFolder(initial, null, null, title)'
    }
    'MUT-UI-RF-FOLDER-START' {
        Backup 'Ui/FolderPicker.cs'
        ReplaceExact 'Ui/FolderPicker.cs' 'string initial = ExistingDirectory(start);' 'string initial = start;'
    }
    'MUT-UI-RF-FOLDER-STALE' {
        Backup 'Pages/RecordPage.cs'
        ReplaceExact 'Pages/RecordPage.cs' 'if (string.IsNullOrEmpty(dir) || version != _saveDirPickVersion || is_recording)' 'if (string.IsNullOrEmpty(dir) || version != _saveDirPickVersion)'
    }
    'MUT-UI-RF-FOLDER-CANCEL' {
        Backup 'Ui/FolderPicker.cs'
        ReplaceExact 'Ui/FolderPicker.cs' 'if (string.IsNullOrWhiteSpace(selected)) return null;' 'if (string.IsNullOrWhiteSpace(selected)) return initial;'
    }
    'MUT-UI-RF-FOLDER-FILE' {
        Backup 'Ui/FolderPicker.cs'
        ReplaceExact 'Ui/FolderPicker.cs' 'if (!Directory.Exists(selected))' 'if (!Directory.Exists(selected) && !File.Exists(selected))'
    }
    'MUT-UI-RF-FOLDER-MODE' {
        Backup 'Ui/FolderPicker.cs'
        ReplaceExact 'Ui/FolderPicker.cs' 'options | PickFolders | ForceFileSystem' 'options | ForceFileSystem'
    }
    'MUT-UI-RF-FOLDER-OTHER' {
        Backup 'Ui/FolderPicker.cs'
        ReplaceExact 'Ui/FolderPicker.cs' ': FileBrowser.PickFolder(initial, null, null, title);' ': WindowsDialog.Pick(initial, title);'
    }
    'MUT-UI-RF-RENDER' {
        Backup 'Pages/RenderPage.cs'
        ReplaceExact 'Pages/RenderPage.cs' '                if (Features.VideoRender.VideoRender.TryStartRender(
                        Features.VideoRender.VideoRender.RenderRange.FromTimeline()))
                    ModernSettingsWindow.CloseForRender();' '                Features.VideoRender.VideoRender.StartRender();'
    }
    'MUT-UI-RF-RENDER-PAINT' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceAfter 'Ui/ModernSettingsWindow.cs' 'private void OnGUI()' 'if (_closeForRender || VideoRender.CapturesWholeScreen) return;' 'if (VideoRender.CapturesWholeScreen) return;'
    }
    'MUT-UI-RF-SECTION' {
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' '                "render.queue.title", "render.recovery.title"),' '                "render.queue.title"),'
    }
    'MUT-UI-RF-HOTKEY' {
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' 'Settings.WindowButton = ints.Value<int?>("window_button") ?? Settings.WindowButton;' 'Settings.WindowButton = (ints.Value<int?>("window_button") ?? Settings.WindowButton) is 277 ? 289 : (ints.Value<int?>("window_button") ?? Settings.WindowButton);'
    }
    'MUT-UI-RF-TYPING' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '!TextField.IsEditing' 'true'
    }
    'MUT-UI-RF-RECOVERY' {
        Backup 'Pages/RenderPage.cs'
        ReplaceExact 'Pages/RenderPage.cs' '? "render.ffmpeg.probing" : "render.ffmpeg.missing");' '? "render.ffmpeg.probing" : "render.ffmpeg.probing");'
    }
    'MUT-QUEUE-RELOAD' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderQueue.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderQueue.cs' 'return SourceFingerprint != null && SourceFingerprint == current.SourceFingerprint;' 'return false;'
    }
    'MUT-QUEUE-SOURCE' {
        Backup 'Features/Replay/Runtime/ReplayReadOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayReadOperation.cs' 'loaded.IdentifySource(raw);' 'loaded.IdentifySource(new byte[1]);'
    }
    'MUT-UI-RF-HOTKEY-CAPTURE' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'OnGui.CapturingTarget == 0' 'true'
    }
    'MUT-UI-RF-MENU-HOVER' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'Gui.FillRounded(tab, HoverFill, Gui.RowRadius)' 'Gui.Fill(tab, HoverFill)'
    }
    'MUT-UI-RF-ROW-GLASS' {
        Backup 'Ui/Gui.cs'
        ReplaceExact 'Ui/Gui.cs' 'row.a *= 0.58f;' 'row.a *= 1f;'
    }
    'MUT-UI-RF-DROPDOWN-ANCHOR' {
        # 将列表移回整行说明下方，长说明再次把选项推离按钮。
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' '                    if (anim > 0.001f && enabled)' '                    GUILayout.EndVertical();
                    GUILayout.EndHorizontal();
                    GUILayout.BeginHorizontal();
                    GUILayout.FlexibleSpace();
                    GUILayout.BeginVertical(GUILayout.Width(menuW));
                    if (anim > 0.001f && enabled)'
    }
    'MUT-UI-RF-WINDOW-CLOSE' {
        # 关闭按钮退回带深色背景的普通按钮。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'Gui.Hover(close) ? _subtabHover : _subtab' 'Gui.QuietButtonStyle'
    }
    'MUT-UI-RF-WINDOW-VERSION' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'return string.IsNullOrWhiteSpace(version) ? Loc.Brand : $"{Loc.Brand} v{version}";' 'return Loc.Brand;'
    }
    'MUT-UI-RF-WINDOW-VERSION-FALLBACK' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'return string.IsNullOrWhiteSpace(version) ? Loc.Brand : $"{Loc.Brand} v{version}";' 'return string.IsNullOrWhiteSpace(version) ? string.Empty : $"{Loc.Brand} v{version}";'
    }
    'MUT-UI-RF-TEXT-SHADOW' {
        Backup 'Ui/Gui.cs'
        ReplaceExact 'Ui/Gui.cs' 'GUI.Label(rect, text, shadow);' '//GUI.Label(rect, text, shadow);'
    }
    'MUT-UI-RF-TEXT-SHADOW-STYLE' {
        Backup 'Ui/Gui.cs'
        ReplaceExact 'Ui/Gui.cs' 'shadow.fontSize = source.fontSize;' 'shadow.fontSize = 14;'
    }
    'MUT-UI-RF-MENU-KEYS' {
        # 按键音退回菜单末尾。
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' '            new("page.keysound"),
            new("page.about", "subtab.about.info"),
            new("page.appearance", "appearance.layout", "appearance.palette", "appearance.language"),' '            new("page.about", "subtab.about.info"),
            new("page.appearance", "appearance.layout", "appearance.palette", "appearance.language"),
            new("page.keysound"),'
    }
    'MUT-UI-RF-MENU-FOOTER' {
        # 试听按钮仍绑定移动前的最后一页。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'OnGui.CurrentTabKey == "page.keysound"' 'OnGui.CurrentTab == 6'
    }
    'MUT-UI-RF-WINDOW-GRIP' {
        # 恢复原来的三笔竖线，长线会伸出下边界。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '            const float dot = 2.5f, step = 5f;
            float inset = Gui.PanelRadius * 0.5f + dot;
            Color color = Quiet;
            for (int row = 0; row < 3; row++)
            {
                for (int column = 0; column < 3 - row; column++)
                {
                    var mark = new Rect(grip.xMax - inset - column * step, grip.yMax - inset - row * step, dot, dot);
                    Gui.FillRounded(mark, color, dot * 0.5f);
                }
            }' '            for (int i = 0; i < 3; i++)
                Gui.Fill(new Rect(grip.xMax - 5f - i * 3f, grip.yMax - 4f, 2f, 2f + i * 3f), Quiet);'
    }
    'MUT-UI-RF-REPLAY-PERF' {
        Backup 'Ui/Gui.cs'
        ReplaceExact 'Ui/Gui.cs' 'if (e != null && e.type == EventType.Repaint) WarmTextGlyphs(text);' ''
    }
    'MUT-UI-RF-FOCUS' {
        Backup 'Ui/TextField.cs'
        ReplaceExact 'Ui/TextField.cs' 'Editing && e.rawType == EventType.MouseDown' 'Editing && e.type == EventType.MouseDown'
    }
    'MUT-UI-RF-INK' {
        Backup 'Ui/TextField.cs'
        ReplaceExact 'Ui/TextField.cs' '                    _singleLine.normal.textColor = basis.normal.textColor;' ''
    }
    'MUT-UI-RF-SCROLL' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '            AdvanceDetails(elapsed);' '            if (_autoScrollSelection && !OnMenuAnimationActive()) _autoScrollSelection = false;
            AdvanceDetails(elapsed);'
    }
    'MUT-UI-RF-OPEN' {
        # 首帧不推进淡入。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'if (!_closing && _show >= 1f)' 'if (!_closing && (!_presented || _show >= 1f))'
    }
    'MUT-UI-RF-CLOSE' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '                _closing = true;
                OnGui.CancelPendingInteraction();' '                _closing = true;
                OnGui.CommitText();
                OnGui.CancelPendingInteraction();'
    }
    'MUT-UI-RF-DRAFT' {
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' '            if (!ModernSettingsWindow.IsOpen && !ModernSettingsWindow.IsClosing)
                RefreshForModernWindow();' '            RefreshForModernWindow();'
    }
    'MUT-UI-RF-SLIDER' {
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' 'else if (!Gui.IsDim && sliderInput)' 'else if (!Gui.IsDim && sliderInput && !commit)'
    }
    'MUT-UI-RF-REOPEN' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'if (_open || VideoRender.CapturesWholeScreen) return;' 'if (_open) return;'
    }
    'MUT-UI-REPLAY-HEIGHT' {
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' 'Gui.ModernMode ? GUILayout.ExpandHeight(true) : GUILayout.Height(300f)' 'GUILayout.Height(300f)'
    }
    'MUT-UI-APPEARANCE' {
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' 'Appearance = AppearanceSettings.Export(),' 'Appearance = new JObject(),'
    }
    'MUT-UI-CLASSIC' {
        Backup 'State/AppearanceSettings.cs'
        ReplaceExact 'State/AppearanceSettings.cs' '            colors = Defaults;' '            colors = (uint[])colors.Clone();'
    }
    'MUT-UI-TREE-DEPTH' {
        Backup 'Ui/SettingsMenuNode.cs'
        ReplaceExact 'Ui/SettingsMenuNode.cs' 'if (expanded <= 0f) return;' 'if (depth > 1 || expanded <= 0f) return;'
    }
    'MUT-UI-TREE-REVERSE' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'out float phase) ? phase : 0f;' 'out float phase) ? (_expanded.Contains(node) ? phase : phase * phase) : 0f;'
    }
    'MUT-UI-RF-DISCLOSURE' {
        # 恢复缩放窗口内的额外旋转，导致箭头偏离滚动区域的行坐标。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '                GUI.DrawTexture(rect, texture);' '                GUIUtility.RotateAroundPivot(45f, new Vector2(x, y)); GUI.DrawTexture(rect, texture);'
    }
    'MUT-UI-RF-WINDOW-BOUNDS' {
        # 屏幕变化后，旧窗口的横坐标不再夹回屏幕内。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'Mathf.Clamp(x, WindowMargin, viewport.width - width - WindowMargin),' 'x,'
    }
    'MUT-UI-RF-WINDOW-GESTURE' {
        # 只在失焦时结束手势，松手后窗口仍跟随鼠标。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'if (e.type == EventType.MouseUp) EndWindowGesture();' 'if (e.type == EventType.MouseUp) return;'
    }
    'MUT-UI-RF-WINDOW-BLOCK' {
        # 窗口化后仍全屏挡输入，窗口外的游戏菜单会不可点击。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'UiInputBlock.Place(_windowed' 'UiInputBlock.Place(false'
    }
    'MUT-UI-WINDOW-CONFIG' {
        # 窗口模式必须随配置保存，否则重启后会切回全屏。
        Backup 'State/AppearanceSettings.cs'
        ReplaceExact 'State/AppearanceSettings.cs' 'json["Windowed"] = Windowed;' 'json["Windowed"] = false;'
    }
    'MUT-UI-RF-WINDOW-POINTER' {
        # 用屏幕上的窗口位置代替回调内的局部矩形，标题与缩放角命中错位。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'if (_windowed) HandleWindowGesture(area);' 'if (_windowed) HandleWindowGesture(_panelRect);'
    }
    'MUT-UI-RF-WINDOW-CALLBACK' {
        # 正文先消费鼠标事件，后处理的窗口手势无法开始。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '            if (_windowed) HandleWindowGesture(area);' ''
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '            DrawBody(right);' '            DrawBody(right);
            if (_windowed) HandleWindowGesture(area);'
    }
    'MUT-UI-RF-WINDOW-LAYOUT' {
        # 模式切换漏掉布局事件。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '                _windowed = AppearanceSettings.Windowed;
                EndWindowGesture();' '                _windowed = AppearanceSettings.Windowed;
                EndWindowGesture();
                return;'
    }
    'MUT-UI-RF-WINDOW-LAYOUT-CAPTURE' {
        # 把 GUI 浮点窗口尺寸的细小差异误判成屏幕变化，切断拖动捕获。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'if (_layoutScreenWidth != Screen.width || _layoutScreenHeight != Screen.height)' 'if (_layoutScreenWidth != Screen.width || _layoutScreenHeight != Screen.height || _windowRect.width != Screen.width / scale || _windowRect.height != Screen.height / scale)'
    }
    'MUT-UI-RF-WINDOW-INPUT-CAPTURE' {
        # 手势标志虽已设置，却未像旧窗一样真正捕获IMGUI鼠标。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '                GUIUtility.hotControl = control;' ''
    }
    'MUT-UI-RF-WINDOW-FINAL-DELTA' {
        # 只处理 MouseDrag 会丢掉松手那一帧的位移。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '                MoveWindowGesture(e.mousePosition - _gestureMouse);' '                if (e.type == EventType.MouseDrag) MoveWindowGesture(e.mousePosition - _gestureMouse);'
    }
    'MUT-UI-RF-WINDOW-CAPTURE' {
        # 浮窗不捕获背景。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '_glass = LiveBackdrop.Capture();' '_glass = _windowed ? null : LiveBackdrop.Capture();'
    }
    'MUT-UI-RF-WINDOW-GLASS' {
        # 浮窗只画底色，未呈现已经捕获的模糊背景。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '            DrawWindowGlass(area);' ''
    }
    'MUT-UI-RF-TOAST-SHADOW' {
        # 上下切片重叠导致单行通知的阴影左右冒尖。
        Backup 'Ui/Toast.cs'
        ReplaceExact 'Ui/Toast.cs' 'new RectOffset(42, 42, 42, 42)' 'new RectOffset(48, 48, 48, 48)'
    }
    'MUT-UI-RF-WINDOW-SHADOW' {
        # 浮窗退回无投影样式，复现窗口贴在背景上的旧问题。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '_windowShadowStyle.normal.background = RoundedTex.Shadow();' '_windowShadowStyle.normal.background = null;'
    }
    'MUT-UI-RF-WINDOW-CROP' {
        # 把整屏背景缩进窗口，背景不再与窗口位置对齐。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'Rect uv = WindowGlassUv(_panelRect, _windowRect);' 'Rect uv = new Rect(0f, 0f, 1f, 1f);'
    }
    'MUT-UI-RF-WINDOW-RELEASE' {
        # 关闭窗口未释放裁剪纹理。
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'LiveBackdrop.Release(ref _windowGlass);' '_windowGlass = null;'
    }
    'MUT-UI-SCROLL-CACHE' {
        Backup 'Ui/Gui.cs'
        ReplaceExact 'Ui/Gui.cs' '            if (_scrollSkin == null)' '            if (true)'
    }
    'MUT-UI-MENU-ELAPSED' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' 'float elapsed = Time.unscaledDeltaTime;' 'float elapsed = Math.Min(Time.unscaledDeltaTime, 1f / 30f);'
    }
    'MUT-UI-DETAIL-SYNC' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '            _detailFrom = rowReveal;' '            _detailFrom = 1f;'
    }
    'MUT-UI-DETAIL-PAINT' {
        Backup 'Ui/ModernSettingsWindow.cs'
        ReplaceExact 'Ui/ModernSettingsWindow.cs' '                    Gui.WindowOpacity *= reveal;' '                    Gui.WindowOpacity *= 1f;'
    }
    'MUT-UI-TREE-STAGGER' {
        Backup 'Ui/SettingsMenuNode.cs'
        ReplaceExact 'Ui/SettingsMenuNode.cs' 'float delayStep = Math.Min(0.075f, 0.36f / Math.Max(1, gaps));' 'float delayStep = 0f;'
    }
    'MUT-UI-MENU-ICONS' {
        Backup 'SpectreReplay.csproj'
        ReplaceExact 'SpectreReplay.csproj' 'SpectreReplay.MenuIcons.%(Filename)%(Extension)' 'MenuIcons.%(Filename)%(Extension)'
    }
    'MUT-SHU8' {
        # SU28 F28-dropdown：恢复该交互的旧故障路径。
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' '            bool enabled = !Gui.IsDim;' '            bool enabled = true;'
    }
    'MUT-SHU9' {
        # SU28 F28-modern-picker：恢复该交互的旧故障路径。
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' '                        GUILayout.Height(28f)) && !Gui.IsDim)
                    _pickOutDirPending = true;' '                        GUILayout.Height(28f)))
                    _pickOutDirPending = true;'
        ReplaceExact 'Ui/OnGui.cs' '            if (Gui.IsDim || !Settings.RenderOn) return;' '            if (!Settings.RenderOn) return;'
    }
    'MUT-SHU10' {
        # SU28 F28-classic-picker：恢复该交互的旧故障路径。
        Backup 'Ui/OnGui.cs'
        ReplaceExact 'Ui/OnGui.cs' 'GUILayout.Width(Gui.ButtonW(changeLabel, Gui.ButtonStyle, 90f)), GUILayout.Height(24f)) && !Gui.IsDim)' 'GUILayout.Width(Gui.ButtonW(changeLabel, Gui.ButtonStyle, 90f)), GUILayout.Height(24f)))'
        ReplaceExact 'Ui/OnGui.cs' '            if (Gui.IsDim || !Settings.RenderOn) return;' '            if (!Settings.RenderOn) return;'
    }
    'MUT-SHU11' {
        # SU29 F29-restore-hides-failure：恢复该交互的旧故障路径。
        Backup 'Pages/CloudPanel.cs'
        ReplaceExact 'Pages/CloudPanel.cs' '                            if (r.Restored > 0 && r.Failed > 0)
                            {
                                Status.Warn("playback.cloud.partial", Loc.F("playback.cloud.partial.detail",
                                    r.Restored, r.Failed, CloudErrorText(r.LastError)));
                            }
                            else if (r.Restored > 0)' '                            if (r.Restored > 0)'
    }
    'MUT-SHU12' {
        # SU29 F29-upload-hides-failure：恢复该交互的旧故障路径。
        Backup 'Pages/CloudPanel.cs'
        ReplaceExact 'Pages/CloudPanel.cs' '                            if (r.Uploaded > 0 && r.Failed > 0)
                            {
                                Status.Warn("playback.cloud.partial", Loc.F("playback.cloud.partial.detail",
                                    r.Uploaded, r.Failed, CloudErrorText(r.LastError)));
                            }
                            else if (r.Uploaded > 0)' '                            if (r.Uploaded > 0)'
    }
    'MUT-SHR2' {
        # F21R 手动保存误把接受请求当成写盘成功，失败后热键不能重试。
        Backup 'Features/Replay/Patches/Patch_Misc.cs'
        ReplaceAfter 'Features/Replay/Patches/Patch_Misc.cs' 'internal class Patch_ConductorUpdate' '        SaveFile();' '        if (SaveFile()) PendingSave = false;'
    }
    'MUT-SHR3' {
        # F21R 普通过关自动保存恢复提前清标记的旧行为。
        Backup 'Features/Replay/Patches/Patch_Recording.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Recording.cs' '        else SaveFile();' '        else if (SaveFile()) PendingSave = false;'
    }
    'MUT-SHR4' {
        # F21R 无失误过关分支也必须等实际保存完成。
        Backup 'Features/Replay/Patches/Patch_Recording.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Recording.cs' '            if (HitMarginCompat.FailCount(HitMarginCounts) == 0) SaveFile();' '            if (HitMarginCompat.FailCount(HitMarginCounts) == 0 && SaveFile()) PendingSave = false;'
    }
    'MUT-SHR5' {
        # F21R 失败自动保存恢复提前清标记的旧行为。
        Backup 'Features/Replay/Patches/Patch_Recording.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Recording.cs' '        if (Settings.FailSave && PendingSave) SaveFile();' '        if (Settings.FailSave && PendingSave && SaveFile()) PendingSave = false;'
    }
    'MUT-SHR6' {
        # F21R 成功完成漏清待保存，会使下一次热键再次发布同局。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '                if (operation.Success && ReferenceEquals(data, Owner)) PendingSave = false;' ''
    }
    'MUT-SHR7' {
        # F21R 丢掉当前数据身份校验，旧局完成清掉另一实例的新局。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'operation.Success && ReferenceEquals(data, Owner)' 'operation.Success'
    }
    'MUT-SHR8' {
        # F21R 同一 ReplayData Reset 后，过期作业不能清新局标记。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '            if (ReferenceEquals(Owner.SaveOperation, operation))' '            if (true)'
    }
    'MUT-SHR9' {
        # F21R 失败时盲目恢复待保存会撤销玩家已经取消的意图。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '        operation.AllowRetry();' '        operation.AllowRetry(); if (!operation.Success) PendingSave = true;'
    }
    'MUT-SHR10' {
        # AS11 丢弃失焦事件时不记断档，恢复仍把真实按下误判为重复。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '            if (_inputGapTicks == 0) _inputGapTicks = DateTime.Now.Ticks;' ''
    }
    'MUT-SHR11' {
        # AS11 只补回放松开却不清来源缓存，恢复首键仍被吞掉。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceAfter 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'SynchronousHandoff gapHandoff = ObserveGapRelease(gapPosition);' 'HeldAtLastEdge[key] = false;' ''
    }
    'MUT-SHR12' {
        # AS11 断档时只清基线，漏记跨断档持键的松开。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '                    data.KeyEvents.Add(release);' ''
    }
    'MUT-SHR13' {
        # AS12 新录制沿用旧断档，错误释放新局同步种下的持键。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceAfter 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '    internal static void BeginRecording()' '        _inputGapTicks = 0;' ''
    }
    'MUT-SHR14' {
        # AS11 断档补松未同步轮询基线，异步转同步会沿用旧持键。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceAfter 'Features/Replay/Runtime/AsyncKeyRecorder.cs' 'SynchronousHandoff gapHandoff = ObserveGapRelease(gapPosition);' 'PrevKeyState[key] = 0;' ''
    }
    'MUT-SHV1' {
        # F20 原生视频仍走 DSP 实时时钟，captureFramerate 不接管它。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'vp.timeUpdateMode = UnityEngine.Video.VideoTimeUpdateMode.GameTime;' 'vp.timeUpdateMode = UnityEngine.Video.VideoTimeUpdateMode.DSPTime;'
    }
    'MUT-SHV2' {
        # F20 漏接尚未激活的视频，首次显示后仍用原来的异步时钟。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'FindObjectsInactive.Include, FindObjectsSortMode.None' 'FindObjectsInactive.Exclude, FindObjectsSortMode.None'
    }
    'MUT-SHV3' {
        # F20 恢复强制 Play，抢跑并跳过游戏 vidOffset/pitch 初始化。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'vp.timeUpdateMode = UnityEngine.Video.VideoTimeUpdateMode.GameTime;' 'vp.timeUpdateMode = UnityEngine.Video.VideoTimeUpdateMode.GameTime; if (!vp.isPlaying) vp.Play();'
    }
    'MUT-SHV4' {
        # F20 退出遗漏时钟恢复，污染后续普通游玩。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'vp.timeUpdateMode = pinnedVideoClockModes[i];' ''
    }
    'MUT-SHV5' {
        # F20 恢复旧收尾副作用：重置歌曲变速并暂停游戏启动的视频。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'vp.timeUpdateMode = pinnedVideoClockModes[i];' 'vp.timeUpdateMode = pinnedVideoClockModes[i]; vp.playbackSpeed = 1f; vp.Pause();'
    }
    'MUT-SHV6' {
        # F20 保存错误的统一时钟模式，退出丢失播放器各自的原始配置。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'pinnedVideoClockModes.Add(vp.timeUpdateMode);' 'pinnedVideoClockModes.Add(UnityEngine.Video.VideoTimeUpdateMode.DSPTime);'
    }
    'MUT-SHV7' {
        # F20 错把背景视频当必需项，无背景视频关卡不能渲染。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '    private void PinVideoPlayers()' '        if (pinnedVideos.Count > 0)' '        if (pinnedVideos.Count == 0) throw new InvalidOperationException("missing background video");
        if (pinnedVideos.Count > 0)'
    }
    'MUT-SHV8' {
        # F20 作业启动重读全局帧率，破坏捕获配置快照。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'int fps = Math.Max(1, options.Fps);' 'int fps = Math.Max(1, Settings.RenderFps);'
    }
    'MUT-SFIX1' {
        # AS13：同一录制缺时钟的尾部队列被重新开启的监听清空。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '            if (!is_recording) AsyncKeyRecorder.DiscardPending();' '            AsyncKeyRecorder.DiscardPending();'
    }
    'MUT-SFIX2' {
        # F28：漏挂退出门，正常退出不再等待已接受的保存。
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' '                Application.wantsToQuit += ReplaySaveShutdown.WantsToQuit;' ''
    }
    'MUT-SFIX3' {
        # F28：只统计已启动线程，等待录音封头的保存被漏出退出凭据。
        Backup 'State/SpectreState.cs'
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'State/SpectreState.cs' '        operation.Accept();' ''
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' '        if (!ThreadPool.QueueUserWorkItem(_ => Run()))' '        Accept();
        if (!ThreadPool.QueueUserWorkItem(_ => Run()))'
    }
    'MUT-SFIX4' {
        # F28：无法创建完成观察器/排队失败仍持有凭据，退出永久等待不存在的工作。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' '                queueFailed = true;
                operation.Release();' '                queueFailed = true;'
    }
    'MUT-SFIX5' {
        # F29：玩家已主动重试退出，旧等待器仍再次触发退出确认。
        Backup 'State/ReplaySaveShutdown.cs'
        ReplaceExact 'State/ReplaySaveShutdown.cs' '            quitDeferred = false;
            return true;' '            return true;'
    }
    'MUT-SFIX6' {
        # F29：新退出请求复用全局标志时，旧等待器未按代际作废，重复存活。
        Backup 'State/ReplaySaveShutdown.cs'
        ReplaceExact 'State/ReplaySaveShutdown.cs' 'if (!quitDeferred || Generation != quitGeneration)' 'if (!quitDeferred)'
    }
    'MUT-SFIX7' {
        # F30：本地回放有效载入仍先停旧会话，漏取消会把捕获误判成自然结束。
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' '        // 替换是外部中断；先取消捕获，不能让 StopPlaying 被当成自然耗尽并发布短片。
        if (SpectreReplay.Features.VideoRender.VideoRender.CaptureInProgress)
            SpectreReplay.Features.VideoRender.VideoRender.CancelRender();' ''
    }
    'MUT-SFIX8' {
        # F30：内存/云载入路径同样不能遗漏捕获取消；不以本地路径的通过替代它。
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' '        // 与文件装载相同：解码验证成功前不触碰旧会话；成功后才停录放并替换音频。
        if (SpectreReplay.Features.VideoRender.VideoRender.CaptureInProgress)
            SpectreReplay.Features.VideoRender.VideoRender.CancelRender();' '        // 与文件装载相同：解码验证成功前不触碰旧会话；成功后才停录放并替换音频。'
    }
    'MUT-SFIX9' {
        # F30：先 StopPlaying 再取消也必须失败；取消标志须在旧会话停止时已经置位。
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' '        // 替换是外部中断；先取消捕获，不能让 StopPlaying 被当成自然耗尽并发布短片。
        if (SpectreReplay.Features.VideoRender.VideoRender.CaptureInProgress)
            SpectreReplay.Features.VideoRender.VideoRender.CancelRender();
        SpectreState.PlayActions.StopPlaying();' '        SpectreState.PlayActions.StopPlaying();
        if (SpectreReplay.Features.VideoRender.VideoRender.CaptureInProgress)
            SpectreReplay.Features.VideoRender.VideoRender.CancelRender();'
    }
    'MUT-SFIX10' {
        # AS14：恢复先同步记账再用最终持键去重，迟交的首DOWN丢失且时间倒序。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'ReplayRecorder.RecordKeyboardState(forceSync: true, reconcileAsyncHandoff: true)' 'ReplayRecorder.RecordKeyboardState(forceSync: true)'
    }
    'MUT-SFIX11' {
        # AS15：按lower_bound插入会把同歌曲时间的新边沿放到已有前缀之前。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '        events.Insert(handoff.PrefixCount + handoff.Published.Count, edge);' '        int index = events.FindIndex(e => e.SongPosition >= position);
        if (index < 0) index = events.Count;
        events.Insert(index, edge);'
    }
    'MUT-SFIX12' {
        # AS16：把采样后才发生的窗口内DOWN强制修正回较早快照，捏造UP。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '            if (duringSample.Contains(key)) continue;' ''
    }
    'MUT-SFIX13' {
        # AS16：窗口内真实边沿未协调实时去重状态，后续UP会被旧snapshot吞掉。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '            HeldAtLastEdge[key] = (held[key] & 0x80) != 0;
            PrevKeyState[key] = held[key];' ''
    }
    'MUT-SFIX14' {
        # AS14/17：交接窗口事件已回溯后又按旧快照走实时消费，制造重复/反序边沿。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '                && (long)ev.GetTimeInTicks() <= synchronousHandoff.SampleTicks) continue;' '                && false) continue;'
    }
    'MUT-SFIX15' {
        # AS17：交接后的第一条真实边沿若不保留到Tail，迟交采样内边沿会复活错误状态。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '        handoff.Tail.Add(new HandoffObservation { Edge = edge });' '        // Drop the first post-handoff observation.'
    }
    'MUT-SFIX16' {
        # AS18：后续同步采样也必须作为交接后缀证据，不能只依赖普通事件列表。
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' '        AsyncKeyRecorder.ObserveSynchronousState(samplePosition);' '        // Do not retain the later synchronous observation.'
    }
    'MUT-SFIX17' {
        # AS19：失焦断档要建立全键释放边界，不能只释放当前Held表里的键。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '            SynchronousHandoff gapHandoff = ObserveGapRelease(gapPosition);' '            SynchronousHandoff gapHandoff = null;'
    }
    'MUT-SFIX18' {
        # AS20：最终排空后要释放旧ReplayData的交接引用。
        Backup 'Features/Replay/Runtime/ReplayRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayRecorder.cs' '        finally { AsyncKeyRecorder.EndRecording(); }' '        finally { }'
    }
    'MUT-SFIX19' {
        # F12：多来源同VK时仍走原生HashSet，第二次DOWN计数被合并。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '        NativeFallbackTicks.Add(tick);' '        // Keep the colliding press on the native HashSet path.'
    }
    'MUT-SFIX20' {
        # F14：碰撞tick的动作键查询若退回整帧状态，会提前读到后续tick的按键。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '        if (_nativeTickContext != long.MinValue && NativeFallbackTicks.Contains(_nativeTickContext))
            return MatchesNativeTick(state, vk, _nativeTickContext);' '        if (false)
            return MatchesNativeTick(state, vk, _nativeTickContext);'
    }
    'MUT-SFIX21' {
        # ⑦b：省略 ProcessKeyInputs Prefix 的 tick 上下文，配对结构接线断言。
        Backup 'Features/Replay/Patches/Patch_InputInjection.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_InputInjection.cs' '    internal static void ProcessKeyInputs_Prefix(long __0)
        => ManagedInput.BeginNativeTick(__0);' '    internal static void ProcessKeyInputs_Prefix(long __0) { }'
    }
    'MUT-SFIX22' {
        # F13：Count 的 tick 分支若错配 tick（或整体失效），同 tick 双来源计数
        # 退回帧级路径——帧级路径在同场景下计数为 0 或合并为 1，F13 变红。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '                if (edge.Tick == _nativeTickContext && edge.Pressed) tickCount++;' '                if (edge.Tick != _nativeTickContext && edge.Pressed) tickCount++;'
    }
    'MUT-SFIX23' {
        # F13：Append 经 TryGetNativeTickPresses 取碰撞 tick 重复数；该查询
        # 失效时 holdKeys 退回帧级计数，同 tick 双来源少追加，F13 变红。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '            if (edge.Tick == _nativeTickContext && edge.Vk == vk && edge.Pressed) count++;
        return true;' '            count = 0;
        return false;'
    }
    'MUT-RFL1' {
        # RF01/02/03/06/07：恢复只保存request，等FIFO轮询才读取，成功数据跨帧过期。
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' '        public bool Completed;' '        public bool Completed;
        public Action Read;'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' 'Action<AsyncGPUReadbackRequest> completed = request => CompleteReadback(flight, request);' 'Action<AsyncGPUReadbackRequest> completed = request => flight.Read = () => CompleteReadback(flight, request);'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' '        Flight head = flights.Peek();' '        Flight head = flights.Peek();
        head.Read?.Invoke();
        head.Read = null;'
    }
    'MUT-RFL2' {
        # RF04：错误地按回调完成顺序而非FIFO交付顺序更新顶替源，失败帧取到未来画面。
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' '        buffers.HoldFrame(pixels);' '        // Held source was incorrectly adopted in the callback.'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' '                flight.Pixels = pixels;' '                buffers.HoldFrame(pixels);
                flight.Pixels = pixels;'
    }
    'MUT-RFL3' {
        # RF05：取消关闭守卫，晚到回调在纹理释放后仍访问原生request。
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' '            if (disposed) return;
            byte[] pixels = null;' '            byte[] pixels = null;'
    }
    'MUT-RFL4' {
        # RF09：回调漏验像素长度，将尺寸异常当成功帧发布。
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' '                if (data.Length != frameBytes) return;' '                // Accept truncated native pixels.'
    }
    'MUT-RFL5' {
        # RF08：复制完成前就发布缓冲，CopyTo抛异常后仍把半成品交给编码器。
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' '                data.CopyTo(pixels);
                flight.Pixels = pixels;' '                flight.Pixels = pixels;
                data.CopyTo(pixels);'
    }
    'MUT-EL1' {
        # EL01/02：恢复直接读取编辑器levelData，Start前customLevel未赋值。
        Backup 'Features/EffectRemover/EffectRemover.cs'
        ReplaceExact 'Features/EffectRemover/EffectRemover.cs' '        return Safety.CanWrite(game == null ? null : game.levelData,' '        return Safety.CanWrite(editor == null ? CurrentLevelData : editor.levelData,'
    }
    'MUT-EL2' {
        # EL02：Start前不查询已创建的游戏单例，去特效原谱被当成干净数据。
        Backup 'Features/EffectRemover/EffectRemover.cs'
        ReplaceExact 'Features/EffectRemover/EffectRemover.cs' '            ? editor.customLevel : ADOBase.customLevel;' '            ? editor.customLevel : null;'
    }
    'MUT-EL3' {
        # EL03：刷新指定编辑器时误用全局单例，按钮与写盘入口保护对象脱节。
        Backup 'Features/EffectRemover/EffectRemover.cs'
        ReplaceExact 'Features/EffectRemover/EffectRemover.cs' '        SetEditorSaveButtons(editor, CanSave(editor));' '        SetEditorSaveButtons(editor, EditorSaveEnabled);'
    }
    'MUT-EL4' {
        # EL04：漏传显式覆盖开关，去特效开启就绕过原谱保护。
        Backup 'Features/EffectRemover/EffectRemover.cs'
        ReplaceExact 'Features/EffectRemover/EffectRemover.cs' '            game == null ? null : game.levelPath,
            !ModDisabled && Enabled && Settings.EffectRemoverEnableSave);' '            game == null ? null : game.levelPath,
            !ModDisabled && Enabled);'
    }
    'MUT-EL5' {
        # EL01/02：直写和还原入口保留不安全的当前谱面getter，Start前仍空引用。
        Backup 'Features/EffectRemover/EffectRemover.cs'
        ReplaceExact 'Features/EffectRemover/EffectRemover.cs' '            scnGame game = CurrentGame(scnEditor.instance);
            return game == null ? null : game.levelData;' '            return scnEditor.instance != null ? scnEditor.instance.levelData
                : ADOBase.customLevel == null ? null : ADOBase.customLevel.levelData;'
    }
    'MUT-NT1' {
        # F14b Count：恢复帧末空持键短路，丢掉早期tick的长按。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '        if (state == ButtonState.IsDown && _heldCount == 0 && _nativeTickContext == long.MinValue) return 0;' '        if (state == ButtonState.IsDown && _heldCount == 0) return 0;'
    }
    'MUT-NT2' {
        # F14b Append：同一缺陷在真实键列表入口也必须被检出。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '        if (state == ButtonState.IsDown && _heldCount == 0 && _nativeTickContext == long.MinValue) { return 0; }' '        if (state == ButtonState.IsDown && _heldCount == 0) { return 0; }'
    }
    'MUT-NT3' {
        # F14c：没有成功注入记录时错误借用帧末Held，失败的未来DOWN/UP提前泄漏。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '                bool heldAtTick = NativeHeld[vk];' '                bool heldAtTick = Held[vk];'
    }
    'MUT-NT4' {
        # F14c/F14：删除已消费事件却忘记推进持键基线，稍后碰撞会丢既有长按。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '            NativeHeld[edge.Vk] = edge.HeldAfter;' '            // Omit the consumed held-state checkpoint.'
    }
    'MUT-NT5' {
        # F14d：恢复按墙钟清理；原生队列并无两秒过期机制。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '    internal static void BeginNativeTick(long tick)
    {
        _nativeTickContext = tick;' '    internal static void BeginNativeTick(long tick)
    {
        long oldestUsefulTick = DateTime.Now.Ticks - 20000000L;
        NativeFallbackTicks.RemoveWhere(queued => queued < oldestUsefulTick);
        InjectedEvents.RemoveAll(edge => edge.Tick < oldestUsefulTick);
        _nativeTickContext = tick;'
    }
    'MUT-NT6' {
        # F14e：原生清队列但补丁遗漏清理，残余回退标记/基线污染后续查询。
        Backup 'Features/Replay/Patches/Patch_InputInjection.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_InputInjection.cs' '    internal static void ClearKeys_Postfix()
        => ManagedInput.ClearNativeEvents();' '    internal static void ClearKeys_Postfix() { }'
    }
    'MUT-NT7' {
        # F14e：消费后不移除碰撞标记，会把旧tick继续留在回退路径。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '        NativeFallbackTicks.Remove(tick);' '        // Leave the consumed fallback marker behind.'
    }
    'MUT-NT8' {
        # F14f：跳转只恢复帧态、不播种tick基线，下一碰撞丢掉恢复的长按。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '        NativeHeld[aggregateVk] = aggregatePressed;' '        // Omit the restored held-state baseline.'
    }
    'MUT-NT9' {
        # F14g：回退为仅镜像开启时隔离，未镜像的真人键重新混入原生队列。
        Backup 'Features/Replay/Patches/Patch_MirrorEchoSuppressor.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_MirrorEchoSuppressor.cs' 'if (!SpectreReplay.SpectreState.is_playing || ev.Key == PauseKey)' 'if (!SpectreReplay.SpectreState.is_playing || !ManagedInput.Mirror || ev.Key == PauseKey)'
    }
    'MUT-SHR1' {
        # F21C2 回退为后台调用带 Unity 日志的包装层；真实保存失败必须被专项击中。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' 'if (!noEncryption) bytes = ReplayCrypto.EncryptCore(bytes);' 'if (!noEncryption) bytes = ReplayCrypto.Encrypt(bytes);'
    }
    'MUT-RV60' {
        # CPU 重跑：就绪后不置位原生跳等待（levelWasSkipped），重试停在「按任意键」
        # 等玩家手动起跑——自动重跑失败。LC25/LC28 的 levelWasSkipped+signalSet 断言守住。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                    controller.levelWasSkipped = true;' '                    // mutation: skip the levelWasSkipped signal'
    }
    'MUT-OF01' {
        Backup 'Features/VideoRender/Pipeline/RenderFrameSchedule.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderFrameSchedule.cs' '            - OutputFrames(simulationIndex, simulationFps, outputFps);' '            - OutputFrames(simulationIndex, simulationFps, outputFps) + 1;'
    }
    'MUT-OF02' {
        Backup 'Features/VideoRender/Pipeline/RenderEncodingSettings.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderEncodingSettings.cs' '        FixedSeed = Settings.RenderFixedSeed;' '        FixedSeed = false;'
    }
    'MUT-OF03' {
        Backup 'Features/VideoRender/Pipeline/RenderDiskBudget.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderDiskBudget.cs' '            volumes[root] = checked(volumes[root] + bytes);' '            volumes[root] = Reserve + bytes;'
    }
    'MUT-OF04' {
        Backup 'Features/VideoRender/Pipeline/RenderDiskBudget.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderDiskBudget.cs' '        double mbps = (bitrate > 0 ? bitrate : target) * 1.5;' '        double mbps = (bitrate > 0 ? bitrate : 8) * 1.5;'
    }
    'MUT-OF05' {
        Backup 'Features/VideoRender/Pipeline/RenderRecovery.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderRecovery.cs' '        finally { if (File.Exists(staging)) File.Delete(staging); }' '        finally { /* mutation: partial output leaked */ }'
    }
    'MUT-OF06' {
        Backup 'Features/VideoRender/Pipeline/RenderRecovery.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderRecovery.cs' '            try { File.Delete(marker); } catch { }' '            // mutation: completed recovery remains queued'
    }
    'MUT-OF07' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderQueue.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderQueue.cs' '        if (VideoRender.CpuRetryPending || VideoRender.Job?.IsCpuRetryFor(source) == true) return;' '        if (false) return;'
    }
    'MUT-OF08' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderQueue.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderQueue.cs' '            if (VideoRender.Active || SpectreState.data == null || level == null || pending.Count >= 32)' '            if (SpectreState.data == null || level == null || pending.Count >= 32)'
    }
    'MUT-OF09' {
        Backup 'Features/VideoRender/Pipeline/RenderRandomScope.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderRandomScope.cs' '        UnityEngine.Random.state = original;' '        // mutation: global RNG not restored'
    }
    'MUT-OF10' {
        Backup 'Features/VideoRender/Pipeline/RenderRecovery.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderRecovery.cs' '        stream.WriteByte(1);' '        stream.WriteByte(0);'
    }
    'MUT-OF11' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            deliveredOutputFrames += pendingRepeats;' '            deliveredOutputFrames++;'
    }
    'MUT-OF12' {
        Backup 'Features/VideoRender/Pipeline/VideoRender.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRender.cs' "        if (!Installed || Job != null || RenderRecovery.Busy)`n            return;" "        if (!Installed || Job != null)`n            return;"
    }
    'MUT-OF13' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        if (!globalStateSaved) { randomScope.Dispose(); return; }' '        // mutation: restore defaults before a global snapshot exists'
    }
    'MUT-OF14' {
        # Run with SRM_RENDER_CPU_CHECK pointing to a software-capable ffmpeg.
        Backup 'Features/VideoRender/Pipeline/RenderRecovery.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderRecovery.cs' '            ? "libopus -b:a 192k -ar 48000" : "aac -b:a 320k";' '            ? "libopus -b:a 192k -ar 48000" : "invalid_audio_encoder -b:a 320k";'
    }
    'MUT-OF15' {
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' '                render_simulation_fps = Settings.RenderSimulationFps,' '                render_simulation_fps = 0,'
    }
    'MUT-OF16' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderQueue.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderQueue.cs' '            if (entry.Matches(source)) return true;' '            if (running != null && entry.Matches(source)) return true;'
    }
    'MUT-OF17' {
        # Same ReplayData reference may have been reset for a different run.
        Backup 'Features/VideoRender/Pipeline/VideoRenderQueue.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderQueue.cs' 'return current.RecordingGeneration == RecordingGeneration;' 'return true;'
    }
    'MUT-OF18' {
        # Old behavior permanently retained interrupted, invisible captures.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                    if (RenderRecovery.RetainWorkspace(stale)) continue;' '                    if (File.Exists(Path.Combine(stale, RenderRecovery.Marker))) continue;'
    }
    'MUT-OF19' {
        Backup 'Features/Replay/Data/ReplayData.cs'
        ReplaceExact 'Features/Replay/Data/ReplayData.cs' '        RecordingGeneration = unchecked(RecordingGeneration + 1);' '        // mutation: recording overwrites the same object without advancing generation'
    }
    'MUT-OF20' {
        # Missing lease metadata cannot be inferred from field initializer defaults.
        Backup 'Features/VideoRender/Pipeline/RenderRecovery.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderRecovery.cs' '            var json = JObject.Parse(File.ReadAllText(marker));' '            var json = JObject.Parse(File.ReadAllText(marker)); json["Version"] ??= 1; json["Complete"] ??= false;'
    }
    'MUT-RF01' {
        # CT1: a duplicate native Wipe must still reach the total restart deadline.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                if (waitClock.Elapsed.TotalSeconds >= WaitBudgetSeconds)' '                if (waitClock.Elapsed.TotalSeconds >= double.PositiveInfinity)'
    }
    'MUT-RF02' {
        # CT2: cancellation must be checked while the native iterator is pending.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                if (cancelRequested)
                    yield break;
                if (restartError != null)' '                if (restartError != null)'
    }
    'MUT-RF03' {
        # CT3: preserve the original ResetScene failure detail for the user.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                    catch (Exception ex) { restartError = ex; }
                    if (restartError != null || !advanced)' '                    catch (Exception ex) { restartError = new InvalidOperationException("mutated reset error"); }
                    if (restartError != null || !advanced)'
    }
    'MUT-RF04' {
        # CT4: nested enumerators must run before checkpoint/start is signaled.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                        cpuRetryRestartWaits.Push(nested);' '                        // mutation: discard the nested native wait'
    }
    'MUT-RF05' {
        # CT5: an unsupported non-null yield must fail rather than be skipped.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                    if (next != null)' '                    if (next is string)'
    }
    'MUT-RF06' {
        # CT6: readiness must not receive a new budget after Reset completes.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                bool ready = controller != null && controller.setupComplete' '                waitClock = System.Diagnostics.Stopwatch.StartNew();
                bool ready = controller != null && controller.setupComplete'
    }
    'MUT-RF07' {
        # PW1: the actual capture boundary must reseed already-loaded particles.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        randomScope.ApplyExisting(scrDecorationManager.instance?.allDecorations);' '        // mutation: existing particles retain their pre-capture random history'
    }
    'MUT-RF08' {
        # PW2: later native ResetParticle calls must apply the active scope too.
        Backup 'Features/VideoRender/Patches/Patch_RenderParticleSeed.cs'
        ReplaceExact 'Features/VideoRender/Patches/Patch_RenderParticleSeed.cs' '            RenderRandomScope.Active?.Apply(__instance.particleSystem, ev.floor, ev.GetInt("randomSeed"), restart);' '            RenderRandomScope.Active?.Apply(__instance.particleSystem, ev.floor, ev.GetInt("randomSeed"), false);'
    }
    'MUT-RF09' {
        # PW3: an explicit chart seed must not be replaced by the render seed.
        Backup 'Features/VideoRender/Pipeline/RenderRandomScope.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderRandomScope.cs' '        if (!enabled || !restart || eventSeed != 0 || particle == null) return;' '        if (!enabled || !restart || particle == null) return;'
    }
    'MUT-RF10' {
        # PW4: cleanup must restore the original seed of every captured particle.
        Backup 'Features/VideoRender/Pipeline/RenderRandomScope.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderRandomScope.cs' '                    item.Key.randomSeed = item.Value.seed;' '                    // mutation: leave the deterministic render seed installed'
    }
    'MUT-RF11' {
        # OS1: Queue.Add options must not alias the settings-page mutable list.
        Backup 'Features/VideoRender/Pipeline/RenderEncodingSettings.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderEncodingSettings.cs' '        OverlayExcludeTypes = new List<string>(Settings.RenderOverlayExcludeTypes ?? new List<string>()).AsReadOnly();' '        OverlayExcludeTypes = Settings.RenderOverlayExcludeTypes ?? new List<string>();'
    }
    'MUT-RF12' {
        # OS2: the real Phases constructor call must pass the queued exclusions.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            options.OverlayExcludeTypes);' '            null);'
    }
    'MUT-RF13' {
        # OS3: a failed entry resumed later must retain its original options.
        Backup 'Features/VideoRender/Pipeline/VideoRenderQueue.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderQueue.cs' '            pending.AddFirst(running);' '            running.Settings = new RenderEncodingSettings();
            pending.AddFirst(running);'
    }
    'MUT-RF14' {
        # OS4: a direct capture caller may also mutate its own exclusion list.
        Backup 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderOverlayCapture.cs' '        sessionExcludeTypes = new List<string>(source).AsReadOnly();' '        sessionExcludeTypes = source;'
    }
    'MUT-RF15' {
        # OS5: Dispose and late constructor failure must restore capture state.
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' '        if (targetsRestored) return;' '        if (!targetsRestored) return;'
    }
    'MUT-RF16' {
        # OS6: WholeScreen needs the same clock session as CleanCamera.
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' '            RenderOverlayCapture.InstallClockOverride(overlayExcludeTypes);' '            if (surface == VideoSurface.CleanCamera) RenderOverlayCapture.InstallClockOverride(overlayExcludeTypes);'
    }
    'MUT-RF17' {
        # RB1: an interval render must not reserve space for the entire song.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        if (renderRange.Enabled)
            end = Math.Min(Math.Max(renderRange.EndSongPosition, renderRange.StartSongPosition), end);' '        if (false)
            end = Math.Min(Math.Max(renderRange.EndSongPosition, renderRange.StartSongPosition), end);'
    }
    'MUT-RF18' {
        # RB2: the effective start floor, not song position zero, owns the budget.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            start = floors[Mathf.Clamp(requestedStartFloor, 0, floors.Count - 1)].entryTime;' '            start = 0;'
    }
    'MUT-RF19' {
        # RB3: the post-start check must use the actual conductor pitch.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        double seconds = RenderDiskBudget.DurationSeconds(end, start, playbackPitch ?? chartPitch * speed, options.TailSeconds);' '        double seconds = RenderDiskBudget.DurationSeconds(end, start, chartPitch * speed, options.TailSeconds);'
    }
    'MUT-RF20' {
        # RB4: each volume needs the complete 512 MiB reserve.
        Backup 'Features/VideoRender/Pipeline/RenderDiskBudget.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderDiskBudget.cs' '    internal const long Reserve = 512L * 1024 * 1024;' '    internal const long Reserve = 511L * 1024 * 1024;'
    }
    'MUT-RF21' {
        # RB5: an unavailable capacity query must reach the user notification.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            TriggerMessage(SpectreReplay.Ui.Loc.T("render.disk.unknown") + "\n" + warning, type: NotifType.Warning);' '            // mutation: omit the capacity-estimate warning notification'
    }
    'MUT-FLC01' {
        # LC02: a synchronous manual request erases the pending CPU attempt.
        Backup 'Features/VideoRender/Pipeline/VideoRender.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/VideoRender.cs' 'internal static bool TryStartRender(RenderRange range)' 'Job != null || CpuRetryPending || RenderRecovery.Busy' 'Job != null || RenderRecovery.Busy'
    }
    'MUT-FLC02' {
        # LC03: a queued request replaces the frozen pending retry settings.
        Backup 'Features/VideoRender/Pipeline/VideoRender.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/VideoRender.cs' 'internal static bool TryStartQueued(' 'Job != null || CpuRetryPending || RenderRecovery.Busy' 'Job != null || RenderRecovery.Busy'
    }
    'MUT-FLC03' {
        # LC04/RC25: rejection leaves the logical job permanently retrying.
        Backup 'Features/VideoRender/Control/RenderControlJobs.cs'
        ReplaceExact 'Features/VideoRender/Control/RenderControlJobs.cs' 'if (state == "retrying") state = "failed";' 'if (state == "retrying") state = "retrying";'
    }
    'MUT-FLC04' {
        # LC01/04: start CPU before delivering synchronous finished callbacks.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        SpectreAPI.RaiseRenderFinished(endStatus, endOutput, endError);' ''
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        VideoRenderQueue.OnFinished(endStatus, sourceReplay);' "        SpectreAPI.RaiseRenderFinished(endStatus, endOutput, endError);`n        VideoRenderQueue.OnFinished(endStatus, sourceReplay);"
    }
    'MUT-FLC05' {
        # LC11/12, RC22-24: active cancel publishes a terminal state too early.
        Backup 'Features/VideoRender/Control/RenderControlJobs.cs'
        ReplaceExact 'Features/VideoRender/Control/RenderControlJobs.cs' 'if (!attemptActive) state = "canceled";' 'state = "canceled";'
    }
    'MUT-FLC06' {
        # RC23: late failure revives a CPU retry after cancellation.
        Backup 'Features/VideoRender/Control/RenderControlJobs.cs'
        ReplaceExact 'Features/VideoRender/Control/RenderControlJobs.cs' 'retry && !cancelRequested ? "retrying" : outcome' 'retry ? "retrying" : outcome'
    }
    'MUT-FLC07' {
        # LC15: idle CancelRender overwrites the completed output/status.
        Backup 'Features/VideoRender/Pipeline/VideoRender.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRender.cs' 'if (Job != null || CpuRetryPending) RenderControlJobs.CancelRetry(Job != null);' 'RenderControlJobs.CancelRetry(Job != null);'
    }
    'MUT-FLC08' {
        # LC17/18: the common launch path ignores an uninstalled render feature.
        Backup 'Features/VideoRender/Pipeline/VideoRender.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRender.cs' 'if (!Installed || Job != null || RenderRecovery.Busy)' 'if (Job != null || RenderRecovery.Busy)'
    }
    'MUT-FLC09' {
        # LC17: Teardown closes render entry only after synchronous stop callbacks.
        Backup 'Main.cs'
        ReplaceAfter 'Main.cs' 'private static bool Teardown(bool force = false)' '            Features.VideoRender.VideoRender.Installed = false;' ''
        ReplaceAfter 'Main.cs' 'private static bool Teardown(bool force = false)' 'try { Features.VideoRender.RenderControl.Uninstall();' 'try { Features.VideoRender.VideoRender.Installed = false; Features.VideoRender.RenderControl.Uninstall();'
    }
    'MUT-FLC10' {
        # LC21: refused disable leaves the previous enabled entry closed.
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'Features.VideoRender.VideoRender.Installed = renderWasInstalled;' ''
    }
    'MUT-FLC11' {
        # LC24: failed enable lets Teardown rollback reopen an invalid entry.
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'if (!Teardown(force: true))' 'if (!Teardown())'
    }
    'MUT-FLC12' {
        # LC23: quit flush callbacks can still launch a new render.
        Backup 'Main.cs'
        ReplaceAfter 'Main.cs' 'private static void OnQuitting()' '            Features.VideoRender.VideoRender.Installed = false;' ''
    }
    'MUT-FLC13' {
        # LC05/RC18: a CPU attempt obtains a new logical identity.
        Backup 'Features/VideoRender/Control/RenderControlJobs.cs'
        ReplaceExact 'Features/VideoRender/Control/RenderControlJobs.cs' 'if (!cpuRetry || state != "retrying") Id = Guid.NewGuid().ToString("N");' 'Id = Guid.NewGuid().ToString("N");'
    }
    'MUT-FLC14' {
        # LC08: a CPU retry can acquire another automatic fallback budget.
        Backup 'Features/VideoRender/Pipeline/VideoRender.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRender.cs' 'if (CpuRetryUsed || CpuRetryPending) return;' 'if (CpuRetryPending) return;'
    }
    'MUT-FLC15' {
        # LC04: the real rejected launch never reports logical failure.
        Backup 'Features/VideoRender/Pipeline/VideoRender.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRender.cs' '        else RenderControlJobs.RetryRejected();' ''
    }
    'MUT-FBG01' {
        # OF20: normal floor mesh is no longer selected.
        Backup 'Features/VideoRender/Pipeline/RenderBgaScope.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderBgaScope.cs' '            Add(floor.floorRenderer?.renderer);' ''
    }
    'MUT-FBG02' {
        # OF21: fake floors are excluded instead of checking decoration ownership.
        Backup 'Features/VideoRender/Pipeline/RenderBgaScope.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderBgaScope.cs' 'if (decorationFloors.Contains(floor)) continue;' 'if (decorationFloors.Contains(floor) || floor.isFake) continue;'
    }
    'MUT-FBG03' {
        # OF22: object-decoration floors are accidentally selected as gameplay.
        Backup 'Features/VideoRender/Pipeline/RenderBgaScope.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderBgaScope.cs' '            if (decorationFloors.Contains(floor)) continue;' ''
    }
    'MUT-FBG04' {
        # OF23: ordinary planet mesh disappears from the selected set.
        Backup 'Features/VideoRender/Pipeline/RenderBgaScope.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderBgaScope.cs' 'Add(planet.sprite?.meshRenderer); Add(planet.ring); Add(planet.glow);' 'Add(planet.ring); Add(planet.glow);'
    }
    'MUT-FBG05' {
        # OF24: object-decoration planets are treated as gameplay renderers.
        Backup 'Features/VideoRender/Pipeline/RenderBgaScope.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderBgaScope.cs' '            if (planet.objectDecoration != null) continue;' ''
    }
    'MUT-FBG06' {
        # OF25: miss indicators are omitted.
        Backup 'Features/VideoRender/Pipeline/RenderBgaScope.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderBgaScope.cs' 'Add(indicator.sprite);' 'Add(null);'
    }
    'MUT-FBG07' {
        # OF22: inactive decoration ownership is lost during enumeration.
        Backup 'Features/VideoRender/Pipeline/RenderBgaScope.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderBgaScope.cs' 'foreach (scrObjectDecoration decoration in Object.FindObjectsByType<scrObjectDecoration>(FindObjectsInactive.Include, FindObjectsSortMode.None))' 'foreach (scrObjectDecoration decoration in Object.FindObjectsByType<scrObjectDecoration>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))'
    }
    'MUT-FBG08' {
        # OF26/27: preflight routes stored WholeScreen while the job uses BGA CleanCamera.
        Backup 'Features/VideoRender/Pipeline/VideoEncoder.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoEncoder.cs' 'int surface = !forConversion && SpectreReplay.Settings.RenderBga ? 0 : SpectreReplay.Settings.RenderCaptureMode;' 'int surface = SpectreReplay.Settings.RenderCaptureMode;'
    }
    'MUT-FBG09' {
        # OF28: conversion inherits the BGA-only surface override.
        Backup 'Features/VideoRender/Pipeline/VideoEncoder.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoEncoder.cs' 'int surface = !forConversion && SpectreReplay.Settings.RenderBga ? 0 : SpectreReplay.Settings.RenderCaptureMode;' 'int surface = SpectreReplay.Settings.RenderBga ? 0 : SpectreReplay.Settings.RenderCaptureMode;'
    }
    'MUT-FBG10' {
        # OF29: disabling BGA fails to restore stored WholeScreen semantics.
        Backup 'Features/VideoRender/Pipeline/RenderEncodingSettings.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderEncodingSettings.cs' 'Surface = Bga ? 0 : Settings.RenderCaptureMode;' 'Surface = 0;'
    }
    'MUT-FBG11' {
        # OF30: cursor UI displays the stored rather than effective BGA value.
        Backup 'Pages/RenderPage.cs'
        ReplaceExact 'Pages/RenderPage.cs' 'OnGui.Row("render.cursor", !RenderBga && RenderCursorOn,' 'OnGui.Row("render.cursor", RenderCursorOn,'
    }
    'MUT-FBG12' {
        # OF30: screen-only warning ignores the BGA effective surface.
        Backup 'Pages/RenderPage.cs'
        ReplaceExact 'Pages/RenderPage.cs' 'if (!RenderBga && RenderCaptureMode == 1 && Render10Bit)' 'if (RenderCaptureMode == 1 && Render10Bit)'
    }
    'MUT-FBG13' {
        # OF31: preflight ignores the caller master override.
        Backup 'Features/VideoRender/Pipeline/VideoEncoder.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoEncoder.cs' 'bool master = !forConversion && (masterOverride ?? SpectreReplay.Settings.RenderOutputProfile == 1);' 'bool master = !forConversion && (SpectreReplay.Settings.RenderOutputProfile == 1);'
    }
    'MUT-FPR01' {
        # RP15: preview strictly validates the invalid current settings again.
        Backup 'Pages/RenderPresetsPage.cs'
        ReplaceExact 'Pages/RenderPresetsPage.cs' 'JObject current = RenderPresets.Capture(validate: false);' 'JObject current = RenderPresets.Capture();'
    }
    'MUT-FPR02' {
        # RP13: default capture silently skips validation (Save remains independently strict).
        Backup 'Features/VideoRender/Pipeline/RenderPresets.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderPresets.cs' 'Capture(bool validate = true)' 'Capture(bool validate = false)'
    }
    'MUT-FPR03' {
        # RP13: overlong overlay names become persistable.
        Backup 'Features/VideoRender/Pipeline/RenderPresets.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderPresets.cs' '((string)x).Length <= 256' '((string)x).Length <= 512'
    }
    'MUT-FPR04' {
        # RP14: the valid inclusive overlay boundary becomes exclusive.
        Backup 'Features/VideoRender/Pipeline/RenderPresets.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderPresets.cs' '((string)x).Length <= 256' '((string)x).Length < 256'
    }
    'MUT-FPR05' {
        # RP12: Differences validates current settings instead of just the saved patch.
        Backup 'Features/VideoRender/Pipeline/RenderPresets.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/RenderPresets.cs' 'internal static string[] Differences(JObject values)' '        Validate(values);' '        Validate(values); Capture();'
    }
    'MUT-FPR06' {
        # RP17: clicking Apply commits without repairing the current invalid values.
        Backup 'Pages/RenderPresetsPage.cs'
        ReplaceExact 'Pages/RenderPresetsPage.cs' '                        RenderPresets.Apply(_renderPresetPreview);' ''
    }
    'MUT-FPR07' {
        # RP13: durable Save accepts an invalid patch.
        Backup 'Features/VideoRender/Pipeline/RenderPresets.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/RenderPresets.cs' 'internal void Save(string name, JObject values, bool overwrite)' '        Validate(values);' ''
    }
    'MUT-FPR08' {
        # RP13: Apply writes fields before rejecting an invalid patch.
        Backup 'Features/VideoRender/Pipeline/RenderPresets.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderPresets.cs' '        Validate(copy);' ''
    }
    'MUT-FRO01' {
        # RO13: Load coerces missing/string/bool offsets into numeric defaults.
        Backup 'Features/VideoRender/Pipeline/RenderRecovery.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/RenderRecovery.cs' 'internal static RenderRecoveryRecord Load(string marker)' '            || (json["AudioOffset"]?.Type != JTokenType.Float && json["AudioOffset"]?.Type != JTokenType.Integer)' ''
    }
    'MUT-FRO02' {
        # RO13: cleanup expires malformed unfinished recovery records.
        Backup 'Features/VideoRender/Pipeline/RenderRecovery.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/RenderRecovery.cs' 'internal static bool RetainWorkspace(string directory)' '                || (json["AudioOffset"]?.Type != JTokenType.Float && json["AudioOffset"]?.Type != JTokenType.Integer)' ''
    }
    'MUT-FRO03' {
        # RO12: reload succeeds but mux silently loses signed offsets.
        Backup 'Features/VideoRender/Pipeline/RenderRecovery.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderRecovery.cs' 'RenderMuxPolicy.Arguments(record.Video, record.Audio, staging, record.AudioOffset,' 'RenderMuxPolicy.Arguments(record.Video, record.Audio, staging, 0,'
    }
    'MUT-FRO04' {
        # RO12: V2 recovered master/gain are dropped at the actual mux boundary.
        Backup 'Features/VideoRender/Pipeline/RenderRecovery.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderRecovery.cs' '            record.Master, record.GainDb, false, record.Keyboard);' '            false, 0, false, record.Keyboard);'
    }
    'MUT-FRO05' {
        # RO08：退回宏块上限估算，1080p30 十分钟的空间门槛必须超出合理预算。
        Backup 'Features/VideoRender/Pipeline/RenderDiskBudget.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderDiskBudget.cs' '        double mbps = 220 * (width * (double)height / (1920 * 1080)) * (fps / 30.0) * 1.5;' '        double blocks = Math.Ceiling(width / 16.0) * Math.Ceiling(height / 16.0);'
        ReplaceAfter 'Features/VideoRender/Pipeline/RenderDiskBudget.cs' 'internal static long MasterVideoBytes(' '        return checked((long)Math.Ceiling(seconds * mbps * 125000));' '        return checked((long)Math.Ceiling(seconds * fps * (blocks * 1024 + 65536) * 1.1));'
    }
    'MUT-ROU1' {
        # RO14: publish must not overwrite a destination created while rendering.
        Backup 'Features/VideoRender/Pipeline/RenderOutputCommit.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderOutputCommit.cs' '                File.Move(stagingPath, candidate);' '                File.Copy(stagingPath, candidate, true); File.Delete(stagingPath);'
    }
    'MUT-ROU2' {
        Backup 'Features/VideoRender/Pipeline/VideoEncoder.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoEncoder.cs' '                if (File.Exists(stagingPath))
                    File.Delete(stagingPath);' '                if (File.Exists(finalVideoPath))
                    File.Delete(finalVideoPath);'
    }
    'MUT-ROU3' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        consumeReplay = true;' "        if (cancelRequested) { NotifyCanceled(); yield break; }`n        consumeReplay = true;"
    }
    'MUT-ROU4' {
        Backup 'Features/VideoRender/Pipeline/RenderRecovery.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderRecovery.cs' 'RenderOutputCommit.CleanupAbandonedStaging(directory);' 'System.GC.KeepAlive(directory);'
    }
    'MUT-ROU5' {
        Backup 'Features/VideoRender/Pipeline/RenderOutputCommit.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderOutputCommit.cs' 'FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);' 'FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose);'
    }
    'MUT-ROU6' {
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' '                Features.VideoRender.RenderRecovery.Refresh(Path.Combine(loader.Path, "RenderTemp"));' ''
    }
    'MUT-ROU7' {
        Backup 'Features/VideoRender/Pipeline/RenderOutputCommit.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderOutputCommit.cs' '                throw new InvalidDataException("Mux staging path does not match its output directory");' '                System.GC.KeepAlive(staging);'
    }
    'MUT-ROU8' {
        Backup 'Features/VideoRender/Pipeline/RenderOutputCommit.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/RenderOutputCommit.cs' 'internal static void CleanupAbandonedStaging(string workspace)' '            CleanupStagingRecord(recordPath);' '            try { CleanupStagingRecord(recordPath); } catch { File.Delete(recordPath); throw; }'
    }
    'MUT-ROU9' {
        Backup 'Features/VideoRender/Pipeline/RenderOutputCommit.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/RenderOutputCommit.cs' 'public void Dispose()' '                File.Delete(recordPath);' '                System.GC.KeepAlive(recordPath);'
    }
    'MUT-ROU10' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            && (tempDir == null || !File.Exists(Path.Combine(tempDir, "mux-staging.json"))))' '            )'
    }
    'MUT-ROU11' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                            throw new IOException("Mux staging cleanup is still pending: " + path);' '                            System.GC.KeepAlive(path);'
    }
    'MUT-ROU12' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                    if (File.Exists(Path.Combine(stale, RenderOutputCommit.StagingRecordName))) continue;' ''
    }
    'MUT-ROU13' {
        Backup 'Features/VideoRender/Pipeline/RenderRecovery.cs'
        ReplaceAfter 'Features/VideoRender/Pipeline/RenderRecovery.cs' 'internal static void Refresh(string root)' '        Result = "";' '        System.GC.KeepAlive(root);'
    }
    'MUT-LDR1-UMM' {
        Backup 'repo:SpectreReplay.Loader.UMM/UmmEntry.cs'
        ReplaceExact 'repo:SpectreReplay.Loader.UMM/UmmEntry.cs' 'callbacks.Toggle(enabled)' 'true'
    }
    'MUT-LDR2-MELON' {
        Backup 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs'
        ReplaceExact 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs' 'initialized = Main.Initialize(host);' 'initialized = false;'
    }
    'MUT-LDR3-INFO' {
        Backup 'info.json'
        ReplaceExact 'info.json' '"AssemblyName": "SpectreReplay.Loader.UMM.dll"' '"AssemblyName": "SpectreReplay.dll"'
    }
    'MUT-LDR4-CORE' {
        Backup 'SpectreReplay.csproj'
        ReplaceAfter 'SpectreReplay.csproj' '<Reference Include="0Harmony">' '    </Reference>' '    </Reference><Reference Include="UnityModManager"><HintPath>$(AdofaiLibsRoot)\UnityModManager.dll</HintPath><Private>false</Private></Reference>'
    }
    'MUT-LDR5-SETTINGS' {
        Backup 'repo:SpectreReplay.Loader.UMM/UmmEntry.cs'
        ReplaceExact 'repo:SpectreReplay.Loader.UMM/UmmEntry.cs' 'public bool HasNativeSettingsWindow => true;' 'public bool HasNativeSettingsWindow => false;'
    }
    'MUT-LDR6-DISCOVERY' {
        # The default MelonLoader scan skips subfolders without a manifest, so entry DLLs must remain at Mods root.
        Backup 'repo:.github/workflows/build.yml'
        ReplaceExact 'repo:.github/workflows/build.yml' 'Copy-Item $melon stage/MelonLoader/' 'Copy-Item $melon stage/MelonLoader/SpectreReplay-melon/'
    }
    'MUT-LDR7-UNITY' {
        # MelonEntry uses UnityEngine.Time directly, so its adapter project needs the Unity CoreModule reference.
        Backup 'repo:SpectreReplay.Loader.Melon/SpectreReplay.Loader.Melon.csproj'
        ReplaceExact 'repo:SpectreReplay.Loader.Melon/SpectreReplay.Loader.Melon.csproj' 'Reference Include="UnityEngine.CoreModule"' 'Reference Include="UnityEngine.UnavailableModule"'
    }
    'MUT-LDR8-FRAMEWORK' {
        # The core must compile against the game's netstandard2.1 contract, not the host framework facade.
        Backup 'SpectreReplay.csproj'
        ReplaceExact 'SpectreReplay.csproj' 'Reference Include="netstandard"' 'Reference Include="netstandard.Broken"'
    }
    'MUT-LDR9-RELEASE-PATHS' {
        # The download artifact strips the repository-root prefix before this release job packages its files.
        Backup 'repo:.github/workflows/build.yml'
        ReplaceExact 'repo:.github/workflows/build.yml' "build/SpectreReplay/bin/Release/SpectreReplay.dll" "build/SpectreReplay/SpectreReplay/bin/Release/SpectreReplay.dll"
    }
    'MUT-LDR10-MIGRATION' {
        # Leaving the migration helper disconnected hides all the legacy data at startup.
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'legacy.MigrateLegacyDataDirectory();' ''
    }
    'MUT-LDR11-MELON-UNREGISTER' {
        # MelonLoader cannot cancel unregister, so the adapter must use the forced safety handoff.
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'return Teardown(force: true);' 'return Teardown();'
    }
    'MUT-LDR12-SAVE-GUARD-FAILURE' {
        # Failed emergency-hook installation must leave the core's existing save guard patches active.
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'if (!retainedSavePatches)' ''
    }
    'MUT-LDR13-FORCED-HANDOFF' {
        # A failed handoff still needs the emergency owner before ordinary patches can be removed.
        Backup 'Main.cs'
        ReplaceAfter 'Main.cs' 'if (!force)' 'Features.EffectRemover.EffectRemover.PrepareForForcedUnload();' ''
    }
    'MUT-LDR14-UNCONFIRMED-GUARD' {
        # A retained history hook alone cannot confirm that the file-write guard is still installed.
        Backup 'Main.cs'
        ReplaceAfter 'Main.cs' 'private static bool RetainEffectRemoverSaveProtection()' '&& SpectrePatchHub.IsApplied(typeof(Features.EffectRemover.Patch_EffectDataSafety));' ';'
    }
    'MUT-LDR15-ROLLBACK' {
        # Closing the render gate alone still leaks services when ordinary disable is refused.
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'if (!Teardown(force: true))' 'Features.VideoRender.VideoRender.Installed = false; if (!Teardown())'
    }
    'MUT-LDR16-RETRY' {
        # Reinitializing while retained save hooks still protect the edited level removes that protection.
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'if (CleanupPending && !RetryPendingCleanup()) return false;' 'if (CleanupPending && !retainedSavePatches && !RetryPendingCleanup()) return false;'
    }
    'MUT-LDR17-UNLOAD-RETRY' {
        # Unregister used to skip a failed enable, even with unconfirmed protection.
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'if (!IsEnabled && !CleanupPending) return true;' 'if (!IsEnabled) return true;'
    }
    'MUT-LDR18-CONFIG' {
        # Moving the files alone leaves the configured replay path pointing at the old directory.
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' 'new[] { "savepath", "render_output_dir" }' 'new[] { "render_output_dir" }'
    }
    'MUT-LDR19-MOVE' {
        # Copy instead of move leaves a stale recording in the legacy directory.
        Backup 'repo:SpectreReplay.Loader.Melon/LegacyDataMigration.cs'
        ReplaceExact 'repo:SpectreReplay.Loader.Melon/LegacyDataMigration.cs' 'File.Move(entry, destination);' 'File.Copy(entry, destination);'
    }
    'MUT-LDR20-WORKSPACE' {
        # The old per-file migration could combine unrelated tracks in one workspace.
        Backup 'repo:SpectreReplay.Loader.Melon/LegacyDataMigration.cs'
        ReplaceExact 'repo:SpectreReplay.Loader.Melon/LegacyDataMigration.cs' '!directory || workspaces ||' '!directory ||'
        ReplaceExact 'repo:SpectreReplay.Loader.Melon/LegacyDataMigration.cs' 'else if (workspaces) Directory.Move(entry, destination);' 'else if (workspaces && !Directory.Exists(destination)) Directory.Move(entry, destination);'
    }
    'MUT-LDR21-RECOVERY' {
        # The recovered file would be exported to the old path despite the moved tracks.
        Backup 'Features/VideoRender/Pipeline/RenderRecovery.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderRecovery.cs' 'record.Output = paths.Relocate(record.Output);' ''
    }
    'MUT-LDR22-AMBIGUOUS-TRACK' {
        # A leftover source track makes the namesake at the destination ambiguous.
        Backup 'Loader/LegacyDataPaths.cs'
        ReplaceExact 'Loader/LegacyDataPaths.cs' 'if (File.Exists(path)) throw new InvalidDataException("Ambiguous legacy render track: " + path);' ''
    }
    'MUT-LDR23-PREFERENCE' {
        # Melon keeps the category in memory during unregister, so duplicate creation throws.
        Backup 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs'
        ReplaceExact 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs' 'enabledPreference = existing ?? category.CreateEntry(' 'enabledPreference = category.CreateEntry('
    }
    'MUT-LDR24-SCENE' {
        # Re-registration in the same scene may receive no new scene-initialized callback.
        Backup 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs'
        ReplaceExact 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs' 'sceneInitialized = existing != null && UnityEngine.SceneManagement.SceneManager.GetActiveScene().isLoaded;' ''
    }
    'MUT-LDR25-PARTIAL-GUARD' {
        # Dropping failed declarations makes a partially installed guard look complete.
        Backup 'Patch/Shared/SpectrePatchHub.cs'
        ReplaceAfter 'Patch/Shared/SpectrePatchHub.cs' 'public static void UnpatchAllExcept(' 'if (spec.PatchMethod != null' 'if (spec.Applied && spec.PatchMethod != null'
    }
    'MUT-LDR26-LINKED-ROOT' {
        # Skipping a linked or partial legacy migration without retaining its root loses access to saved data.
        Backup 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs'
        ReplaceExact 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs' 'if (!moved && Directory.Exists(legacyRoot)) path = legacyRoot;' ''
    }
    'MUT-LDR27-UNPATCH-TRACKING' {
        # Forgetting a failed hook makes the next teardown or initialization unable to retry its removal.
        Backup 'Patch/Shared/SpectrePatchHub.cs'
        ReplaceAfter 'Patch/Shared/SpectrePatchHub.cs' 'public static void UnpatchAll()' 'if (failed)' 'if (failed) { _specs.Clear(); }'
        ReplaceAfter 'Patch/Shared/SpectrePatchHub.cs' 'public static void UnpatchAllExcept(' 'if (failed)' 'if (failed) { _specs.Clear(); }'
        ReplaceAfter 'Patch/Shared/SpectrePatchHub.cs' 'public static bool IsApplied(Type patchClass)' 'if (!s.Applied || s.UnapplyFailed)' 'if (!s.Applied)'
    }
    'MUT-LDR28-CLEANUP-STATUS' {
        # Reporting a partial teardown as successful lets the loader turn off with live patches.
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' 'return saveProtectionReady && cleanupComplete;' 'return saveProtectionReady;'
    }
    'MUT-LDR29-MELON-CLEANUP-RETRY' {
        # A disabled preference must not strand hooks left by an incomplete MelonLoader shutdown.
        Backup 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs'
        ReplaceAfter 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs' 'public override void OnUpdate()' 'if (Main.CleanupPending && UnityEngine.Time.realtimeSinceStartup >= nextEnableRetry)' ''
    }
    'MUT-LDR30-MANUAL-REPLACE' {
        # Replacing a manual hook after failed unpatch must preserve its old owner for retry.
        Backup 'Patch/Shared/SpectrePatchHub.cs'
        ReplaceAfter 'Patch/Shared/SpectrePatchHub.cs' 'if (old.Applied) Unapply(old);' 'if (old.Applied)' 'if (old.Applied && !old.UnapplyFailed)'
    }
    'MUT-LDR31-LINKED-ENTRY' {
        # A skipped nested reparse point must fail migration so the legacy root stays active.
        Backup 'repo:SpectreReplay.Loader.Melon/LegacyDataMigration.cs'
        ReplaceAfter 'repo:SpectreReplay.Loader.Melon/LegacyDataMigration.cs' 'if ((attributes & FileAttributes.ReparsePoint) != 0)' 'complete = false;' 'complete = true;'
    }
    'MUT-RPS1' {
        # F32: new replay writes must refuse an occupied destination instead of replacing it.
        Backup 'State/AtomicFile.cs'
        ReplaceExact 'State/AtomicFile.cs' '                    File.Move(temporary, fullPath);' '                    File.Copy(temporary, fullPath, true); File.Delete(temporary);'
    }
    'MUT-FPS01' {
        # FPS01: the real delta-source match must occur exactly once.
        Backup 'Features/VideoRender/Patches/VideoRenderPatches.cs'
        ReplaceExact 'Features/VideoRender/Patches/VideoRenderPatches.cs' '        if (matches != 1)' '        if (matches != 2)'
    }
    'MUT-FPS02' {
        # FPS02: returning the pinned getter for previous position freezes delta-driven effects.
        Backup 'Features/VideoRender/Patches/VideoRenderPatches.cs'
        ReplaceExact 'Features/VideoRender/Patches/VideoRenderPatches.cs' '        => VideoRender.TryReadPinnedPosition(out _) ? RawPosition(conductor) : conductor.songposition_minusi;' '        => conductor.songposition_minusi;'
    }
    'MUT-FPS03' {
        # FPS05: sampling the next simulated position puts the cursor ahead of rendered pixels.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '                ? renderedPosition : (double?)null;' '                ? renderedPosition + 1.0 / fps : (double?)null;'
    }
    'MUT-FPS04' {
        # FPS04: reading the live pin in Grab ignores the rendered-frame snapshot.
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' 'CursorTrackSampler.Sample(CursorTrack, frameSongPosition.Value,' 'CursorTrackSampler.Sample(CursorTrack, VideoRender.PinnedSongPosition,'
    }
    'MUT-AP01' {
        Backup 'Features/VideoRender/Pipeline/RenderPipelineBudget.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderPipelineBudget.cs' 'QueueCapacity = (int)Math.Max(2, Math.Min(preferredQueue, (slots - 4 - 2 * MaxInFlight) / 2));' 'QueueCapacity = 64;'
    }
    'MUT-AP02' {
        Backup 'Features/VideoRender/Pipeline/RenderPipelineBudget.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderPipelineBudget.cs' 'if (bytesPerPixel != 4 && bytesPerPixel != 8 || hdr10 && bytesPerPixel != 8)' 'if (false)'
    }
    'MUT-AP03' {
        Backup 'Features/VideoRender/Pipeline/RenderPipelineBudget.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderPipelineBudget.cs' 'LimitBytes = Math.Max(TargetBytes,' 'LimitBytes = Math.Min(TargetBytes,'
    }
    'MUT-AP04' {
        Backup 'Features/VideoRender/Pipeline/RenderStageTiming.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderStageTiming.cs' '            samples++;' ''
    }
    'MUT-AP05' {
        Backup 'Features/VideoRender/Pipeline/RenderStageTiming.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderStageTiming.cs' 'if (waiting && encoderQueue == forEncoder) return;' ''
    }
    'MUT-AP06' {
        Backup 'Features/VideoRender/Pipeline/VideoFrameSource.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoFrameSource.cs' 'CopyTiming.Record(copyStarted, System.Diagnostics.Stopwatch.GetTimestamp());' ''
    }
    'MUT-AP07' {
        Backup 'Features/VideoRender/Pipeline/FrameBufferOwnership.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/FrameBufferOwnership.cs' 'spareLimit = Math.Max(1, limit);' 'spareLimit = Math.Max(spareLimit, limit);'
    }
    'MUT-AP08' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'frames.SetSparePoolLimit(frames.Budget.SpareCapacity);' 'frames.SetSparePoolLimit(encoder.QueueCapacity + frames.MaxInFlight);'
    }
    'MUT-AP09' {
        # 取消时仍在写入的操作不在累计中，必须标记为部分快照而非完整最终统计。
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'scope=teardown_snapshot; incomplete_operations=excluded' 'scope=final'
    }
    'MUT-AP10' {
        # Execute Begin with a real queue whose actual capacity disagrees with the shared plan.
        Backup 'Features/VideoRender/Pipeline/VideoEncoder.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoEncoder.cs' 'QueueCapacity = Budget.QueueCapacity;' 'QueueCapacity = Math.Max(1, Budget.QueueCapacity - 1);'
    }
    'MUT-AP11' {
        # The real resize path must dispose the old encoder before constructing its replacement.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'encoder, current => current.Dispose(), current => current.HasActiveWorker))' 'encoder, current => { }, current => current.HasActiveWorker))'
    }
    'MUT-AP12' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '+ "; readback={" + frames?.ReadbackTiming + "}; copy={" + frames?.CopyTiming + "}"' '+ "; readback={}; copy={}"'
    }
    'MUT-AP13' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        frames.Budget.EnsureCompatible(encoder.Budget);' ''
    }
    'MUT-AP14' {
        # Restore independently sampled timing counters while writers are committing updates.
        Backup 'Features/VideoRender/Pipeline/RenderStageTiming.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderStageTiming.cs' "        lock (gate)`n            return new Statistics(samples, totalTicks, maxTicks);" '        return new Statistics(samples, totalTicks, maxTicks);'
    }
    'MUT-AP15' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'if (!EncoderPreStartOwnership<VideoEncoder>.CanReplaceAfterDispose(' 'if (false && !EncoderPreStartOwnership<VideoEncoder>.CanReplaceAfterDispose('
    }
    'MUT-AP16' {
        # Removing the assignment is equivalent: the frame source already starts with
        # the same planned pool limit. Inject an actually wrong capacity instead.
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '        frames.SetSparePoolLimit(frames.Budget.SpareCapacity);' '        frames.SetSparePoolLimit(1);'
    }
    'MUT-AP17' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' '            + "; readback_fifo_pending=" + (frames?.InFlight ?? 0)' ''
    }
    'MUT-CF16' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (!operation.WavHashValidation.GetAwaiter().GetResult())' 'if (false)'
    }
    'MUT-CF17' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (!operation.ExistingCloudWavHashValidation.GetAwaiter().GetResult())' 'if (false)'
    }
    'MUT-CF18' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (currentEntry.Size != operation.Size || currentEntry.Timestamp != operation.Timestamp)' 'if (false)'
    }
    'MUT-CF19' {
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' 'if (!string.IsNullOrEmpty(data.KeybdSoundHash)' 'if (true || !string.IsNullOrEmpty(data.KeybdSoundHash)'
    }
    'MUT-CF20' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (operation.CloudChanged) result.Uploaded++;' 'if (operation.BodyUploaded) result.Uploaded++;'
    }
    'MUT-CF21' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' "catch (Exception ex)`n                {`n                    result.Failed++;`n                    result.LastError = ex.GetType().Name;" "catch (Exception ex)`n                {`n                    result.LastError = ex.GetType().Name;"
    }
    'MUT-CF22' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '// Sidecar names may be shared by other replays. Keep cloud audio files' 'if (SteamCloud.Exists(RemoteNameOf("original.wav"))) SteamCloud.Delete(RemoteNameOf("original.wav"), out _);'
    }
    'MUT-CF23' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '                ReleaseSnapshot(Snapshot, LocalSnapshot);' '                // leaked replay snapshot source'
    }
    'MUT-CF24' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (!operation.LocalWavHashValidation.GetAwaiter().GetResult())' 'if (false)'
    }
    'MUT-CF25' {
        Backup 'Ui/LocData.cs'
        ReplaceExact 'Ui/LocData.cs' '键盘音文件会保留' '连配套键盘音'
    }
    'MUT-CF26' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'SteamCloud.Upload(wavRemote, wavBytes, out error)' 'SteamCloud.Upload(wavRemote, File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(localPath), wavName)), out error)'
    }
    'MUT-CF27' {
        Backup 'repo:SpectreReplay/Pages/PlaybackPage.cs'
        ReplaceAfter 'repo:SpectreReplay/Pages/PlaybackPage.cs' 'private static System.Collections.IEnumerator UploadReplayRoutine(' 'if (string.Equals(error, "still_running", StringComparison.Ordinal))' 'if (!operation.Validation.IsCompleted)'
    }
    'MUT-CF28' {
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' '!string.IsNullOrEmpty(source.KeybdSoundHash)' 'true'
    }
    'MUT-CF29' {
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' '!string.IsNullOrEmpty(data.KeybdSoundHash)' 'true'
    }
    'MUT-TIMING1' {
        # 守住 IMGUI 命中分析只在回放/关卡上下文变化时重算；无条件命中会复活每趟布局的全量分析。
        Backup 'repo:SpectreReplay/Pages/PlaybackPage.cs'
        ReplaceExact 'repo:SpectreReplay/Pages/PlaybackPage.cs' 'if (!cacheHit)' 'if (true)'
    }
    'MUT-TIMING2' {
        # 页面卸载/录制期间必须释放缓存的旧 ReplayData 和大样本报告，避免静态字段长期持有。
        Backup 'repo:SpectreReplay/Pages/PlaybackPage.cs'
        ReplaceExact 'repo:SpectreReplay/Pages/PlaybackPage.cs' '            timingAnalysisData = null;' '            timingAnalysisData = data;'
    }
    'MUT-TIMING3' {
        # 卸载回放会绕过摘要绘制路径，必须在卸载调用点主动释放缓存引用。
        Backup 'repo:SpectreReplay/State/SpectreState.cs'
        ReplaceExact 'repo:SpectreReplay/State/SpectreState.cs' '            PlayActions.StopRecording();
            SpectreReplay.Pages.Pages.InvalidateTimingAnalysisCache();
            Features.Replay.ReplayManager.UnLoadReplay(out data);' '            PlayActions.StopRecording();
            Features.Replay.ReplayManager.UnLoadReplay(out data);'
    }
    'MUT-AUDIOTRACK1' {
        # 构造失败时调用方拿不到 VideoAudioTrack；清理代码必须释放已打开的混音文件句柄。
        Backup 'Features/VideoRender/Pipeline/VideoAudioTrack.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoAudioTrack.cs' '            FileStream opened = file;
            file = null;
            try { opened?.Dispose(); } catch { }
' ''
    }
    'MUT-AR36' {
        # AR36：相等位置跨过完整环缓冲时也必须排空一圈。
        Backup 'State/AudioRecorder.cs'
        ReplaceExact 'State/AudioRecorder.cs' '        if (fullCycle)' '        if (false)'
    }
    'MUT-AR37' {
        # AR37：Microphone.GetPosition 必须在 Unity 主线程采样并通过位置队列交给 worker。
        Backup 'State/AudioRecorder.cs'
        ReplaceExact 'State/AudioRecorder.cs' '        int lastPosition = -1;' '        int lastPosition = Microphone.GetPosition(microphoneDevice);'
    }
    'MUT-AR38' {
        # AR38：StopAllMicrophones 不得在采集 worker 排空位置队列前结束归属设备。
        Backup 'State/AudioRecorder.cs'
        ReplaceExact 'State/AudioRecorder.cs' '            if (deferRecorderDevice && string.Equals(device, recorder.microphoneDevice, StringComparison.Ordinal))
                continue;' ''
    }
    'MUT-CLOUD1' {
        # 云恢复等待 Steam 超时后必须释放 scheduled 状态，否则本会话无法再安排恢复。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '            if (!SteamCloud.Ready)
            {
                Debug.Log("[SpectreReplay] Steam 云 60 秒内未就绪（原因：" + SteamCloud.Reason
                    + "），本次跳过云回填");
                Debug.LogWarning("[SpectreReplay] 云端配置恢复超时，自动上传继续关闭，需手动上传确认本地配置");
                if (generation == _restoreGeneration) _configRestoreScheduled = false;
                yield break;
            }
            yield return DoRestoreOnceAsync(generation);' '            if (!SteamCloud.Ready)
            {
                Debug.Log("[SpectreReplay] Steam 云 60 秒内未就绪（原因：" + SteamCloud.Reason
                    + "），本次跳过云回填");
                Debug.LogWarning("[SpectreReplay] 云端配置恢复超时，自动上传继续关闭，需手动上传确认本地配置");
                yield break;
            }
            yield return DoRestoreOnceAsync(generation);'
    }
    'MUT-CLOUD2' {
        # 配置冲突时错误地把配置与回放回填耦合，恢复本地回放也被跳过。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '            int restoreFailures = 0;
            yield return RestoreMissingRoutine(r =>' '            if (!_configRestoreSettled)
            {
                if (generation == _restoreGeneration) _configRestoreScheduled = false;
                yield break;
            }
            int restoreFailures = 0;
            yield return RestoreMissingRoutine(r =>'
    }
    'MUT-CLOUD3' {
        # 云配置仍未落定时，回放文件恢复结束后必须释放调度标记以允许配置恢复重试。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'restoreFailures > 0 || !_configRestoreSettled' 'restoreFailures > 0'
    }
    'MUT-CLOUD4' {
        # 云配置关闭自动恢复时必须释放启动调度标记，否则本会话无法重新安排回放恢复。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '            if (!StartupRestoreAllowed(generation))
            {
                if (generation == _restoreGeneration) _configRestoreScheduled = false;
                yield break;
            }
            int restoreFailures = 0;' '            if (!StartupRestoreAllowed(generation))
            {
                yield break;
            }
            int restoreFailures = 0;'
    }
    'MUT-WAVRATE1' {
        # WAV 头采样率必须来自 Microphone.Start 实际返回的 AudioClip，不能沿用请求/预热旧值。
        Backup 'State/AudioRecorder.cs'
        ReplaceExact 'State/AudioRecorder.cs' 'recordingFrequency = recordingClip.frequency;' 'recordingFrequency = frequency;'
    }
    'MUT-ATOMIC1' {
        # 固定 .tmp 与 rolling backup 的写事务必须串行，公开 SaveSettings 可被并发调用。
        Backup 'State/AtomicFile.cs'
        ReplaceAfter 'State/AtomicFile.cs' 'private static void Write(string path, Action<string> write)' 'lock (WriteLock)' 'if (true)'
    }
    'MUT-CURSOR1' {
        # 检查坐标却遗漏无穷时间，负无穷可能混入轨迹。
        Backup 'Features/Replay/Codec/ReplayDecoder.cs'
        ReplaceAfter 'Features/Replay/Codec/ReplayDecoder.cs' 'private static List<CursorSample> ReadCursorTrackIfPresent' ' || double.IsInfinity(songPosition)' ''
    }
    'MUT-CURSOR-LEGACY' {
        # 复现 0.3.11 拒绝旧文件中时间回退的光标点。
        Backup 'Features/Replay/Codec/ReplayDecoder.cs'
        ReplaceExact 'Features/Replay/Codec/ReplayDecoder.cs' '|| float.IsNaN(x) || float.IsInfinity(x)' '|| (i > 0 && songPosition < track[i - 1].SongPosition) || float.IsNaN(x) || float.IsInfinity(x)'
    }
    'MUT-KEY-TIME' {
        Backup 'Features/Replay/Codec/ReplayDecoder.cs'
        ReplaceAfter 'Features/Replay/Codec/ReplayDecoder.cs' 'private static List<KeyEvent> ReadKeyEvents' 'double.IsInfinity(songPosition)' 'double.IsPositiveInfinity(songPosition)'
    }
    'MUT-RIBRIDGE1' {
        # ReplayInput 调用使用 Invoke(null)，实例方法不能作为静态契约目标接受。
        Backup 'Features/Replay/Runtime/ReplayInputBridge.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayInputBridge.cs' '&& release != null && release.IsStatic)' '&& release != null)'
    }
    'MUT-ASYNCFIELD1' {
        # Inject 后续会写 TimeSubsecNano，字段缺失时必须在反射赋值前回退。
        Backup 'Features/Replay/Runtime/AsyncInputInjector.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncInputInjector.cs' 'if (_fTimeSec == null || _fTimeSubsecNano == null || _fType == null
            || _fLabel == null || _fKey == null) return Fail();' 'if (_fTimeSec == null || _fType == null || _fLabel == null || _fKey == null) return Fail();'
    }
    'MUT-INJECTTAKEOVER1' {
        # 同帧注入失败后要清空 NativeTakeover 缓存，后续查询才会使用托管回退。
        Backup 'Features/Replay/Runtime/AsyncInputInjector.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncInputInjector.cs' 'ManagedInput.InvalidateNativeTakeover();' ''
    }
    'MUT-ASYNCFALLBACK1' {
        # 注入失败后的托管回退必须保持到本次回放结束，不能经过两个帧号自动重新接管原生路径。
        Backup 'Features/Replay/Runtime/AsyncInputInjector.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncInputInjector.cs' 'if (_managedFallbackRequired) return false;' 'if (false) return false;'
    }
    'MUT-ASYNCQUEUE1' {
        # AsyncInputManager.ClearKeys 会清掉同一队列中的真实玩家输入，失败回退不得清空共享队列。
        Backup 'Features/Replay/Runtime/AsyncInputInjector.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncInputInjector.cs' '        // keyQueue is shared by replay injections and real SkyHook keyboard input.' '        try { AsyncInputManager.ClearKeys(); }'
    }
    'MUT-ASYNCRELEASE1' {
        # 释放失败后的回退必须移除回放实际持有的原生 keyMask，否则下一局会继承卡住的按键。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '            AsyncInputManager.keyMask.Remove(key);' ''
    }
    'MUT-ASYNCREALINPUT1' {
        # 与回放同VK实体键仍按住时必须保留共享 keyMask，不能把玩家按键误清掉。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' 'if (AsyncInputInjector.TryIsPhysicalKeyDown(vk, out bool physicalHeld) && !physicalHeld)' 'if (true)'
    }
    'MUT-ASYNCRELEASE2' {
        # seek/停止重置输入元数据时不能提前丢掉尚待 UpdateInput postfix 消费的释放清理标记。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '        Array.Clear(NativeHeldTick, 0, NativeHeldTick.Length);' '        Array.Clear(NativeHeldTick, 0, NativeHeldTick.Length);
        Array.Clear(FailedNativeReleases, 0, FailedNativeReleases.Length);'
    }
    'MUT-ASYNCEDGE1' {
        # 清理持键残留不得抹掉同 VK 的真实按下/抬起边沿掩码。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' '            AsyncInputManager.frameDependentKeyMask.Remove(key);' '            AsyncInputManager.frameDependentKeyMask.Remove(key);
            AsyncInputManager.keyUpMask.Remove(key);'
    }
    'MUT-ASYNCINFLIGHT1' {
        # 当前真实键盘快照必须覆盖监听器注册期间漏掉的按下事件。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' 'if ((PhysicalKeySnapshot[vk] & 0x80) != 0) continue;' 'if (false) continue;'
    }
    'MUT-CFGROLLBACK' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'AtomicFile.WriteAllBytes(localPath, File.ReadAllBytes(localPath + ".bak"));' ''
    }
    'MUT-CFGMANUALQUERY' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'error = string.IsNullOrEmpty(err) ? "empty_config" : err;' 'error = "not_found";'
    }
    'MUT-HELDVIEW' {
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' 'FailedNativeReleases[vk] : IsHeldVk(vk);' 'FailedNativeReleases[vk] : IsHeldVk(vk) || FailedNativeReleases[vk];'
    }
    'MUT-HELDRETRY' {
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' 'FailedNativeReleases[vk] |= pending[vk];' 'FailedNativeReleases[vk] = pending[vk];'
    }
    'MUT-CFGRESTART' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' '_configRestoreSettled = !File.Exists(marker);' '_configRestoreSettled = true;'
    }
    'MUT-CFGQUERY' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (!SteamCloud.Exists(RemoteConfigName, throwOnError: true))' 'if (!SteamCloud.Exists(RemoteConfigName))'
    }
    'MUT-LISTFAIL' {
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceAfter 'Features/Cloud/CloudReplay.cs' 'internal static IEnumerator RestoreMissingRoutine(' 'list = SteamCloud.List(SteamCloud.RemoteReplayDir + "/", throwOnError: true);' 'list = SteamCloud.List(SteamCloud.RemoteReplayDir + "/");'
    }
    'MUT-ASYNCINJECTEX1' {
        # UnityEvent 后续监听器抛异常时，游戏队列前置监听器可能已接受当前回放按键，必须单键登记清理。
        Backup 'Features/Replay/Runtime/AsyncInputInjector.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncInputInjector.cs' '            ManagedInput.MarkNativeKeyForCleanup(vk);' ''
    }
    'MUT-KEYSAMPLEFAIL1' {
        # GetKeyboardState 返回 0 表示采样失败，不能把旧快照当成当前实体键状态。
        Backup 'Features/Replay/Runtime/KeyboardSimulation.cs'
        ReplaceExact 'Features/Replay/Runtime/KeyboardSimulation.cs' 'if (GetKeyboardState(pbKeyState) != 0) return true;' 'GetKeyboardState(pbKeyState); return true;'
    }
    'MUT-UNITYEVENTLOCK1' {
        # 异步录制必须保留游戏 KeyUpdated 事件入口捕获，避免动态 UnityEvent listener 并发窗口。
        Backup 'repo:SpectreReplay/Features/Replay/Patches/Patch_MirrorEchoSuppressor.cs'
        ReplaceExact 'repo:SpectreReplay/Features/Replay/Patches/Patch_MirrorEchoSuppressor.cs' '        AsyncKeyRecorder.OnKeyUpdated(arg0);' ''
    }
    'MUT-ASYNCENABLED1' {
        # UnityEvent 入口采集后仍必须尊重异步录制的接纳开关。
        Backup 'Features/Replay/Runtime/AsyncKeyRecorder.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncKeyRecorder.cs' '            if (!_accepting) return;' '            if (false) return;'
    }
    'MUT-MAINTHREAD1' {
        # 安全性回归：未知线程在主线程身份捕获前不能因 pump==null 被误判为主线程。
        Backup 'State/MainThread.cs'
        ReplaceExact 'State/MainThread.cs' 'return pump != null && pump.ThreadRef == Thread.CurrentThread;' 'return pump == null || pump.ThreadRef == Thread.CurrentThread;'
    }
    'MUT-MAINTHREAD2' {
        # public API 可在泵安装前调用；Initialize 必须先从 loader 主线程捕获身份。
        Backup 'Main.cs'
        ReplaceExact 'Main.cs' '                MainThread.CaptureCurrentThread();' ''
    }
    'MUT-ISUP1' {
        # 回放 IsUp 必须保留原生 isReleaseCount 结果，不能以托管层的 false 覆盖。
        Backup 'Features/Replay/Patches/Patch_InputInjection.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_InputInjection.cs' 'if (state == ButtonState.IsUp) return;
        if (ManagedInput.NativeTakeover) return;
        __result = ManagedInput.Count(state);' 'if (ManagedInput.NativeTakeover) return;
        __result = ManagedInput.Count(state);'
    }
    'MUT-ISUP2' {
        # 时间轴捕获 IsUp 时也必须先清空游戏提供的物理按键列表，不能提前让位给原版。
        Backup 'Features/Replay/Patches/Patch_InputInjection.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_InputInjection.cs' '        if (!ManagedInput.Active || keys == null) return;
        if (TimelineController.InputCaptured)' '        if (!ManagedInput.Active || keys == null) return;
        if (state == ButtonState.IsUp) return;
        if (TimelineController.InputCaptured)'
    }
    'MUT-ISUP3' {
        # r147-r149 旧版列表签名在时间轴捕获时也要先清空 IsUp 的真实释放键列表。
        Backup 'Features/Replay/Patches/Patch_InputInjection.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_InputInjection.cs' '    internal static void GetStateKeys_PostfixOld(ref List<AnyKeyCode> __result, ButtonState state)
    {
        if (!ManagedInput.Active) return;
        if (TimelineController.InputCaptured)' '    internal static void GetStateKeys_PostfixOld(ref List<AnyKeyCode> __result, ButtonState state)
    {
        if (!ManagedInput.Active) return;
        if (state == ButtonState.IsUp) return;
        if (TimelineController.InputCaptured)'
    }
    'MUT-NOSOUND1' {
        # without_sound 会删除旁挂 WAV，写文件前必须同步清空 file name/hash 元数据。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' '            if (!withSound)
            {
                data.KeybdAudio = default;
                data.KeybdSoundFileName = null;
                data.KeybdSoundHash = null;
                data.KeybdSoundStartTick = null;
            }' '            if (!withSound) data.KeybdAudio = default;'
    }
    'MUT-LDR32' {
        # MelonBase.Registered 只表示已注册，不能作为真实启用状态展示给用户。
        Backup 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs'
        ReplaceExact 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs' 'enabled state unknown (registered=' 'Enabled (registered='
    }
    'MUT-LDR33-MELON-VERSION' {
        # 发版时只改 MelonInfo，MelonHost 退回硬编码旧版本号。
        Backup 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs'
        ReplaceExact 'repo:SpectreReplay.Loader.Melon/MelonEntry.cs' 'return version;' 'return new Version("0.3.10");'
    }
    'MUT-RANGE1' {
        # OF21 必须以当前帧歌曲时间和选区起点决定第一帧。延后 100 秒会吞掉选区内容。
        Backup 'repo:SpectreReplay/Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'repo:SpectreReplay/Features/VideoRender/Pipeline/VideoRenderJob.cs' 'frameSongPosition.Value + 1e-6 >= rangeStartSongPosition' 'frameSongPosition.Value + 1e-6 >= rangeStartSongPosition + 100.0'
    }
    'MUT-RANGE2' {
        # OF32 回放成片的音频起点必须裁掉采集预热前缀；退回零裁剪会让音频比视频多出该前缀。
        Backup 'repo:SpectreReplay/Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'repo:SpectreReplay/Features/VideoRender/Pipeline/VideoRenderJob.cs' 'long trimFrames = (long)Math.Floor(seconds * sampleRate + 1e-7);' 'long trimFrames = 0L;'
    }
    'MUT-RANGE3' {
        # OF33 选区裁剪时 staging WAV 与原始 WAV 同时存在，必须预留额外完整估算音频空间。
        Backup 'repo:SpectreReplay/Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'repo:SpectreReplay/Features/VideoRender/Pipeline/VideoRenderJob.cs' '=> rangeEnabled ? Math.Max(0L, estimatedAudioBytes) : 0L;' '=> 0L;'
    }
    'MUT-RFIX01-SNAPSHOT' {
        # RFIX01F 只在录制中检查开关会把停录后的音轨送进 F9 保存快照。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'if (!Settings.KeybdSoundRecordActive && owner.KeybdSoundStop != null)' 'if (is_recording && !Settings.KeybdSoundRecordActive && owner.KeybdSoundStop != null)'
    }
    'MUT-RFIX03-READER' {
        # RFIX03L 要求独占读取新原件，会把已有读者下的版本冲突误判为写入失败。
        Backup 'State/AtomicFile.cs'
        ReplaceExact 'State/AtomicFile.cs' 'if (!MatchesFile(path, original)) return false;' 'File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None).Dispose(); if (!MatchesFile(path, original)) return false;'
    }
    'MUT-RFIX03-BACKUP' {
        # RFIX03B 备份路径是目录时跳过轮换就会提前发布，导致原载入对象无法重试。
        Backup 'State/AtomicFile.cs'
        ReplaceExact 'State/AtomicFile.cs' 'else File.Move(displaced, backup);' 'else if (!Directory.Exists(backup)) File.Move(displaced, backup);'
    }
    'MUT-RFIX03-INTERRUPT' {
        # RFIX03X 用两次移动代替原子替换，在首个文件操作后退出会失去原路径。
        Backup 'State/AtomicFile.cs'
        ReplaceExact 'State/AtomicFile.cs' 'File.Replace(temporary, path, displaced);' 'if (File.Exists(backup)) { File.Replace(temporary, path, displaced); } else { File.Move(path, backup); File.Move(temporary, path); File.Move(backup, displaced); }'
    }
    'MUT-RFIX03-READONLY' {
        # RFIX03O 强行清除只读位后继续写回，破坏受保护的原件。
        Backup 'State/AtomicFile.cs'
        ReplaceExact 'State/AtomicFile.cs' 'if (new System.IO.FileInfo(path).IsReadOnly)' 'new System.IO.FileInfo(path).IsReadOnly = false; if (new System.IO.FileInfo(path).IsReadOnly)'
    }
    'MUT-RFIX03-HISTORY' {
        # RFIX03H 在识别版本冲突前尝试轮换历史，备份读者会阻止正常拒绝。
        Backup 'State/AtomicFile.cs'
        ReplaceExact 'State/AtomicFile.cs' 'if (!MatchesFile(path, original)) return false;' 'if (File.Exists(backup)) File.Open(backup, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(); if (!MatchesFile(path, original)) return false;'
    }
    'MUT-RFIX03-BUSY' {
        # RFIX03K 备份被占用时降级为无备份提交会使同一份回放无法安全重试。
        Backup 'State/AtomicFile.cs'
        ReplaceExact 'State/AtomicFile.cs' 'if (File.Exists(backup)) File.Replace(displaced, backup, null);' 'if (File.Exists(backup)) { try { File.Replace(displaced, backup, null); } catch (IOException) { File.Delete(displaced); } }'
    }
    'MUT-RFIX03-FINAL' {
        # RFIX03F 仅验证操作前的路径，遗漏替换时实际换出的文件。
        Backup 'State/AtomicFile.cs'
        ReplaceExact 'State/AtomicFile.cs' 'if (!MatchesFile(displaced, original)) return false;' ''
    }
    'MUT-RFIX03-RETAIN' {
        Backup 'State/AtomicFile.cs'
        ReplaceExact 'State/AtomicFile.cs' 'throw new ReplacementRetainedException(displaced, ex);' 'throw;'
    }
    'MUT-RFIX03-FOREIGN' {
        Backup 'State/AtomicFile.cs'
        ReplaceExact 'State/AtomicFile.cs' 'if (!MatchesFile(displaced, original) || !MatchesFile(path, replacement)) throw;' 'if (!MatchesFile(displaced, original)) throw;'
    }
    'MUT-RFIX05-RETRY' {
        # 清理前就解绑，遇到文件锁后无法复用该凭据。
        Backup 'Features/Replay/Data/ReplayData.cs'
        ReplaceExact 'Features/Replay/Data/ReplayData.cs' 'stopped.DiscardUnclaimedAudio();' 'KeybdSoundStop = null; stopped.DiscardUnclaimedAudio();'
    }
    'MUT-RFIX05-RESTORE' {
        Backup 'State/RecordingStop.cs'
        ReplaceExact 'State/RecordingStop.cs' 'throw new IOException("Could not restore WAV. Retained recording: " + held, ex);' 'throw;'
    }
    'MUT-RFIX05-ASYNC' {
        Backup 'State/RecordingStop.cs'
        ReplaceExact 'State/RecordingStop.cs' 'if (fileLength <= 1024 * 1024)' 'if (fileLength <= int.MaxValue)'
    }
    'MUT-RFIX05-SAVE-CLEANUP' {
        # RFIX05S：去掉失败清理后的解锁，回归必须重新变红。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' 'if ((!Success || CleanupFailed || AudioFailed) && data.KeybdSoundStop != null)' 'if (!Success && data.KeybdSoundStop != null)'
    }
    'MUT-RFIX04-CANCEL' {
        # RFIX04V：去掉碰撞后的阶段复位，回归必须重新变红。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' 'Interlocked.CompareExchange(ref phase, Preparing, Committing);' ''
    }
    'MUT-RFIX05-REPLACED' {
        # RFIX05R 只凭录音路径取消，误删同名换入的 WAV。
        Backup 'State/RecordingStop.cs'
        ReplaceExact 'State/RecordingStop.cs' 'if (sha.ComputeHash(stream).AsSpan().SequenceEqual(fileDigest)) File.Delete(held);' 'File.Delete(held);'
    }
    'MUT-RFIX04-LOCK' {
        # RFIX04L 发布主文件前没有读句柄，独占读者会让后续校验失败并重复保存。
        Backup 'State/AtomicFile.cs'
        ReplaceExact 'State/AtomicFile.cs' 'WriteNewCore(path, data, true, out published)' 'WriteNewCore(path, data, false, out published)'
    }
    'MUT-RFIX04-DURATION' {
        # RFIX04D 按固定 128 MB 截断，而不是依据单声道样本容量限制 WAV。
        Backup 'Features/Replay/Codec/BoundedFile.cs'
        ReplaceExact 'Features/Replay/Codec/BoundedFile.cs' 'MaxWaveBytes = 44 + 100_000_000 * 2;' 'MaxWaveBytes = 128_000_000;'
    }
    'MUT-RFIX04-PUBLISH' {
        # RFIX04P 放开 WAV 写权限且只相信首次校验，发布间隙的替换会连带丢失原件。
        $save = 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        Backup $save
        ReplaceExact $save 'using var audio = createdWav == null ? null : File.OpenRead(createdWav);' 'using var audio = createdWav == null ? null : File.Open(createdWav, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);'
        ReplaceAfter $save 'private static bool MatchesSidecar(' 'return AtomicFile.MatchesStream(input, expected);' 'return input.Length == expected.Length;'
    }
    'MUT-RFIX04-BACKUP' {
        # RFIX04B 备份放开写权限又跳过发布后的内容校验，可能报告错配的副本成功。
        $save = 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        Backup $save
        ReplaceExact $save 'using var audio = backupWav == null ? null : File.OpenRead(backupWav);' 'using var audio = backupWav == null ? null : File.Open(backupWav, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);'
        ReplaceExact $save 'if (backupWav != null && !MatchesSidecar(backupWav, wav))' 'if (backupWav != null && !File.Exists(backupWav))'
    }
    'MUT-RFIX04-MAIN' {
        # RFIX04M 只看主 WAV 是否存在会漏掉备份期间的同名改写。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' 'primaryWav != null && !MatchesSidecar(primaryWav, wav)' 'primaryWav != null && !File.Exists(primaryWav)'
    }
    'MUT-RFIX04-QUOTA' {
        # RFIX04Q 旁挂失败后重试仍要求完整 WAV，空间仅够主文件时整局丢失。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' 'if (IsCanceled || (sidecar == null && !data.KeybdAudio.HasData)) return;' 'if (IsCanceled || sidecar != null || !data.KeybdAudio.HasData) return;'
    }
    'MUT-RFIX04-EMBED' {
        # RFIX04E 只让独立 WAV 降级时，内嵌录音写满磁盘会丢失整局。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' 'if (IsCanceled || (sidecar == null && !data.KeybdAudio.HasData)) return;' 'if (IsCanceled || sidecar == null) return;'
    }
    'MUT-RFIX04-CLEANUP-IDLE' {
        # RFIX04E/RFIX04Q 模拟保存仍排队时关闭录音，清理必须保留未清理的文件。
        Backup 'repo:tools/UiPreview/ShippingReplayCheck.cs'
        ReplaceExact 'repo:tools/UiPreview/ShippingReplayCheck.cs' 'stop.DiscardUnclaimedAudio();' 'stop.SaveQueued = true; stop.DiscardUnclaimedAudio();'
    }
    'MUT-RFIX04-SOURCE' {
        # RFIX04S 仅按录音路径删除会误删同步软件刚换入的文件。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' 'AtomicFile.DiscardIfUnchanged(owned, wav);' 'File.Delete(owned);'
    }
    'MUT-RFIX04-SILENT' {
        # RFIX04N 无声保存只认路径，误删外部文件。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' 'if (!data.KeybdSoundStop.DiscardOwnedFile(owned)) CleanupFailed = true;' 'if (withSound) data.KeybdSoundStop.DiscardOwnedFile(owned); else File.Delete(owned);'
    }
    'MUT-RFIX04-PREEMBED' {
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' 'if (!data.KeybdSoundStop.DiscardOwnedFile(owned)) CleanupFailed = true;' 'if (!withSound) data.KeybdSoundStop.DiscardOwnedFile(owned);'
    }
    'MUT-RFIX04-OVERSIZE' {
        # 恢复先分配整个文件再做校验的无声清理逻辑。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' 'if (!data.KeybdSoundStop.DiscardOwnedFile(owned)) CleanupFailed = true;' 'if (VerifyWav(File.ReadAllBytes(owned), data.KeybdSoundStop.Hash)) data.KeybdSoundStop.DiscardOwnedFile(owned);'
    }
    'MUT-RFIX12-WEAK' {
        # RFIX12W 恢复逐样本固定噪声门，轻敲在加密回放保存后会消失。
        Backup 'Features/Replay/Codec/KeybdAudioCodec.cs'
        ReplaceExact 'Features/Replay/Codec/KeybdAudioCodec.cs' 'short[] pcm = ToPcm16(samples);' 'for (int i = 0; i < samples.Length; i++) if (Math.Abs(samples[i]) < 0.0013f) samples[i] = 0f; short[] pcm = ToPcm16(samples);'
    }
    'MUT-RFIX12-SILENT' {
        # RFIX12S 跳过全零块压缩，纯静音应检出异常增大的负载。
        Backup 'Features/Replay/Codec/KeybdAudioCodec.cs'
        ReplaceExact 'Features/Replay/Codec/KeybdAudioCodec.cs' 'if (IsAllZero(pcm, sampleIndex, count))' 'if (count == 0 && IsAllZero(pcm, sampleIndex, count))'
    }
    'MUT-RFIX12-LONG' {
        Backup 'Features/Replay/Codec/KeybdAudioCodec.cs'
        ReplaceExact 'Features/Replay/Codec/KeybdAudioCodec.cs' 'CompactBackground(pcm, ref payload, payloadBudget);' '{ }'
    }
    'MUT-RFIX13-DISPLAY' {
        # 退回旧开局逻辑，游标直接跳过预备段。
        Backup 'Features/Replay/Runtime/ReplayPlayer.cs'
        ReplaceAfter 'Features/Replay/Runtime/ReplayPlayer.cs' '_pendingCountdownEnd = KeyEventIndex;' 'KeyEventIndex = 0;' ''
    }
    'MUT-RFIX13-RELEASE' {
        Backup 'Features/Replay/Runtime/ReplayPlayer.cs'
        ReplaceAfter 'Features/Replay/Runtime/ReplayPlayer.cs' 'private static void PumpInput(double songPosition' ' || ManagedInput.Countdown.Owns(ev.KeyCode)' ''
    }
    'MUT-RFIX13-OVERLAP' {
        Backup 'Features/Replay/Runtime/ReplayPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayPlayer.cs' 'displayChanged = aggregateChanged && !ManagedInput.Countdown.IsHeld(aggregateVk);' 'displayChanged = aggregateChanged;'
    }
    'MUT-RFIX13-RESET' {
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' 'Countdown.Clear();' ''
    }
    'MUT-RFIX13-LATE' {
        Backup 'Features/Replay/Runtime/ReplayPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayPlayer.cs' 'if (songPosition >= _gameplayStart) KeyEventIndex = _pendingCountdownEnd;' ''
    }
    'MUT-RFIX13-SEEK' {
        Backup 'Features/Replay/Runtime/ReplayPlayer.cs'
        ReplaceAfter 'Features/Replay/Runtime/ReplayPlayer.cs' 'private static void RebuildHeldInputs' 'ev.SongPosition < _gameplayStart || ManagedInput.Countdown.Owns(ev.KeyCode)' 'ManagedInput.Countdown.Owns(ev.KeyCode)'
    }
    'MUT-RFIX13-ZERO' {
        # 恢复倒计时按下帧的默认零值，首次 Clear 前第 0 帧会误亮。
        Backup 'Features/Replay/Runtime/ManagedInput.cs'
        ReplaceExact 'Features/Replay/Runtime/ManagedInput.cs' 'int[] DownFrame = CreateFrameStamps();' 'int[] DownFrame = new int[256];'
    }
    'MUT-RFIX13-PULSE' {
        Backup 'Features/Replay/Runtime/KeyViewerBridge.cs'
        ReplaceExact 'Features/Replay/Runtime/KeyViewerBridge.cs' ' || ManagedInput.WasPressedThisFrame(index)' ''
    }
    'MUT-RFIX13-CHECKPOINT' {
        Backup 'Features/Replay/Runtime/ReplayPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayPlayer.cs' 'listFloors[startTile].entryTimeAfterExtraBeats' 'listFloors[startTile].entryTime'
    }
    'MUT-KS-DRAG' {
        Backup 'Features/Replay/Runtime/KeySoundPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundPlayer.cs' 'Math.Max(playedUntil, Math.Max(position, previous))' 'Math.Max(position, previous)'
    }
    'MUT-KS-CUT' {
        Backup 'Features/Replay/Runtime/KeySoundPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundPlayer.cs' 'playedUntil = position;' 'playedUntil = position - BlockSeconds * rate;'
    }
    'MUT-KS-TAIL-CONTROL' {
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' 'bool tailPlaying = KeySoundPlayer.HasScheduledAudio' 'bool tailPlaying = false'
    }
    'MUT-KS-MX' {
        Backup 'Features/Replay/Runtime/KeySoundBank.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundBank.cs' '6 => "Black",' '6 => "Red",'
    }
    'MUT-KS-OFFSET' {
        Backup 'Features/Replay/Runtime/KeySoundPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundPlayer.cs' 'calibration - offsetMs / 1000.0' 'calibration + offsetMs / 1000.0'
    }
    'MUT-KS-DELAY' {
        Backup 'Features/Replay/Runtime/KeySoundPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundPlayer.cs' 'now + Math.Min(MaxDelay, remaining) + BlockSeconds' 'now + BlockSeconds'
    }
    'MUT-KS-OFFSET-SAVE' {
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' 'KeySoundOffsetMs = Settings.KeySoundOffsetMs,' 'KeySoundOffsetMs = 0,'
    }
    'MUT-KS-TONE' {
        Backup 'Features/Replay/Runtime/KeySoundSynth.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundSynth.cs' 'var bank = samples ?? KeySoundBank.Get(style);' 'var bank = KeySoundBank.Get(0);'
    }
    'MUT-KS-CHORD' {
        Backup 'Features/Replay/Runtime/KeySoundSynth.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundSynth.cs' 'Pan = Pan(key),' 'Pan = 0f,'
    }
    'MUT-KS-PROFILE' {
        Backup 'Features/Replay/Runtime/KeySoundProfiles.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundProfiles.cs' 'KeySoundOffsetMs = (int)values["OffsetMs"];' ''
    }
    'MUT-KS-FOLDER' {
        Backup 'Features/Replay/Runtime/KeySoundProfiles.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundProfiles.cs' 'Activate(root == "" ? DefaultRoot : root, (string)selection["Name"], remember: false);' 'Activate(DefaultRoot, "", remember: false);'
    }
    'MUT-KS-ROLLBACK' {
        Backup 'Features/Replay/Runtime/KeySoundProfiles.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundProfiles.cs' 'if (copied) bank.DiscardCopy(dir);' ''
    }
    'MUT-KS-PROTECT' {
        Backup 'Features/Replay/Runtime/KeySoundBank.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundBank.cs' 'else if (!AtomicFile.TryReplaceUnchanged(Path.Combine(directory, FileName), Custom.original, wav))' 'else if (!AtomicFile.TryReplaceUnchanged(Path.Combine(directory, FileName), File.ReadAllBytes(Path.Combine(directory, FileName)), wav))'
    }
    'MUT-KS-IMPORT' {
        Backup 'Features/Replay/Runtime/KeySoundBank.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundBank.cs' 'clips.AddRange(edges);' 'clips.Add(edges[0]);'
    }
    'MUT-KS-INVALID' {
        Backup 'Features/Replay/Codec/KeybdAudioCodec.cs'
        ReplaceExact 'Features/Replay/Codec/KeybdAudioCodec.cs' '|| ReadU32(wav, 4) > wav.Length - 8 || ReadU32(wav, fmt.DataOffset - 4) != fmt.DataSize' ''
    }
    'MUT-KS-PAIR' {
        Backup 'Features/Replay/Runtime/KeySoundBank.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundBank.cs' 'up[i] = edges[i * 2 + 1];' 'up[i] = edges[i * 2];'
    }
    'MUT-KS-CANCEL' {
        Backup 'Features/Replay/Runtime/KeySoundCapture.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundCapture.cs' 'if (!ReferenceEquals(owner, clip)) yield break;' ''
    }
    'MUT-KS-SPLIT' {
        Backup 'Features/Replay/Runtime/KeySoundBank.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundBank.cs' 'int end = i + 1 < starts.Count ? starts[i + 1] : pcm.Length;' 'int end = pcm.Length;'
    }
    'MUT-KS-MIC' {
        Backup 'Features/Replay/Runtime/KeySoundCapture.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundCapture.cs' 'int rate = owner.frequency, channels = owner.channels;' 'int rate = KeySoundSynth.SampleRate, channels = owner.channels;'
    }
    'MUT-KS-TAIL' {
        Backup 'Features/Replay/Runtime/KeySoundPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundPlayer.cs' ' || synth.HasTail' ''
    }
    'MUT-KS-LEVEL' {
        # 撤掉按键音输出补偿：100% 音量下的轻采样电平契约必须变红。
        Backup 'Features/Replay/Runtime/KeySoundSynth.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundSynth.cs' 'private const float OutputGain = 2f;' 'private const float OutputGain = 1f;'
    }
    'MUT-KS-VOLUME-GAIN' {
        Backup 'Features/Replay/Runtime/KeySoundSynth.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundSynth.cs' ': sample * volume / (float)Math.Sqrt(1f + (volume * volume - 1f) * sample * sample);' ': sample;'
    }
    'MUT-KS-VOLUME-CACHE' {
        Backup 'Features/Replay/Runtime/KeySoundPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundPlayer.cs' 'cached.Boosted[i] = KeySoundSynth.ApplyVolume(samples[i], boost);' 'cached.Boosted[i] = samples[i] = KeySoundSynth.ApplyVolume(samples[i], boost);'
    }
    'MUT-KS-VOLUME-CONFIG' {
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' '?? Settings.KeySoundVolume, 0, 200);' '?? Settings.KeySoundVolume, 0, 100);'
    }
    'MUT-RK-VOLUME-LIVE' {
        Backup 'State/WavLoader.cs'
        ReplaceExact 'State/WavLoader.cs' 'samples[i] = (float)WavAudioTransform.ApplyGain(samples[i], gain);' 'samples[i] = samples[i];'
    }
    'MUT-RK-VOLUME-TAIL' {
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Playback.cs' 'WavLoader.SetKeyboardVolume(prefs.IsMuted ? 0f : Mathf.Clamp(volume, 0, 20) / 10f);' 'WavLoader.SetKeyboardVolume(prefs.IsMuted ? 0f : Mathf.Clamp(volume, 0, 10) / 10f);'
    }
    'MUT-RK-VOLUME-GAIN' {
        Backup 'Features/Replay/Codec/WavAudioTransform.cs'
        ReplaceExact 'Features/Replay/Codec/WavAudioTransform.cs' 'return sample * gain / Math.Sqrt(1.0 + (gain * gain - 1.0) * sample * sample);' 'return sample * gain;'
    }
    'MUT-RK-VOLUME-EXPORT' {
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' 'int volumeStep = Math.Max(0, Math.Min(20,' 'int volumeStep = Math.Max(0, Math.Min(10,'
    }
    'MUT-RK-VOLUME-CONFIG' {
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' '?? Settings.KeybdSoundVolume, 0, 20);' '?? Settings.KeybdSoundVolume, 0, 10);'
    }
    'MUT-RK-VOLUME-PREFS' {
        Backup 'Features/Replay/Codec/ReplayEncoder.cs'
        ReplaceExact 'Features/Replay/Codec/ReplayEncoder.cs' 'w.Write(prefs.HasVolume ? prefs.Volume : 0);' 'w.Write(prefs.HasVolume ? System.Math.Min(10, prefs.Volume) : 0);'
    }
    'MUT-RK-VOLUME-RESET' {
        Backup 'State/WavLoader.cs'
        $beforeReset = [string]::Join([char]10, @('        RecordedKeybdGain.Boost = 1f;', '        AudioClip previous = loaded_clip;'))
        $afterReset = [string]::Join([char]10, @('        RecordedKeybdGain.Boost = 2f;', '        AudioClip previous = loaded_clip;'))
        ReplaceExact 'State/WavLoader.cs' $beforeReset $afterReset
    }
    'MUT-KS-FORCE' {
        # 忽略力度变化。
        Backup 'Features/Replay/Runtime/KeySoundSynth.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundSynth.cs' 'LinearForce(strength, dynamics, gap, recoverySeconds)' 'LinearForce(strength, 0f, gap, recoverySeconds)'
    }
    'MUT-KS-FORCE-LINEAR' {
        # 间隔变长但力度不恢复。
        Backup 'Features/Replay/Runtime/KeySoundSynth.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundSynth.cs' 'float recovery = (float)Math.Min(1.0, gapSeconds / recoverySeconds);' 'float recovery = 0f;'
    }
    'MUT-UI-RF-WINDOW-LIVE' {
        # 窗口和通知一直复用旧画面。
        Backup 'Ui/LiveBackdrop.cs'
        ReplaceExact 'Ui/LiveBackdrop.cs' 'if (capturedFrame == Time.frameCount) return glass;' 'if (glass != null) return glass;'
    }
    'MUT-KS-RECOVERY-MS' {
        # 恢复时间固定为旧值。
        Backup 'Features/Replay/Runtime/KeySoundSynth.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundSynth.cs' 'recoverySeconds = recoveryMs / 1000.0;' 'recoverySeconds = 0.24;'
    }
    'MUT-KS-SAVE-MS' {
        # 配置写回重置恢复时间。
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' 'KeySoundRecoveryMs = Settings.KeySoundRecoveryMs,' 'KeySoundRecoveryMs = 240,'
    }
    'MUT-KS-PROFILE-MS' {
        # 切换方案丢失独立恢复时间。
        Backup 'Features/Replay/Runtime/KeySoundProfiles.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundProfiles.cs' 'KeySoundRecoveryMs = (int)values["RecoveryMs"];' 'KeySoundRecoveryMs = 240;'
    }
    'MUT-KS-STANDALONE' {
        # 单独导出的 WAV 漏掉用户偏移。
        Backup 'Features/Replay/Runtime/KeySoundWaveExport.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundWaveExport.cs' 'start = (origin - delay) * rate;' 'start = origin * rate;'
    }
    'MUT-KS-SPEED' {
        # 直接显示从 float 转换的 double 时泄漏浮点尾数。
        Backup 'Features/Replay/Data/ReplayFileInfo.cs'
        ReplaceExact 'Features/Replay/Data/ReplayFileInfo.cs' 'speed.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)' 'speed.ToString(System.Globalization.CultureInfo.InvariantCulture)'
    }
    'MUT-KS-RELEASE' {
        Backup 'Features/Replay/Runtime/KeySoundSynth.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundSynth.cs' 'while (next < first) Track(events[next++], speed);' 'next = first;'
    }
    'MUT-KS-PREVIEW' {
        Backup 'Features/Replay/Runtime/KeySoundSynth.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundSynth.cs' 'intervalMs / 1000.0' '0.125'
    }
    'MUT-KS-ROUTE' {
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Playback.cs' 'KeySoundPlayer.UseSynth || data.KeybdSoundStartTick' 'data.KeybdSoundStartTick'
    }
    'MUT-KS-EXPORT' {
        Backup 'Features/Replay/Runtime/KeySoundPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundPlayer.cs' 'start + Correction(scrConductor.calibration_i, settings.OffsetMs) * rate' 'start'
    }
    'MUT-KS-QUEUE' {
        Backup 'Features/Replay/Runtime/KeySoundPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundPlayer.cs' 'VideoRender.VideoRender.Job?.KeySounds ?? new ExportSettings()' 'new ExportSettings()'
    }
    'MUT-KS-MUX' {
        Backup 'Features/VideoRender/Pipeline/RenderMuxPolicy.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderMuxPolicy.cs' ' -map 2:a:0 ' ' -map 1:a:0 '
    }
    'MUT-KS-RECOVERY' {
        Backup 'Features/VideoRender/Pipeline/RenderRecovery.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderRecovery.cs' 'return json["Keyboard"]?.Type == JTokenType.String && Path.IsPathRooted(json.Value<string>("Keyboard"));' 'return true;'
    }
    'MUT-KS-TRACK-SAVE' {
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' 'public bool KeybdSoundCompact { get; set; }' 'public bool KeybdSoundCompact { get; set; } public bool KeySoundSeparateTrack => true;'
    }
    'MUT-KS-LIVE' {
        Backup 'Features/Replay/Runtime/KeySoundPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/KeySoundPlayer.cs' 'synth.SkipBefore(position - BlockSeconds * rate, rate);' 'synth = Create(data.KeyEvents, firstLiveKey, rate); synth.SkipBefore(position - BlockSeconds * rate, rate);'
    }
    'MUT-KS-CONFIG' {
        Backup 'State/ConfigManager.cs'
        ReplaceExact 'State/ConfigManager.cs' 'KeySoundInterval = Settings.KeySoundInterval,' 'KeySoundInterval = 125,'
    }
    'MUT-KS-ANCHOR' {
        Backup 'Features/VideoRender/Pipeline/VideoRenderJob.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoRenderJob.cs' 'double sincePin = (elapsed - pinnedElapsed) * pitch;' 'double sincePin = elapsed * pitch;'
    }
    'MUT-KS-WAV' {
        Backup 'Features/VideoRender/Pipeline/VideoAudioTrack.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/VideoAudioTrack.cs' 'MixKeySounds?.Invoke(managed, perChannel, Seconds);' ''
    }
    'MUT-KBD-WAV-BUDGET' {
        Backup 'Features/Replay/Codec/KeybdAudioCodec.cs'
        ReplaceExact 'Features/Replay/Codec/KeybdAudioCodec.cs' 'ResampledCount(fmt.FrameCount, fmt.SampleRate, targetRate)' 'ResampledCount(ReadMono(wavFile, fmt).Length, fmt.SampleRate, targetRate)'
    }
    'MUT-RFIX04-BODY' {
        # RFIX04T 只看主回放是否存在会漏掉备份期间的同名改写。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' '!MatchesSidecar(replayPath, bytes)' '!File.Exists(replayPath)'
    }
    'MUT-RFIX04-CLOUD' {
        # RFIX04C 云同步只信路径会上传保存回调中换入的另一局。
        Backup 'Features/Cloud/CloudReplay.cs'
        ReplaceExact 'Features/Cloud/CloudReplay.cs' 'if (!BytesEqual(replayBytes, savedBytes))' 'if (savedBytes == null)'
    }
    'MUT-RFIX09-VOLUME' {
        # RFIX09V 输入释放后忽略音量和静音，尾音继续全音量播放。
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Playback.cs' 'source.volume = prefs.IsMuted ? 0f : Mathf.Clamp(volume, 0, 10) / 10f;' 'source.volume = 1f;'
    }
    'MUT-RFIX09-MUTED' {
        # RFIX09M 结算时停止静音的音源，再调回音量时已失去尾音时钟。
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Playback.cs' 'if (!finishing && (prefs.IsMuted || volumeStep <= 0))' 'if (prefs.IsMuted || volumeStep <= 0)'
    }
    'MUT-RFIX09-OFFSET' {
        # RFIX09O 结算后忽略修改的偏移。
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Playback.cs' 'double cursor = AudioSettings.dspTime - tailStartDsp + offset / 1000.0;' 'double cursor = AudioSettings.dspTime - tailStartDsp;'
    }
    'MUT-RFIX09-GLOBAL' {
        # RFIX09G 录制页修改音量后只写设置，已播放的尾音仍按旧音量播放。
        Backup 'Pages/RecordPage.cs'
        ReplaceAfter 'Pages/RecordPage.cs' 'KeybdSoundVolume = Mathf.Clamp((int)Mathf.Round(v / 10f), 0, 10);' 'Patch_PlayerControlUpdate.RefreshKeyboardTail();' ''
    }
    'MUT-RFIX09-PENDING' {
        # RFIX09P 负游标改为立即播放，短录音在新偏移到达前就会播完。
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Playback.cs' 'if (cursor < 0.0) source.PlayDelayed((float)-cursor);' 'if (cursor < 0.0) source.Play();'
    }
    'MUT-RFIX09-RESUME' {
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceAfter 'Features/Replay/Patches/Patch_Playback.cs' 'internal static void RefreshKeyboardTail()' 'source.volume = 0f;' 'source.Stop();'
    }
    'MUT-RFIX11-READ' {
        # RFIX11R 原样使用倒退的按键列表，跳转时无法二分。
        Backup 'Features/Replay/Codec/ReplayDecoder.cs'
        ReplaceExact 'Features/Replay/Codec/ReplayDecoder.cs' 'ReplayData.PlaybackKeys(replay.KeyEvents)' 'replay.KeyEvents'
    }
    'MUT-RFIX11-SAVE' {
        Backup 'Features/Replay/Data/ReplayData.cs'
        ReplaceExact 'Features/Replay/Data/ReplayData.cs' 'snapshot.KeyEvents = KeyEvents.ConvertAll(edge => new KeyEvent
        {
            KeyCode = edge.KeyCode, IsPressed = edge.IsPressed,
            SongPosition = edge.RecordedSongPosition ?? edge.SongPosition
        });' 'snapshot.KeyEvents = PlaybackKeys(KeyEvents);'
    }
    'MUT-RFIX11-BOUND' {
        # 复现 0.3.11 的 1 ms 容差，超过容差的旧录制会被拒绝。
        Backup 'Features/Replay/Codec/ReplayDecoder.cs'
        ReplaceAfter 'Features/Replay/Codec/ReplayDecoder.cs' 'private static List<KeyEvent> ReadKeyEvents' 'double.IsInfinity(songPosition)' 'double.IsInfinity(songPosition) || (i > 0 && songPosition + 0.001 < events[i - 1].SongPosition)'
    }
    'MUT-RFIX11-CURSOR' {
        Backup 'Features/Replay/Data/ReplayData.cs'
        ReplaceExact 'Features/Replay/Data/ReplayData.cs' 'snapshot.CursorTrack = CursorTrack.ConvertAll(c => new CursorSample
            { SongPosition = c.SongPosition, X = c.X, Y = c.Y });' 'snapshot.CursorTrack = PlaybackCursor(CursorTrack);'
    }
    'MUT-RFIX11-PREFS' {
        # 把播放用的校正时间写回旧回放，破坏原始时间。
        $file = 'Features/Replay/Runtime/ReplayManager.cs'
        Backup $file
        ReplaceExact $file 'byte[] encoded = ReplayEncoder.RewriteKeybdPrefs(payload, replayData.KeybdPrefs);' 'Replay replay = ReplayDecoder.Decode(payload);
            replay.KeyEvents = replayData.KeyEvents;
            replay.CursorTrack = replayData.CursorTrack;
            replay.KeybdPrefs = replayData.KeybdPrefs;
            byte[] encoded = ReplayEncoder.Encode(replay);'
    }
    'MUT-RFIX11-INJECT' {
        Backup 'Features/Replay/Runtime/ReplayPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayPlayer.cs' 'out long eventTicks, ev.RecordedSongPosition' 'out long eventTicks, null'
    }
    'MUT-RFIX11-TICK' {
        Backup 'Features/Replay/Runtime/AsyncInputInjector.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncInputInjector.cs' 'eventTicks = ManagedInput.OrderInjectionTick(vk, pressed, evTicks);' 'eventTicks = evTicks;'
    }
    'MUT-RFIX11-AGE' {
        Backup 'Features/Replay/Runtime/AsyncInputInjector.cs'
        ReplaceExact 'Features/Replay/Runtime/AsyncInputInjector.cs' 'if (Math.Abs(recordedDsp - dspNow) <= maxAgeSeconds) dsp = recordedDsp;' 'dsp = recordedDsp;'
    }
    'MUT-RFIX09-UI' {
        # RFIX09U 输入结束后隐藏停止按钮，无法终止仍在播放或等待起播的尾音。
        Backup 'Pages/PlaybackPage.cs'
        ReplaceExact 'Pages/PlaybackPage.cs' 'if (is_playing || tailPlaying)' 'if (is_playing)'
    }
    'MUT-RFIX09-END' {
        # RFIX09E 自然结束立刻停止音源，延迟的最后一击消失。
        Backup 'Features/Replay/Runtime/ReplayPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayPlayer.cs' 'if (naturalEnd) Patch_PlayerControlUpdate.SyncKeyboardSound(finishing: true);' 'if (naturalEnd) WavLoader.Stop_keybdsound();'
    }
    'MUT-RFIX09-DELAY' {
        # RFIX09D 事件耗尽时忽略负游标所需的剩余等待，短录音提前起播。
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Playback.cs' 'source.PlayDelayed(-num);' 'source.Play();'
    }
    'MUT-RFIX09-STOP' {
        # RFIX09S 将手动停止也当作自然收尾，停止后音源仍播放。
        Backup 'Features/Replay/Runtime/ReplayPlayer.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayPlayer.cs' 'else WavLoader.Stop_keybdsound();' 'else Patch_PlayerControlUpdate.SyncKeyboardSound(finishing: true);'
    }
    'MUT-RFIX01-STOPPED' {
        # RFIX01R 停录后关闭开关若直接返回，待保存的 WAV 和文件名仍被保留。
        Backup 'State/AudioRecorder.cs'
        ReplaceAfter 'State/AudioRecorder.cs' 'internal static void DisableKeyboardRecording()' 'if (recorder == null) return;' 'if (recorder == null || !recorder.IsRecording) return;'
    }
    'MUT-RFIX06-CLIP' {
        # RFIX06R 缺少 clip 时只回收托管资源会阻止下一次启动设备。
        Backup 'State/AudioRecorder.cs'
        ReplaceAfter 'State/AudioRecorder.cs' 'if (recordingClip == null || !Microphone.IsRecording(microphoneDevice))' 'Cleanup(End_microphone: true);' 'Cleanup();'
    }
    'MUT-RFIX10-LEGACY' {
        # RFIX10R 编解码都直接传值可通过普通往返，但会反转旧版已经调好的时间。
        Backup 'Features/Replay/Data/KeybdPrefs.cs'
        ReplaceExact 'Features/Replay/Data/KeybdPrefs.cs' 'value == int.MinValue ? int.MaxValue : -value;' 'value;'
    }
    'MUT-RFIX03-RACE' {
        # RFIX03R 只核对替换前的原件，提交间隙的外部写入会被错误接纳为历史备份。
        Backup 'State/AtomicFile.cs'
        ReplaceExact 'State/AtomicFile.cs' 'if (!MatchesFile(path, original)) return false;' ''
        ReplaceExact 'State/AtomicFile.cs' 'if (!MatchesFile(displaced, original)) return false;' ''
    }
    'MUT-RFIX04-RACE' {
        # RFIX04R 旁挂占名时错误报告成功会跳过整组换名，留下缺失的回放。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceAfter 'Features/Replay/Runtime/ReplaySaveOperation.cs' 'string candidate = Path.Combine(directory, data.KeybdSoundFileName);' 'collision = true;' 'collision = false;'
    }
    'MUT-RFIX04-ROLLBACK' {
        # RFIX04R 主文件抢写失败后跳过旁挂回收，会留下无人认领的 WAV。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' 'AtomicFile.DiscardIfUnchanged(createdWav, wav);' ''
    }
    'MUT-RFIX01' {
        # RFIX01 录音器忽略关闭请求，重新开启会混入关闭期间的样本。
        Backup 'State/AudioRecorder.cs'
        ReplaceExact 'State/AudioRecorder.cs' '            DisableKeyboardRecording();' ''
    }
    'MUT-RFIX02' {
        # RFIX02 恢复只清 PendingSave 的旧路径，排队作业仍落盘和同步。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'operation != null && !operation.TryCancel()' 'operation != null && operation.IsCanceled'
    }
    'MUT-RFIX03' {
        # RFIX03 忽略载入时的来源标识会把偏好写入另一份文件。
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' 'payload == null || ReplayData.Fingerprint(payload) != replayData.SourceFingerprint' 'payload == null'
    }
    'MUT-RFIX03-TRACK' {
        # 重编码已为播放抽样的轨迹会永久删掉旧文件中的样本。
        $file = 'Features/Replay/Runtime/ReplayManager.cs'
        Backup $file
        ReplaceExact $file 'byte[] encoded = ReplayEncoder.RewriteKeybdPrefs(payload, replayData.KeybdPrefs);' 'Replay replay = ReplayDecoder.Decode(payload);
            replay.KeybdPrefs = replayData.KeybdPrefs;
            byte[] encoded = ReplayEncoder.Encode(replay);'
    }
    'MUT-RFIX03-LIMIT' {
        # 偏好首次插入超过解压预算时，不得发布超限文件。
        Backup $ENC
        ReplaceExact $ENC 'if (length > ReplayCompression.MaxDecompressed)' 'if (false)'
    }
    'MUT-RFIX03-FULL' {
        # 已达预算的文件仍可等长替换现有偏好。
        Backup $ENC
        ReplaceExact $ENC 'if (length > ReplayCompression.MaxDecompressed)' 'if (length >= ReplayCompression.MaxDecompressed)'
    }
    'MUT-RFIX03-REPEAT' {
        # RFIX03 成功后未更新来源会把第二次正常修改也判为冲突。
        Backup 'Features/Replay/Runtime/ReplayManager.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayManager.cs' 'replayData.IdentifySource(encoded);' ''
    }
    'MUT-RFIX04' {
        # RFIX04 只检查主目录会与备份目录中的同名文件冲突。
        Backup 'Features/Replay/Runtime/ReplaySaveOperation.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplaySaveOperation.cs' 'if (backupDirectory != null && (File.Exists(' 'if (backupDirectory == directory && (File.Exists('
    }
    'MUT-RFIX05' {
        # RFIX05 取消时只停止录制，封头前后都可能留下独占 WAV。
        Backup 'State/SpectreState.cs'
        ReplaceExact 'State/SpectreState.cs' 'owner?.KeybdSoundStop?.DiscardUnclaimedAudio();' ''
    }
    'MUT-RFIX05-EXIT' {
        # RFIX05 退出时跳过未被保存作业认领的文件。
        Backup 'State/AudioRecorder.cs'
        ReplaceAfter 'State/AudioRecorder.cs' 'internal static void StopAllMicrophones()' 'recorder.DiscardUnclaimedRecording();' ''
    }
    'MUT-RFIX06' {
        # RFIX06 只读起点但不入队，worker 从下一帧开始采样。
        Backup 'State/AudioRecorder.cs'
        ReplaceAfter 'State/AudioRecorder.cs' 'lastPositionObservedAt = 0;' 'CaptureMicrophonePosition(force: true);' 'lastObservedMicrophonePosition = Microphone.GetPosition(microphoneDevice);'
    }
    'MUT-RFIX06-INVALID' {
        # RFIX06 错误接受设备未就绪时的 -1 游标。
        Backup 'State/AudioRecorder.cs'
        ReplaceExact 'State/AudioRecorder.cs' 'if (lastObservedMicrophonePosition < 0)' 'if (lastObservedMicrophonePosition < -1)'
    }
    'MUT-RFIX07' {
        # RFIX07 丢弃全部预热音频导致正校准时开头的脉冲消失。
        Backup 'Features/VideoRender/Pipeline/RenderMuxPolicy.cs'
        ReplaceExact 'Features/VideoRender/Pipeline/RenderMuxPolicy.cs' 'double retained = Math.Min(warmupSeconds, Math.Max(0.0, offset));' 'double retained = 0.0;'
    }
    'MUT-RFIX08' {
        # RFIX08 重新使用编辑器当前音高会改变同一回放的毫秒误差。
        Backup 'Features/Replay/Runtime/ReplayAnalyzer.cs'
        ReplaceExact 'Features/Replay/Runtime/ReplayAnalyzer.cs' 'float pitch = (float)(chartPitch * speed);' 'float pitch = conductor.song.pitch;'
    }
    'MUT-RFIX09' {
        # RFIX09 恢复提前 100 ms 停播，短录音和尾音消失。
        Backup 'Features/Replay/Patches/Patch_Playback.cs'
        ReplaceExact 'Features/Replay/Patches/Patch_Playback.cs' 'num < WavLoader.loaded_clip.length)' 'num < WavLoader.loaded_clip.length - 0.1f)'
    }
    'MUT-RFIX10' {
        # RFIX10 把声音延迟直接当作源游标偏移会反转播放和导出方向。
        Backup 'Features/Replay/Data/KeybdPrefs.cs'
        ReplaceExact 'Features/Replay/Data/KeybdPrefs.cs' 'HasOffset ? -(long)OffsetMs : globalCorrection' 'HasOffset ? (long)OffsetMs : globalCorrection'
    }
    default {
        throw "未知变异 $Which（可用：MUT-P0…P11 / MUT-U1 / U2 / U3 / U4 / U5 / MUT-K1 / MUT-A1 / A2 / A3 / A4 / A5 / A6 / MUT-C1 / C2 / C3 / MUT-T1 / MUT-R1 / MUT-L1 / MUT-L2 / MUT-V1 / MUT-V2 / MUT-V3 / MUT-V4 / MUT-V5 / MUT-V6 / MUT-V7 / MUT-V8 / MUT-V9 / MUT-V10 / MUT-V11 / MUT-V12 / MUT-V13 / MUT-X1 / MUT-X2 / MUT-E1 / MUT-N1 / MUT-N2 / MUT-D1 / MUT-F1 / MUT-I1 / MUT-G1 / MUT-W1 / MUT-K2 / MUT-D2 / MUT-P12 / MUT-P13 / MUT-U6 / MUT-U7 / MUT-U8 / MUT-U9 / MUT-U10 / MUT-U11 / MUT-U12 / MUT-U13 / MUT-U14 / MUT-U15 / MUT-U19 / MUT-U20 / MUT-U21 / MUT-U22 / MUT-U23 / MUT-U24 / MUT-U25 / MUT-U26 / MUT-U27 / MUT-U28 / MUT-U29 / MUT-U30 / MUT-U31 / MUT-U32…MUT-U100 / MUT-MUX1 / MUT-MUX2 / MUT-MUX3 / MUT-API1 / MUT-API2 / MUT-API3 / MUT-RI1 / MUT-RI2 / MUT-RI3 / MUT-ENC1 / MUT-ENC2 / MUT-ENC3 / MUT-ENC4 / MUT-AV1-1 / MUT-AV1-2 / MUT-AV1-3 / MUT-AV1-4 / MUT-AV1-5 / MUT-AV1-6 / MUT-AV1-7 / MUT-AV1-8 / MUT-AV1-9 / MUT-AV1-10 / MUT-CPU1 / MUT-CPU2 / MUT-CPU3 / MUT-CPU4 / MUT-CPU5 / MUT-CI22 / MUT-CI23 / MUT-CI24 / MUT-HDR1 / MUT-HDR2 / MUT-HDR3 / MUT-HDR4 / MUT-HDR5 / MUT-HDR6 / MUT-HDR7 / MUT-HDR10-1 / MUT-HDR10-2 / MUT-HDR10-3 / MUT-HDR10-4 / MUT-JRP1 / MUT-JRP2 / MUT-2C1 / MUT-2C2 / MUT-OVL1 / MUT-OVL2 / MUT-SFIX19 / MUT-SFIX20 / MUT-SFIX21 / MUT-SFIX22 / MUT-SFIX23 / MUT-10B1 / MUT-10B2 / MUT-10B3 / MUT-10B4 / MUT-10B5 / MUT-HW1 / MUT-HW2 / MUT-HW3 / MUT-HW4 / MUT-HW5 / MUT-HW6 / MUT-EF1 / MUT-EF2 / MUT-WS1 / MUT-WS2 / MUT-WS3 / MUT-U108 / MUT-U109 / MUT-U110 / MUT-U111 / MUT-U112 / MUT-U113 / MUT-U114 / MUT-U115 / MUT-U116 / MUT-U140 / MUT-U142 / MUT-QC1 / MUT-QC2 / MUT-QC3 / MUT-QC4 / MUT-QC5 / MUT-QC6 / MUT-QC7 / MUT-QC8 / MUT-QC9 / MUT-QC10 / MUT-QC11 / MUT-QC12 / MUT-QC13 / MUT-QC14 / MUT-LDR11-MELON-UNREGISTER / MUT-LDR12-SAVE-GUARD-FAILURE / MUT-LDR13-FORCED-HANDOFF / MUT-LDR14-UNCONFIRMED-GUARD / MUT-TOOLING-* / MUT-VCONVERT* / MUT-VOUTPUTDIR / MUT-API-BLOCK-GENERATION / MUT-RECORD-FAIL-CLOSED / MUT-AUDIO-FAULT-*）"
    }
}

# 隔离夹具可抽取此真实判定函数；不必应用变异或运行整个闸门。
function Test-MutationRunCompletion {
    param([string[]]$Lines, [int]$RunExit, [bool]$ToolingRegression)
    $bad = @($Lines | Where-Object { $_ -match '^\s+✗' })
    $receiptPattern = if ($ToolingRegression) { '^SRM_TOOLING_COMPLETE exit=(\d+)$' }
                      else { '^SRM_CHECK_COMPLETE exit=(\d+)$' }
    $receipts = @($Lines | Where-Object { $_ -match $receiptPattern })
    $nonempty = @($Lines | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    $complete = $receipts.Count -eq 1 -and $nonempty.Count -gt 0 `
        -and $nonempty[-1] -eq $receipts[0]
    $reportedExit = -1
    if ($complete -and $receipts[0] -match $receiptPattern) {
        $complete = [int]::TryParse($Matches[1], [ref]$reportedExit)
    }
    # 正常红可能返回 1 或失败断言数。崩溃码、编译失败和截断输出不算有效检出。
    $exitMatchesAssertions = if ($bad.Count -eq 0) { $RunExit -eq 0 }
                             else { $RunExit -eq 1 -or $RunExit -eq $bad.Count }
    $executionFailed = @($Lines | Where-Object {
        $_ -match 'fixture failed:|真实回放输入修复无法执行|\berror (?:CS|MSB|NETSDK)\d+:|^Unhandled exception|^Fatal error\.'
    }).Count -gt 0
    return $complete -and $reportedExit -eq $RunExit -and $exitMatchesAssertions -and -not $executionFailed
}

# 定向离线子进程不得继承可选真实媒体编码开关；不修改用户/机器持久环境。
if ($RenderGroup -ne 'all') { $env:SRM_RENDER_CPU_CHECK = $null }
# 跑闸门。纯脚本工具变异运行只读脚本回归；产品变异运行 UiPreview。
if ($Which -match '^MUT-TOOLING-') {
    $toolRegression = Join-Path $root 'tools\tooling-regression.ps1'
    $out = & powershell -NoProfile -ExecutionPolicy Bypass -File $toolRegression 2>&1
    $runExit = $LASTEXITCODE
} else {
    Push-Location -LiteralPath (Join-Path $root 'tools\UiPreview')
    $b = & dotnet build UiPreview.csproj -c Release --no-incremental --verbosity quiet 2>&1
    $buildExit = $LASTEXITCODE
    $berrs = @($b | Select-String -Pattern 'error CS')
    if ($buildExit -ne 0 -or $berrs.Count -gt 0) {
        Pop-Location; Cleanup
        Write-Host ("✗ 预览器构建失败（exit=" + $buildExit + "；检查代码写错了，不是被测对象）") -ForegroundColor Red
        if ($berrs.Count -gt 0) {
            $berrs | Select-Object -First 5 | ForEach-Object { Write-Host ('  ' + $_.Line.Trim()) -ForegroundColor Red }
        } else {
            $b | Select-Object -Last 12 | ForEach-Object { Write-Host ('  ' + $_) -ForegroundColor DarkGray }
        }
        exit 2
    }
    $runArgs = @('--no-build', '-c', 'Release')
    if ($Which -eq 'MUT-RK-VOLUME-PREFS') { $runArgs += @() }
    elseif ($Which -match '^MUT-(SHR1[124]$|AUDIT-(FOCUS-|HIT-FRAME|WON-SAMPLE|HANDOFF-MENU|PORTAL-SAMPLE|BACKGROUND-KEY|SYNC-FOCUS|HOOK-SUSPENDED|PAUSE-))') {
        $runArgs += @('--', '--record-input')
    }
    elseif ($Which -match '^MUT-(AUDIT-|V6$)') { $runArgs += @('--', '--audit-fixes') }
    elseif ($Which -match '^MUT-PRACTICE-') { $runArgs += @('--', '--practice-length') }
    elseif ($Which -match '^MUT-CLOUD-CANCEL-') { $runArgs += @('--', '--cloud-download-cancellation') }
    elseif ($Which -match '^MUT-SW') { $runArgs += @('--', '--swarm-repairs') }
    elseif ($Which -eq 'MUT-RK-VOLUME-CONFIG') { $runArgs += @('--', '--key-sounds') }
    elseif ($Which -match '^MUT-RK-VOLUME-') { $runArgs += @('--', '--replay-fixes') }
    elseif ($Which -match '^MUT-RWC') { $runArgs += @('--', '--render-window') }
    elseif ($Which -match '^MUT-RFIX13-' -or $Which -eq 'MUT-HELDVIEW') { $runArgs += @('--', '--replay-input') }
    elseif ($Which -match '^MUT-RFIX') { $runArgs += @('--', '--replay-fixes') }
    elseif ($Which -eq 'MUT-JRP1' -or $Which -match '^MUT-JRP-CALL-') { $runArgs += @('--', '--jrp-compat') }
    elseif ($Which -match '^MUT-KS-') { $runArgs += @('--', '--key-sounds') }
    elseif ($Which -match '^MUT-DPH') { $runArgs += @('--', '--decoration-placeholders') }
    elseif ($Which -match '^MUT-API-BLOCK') { $runArgs += @('--', '--replay-fixes') }
    elseif ($Which -match '^MUT-AP[0-9]+$') { $runArgs += @('--', '--render-pipeline') }
    elseif ($Which -match '^MUT-UI-RF-') { $runArgs += @('--', '--shipping-ui') }
    elseif ($Which -match '^MUT-AUDIO-FAULT') { $runArgs += @('--', '--replay-fixes') }
    elseif ($RenderGroup -eq 'all') { $runArgs += @() } else { $runArgs += @('--', '--render-group', $RenderGroup) }
    $out = & dotnet run @runArgs 2>&1
    $runExit = $LASTEXITCODE
    Pop-Location
}

$bad = @($out | Where-Object { $_ -match '^\s+✗' })
$good = @($out | Where-Object { $_ -match '^\s+✓' })
foreach ($b2 in $bad) { Write-Host ('  ' + $b2.Trim()) -ForegroundColor Red }
Write-Host ('  断言 ' + ($good.Count + $bad.Count) + ' 条，失败 ' + $bad.Count + '；UiPreview exit=' + $runExit)
if (-not (Test-MutationRunCompletion -Lines $out -RunExit $runExit `
        -ToolingRegression ([bool]($Which -match '^MUT-TOOLING-')))) {
    Write-Host ('✗ 闸门未完整完成或退出码与断言不符（exit=' + $runExit + '）；崩溃/编译失败不能算有效验证') -ForegroundColor Red
    $out | Select-Object -Last 15 | ForEach-Object { Write-Host ('  ' + $_) -ForegroundColor DarkGray }
    exit 2
}

# **0 条断言 = 无法判定，不能记成「断言是假的」。** 解析不到输出与
# 「变异没被检出」是两件事：前者说明预览器崩了或编码不对，后者才是判据有问题。
# 混为一谈会让执行器去追一个不存在的假断言。exit 2 与「脚本没跑成」同义。
if (($good.Count + $bad.Count) -eq 0) {
    Cleanup
    Write-Host '✗ 一条断言都没解析到（预览器崩溃或输出编码不对）——无法判定本次变异' -ForegroundColor Red
    $out | Select-Object -Last 15 | ForEach-Object { Write-Host ('  ' + $_) -ForegroundColor DarkGray }
    exit 2
}
if ($followupExpected.ContainsKey($Which) -and -not $ExpectGreen -and $bad.Count -gt 0) {
    $targetPattern = '(?:' + $followupExpected[$Which] + ')\b'
    $targetHits = @($bad | Where-Object { $_ -match $targetPattern })
    if ($targetHits.Count -eq 0) {
        Write-Host ('✗ 其他检查变红，但未命中目标断言 ' + $followupExpected[$Which]) -ForegroundColor Red
        exit 2
    }
    if ($Which -eq 'MUT-RK-VOLUME-GAIN') {
        foreach ($format in @('PCM8', 'PCM16', 'PCM24', 'PCM32', 'FLOAT32')) {
            if (@($targetHits | Where-Object { $_ -match ('\bAR42-' + $format + '\b') }).Count -eq 0) {
                Write-Host ('✗ 未命中音频格式增益断言 AR42-' + $format) -ForegroundColor Red
                exit 2
            }
        }
    }
    foreach ($hit in $targetHits) { Write-Host ('TARGET-HIT ' + $hit.Trim()) }
}
Cleanup
Write-Host ("已还原 " + $Which) -ForegroundColor Yellow

if ($ExpectGreen) {
    if ($bad.Count -eq 0) {
        Write-Host ("✓ $Which 反向对照成立：闸门保持全绿") -ForegroundColor Green
        exit 0
    }
    Write-Host ("✗ $Which 反向对照被检出（失败 " + $bad.Count + " 条）") -ForegroundColor Red
    exit 1
}

if ($bad.Count -eq 0) {
    Write-Host ("✗ $Which 没有让闸门变红——这条断言是假的") -ForegroundColor Red
    exit 1
}
Write-Host ("✓ $Which 被检出（失败 " + $bad.Count + " 条）") -ForegroundColor Green
exit 0
} finally {
    Cleanup
}
