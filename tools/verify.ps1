<#
    注意：**这个文件必须存成 UTF-8 带 BOM**。PowerShell 5.1 按 ANSI 读脚本，
    没有 BOM 就会把中文读成乱码，连字符串引号都配不上，直接语法错误。
    而 write/edit 工具写文件时默认不带 BOM——每次改完都得补回来。

    一次性跑完所有离线验证，任何一项红就返回非零。

    为什么要单独一个闸门：预览器和主项目编译的是**不同的源码集**。
    预览器是 net10.0-windows，不链接 Features\（那些文件反过来依赖引擎），
    核心及 UMM/MelonLoader adapters 是 netstandard2.1。于是完全可能出现"预览器全绿、主项目编译不过"
    ——上一轮就真踩了：改完没看构建结果就把编译不过的代码提交了。
    把两边绑在一起，红了就一定会被看见。
#>
param(
    [switch]$SkipPreview,
    [switch]$SkipDeploy,
    [switch]$SkipAudits,
    # CI 模式：跳过所有依赖本机安装的项（部署一致性比对 Steam 目录、
    # 「Spectre 未被污染」检查本机那份上游工作区）。这两项在 CI 里
    # 不是"没部署"就是"目录不存在"，会让每次构建都以失败收场，
    # 而那与代码质量无关——闸门一旦长期假红，真正的问题就被淹了。
    # 其余各项（构建 / 离线套件 / 只读审计）在 CI 里照常全跑。
    [switch]$Ci
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$fail = 0

# **必须把控制台解码设成 UTF-8。** Windows PowerShell 5.1 读原生程序输出时用的是
# 控制台 OEM 码页（中文系统 936、英文 CI 437），而 dotnet 输出的是 UTF-8。
# 于是 `✓` / `✗` 全被解成乱码：2026-10-19 实测闸门印出「断言 0 条，失败 0」——
# **零失败和零断言长得一模一样**，整套离线套件等于没跑，闸门却一直是绿的。
# 这正是本文件开头警告的那种失效形态。
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
$OutputEncoding = [Console]::OutputEncoding

function Step($name, [scriptblock]$body) {
    Write-Host ''
    Write-Host "── $name " -ForegroundColor Cyan -NoNewline
    Write-Host ('─' * [Math]::Max(0, 60 - $name.Length))
    & $body
}

# 只读审计脚本（离线、不起游戏、不改任何文件）。
# **每个都必须登记在这里**：2026-10-06 抓到一次真孤儿——四个补丁审计脚本
# （harmony-shape / instance-injection / patch-sig / result-injection）写完后
# 只在当轮手工跑过，从没进过闸门。不登记 = 一次都不自动跑 = 等于没写，
# 而闸门只会更绿。LevelProbeCheck 也栽过同样的跟头。
#
# **输出只留摘要。** deadcode-audit 是"报告型"脚本，一次吐 100 行；
# 全量贴进闸门会把真正的 ✗ 埋掉（第一次接进来就这样，绿色的部署摘要被
# 一百行灰字推到屏幕外）。判据：正常时只印一行摘要，出问题时才贴详情——
# 而"出问题"由退出码判定，不靠人眼扫输出。
function RunAudits {
    $audits = @(
        @{ Name = 'harmony-shape-audit.ps1';      Label = 'Harmony 补丁签名形状（32 处）' }
        @{ Name = 'instance-injection-audit.ps1'; Label = '__instance 只对实例方法（16 处）' }
        @{ Name = 'patch-sig-audit.ps1';          Label = '普通形参与目标同名同型（7 处）' }
        @{ Name = 'result-injection-audit.ps1';   Label = '__result 目标均有返回类型（3 处）' }
        @{ Name = 'deadcode-audit.ps1';           Label = '零调用点静态方法（报告型）' }
        @{ Name = 'settings-ui-audit.ps1';        Label = '设置项是否有界面入口（报告型）' }
        # （port-diff-audit 已于 2026-10-30 移除：本模组与上游 Spectre 早已大幅
        # 分叉——架构、数据模型、功能集都不同了，「逐文件比对 + 差异挂记录」
        # 只剩噪音，不再表达任何约束。上游仓库仍保留作参照，闸门继续核对它
        # 未被本模组污染，但不再做内容比对。）
    )
    foreach ($a in $audits) {
        $p = Join-Path $root "tools\$($a.Name)"
        if (-not (Test-Path $p)) {
            Write-Host "  ✗ 审计脚本不存在：$($a.Name)（注册表与磁盘不一致）" -ForegroundColor Red
            $script:fail++
            continue
        }
        $tmp = [IO.Path]::GetTempFileName()
        try {
            & powershell -NoProfile -ExecutionPolicy Bypass -File $p > $tmp 2>&1
            $code = $LASTEXITCODE
            $out = @(Get-Content $tmp -ErrorAction SilentlyContinue)
            if ($code -eq 0) {
                # 取脚本自己印的统计行，凑成一行摘要
                $summary = (($out | Where-Object { $_ -match '全部通过|共 \d+ 个|不合规' } | Select-Object -First 2) -join '；')
                if ([string]::IsNullOrWhiteSpace($summary)) { $summary = '退出码 0' }
                Write-Host ("  ✓ {0}  →  {1}" -f $a.Label, $summary.Trim()) -ForegroundColor DarkGray
            } else {
                Write-Host "  ✗ $($a.Label)  →  退出码 $code" -ForegroundColor Red
                # 报告型审计（deadcode / settings-ui）失败时**只贴统计行**，不贴全表：
                # 它们动辄上百行，全贴会把真正的 ✗ 埋掉，也不会有人读。
                # 统计行认 "=== " 与几个分类关键字；匹配不到才退回复印末 12 行。
                $detail = @($out | Where-Object { $_ -match '^=== |wired|UI 壳|无界面但被消费|零读取|不合规|全部通过' })
                if ($detail.Count -eq 0) { $detail = @($out | Select-Object -Last 12) }
                $detail | Select-Object -Last 12 | ForEach-Object { Write-Host ('      ' + $_) }
                $script:fail++
            }
        } catch {
            Write-Host "  ✗ $($a.Label)  →  抛异常：$($_.Exception.Message)" -ForegroundColor Red
            $script:fail++
        } finally {
            Remove-Item $tmp -Force -ErrorAction SilentlyContinue
        }
    }
}

# **编码自检放在最前面。** 2026-10-26 实测踩到：编辑工具把 port-diff-audit.ps1
# 的 BOM 写掉，5.1 按 ANSI(GBK) 读中文，从 `Enum.IsDefined` 那行开始引号配不上，
# 报的是「hash literal was incomplete，line 124」——指不到真凶，看着像登记表写坏了。
# 这里提前拦：缺 BOM 直接点名文件，并给出补 BOM 的一行命令。
Step '脚本编码（UTF-8 BOM）' {
    # 包含 tools/i18n：gen-locdata.ps1 也在 PowerShell 5.1 下运行，缺 BOM 会 ParserError。
    $scripts = @(
        Get-ChildItem -LiteralPath $PSScriptRoot -Filter *.ps1 -File
    ) + @(
        Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'i18n') -Filter *.ps1 -File
    )
    $noBom = @()
    foreach ($s in $scripts) {
        $fs = [IO.File]::OpenRead($s.FullName)
        try {
            $b = New-Object byte[] 3
            $n = $fs.Read($b, 0, 3)
        } finally {
            $fs.Dispose()
        }
        if ($n -lt 3 -or $b[0] -ne 0xEF -or $b[1] -ne 0xBB -or $b[2] -ne 0xBF) {
            $noBom += $s.Name
        }
    }
    if ($noBom.Count -gt 0) {
        Write-Host ('  ✗ 缺 UTF-8 BOM：' + ($noBom -join '、')) -ForegroundColor Red
        Write-Host '    5.1 会按 ANSI 读这些文件，中文变乱码后连引号都配不上（报错行号指不到真凶）。' -ForegroundColor DarkGray
        Write-Host '    补 BOM：$p=''tools\x.ps1''; [IO.File]::WriteAllText($p,[IO.File]::ReadAllText($p,[Text.UTF8Encoding]::new($false)),[Text.UTF8Encoding]::new($true))' -ForegroundColor DarkGray
        $script:fail++
    } else {
        Write-Host ("  ✓ {0} 个脚本均带 BOM" -f $scripts.Count)
    }
}

