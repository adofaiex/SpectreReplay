using System;
using System.IO;
using HarmonyLib;
using UnityEngine;
using SpectreReplay.Loader;
using SpectreReplay.PatchShared;
using SpectreReplay.Features.Replay;

namespace SpectreReplay
{
    /// <summary>
    /// 入口：装配录制/回放/视频渲染三大功能族的补丁与界面回调。
    /// Initialize 只做最轻的事（配置/文案/界面回调），重活全在 Toggle。
    /// </summary>
    public static class Main
    {
        private const string ActiveLoaderKey = "SpectreReplay.ActiveLoader";
        private static readonly object LoaderLock = new object();
        private static bool initialized;

        public static IModLoaderHost Loader { get; private set; }
        public static bool IsEnabled { get; private set; }

        public static bool Initialize(IModLoaderHost loader)
        {
            if (loader == null) throw new ArgumentNullException(nameof(loader));
            lock (LoaderLock)
            {
                if (initialized)
                {
                    if (ReferenceEquals(Loader, loader)) return true;
                    loader.LogWarning("[SpectreReplay] 已由 " + Loader.LoaderName + " 初始化，忽略重复的 " + loader.LoaderName + " 入口。");
                    return false;
                }

                string activeLoader = AppDomain.CurrentDomain.GetData(ActiveLoaderKey) as string;
                if (!string.IsNullOrEmpty(activeLoader))
                {
                    loader.LogWarning("[SpectreReplay] 当前进程已由 " + activeLoader + " 加载，忽略重复入口。");
                    return false;
                }

                if (string.IsNullOrWhiteSpace(loader.Path) || !System.IO.Directory.Exists(loader.Path))
                    throw new InvalidOperationException("Mod loader returned an invalid mod directory: " + loader.Path);

                Loader = loader;
                initialized = true;
                AppDomain.CurrentDomain.SetData(ActiveLoaderKey, loader.LoaderName);
            }

            UnityEngine.Debug.Log("[SpectreReplay] Initialize() via " + loader.LoaderName);
            try
            {
                // 必须早于载入/归一化：Settings.check 可能先把默认配置写出来。
                Features.Cloud.CloudReplay.CaptureStartupConfigState(Path.Combine(loader.Path, "Configs.json"));
                try
                {
                    ConfigManager.LoadConfigs(Path.Combine(loader.Path, "Configs.json"));
                    Settings.check(loader.Path);
                }
                finally { Features.Cloud.CloudReplay.CompleteStartupConfigInitialization(); }
                WavLoader.reset();
                Ui.Timeline.TimelineOverlay.Ensure();

                loader.BindCallbacks(new ModLoaderCallbacks
                {
                    Toggle = OnToggle,
                    SettingsGUI = Ui.OnGui.OnUmmOpen,
                    SettingsShown = Ui.OnGui.OnShow,
                    SettingsHidden = Ui.OnGui.OnHide,
                    SettingsSaved = Ui.OnGui.OnSave
                });
                // 退出时补上拖动滑条期间被推迟的落盘（见 Pages.Commit）。
                // 少了这一步，拖完滑条直接退游戏会丢掉这次改动。
                Application.wantsToQuit -= ReplaySaveShutdown.WantsToQuit;
                Application.wantsToQuit += ReplaySaveShutdown.WantsToQuit;
                Application.quitting -= OnQuitting;
                Application.quitting += OnQuitting;
                return true;
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogError("[SpectreReplay] 加载失败：" + ex);
                try { loader.LogError("[SpectreReplay] 加载失败：" + ex); } catch { }
                Application.wantsToQuit -= ReplaySaveShutdown.WantsToQuit;
                Application.quitting -= OnQuitting;
                lock (LoaderLock)
                {
                    Loader = null;
                    initialized = false;
                    AppDomain.CurrentDomain.SetData(ActiveLoaderKey, null);
                }
                throw;
            }
        }

        public static bool SetEnabled(bool enabled)
        {
            if (!initialized) return false;
            return OnToggle(enabled);
        }

        public static bool Shutdown()
        {
            if (!initialized) return true;
            if (IsEnabled && !OnToggle(false)) return false;

            Application.wantsToQuit -= ReplaySaveShutdown.WantsToQuit;
            Application.quitting -= OnQuitting;
            lock (LoaderLock)
            {
                Loader = null;
                initialized = false;
                IsEnabled = false;
                AppDomain.CurrentDomain.SetData(ActiveLoaderKey, null);
            }
            return true;
        }

