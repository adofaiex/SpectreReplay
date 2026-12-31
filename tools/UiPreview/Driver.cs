// 离线验证（移植 Spectre 后）：只验不碰引擎的纯逻辑层。
//   · LocCheck      文案表完整性
//   · HardTextCheck 用户可见中文有没有写死
//   · ReplayCheck   回放文件格式往返（Encoder/Decoder 真实源码）
// 界面的数据层/回放语义随 Spectre 移植走 SpectrePatchHub 补丁链，
// 离线闸门不再逐条复刻引擎内部（那是 Spectre 已验过的）。
using System;
using System.IO;

namespace UiPreview
{
    internal static class Driver
    {
        // 主项目目录：从**程序集位置**向上找，取同时含 SpectreReplay/ 与 tools/ 的目录。
        // 老实现按 `Path.GetFullPath(@"..\..\SpectreReplay")` 从**工作目录**推导，只在
        // cwd 恰好是 tools/UiPreview 时成立——在仓库根 `dotnet run --project tools/UiPreview`
        // 会把根算成 <盘>:\SpectreReplay，第一个按文件扫描的检查直接
        // DirectoryNotFoundException 炸掉整套。向上找则与 cwd、输出路径深度
        // （bin\Debug|Release\net10.0-windows\）都无关。
        internal static readonly string ProjectDir = FindProjectDir();