Step '工具回归（生成器 / 变异 / 部署 / Steam 探针）' {
    $tooling = Join-Path $PSScriptRoot 'tooling-regression.ps1'
    & powershell -NoProfile -ExecutionPolicy Bypass -File $tooling
    if ($LASTEXITCODE -ne 0) {
        Write-Host "  ✗ 工具回归退出码 $LASTEXITCODE" -ForegroundColor Red
        $script:fail++
    }
}

Step '主项目构建' {
    Push-Location $root
    $out = & dotnet build 'SpectreReplay.slnx' -c Release --no-incremental -v m --nologo 2>&1
    $buildExit = $LASTEXITCODE
    Pop-Location
    $errs = @($out | Select-String -Pattern 'error CS')
    $warns = @($out | Select-String -Pattern 'warning CS')
    if ($buildExit -ne 0) {
        Write-Host "  ✗ 主项目 dotnet build 退出码 $buildExit" -ForegroundColor Red
        $out | Select-Object -Last 12 | ForEach-Object { Write-Host ('      ' + $_) -ForegroundColor DarkGray }
        $script:fail++
    } elseif ($errs.Count -gt 0) {
        $errs | Select-Object -Unique -First 8 | ForEach-Object {
            Write-Host ('  ✗ ' + $_.Line.Trim()) -ForegroundColor Red
        }
        Write-Host "  ✗ 主项目编译不过" -ForegroundColor Red
        $script:fail++
    } elseif ($warns.Count -gt 0) {
        # 警告也判红：基线现在是 0 警告。放过一次，下一次就会有人把
        # CS0162/CS0219 这类「代码没生效」的真问题藏在噪音里。
        $warns | Select-Object -Unique -First 8 | ForEach-Object {
            Write-Host ('  ✗ ' + $_.Line.Trim()) -ForegroundColor Red
        }
        Write-Host "  ✗ 主项目有 $($warns.Count) 条警告（基线要求 0 警告）" -ForegroundColor Red
        $script:fail++
    } else {
        Write-Host '  ✓ 0 错误，0 警告'
    }
}