        // MelonLoader ignores the outcome of OnDeinitializeMelon and unregisters
        // the mod anyway. Unlike a UMM toggle, this path must always release the
        // shared loader marker, while making one last attempt to preserve save safety.
        public static bool ShutdownForMelonUnload()
        {
            if (!initialized) return true;

            bool saveProtectionReady = true;
            bool emergencySaveGuardInstalled = false;
            try
            {
                if (IsEnabled) saveProtectionReady = Teardown(forceForLoaderUnload: true);
            }
            catch (Exception ex)
            {
                saveProtectionReady = false;
                UnityEngine.Debug.LogError("[SpectreReplay] MelonLoader forced shutdown failed: " + ex);
                try
                {
                    Features.EffectRemover.EffectRemover.PrepareForForcedUnload();
                    saveProtectionReady = true;
                    emergencySaveGuardInstalled = true;
                    UnityEngine.Debug.LogWarning("[SpectreReplay] Installed the emergency save guard after forced shutdown failed.");
                }
                catch (Exception guardError)
                {
                    UnityEngine.Debug.LogError("[SpectreReplay] Emergency save guard installation failed: " + guardError);
                    try
                    {
                        saveProtectionReady = RetainEffectRemoverSaveProtectionForMelonUnload();
                    }
                    catch (Exception retentionError)
                    {
                        UnityEngine.Debug.LogError("[SpectreReplay] Could not retain existing save protection during forced shutdown: " + retentionError);
                    }
                }
                try
                {
                    if (emergencySaveGuardInstalled) SpectrePatchHub.UnpatchAll();
                }
                catch (Exception hubError)
                {
                    UnityEngine.Debug.LogError("[SpectreReplay] Could not finish patch cleanup during forced shutdown: " + hubError);
                }
                try
                {
                    PatchManager.UnpatchAll();
                }
                catch (Exception patchManagerError)
                {
                    UnityEngine.Debug.LogError("[SpectreReplay] Could not remove manual patches during forced shutdown: " + patchManagerError);
                }
            }
            finally
            {
                Application.wantsToQuit -= ReplaySaveShutdown.WantsToQuit;
                Application.quitting -= OnQuitting;
                lock (LoaderLock)
                {
                    Loader = null;
                    initialized = false;
                    IsEnabled = false;
                    AppDomain.CurrentDomain.SetData(ActiveLoaderKey, null);
                }
            }
            return saveProtectionReady;
        }

        public static void Log(string message)
        {
            try { Loader?.Log(message); } catch { }
            UnityEngine.Debug.Log(message);
        }