        private static string FindProjectDir()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "SpectreReplay"))
                    && Directory.Exists(Path.Combine(dir.FullName, "tools")))
                    return Path.Combine(dir.FullName, "SpectreReplay");
            }
            throw new InvalidOperationException(
                "找不到项目根：从 \"" + AppContext.BaseDirectory
                + "\" 向上没有同时含 SpectreReplay/ 与 tools/ 的目录");
        }

        internal static int Run(string outDir, string[] args)
        {
            int locFail = LocCheck.Run(LocCheck.CollectUsedKeys());
            int hardFail = HardTextCheck.Run(
                ProjectDir);
            int replayFail = ReplayCheck.Run();
            int encMatrixFail = EncoderMatrixCheck.Run().Failed;
            int timelineFail = ReplayTimelineCheck.Run();
            int analyzerIdentityFail = AnalyzerIdentityCheck.Run();
            int wavFail = WavRoundTripCheck.Run();
            int runtimeFail = LocRuntimeCheck.Run();
            int portedFail = PortedCompletenessCheck.Run(
                ProjectDir);
            int shapeFail = UiLogicShapeCheck.Run(
                ProjectDir);
            int effectSnapshotFail = EffectRemoverSnapshotCheck.Run().Failed;
            int cpuRetryFail = CpuRetryCheck.Run().Failed;
            int hdrProbeFail = HdrProbeCheck.Run().Failed;
            int tenBitFail = TenBitCheck.Run().Failed;
            int hdr10Fail = Hdr10Check.Run().Failed;
            int overlayFilterFail = OverlayFilterCheck.Run().Failed;
            int writeSafetyFail = WriteSafetyCheck.Run().Failed;
            int missingKeyFail = MissingRuntimeKeyCheck.Run(
                ProjectDir);
            int keybdFail = KeybdSoundTickCheck.Run(
                ProjectDir);
            int cfgFail = ConfigMigrationCheck.Run(
                ProjectDir);
            int patchFail = PatchTargetCheck.Run(
                ProjectDir);
            int reflectFail = ReflectionTargetCheck.Run(
                ProjectDir);
            // LevelProbeCheck 记录三次错判据的历史 + 钉住"移植后仍用场景名"。
            // 它曾是一份从未注册的孤儿检查（存在但一次都不跑）——
            // 所以任何 *.cs 加进 tools\UiPreview 后，必须在这里登记，
            // 否则它既不跑也不会有人发现。
            int levelFail = LevelProbeCheck.Run();
            int xthreadFail = CrossThreadFieldCheck.Run(
                ProjectDir);
            int cryptoFail = ReplayCryptoCheck.Run(
                ProjectDir);
            int enumFail = EnumParseGuardCheck.Run(
                ProjectDir);
            int loadMarkerFail = LoadMarkerCheck.Run(
                ProjectDir);
            int loaderAdapterFail = LoaderAdapterCheck.Run(
                ProjectDir);
            int locFallbackFail = LocFallbackCheck.Run(
                ProjectDir);
            int locLangFail = LocLanguageCheck.Run(
                ProjectDir);
            int pinStateFail = PinStateCheck.Run(
                ProjectDir);
            int injectFail = InstanceInjectionCheck.Run(
                ProjectDir);
            int logPrefixFail = LogPrefixCheck.Run(
                ProjectDir);
            int scatterFail = HitScatterMathCheck.Run();
            // 鼠标指针合成：没有异常的那类缺陷——指针不出现、画反、上下颠倒，
            // 只有翻成片才发现，所以拿真源码往 byte[] 上真画一遍再验像素。
            int cursorFail = CursorOverlayCheck.Run();
            // 指针轨迹：尾部可选段的兼容矩阵（无段/未知尾部/版本上界/count 防护）
            // 与按歌曲时间取样（插值/夹取/倒计时负区间）——兼容路径断了在游戏里
            // 毫无症状，只有成片里指针消失/跳回才看得到，必须离线钉住。
            int cursorTrackFail = CursorTrackCheck.Run();
            // 嵌入键盘音：容器段（与轨迹共存的回退位置、段版本/长度上界）
            // 与压缩编解码（压缩率、时长守恒、导出 wav 头自洽、畸形输入不 OOM）。
            // 这一段的缺陷在游戏里全都没有异常，只表现为「没声音」，必须离线钉住。
            int keybdAudioFail = KeybdAudioCheck.Run();
            // 逐份回放的键盘音覆盖值（音量/偏移/静音）：尾部可选段的「不写段」「与音频
            // 共存」「无音频仍可读」三种布局 + 版本上界 + 垃圾尾部。这些缺陷在游戏里
            // 一律不抛异常，只表现为音量/静音突然不对，必须离线钉住。
            int keybdPrefsFail = KeybdPrefsCheck.Run();
            // 跨平台回放输入：非 Windows / 未聚焦时 SendInput 完全没有用，
            // 而这条链最弱的环（holdKeys 里是不是真实键、去重条件对不对）
            // 只会在实机上暴露。离线钉住它的接线形状。
            int crossInputFail = CrossPlatformInputCheck.Run(
                ProjectDir);
            int saveToastFail = SaveToastOnceCheck.Run(
                ProjectDir);
            // Steam 云生命周期：退出链 OnQuitting → FlushConfig 会在 Steam 上下文
            // 已被游戏 Shutdown 之后上传（_RE 工程编辑器退出实测崩进程，原生栈）。
            // 三处接线（退出先失能再落盘 / 装配重置探测 / 失能是持久标志）断在
            // 游戏里毫无托管异常——直接原生访问违例，必须离线钉住形状。
            int cloudFail = CloudLifecycleCheck.Run(
                ProjectDir);
            // 调试开关曾经只搬了读取点、没搬开关（五个字段恒为 false）。现在按
            // 「不持久化 + 必须改源码才显示分区」接线，判据钉住别退化回配置项。
            int debugFail = DebugSwitchCheck.Run(
                ProjectDir);
            // 音画偏移：mux 侧 -itsoffset 注入分支、跟随校准的快照语义、
            // 设置项四件套与抢救命令同参 —— 缺陷只在成片里可见（音频提前），
            // 离线钉住接线形状。
            int muxOffsetFail = MuxOffsetCheck.Run(
                ProjectDir);
            // 回放按键查询 API（SpectreAPI 的 KeyViewer 拉取接口）：成员名是
            // 软依赖 mod 的反射探测面，事件接线与 never-null 契约断在游戏里
            // 毫无异常（调用方静默收不到键）。离线钉住源码形状。
            int apiSurfaceFail = ApiSurfaceCheck.Run(
                ProjectDir);
            // ReplayInput 推桥（跨 KV 通用约定，按类型名扫描程序集发现目标）：
            // 受控模式只认显式 ReplayInput 调用，桥断在游戏里毫无异常
            // （KV 全程不亮 / 结束后卡死在受控模式）。离线钉住五处接线与通用扫描。
            int rkBridgeFail = ReplayInputBridgeCheck.Run(
                ProjectDir);
            // 补丁失败账本必须随装配复位：不复位则「补丁没挂上」的常驻行会跨会话残留
            // （审计 P1-2）。缺陷在游戏里毫无异常，只表现为设置页显示着上次的失败数。
            int ledgerFail = PatchLedgerCheck.Run(
                ProjectDir);
            // info.json 的 GameVersion 必须与 AGENT.md 的「游戏基线」一致（审计 P1-4）：
            // UMM 按这个字段做版本匹配/提示，写错时构建与闸门全绿、只有玩家看到「版本不符」。
            int verBaseFail = VersionBaselineCheck.Run(
                ProjectDir);
            // 回放命中推进兜底（2026-11-19 Atohs Strict 卡死）：重判窗口比录制时窄时，
            // 录制认为成立的一击必须仍然成立，否则砖块不推进、泵永久卡住。纯算术
            // 落在 HitAdvanceGuard 里，这里拿真源码跑断言（不是复刻公式）。
            int advanceGuardFail = HitAdvanceGuardCheck.Run();
            // 分布图缓存必须随样本与窗口更新。
            int timingContextFail = ReplayTimingContextCheck.Run(
                ProjectDir);
            int reviewRegressionFail = ReviewRegressionCheck.Run();
            int lifecycleRegressionFail = LifecycleRegressionCheck.Run();
            int boundaryRegressionFail = BoundaryRegressionCheck.Run();
            int orphanFail = PortedCompletenessCheck.NoOrphanChecks(
                ProjectDir);
            int total = locFail + hardFail + replayFail + encMatrixFail + timelineFail + analyzerIdentityFail + wavFail + runtimeFail + portedFail + shapeFail + effectSnapshotFail + cpuRetryFail + hdrProbeFail + tenBitFail + hdr10Fail + overlayFilterFail + writeSafetyFail + missingKeyFail + keybdFail + cfgFail + patchFail + reflectFail + levelFail + xthreadFail + cryptoFail + enumFail + loadMarkerFail + loaderAdapterFail + locFallbackFail + locLangFail + pinStateFail + injectFail + logPrefixFail + scatterFail + cursorFail + cursorTrackFail + keybdAudioFail + keybdPrefsFail + crossInputFail + saveToastFail + cloudFail + debugFail + muxOffsetFail + apiSurfaceFail + rkBridgeFail + ledgerFail + verBaseFail + advanceGuardFail + timingContextFail + orphanFail;
            total += reviewRegressionFail;
            total += lifecycleRegressionFail;
            total += boundaryRegressionFail;
            total += EffectSaveGuardCheck.Run();
            total += UiToolRepairCheck.Run();
            total += AuditFixCheck.Run();
            total += ReplayInputRepairCheck.Run();
            total += EffectRestoreCheck.Run();
            total += SessionRepairCheck.Run(ProjectDir);
            total += AsyncRepairCheck.Run();
            total += RenderRepairCheck.Run();
            total += ReadbackLifetimeCheck.Run();
            total += RenderPipelineCheck.Run();
            total += RenderPipelineSetupCheck.Run();
            total += EffectEditorLifetimeCheck.Run();
            total += DecorationPlaceholderCheck.Run();
            total += AudioRepairCheck.Run();
            total += ReplayFixCheck.Run();
            total += ShippingCoreCheck.Run();
            total += ShippingCloudCheck.Run();
            total += ShippingReplayCheck.Run();
            total += ShippingRenderCheck.Run();
            total += ShippingUiCheck.Run();
            total += AuditHardeningCheck.Run();
            total += AuditLifecycleCheck.Run();
            total += AuditAsyncCloudCheck.Run();
            total += RenderFeatureCheck.Run();
            total += RenderWindowCheck.Run();
            total += RenderOutputCheck.Run();
            total += RenderPresetCheck.Run();
            total += RenderControlCheck.Run();
            total += RenderJobBoundaryCheck.Run();
            total += RenderFrameTimingCheck.Run();
            total += RunSwarmRepairs();
            Console.WriteLine();
            Console.WriteLine(total == 0
                ? "  全部通过"
                : $"  {total} 项不通过");
            return total;
        }

        private static int RunSwarmRepairs()
        {
            int failed = SwarmReplayRepairCheck.Run(ProjectDir);
            failed += SwarmLifecycleRepairCheck.Run(ProjectDir);
            failed += SwarmToolRepairCheck.Run(ProjectDir);
            failed += SwarmRenderRepairCheck.Run();
            return failed;
        }

        private static int RunRenderFollowup(string group)
        {
            int fail = 0;
            if (group == "all" || group == "lifecycle")
            {
                fail += CpuRetryCheck.Run().Failed;
                fail += RenderControlCheck.Run();
                fail += RenderJobBoundaryCheck.Run();
            }
            if (group == "all" || group == "bga") fail += RenderFeatureCheck.RunBgaOffline();
            if (group == "all" || group == "output") fail += RenderOutputCheck.Run();
            if (group == "all" || group == "presets") fail += RenderPresetCheck.Run();
            if (group == "all" || group == "compat")
            {
                fail += AnalyzerIdentityCheck.Run();
                fail += AuditHardeningCheck.Run();
                fail += AuditLifecycleCheck.Run();
                fail += AuditAsyncCloudCheck.Run();
                fail += AudioRepairCheck.Run();
                fail += ReviewRegressionCheck.Run();
                fail += EffectRemoverSnapshotCheck.Run().Failed;
                fail += WriteSafetyCheck.Run().Failed;
                fail += ShippingReplayCheck.Run();
                fail += ShippingRenderCheck.Run();
                fail += ShippingCloudCheck.Run();
                fail += LifecycleRegressionCheck.Run();
            }
            return fail;
        }

        internal static int Main(string[] args)
        {
            int exit = RunMain(args);
            // Mutation verdicts must distinguish completed assertions from a process
            // that printed a few successes and then crashed. Exceptions emit no marker.
            Console.WriteLine("SRM_CHECK_COMPLETE exit=" + exit);
            return exit;
        }

        private static int RunMain(string[] args)
        {
            if (args.Length == 1 && args[0] == "--swarm-repairs")
                return RunSwarmRepairs();
            if (args.Length == 3 && args[0] == "--hold-mux-staging")
                return RenderOutputCheck.HoldStaging(args[1], args[2]);
            if (args.Length == 1 && args[0] == "--render-window")
                return RenderWindowCheck.Run();
            if (args.Length == 1 && args[0] == "--shipping-ui")
                return ShippingUiCheck.Run();
            if (args.Length == 1 && args[0] == "--replay-input")
                return ShippingReplayCheck.RunInput();
            if (args.Length == 1 && args[0] == "--record-input")
                return ReplayInputRepairCheck.Run() + AsyncRepairCheck.Run();
            if (args.Length == 1 && args[0] == "--key-sounds")
                return ReplayFixCheck.Run() + ShippingCoreCheck.Run() + ShippingRenderCheck.Run() + ReadbackLifetimeCheck.Run();
            if (args.Length == 1 && args[0] == "--replay-fixes")
                return ReplayFixCheck.Run() + ShippingReplayCheck.Run() + RenderFeatureCheck.Run() + AudioRepairCheck.Run();
            if (args.Length == 1 && args[0] == "--render-pipeline")
                return RenderPipelineCheck.Run() + ReadbackLifetimeCheck.Run() + RenderPipelineSetupCheck.Run();
            if (args.Length == 1 && args[0] == "--jrp-compat")
                return JrpCompatCheck.Run();
            if (args.Length == 1 && args[0] == "--audit-fixes")
                return AuditFixCheck.Run() + CursorTrackCheck.Run() + LifecycleRegressionCheck.Run()
                    + ShippingCloudCheck.Run() + ReplayFixCheck.Run()
                    + ReplayInputRepairCheck.Run() + EffectRestoreCheck.Run() + RenderFeatureCheck.RunLifecycleFixes();
            if (args.Length == 1 && args[0] == "--cloud-download-cancellation")
                return ShippingCloudCheck.RunDownloadCancellation(ProjectDir);
            if (args.Length == 1 && args[0] == "--practice-length")
                return ReplayCheck.PracticeLengthTail();
            if (args.Length == 1 && args[0] == "--decoration-placeholders")
                return DecorationPlaceholderCheck.Run();
            if (args.Length > 0 && args[0] == "--render-followup") return RunRenderFollowup("all");
            if (args.Length == 2 && args[0] == "--render-group")
            {
                if (args[1] != "lifecycle" && args[1] != "bga" && args[1] != "output"
                    && args[1] != "presets" && args[1] != "compat")
                    throw new ArgumentException("Unknown offline render group: " + args[1]);
                return RunRenderFollowup(args[1]);
            }
            if (args.Length > 1 && args[0] == "--inspect")
            {
                var files = new string[args.Length - 1];
                Array.Copy(args, 1, files, 0, files.Length);
                return OfflineInspect.Run(files);
            }
            return Run(args.Length > 0 ? args[0] : "preview", args);
        }
    }
}