if (-not $SkipPreview) {
    Step '离线验证套件' {
        Push-Location (Join-Path $root 'tools\UiPreview')
        $outDir = Join-Path $env:TEMP 'uipreview'
        # 必须 --no-incremental：预览器链接的是**外部**文件（Gfx.cs、
        # PanelHost.cs、UiFonts.cs …），改完还原之后普通的增量构建察觉不到，
        # 跑出来还是上一次的二进制。已经因此误判过两次"修复没生效"。
        #
        # **构建失败必须判红，不能把输出丢掉。** 原先这里写的是
        # `| Out-Null`，于是预览器编译不过时后面 --no-build 去跑一个
        # 不存在的 exe，报的是"系统找不到指定的文件"——把"代码写错了"
        # 伪装成"环境有问题"，排查方向整个带偏（这次就撞上了）。
        $buildOut = & dotnet build -c Release -v q --nologo --no-incremental 2>&1
        $previewBuildExit = $LASTEXITCODE
        $buildErrs = @($buildOut | Select-String -Pattern 'error CS')
        if ($previewBuildExit -ne 0) {
            Write-Host "  ✗ 预览器 dotnet build 退出码 $previewBuildExit" -ForegroundColor Red
            $buildOut | Select-Object -Last 12 | ForEach-Object { Write-Host ('      ' + $_) -ForegroundColor DarkGray }
            $script:fail++
            Pop-Location
            return
        } elseif ($buildErrs.Count -gt 0) {
            $buildErrs | Select-Object -Unique -First 8 | ForEach-Object {
                Write-Host ('  ✗ 预览器编译不过：' + $_.Line.Trim()) -ForegroundColor Red
            }
            $script:fail++
            Pop-Location
            return
        }
        $out = & dotnet run -c Release -v q --no-build -- $outDir --click 2>&1
        $previewRunExit = $LASTEXITCODE
        Pop-Location
        $lines = $out
        $bad = @($lines | Where-Object { $_ -match '^\s+✗' })
        $good = @($lines | Where-Object { $_ -match '^\s+✓' })
        foreach ($g in $good) { Write-Host ('  ' + $g.Trim()) -ForegroundColor DarkGray }
        foreach ($b in $bad) { Write-Host ('  ' + $b.Trim()) -ForegroundColor Red }
        Write-Host ('  断言 ' + ($good.Count + $bad.Count) + ' 条，失败 ' + $bad.Count)
        if ($previewRunExit -ne 0) {
            Write-Host "  ✗ 预览器 dotnet run 退出码 $previewRunExit" -ForegroundColor Red
            $script:fail++
        }
        if ($bad.Count -gt 0) { $script:fail++ }
        # **0 条断言必须判红。** 这里踩过一次真的：控制台解码用了 OEM 码页，
        # `✓`/`✗` 全变乱码，good/bad 两边都数到 0，闸门印着「失败 0」——
        # 与「全部通过」肉眼无法区分。计数为 0 之前先证明自己真读到了输出，
        # 与 tools\*audit.ps1 里那条判据同一个道理。
        if (($good.Count + $bad.Count) -eq 0) {
            Write-Host '  ✗ 一条断言都没解析到（输出编码或预览器崩溃？）' -ForegroundColor Red
            Write-Host '    以下是原始输出的末尾，用于定位：' -ForegroundColor DarkGray
            $out | Select-Object -Last 15 | ForEach-Object { Write-Host ('      ' + $_) -ForegroundColor DarkGray }
            $script:fail++
        }
    }
}