        /// <summary>进程退出前的最后一道落盘。只做能做的：写配置文件。</summary>
        private static void OnQuitting()
        {
            Features.VideoRender.VideoRender.Installed = false;
            try
            {
                // **云同步必须先失能再落盘，顺序不能反。** 退出时序里游戏自己的
                // SteamClient.Shutdown()（scrController.OnApplicationQuit）跑在
                // Application.quitting 之前（编辑器 ExitPlayMode 崩溃栈实证），
                // 此时模组缓存的 RemoteStorage 句柄已经悬空；FlushConfig 会触发
                // 配置上传，拿悬空句柄调 FileWrite 是原生访问违例，try/catch
                // 拦不住，整个进程跟着崩。失能后 OnConfigSaved 见 Ready=false
                // 静默早退，本地照写；退出瞬间的写入本来也赶不上 Steam 客户端
                // 的批量上传，下次会话第一次写盘会全量补传。
                Features.VideoRender.RenderControl.Uninstall();
                Features.Cloud.CloudReplay.PrepareForExit();
                Ui.OnGui.FlushConfig();
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning("[SpectreReplay] 退出落盘失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 关闭模组或启用失败时的统一收尾。**必须幂等**：OnToggle(true) 的 catch
        /// 会调用它，之后 UMM 还可能再发一次 OnToggle(false)。
        /// 每一步都单独 try：某一步抛异常不能阻断后面的补丁卸载/线程停止。
        /// </summary>
        private static bool Teardown(bool forceForLoaderUnload = false)
        {
            bool renderWasInstalled = Features.VideoRender.VideoRender.Installed;
            bool saveProtectionReady = true;
            bool preserveCoreSavePatches = false;
            Features.VideoRender.VideoRender.Installed = false;
            Features.Cloud.CloudReplay.CancelStartupRestore();
            // 关模组等于设置页没了：把拖动期间攒下的改动先写掉
            try { Ui.OnGui.FlushConfig(); }
            catch (Exception ex) { UnityEngine.Debug.LogWarning("[SpectreReplay] 收尾时落盘失败：" + ex.Message); }

            // **先把在跑的回放/录制/渲染收场，再拆补丁。** 关模组不是关一个开关：
            // ReplayPlayer.Stop 才是「还原难度与 noFail、把键盘交还玩家」的唯一路径。
            // 跳过它，玩家会被留在录像的判定模式里，而 CachedDifficulty 还攥着
            // 他的原值——下次装弹再 Stop 时会把泄漏值当成原值写回，玩家真正的
            // 设置就永久丢了。StopRecording 同理：is_recording 翻假后没人收，
            // 这份录制再也不会被保存。CancelRender 让渲染作业自己走收尾，
            // 否则它会带着钉扎时钟继续跑，而它依赖的补丁马上就不在了。
            // 三步都自带「没在跑就早退」的守卫，空闲时关模组只是三次空调用。
            try { SpectreState.PlayActions.StopPlaying(); }
            catch (Exception ex) { UnityEngine.Debug.LogWarning("[SpectreReplay] 收尾时停止回放失败：" + ex.Message); }
            try { SpectreState.PlayActions.StopRecording(); }
            catch (Exception ex) { UnityEngine.Debug.LogWarning("[SpectreReplay] 收尾时停止录制失败：" + ex.Message); }
            try { Features.Replay.ManualSaveHotkey.Reset(); }
            catch (Exception ex) { UnityEngine.Debug.LogWarning("[SpectreReplay] 收尾时复位手动保存热键失败：" + ex.Message); }
            try { Features.VideoRender.VideoRender.CancelRender(); }
            catch (Exception ex) { UnityEngine.Debug.LogWarning("[SpectreReplay] 收尾时取消渲染失败：" + ex.Message); }

            // 原地编辑会阻止快照回滚。必须先把残留谱面的保存保护交接给独立 owner，
            // 交接失败时保留普通补丁并拒绝禁用，不能只靠禁用按钮挡 Ctrl+S。
            if (!Features.EffectRemover.EffectRemover.TryPrepareForDisable())
            {
                if (forceForLoaderUnload)
                {
                    try
                    {
                        Features.EffectRemover.EffectRemover.PrepareForForcedUnload();
                        UnityEngine.Debug.LogWarning("[SpectreReplay] MelonLoader cannot cancel unregister; the emergency save guard will remain active.");
                    }
                    catch (Exception ex)
                    {
                        UnityEngine.Debug.LogError("[SpectreReplay] MelonLoader cannot cancel unregister and the emergency save guard failed: " + ex);
                        preserveCoreSavePatches = true;
                        saveProtectionReady = RetainEffectRemoverSaveProtectionForMelonUnload();
                    }
                }
                else
                {
                    // UMM 拒绝禁用时补丁与控制服务仍在；恢复入口，但收尾回调期间仍须关门。
                    Features.VideoRender.VideoRender.Installed = renderWasInstalled;
                    return false;
                }
            }
            Features.VideoRender.RenderControl.Uninstall();
            Ui.ModernSettingsWindow.Destroy();
            SpectreState.SetGetKeyAsyncEnabled(false);
            if (!preserveCoreSavePatches)
                SpectrePatchHub.UnpatchAll();
            PatchManager.UnpatchAll();
            Features.VideoRender.HdrProbe.Stop();
            MainThread.Uninstall();
            AudioRecorder.StopAllMicrophones();
            Ui.Timeline.TimelineOverlay.Destroy();
            Features.Replay.TimelineController.Clear();
            // 去特效关闭后按当前 LevelData 与原文件路径刷新保存按钮；若当前对象
            // 仍被保护，SaveLevel 与 RDFile 写盘入口都会拦截覆盖。
            try { Features.EffectRemover.EffectRemover.RestoreEditorSaveButtons(); }
            catch (Exception ex) { UnityEngine.Debug.LogWarning("[SpectreReplay] 收尾时恢复编辑器保存按钮失败：" + ex.Message); }
            return saveProtectionReady;
        }

        private static bool RetainEffectRemoverSaveProtectionForMelonUnload()
        {
            SpectrePatchHub.UnpatchAllExcept(
                typeof(Features.EffectRemover.Patch_LevelDataCopySafety),
                typeof(Features.EffectRemover.Patch_EditorLoadGameScene),
                typeof(Features.EffectRemover.Patch_EffectDataSafety));
            return SpectrePatchHub.IsApplied(typeof(Features.EffectRemover.Patch_LevelDataCopySafety))
                && SpectrePatchHub.IsApplied(typeof(Features.EffectRemover.Patch_EffectDataSafety));
        }

        private static bool OnToggle(bool isToggled)
        {
            if (!isToggled)
            {
                bool stopped = Teardown();
                if (stopped) IsEnabled = false;
                return stopped;
            }

            try
            {
                IModLoaderHost loader = Loader;
                if (loader == null) return false;
                Harmony harmony = new Harmony(loader.Id);
                Settings.check(loader.Path);
                PatchManager.Initialize(harmony);
                MainThread.Install();
                // 命令行诊断：--spectre-hdr-probe（2B-0 颜色先导实验）。正常启动不创建对象。
                Features.VideoRender.HdrProbe.TryStart();
                Ui.Timeline.TimelineOverlay.Ensure();
                Features.VideoRender.VideoEncoder.WarmUp();

                SpectrePatchHub.LogTag = "SpectreReplay";
                SpectrePatchHub.Configure(typeof(ADOBase).Assembly,
                    PatchShared.GameVersion.Release, 141, 150);
                SpectrePatchHub.Initialize(typeof(Main).Assembly);
                // KeyViewer 桥接是 PatchManual 挂上去的：补丁会随 Initialize 里的
                // UnpatchAll 一并卸掉，但桥接自己的「已挂接」静态标志不会跟着翻假。
                // 不清它，关开一次模组之后键位显示器就永久失联且无日志（见 Reset 注释）。
                Features.Replay.KeyViewerBridge.Reset();
                // CT 键位桥同理：它的补丁也随 UnpatchAll 卸掉，静态「已安装」
                // 标志不跟着翻假，不在这里复位就会永久失联且无日志。
                Features.Replay.CheryToolsKvBridge.Reset();
                // ReplayInput 契约桥是纯反射直调（无补丁），但「已解析/受控中」的
                // 会话状态同样要在重装配时归零，与另几座桥同一纪律。
                Features.Replay.ReplayInputBridge.Reset();
                // Steam 云探测同理：编辑器 Play 会话之间模组域不重载，上一个
                // Play 留下的接口指针指向已随 SteamClient.Shutdown 销毁的
                // Steam 上下文，不清就是拿悬空句柄开路（见 ResetProbe 注释）。
                Features.Cloud.SteamCloud.ResetProbe();

                // 调试开关。**不持久化、不进配置**：DebugMode 只反映构建类型
                // （编辑器与 Debug 构建为 true），四个行为开关每次装配都复位。
                // 它们是临时排查用具，活在内存里就够；写进配置只会在下次启动
                // 变成「回放播不了 / 提示不弹」却查不到原因。
                // 这四个开关的界面只存在于调试分区，而那个分区还要先改
                // SpectreState.ShowDebugSection 才会显示（默认 false）。
                SpectreState.DebugMode = UnityEngine.Debug.isDebugBuild;
                SpectreState.debug_skip_Verification = false;
                SpectreState.debug_no_encryption = false;
                SpectreState.debug_hide_text = false;
                SpectreState.debug_use_old_hit = false;

                // 回放功能开关（录制/回放/保存/录像共用这一个功能族）
                SpectrePatchHub.SetFeatureToggle(FeatureKeys.Replay, () => Settings.ReplayOn);
                SpectrePatchHub.SetFeatureToggle(FeatureKeys.ReplayManualSave, () => Settings.ReplayOn && Settings.ManualSave);
                SpectrePatchHub.SetFeatureToggle(FeatureKeys.ReplayCancelSave, () => Settings.ReplayOn && Settings.CancelSave);
                SpectrePatchHub.SetFeatureToggle(FeatureKeys.ReplayAsyncInput, () => Settings.ReplayOn && Settings.GetDataFromAsyncInput);
                // 去特效。**必须注册**：未注册的功能其补丁按"关闭"处理且日志告警，
                // 而它的三个补丁分别负责「摘事件 / 禁止存盘 / 刷新按钮」——漏注册时
                // 表现为"开关拨到开、谱面一点没变"，日志里只有一行未注册告警。
                SpectrePatchHub.SetFeatureToggle(FeatureKeys.EffectRemover,
                    () => Settings.EffectRemoverOn);
                // 特殊按键过滤。**必须注册**（同 EffectRemover 的理由）：它的两条补丁
                // 分别接管轮询输入与异步输入两条路径，未注册时按"关闭"处理——
                // 玩家勾了一堆键、回放里照样没有它们，而这个现象与"游戏本来就
                // 不录这些键"一模一样，几乎不可能从界面上追到注册漏了。
                // 谓词要「至少勾了一个键」而不是恒真：这条路径在每帧输入处理上，
                // 没勾键的玩家不该为一个用不到的功能付每帧委托调用的代价。
                SpectrePatchHub.SetFeatureToggle(FeatureKeys.SpecialKeys,
                    () => Settings.ReplayOn
                        && (Settings.AllowedKeyboardSpecialKeys.Count > 0
                            || Settings.AllowedAsyncSpecialKeys.Count > 0));
                SpectrePatchHub.SetFeatureToggle(FeatureKeys.AlwaysShowMaxUsedKeys,
                    () => Settings.AlwaysShowMaxUsedKeys);
                SpectrePatchHub.SetFeatureToggle(FeatureKeys.CrossEraAccuracy,
                    () => Settings.CrossEraAccuracy);
                SpectrePatchHub.SetFeatureToggle(FeatureKeys.DecorationPlaceholders,
                    () => Settings.FixEditorDecorationPlaceholders);
                SpectrePatchHub.Refresh();

                SpectreState.SetGetKeyAsyncEnabled(Settings.ReplayOn && Settings.GetDataFromAsyncInput);
                SpectreState.data = new ReplayData();
                SpectreState.data.Reset();
                SpectreState.PlayActions.SwitchToRecordMode();

                SpectrePatchHub.ShowApplyFailureSummary();
                Features.EffectRemover.EffectRemover.ResumeAfterEnable();
                // 挂失败的补丁还要在设置页**常驻**说一句：通知弹一次就没了，
                // 而玩家往往是"发现某个开关点了没反应"才去翻设置页。
                Ui.OnGui.PatchFailures = SpectrePatchHub.ApplyFailureCount;

                // Steam 云回填：换机器/重装后把云端有、本地没有的回放写回来。
                // 放在最后一步——它只碰磁盘文件，不依赖任何补丁，失败也只记日志。
                // 内部自带开关判断与 try/catch，关模组后再开也只会再扫一次缺失。
                Features.Cloud.CloudReplay.RestoreOnStartup();
                // 只在装配成功时挂上热键监听；禁用会销毁窗口，下次启用必须重建。
                Features.VideoRender.VideoRender.Installed = true;
                Features.VideoRender.RenderControl.Install();
                Features.VideoRender.RenderRecovery.Refresh(Path.Combine(loader.Path, "RenderTemp"));
                Ui.ModernSettingsWindow.Ensure();
                IsEnabled = true;
                return true;
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogError("[SpectreReplay] 装配失败：" + ex);
                // 装配失败不是 UMM 拒绝禁用，不能让收尾的拒绝路径重新放行渲染。
                Features.VideoRender.VideoRender.Installed = false;
                // 启用失败可能发生在补丁/线程/UI 已部分安装之后。必须主动收尾，
                // Loader adapters may not retry a rejected disable callback.
                try { Teardown(); }
                catch (Exception cleanup) { UnityEngine.Debug.LogWarning("[SpectreReplay] 装配失败后的收尾异常：" + cleanup.Message); }
                IsEnabled = false;
                return false;
            }
        }

        public static string[] GetLoadedMods()
        {
            try
            {
                return Loader?.LoadedMods ?? Array.Empty<string>();
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogError("[" + SpectrePatchHub.LogTag + "] 获取模组列表失败: " + ex);
            }
            return Array.Empty<string>();
        }
    }
}