if (-not $SkipAudits) {
    Step '只读审计（Harmony 形参 / 死代码）' { RunAudits }
}

Step '本仓库工作区干净' {
    # 有未提交改动时跑不出可归因的结论：今天绿、明天红，分不清是代码还是
    # 工作区里的半成品。CI 的 checkout 天然干净；本地这条会拦住「拿脏树当基线」。
    $dirty = @(& git -C $root status --porcelain)
    if ($dirty.Count -gt 0) {
        Write-Host "  ✗ 工作区有未提交改动（$($dirty.Count) 项）" -ForegroundColor Red
        $dirty | Select-Object -First 12 | ForEach-Object { Write-Host ('      ' + $_) -ForegroundColor Red }
        $script:fail++
    } else {
        Write-Host '  ✓ 工作区干净'
    }
}

Step '部署一致性' {
    if ($Ci) {
        Write-Host '  · CI 模式跳过：本机无 Steam 安装，比对没有意义'
        return
    }
    # 模组目录不硬编码：交给 tools\_gameroot.ps1 解析（Get-SrmModsRoot，与 deploy.ps1 同源：
    # 显式参数 → SRM_MODS_ROOT → Mods → UMMMods，判据是「该目录真有模组」）。
    # 加载器实际扫描的是 Mods（2026-11-23 实测，见 _gameroot.ps1 开头），所以这里比对的是游戏真正加载的那份 dll。
    . (Join-Path $root 'tools\_gameroot.ps1')
    $resolved = Get-SrmModsRoot
    $built = Join-Path $root 'SpectreReplay\bin\Release\SpectreReplay.dll'
    $mod = Join-Path $resolved.Root 'SpectreReplay'
    $live = Join-Path $mod 'SpectreReplay.dll'
    Write-Host ('  · 模组目录：' + $resolved.Root + '（来源 ' + $resolved.Source + '）') -ForegroundColor DarkGray
    # 取最后一条**非空**输出：deploy.ps1 结尾是个空行，直接 -Last 1 会拿到
    # 它，看起来像"部署脚本啥也没干"。这里踩过一次，误以为部署失败。
    if (-not $SkipDeploy) {
        # 部署失败（游戏在跑 = dll 被锁）**必须记成一项失败，不能让它抛出来**。
        # 原先直接 & 调用，deploy.ps1 的 throw 会把整个闸门掀掉：
        # 后面「Spectre 未被污染」整段不跑，末尾也没有汇总——
        # 看上去像"闸门崩了"，而不是"部署这一项没过"。
        # 游戏开着是常态，不是异常。
        $d = ''
        try {
            $deployOutput = @(& powershell -NoProfile -ExecutionPolicy Bypass `
                -File (Join-Path $root 'tools\deploy.ps1') -Config Release 2>&1)
            $deployExitCode = $LASTEXITCODE
            $d = $deployOutput |
                Where-Object { $_.ToString().Trim() } | Select-Object -Last 1
            Write-Host ('  ' + $d)
            if ($deployExitCode -ne 0) {
                throw "deploy.ps1 exited with code $deployExitCode"
            }
        } catch {
            Write-Host ('  ✗ 部署失败：' + $_.Exception.Message) -ForegroundColor Red
            Write-Host '    （游戏在跑时 dll 被锁，先关掉再部署）' -ForegroundColor DarkGray
            $script:fail++
        }
    }
    $builtAdapter = Join-Path $root 'SpectreReplay.Loader.UMM\bin\Release\SpectreReplay.Loader.UMM.dll'
    $liveAdapter = Join-Path $mod 'SpectreReplay.Loader.UMM.dll'
    $builtManifest = Join-Path $root 'SpectreReplay\info.json'
    $liveManifest = Join-Path $mod 'info.json'
    foreach ($artifact in @(
        @{ Name = 'UMM adapter'; Built = $builtAdapter; Live = $liveAdapter },
        @{ Name = 'UMM manifest'; Built = $builtManifest; Live = $liveManifest }
    )) {
        if (-not (Test-Path -LiteralPath $artifact.Built -PathType Leaf)) {
            Write-Host "  ✗ $($artifact.Name) 构建产物不存在" -ForegroundColor Red
            $script:fail++
        } elseif (-not (Test-Path -LiteralPath $artifact.Live -PathType Leaf)) {
            Write-Host "  ✗ 已部署的 $($artifact.Name) 不存在" -ForegroundColor Red
            $script:fail++
        } else {
            $builtHash = (Get-FileHash -LiteralPath $artifact.Built -Algorithm SHA256).Hash
            $liveHash = (Get-FileHash -LiteralPath $artifact.Live -Algorithm SHA256).Hash
            if ($builtHash -eq $liveHash) {
                Write-Host "  ✓ 已部署的 $($artifact.Name) 与构建产物一致"
            } else {
                Write-Host "  ✗ 已部署的 $($artifact.Name) 与构建产物不一致" -ForegroundColor Red
                $script:fail++
            }
        }
    }
    if (-not (Test-Path $built)) {
        Write-Host '  ✗ 构建产物不存在' -ForegroundColor Red
        $script:fail++
    } elseif (-not (Test-Path $live)) {
        Write-Host '  ✗ 线上 dll 不存在' -ForegroundColor Red
        Format-SrmModsDiagnosis | ForEach-Object { Write-Host ('    ' + $_) -ForegroundColor DarkGray }
        $script:fail++
    } elseif ((Get-FileHash $built -Algorithm SHA256).Hash -eq (Get-FileHash $live -Algorithm SHA256).Hash) {
        Write-Host '  ✓ 线上 dll 与构建产物一致'
        # 这里原有一条「.cache 残留 ⇒ 游戏可能仍加载旧版本」的告警，2026-10-25
        # 实测证明前提是错的，已移除：9 个模组的 .cache 与对应 dll 逐字节相同，
        # 且 UnityModManager.dll 里没有任何 ".cache" 字符串。
        # 详见 tools\deploy.ps1 里那段更正说明。真正的「改了没反应」通常是
        # 部署目录不对（tools\_gameroot.ps1）或游戏没重启。
    } else {
        Write-Host '  ✗ 线上 dll 与构建产物不一致（没部署？）' -ForegroundColor Red
        $script:fail++
    }
}

Step 'Spectre 未被污染' {
    if ($Ci) {
        Write-Host '  · CI 模式跳过：检查的是本机那份上游工作区，CI 里不存在'
        return
    }
    $upstream = $env:SPECTRE_UPSTREAM
    if ([string]::IsNullOrWhiteSpace($upstream)) {
        $upstream = 'D:\Projects\Spectre'
    }
    if (-not (Test-Path -LiteralPath $upstream)) {
        Write-Host "  ✗ 上游工作区不存在：$upstream（设置 SPECTRE_UPSTREAM 或重新克隆）" -ForegroundColor Red
        $script:fail++
        return
    }
    Push-Location -LiteralPath $upstream
    # 只看**已跟踪**文件的改动（git status 的第一列非 ??）。
    #
    # 原先用 `status --porcelain` 全量判定，结果被未跟踪目录误伤：
    # .zcode/ 下出现了别人留下的反编译产物（第三方库，不是我们的代码），
    # 于是闸门报"绝不该动它"——而 Spectre 的源码一个字节都没变。
    #
    # 判据仍然是硬的：只要有任何一个已跟踪文件被改过或被删，就红。
    # 未跟踪目录（?? 前缀）不归我们管，也无权替别人删。
    $dirty = @(& git status --porcelain |
        Where-Object { $_ -notmatch '^\?\?' })
    $untracked = @(& git status --porcelain |
        Where-Object { $_ -match '^\?\?' })
    $head = (& git log --oneline -1)
    Pop-Location
    if ($dirty.Count -gt 0) {
        Write-Host '  ✗ Spectre 有已跟踪文件被改动——绝不该动它' -ForegroundColor Red
        foreach ($d in $dirty) { Write-Host "      $d" -ForegroundColor Red }
        $script:fail++
    } else {
        $note = if ($untracked.Count -gt 0) {
            "（有 $($untracked.Count) 个未跟踪目录，非本工程产物，不计）"
        } else { '' }
        Write-Host "  ✓ 已跟踪文件干净$note（$head）"
    }
}

Write-Host ''
if ($fail -eq 0) {
    Write-Host '全部通过' -ForegroundColor Green
} else {
    Write-Host "$fail 项不通过" -ForegroundColor Red
}
exit $fail
