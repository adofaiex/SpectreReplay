# 离线验证清单

## 异步渲染流水线（2026-12-06）

捕获窗口满或收尾排空时，作业在每次帧末先尝试交付 FIFO 队首。如果同一队首连续等待 5 秒后仍未就绪，作业报告 GPU 回读超时。编码队列满时使用编码器自己的提交超时，每次提交成功就结束该段 `encoder_wait`。完整离线检查的 RB09、RB10、RB11 覆盖慢编码后恢复、捕获及收尾的队首停滞、连续两次编码等待。

- 当前路径仍是 Unity 主线程确定性推进 → 多帧 `AsyncGPUReadback` → FIFO 交付 → 非阻塞有界编码队列 → 后台 ffmpeg 管道写入；没有把 Unity 场景搬到线程池，也不是一边正常游玩一边独立渲染。
- `RenderPipelineBudget` 同时规划在途帧、队列、空闲池，另预留 pending/pump/held/blackout 与 HDR 转换缓冲。8-bit 默认目标 512 MiB，16-bit/HDR 默认目标 768 MiB；若超大尺寸最小工作集高于目标，会在诊断中标记 `minimum_raised=True` 和实际计划上限。不声称限制 Unity RT、GPU staging、驱动、ffmpeg、音频或 GC 尚未回收对象的全进程内存。
- 渲染页复制诊断/日志可见实际尺寸/每像素字节数/HDR 标识、`managed_buffers_mib`、`flight_peak`、`readback_fifo_pending`、`queue_peak_observed`、`readback`、`copy`、`pipe_write`、`readback_wait`、`encoder_wait`。`readback_fifo_pending` 是尚未从 FIFO 交付的回读帧数，包含已经完成但被较早帧阻塞的项，不等于 GPU 上仍在运行的 request 数。每个计时器在同一短锁内更新/读取 count、total、max，格式化不可变快照；不同计时阶段不构成全流水线同一时点的原子快照。回读延迟是提交至完成回调的 CPU 墙钟观测，不是 GPU profiler；管道写入包含 HDR 转换、重复帧和 ffmpeg 背压，不等于实际编码耗时。队列峰值为并发采样值，可能低估。退出记录标记为 `scope=teardown_snapshot; incomplete_operations=excluded`，取消时尚未结束的回读/写入不会计入，不应把零样本或偏低耗时解读为“没有阻塞”。
- 专项：`dotnet run --project tools/UiPreview -- --render-pipeline`。执行真实容量/计时/池源码以及完整生产帧源（GPU/Unity 边界受控），覆盖位深/尺寸/溢出、计时竞争、重复轮询、乱序/过期回读与取消后晚到回调。AP08 仅为源码接线检查，不作为行为验收。
- `RenderPipelineSetupCheck` 还执行生产编码器构造/`Begin()`、连续的作业初始化/尺寸重建/池设置片段及真实诊断/退出快照片段。覆盖 CleanCamera/WholeScreen、8-bit/16-bit/支持的 HDR 组合，断言实际队列和池容量、黑帧长度、重建后的预算身份一致；旧 worker 仍活跃时不得启动替代编码器，尺寸/位深/HDR 不符时明确失败。音频、图形、线程泵和进程启动边界受控，不是完整 `Phases`/`TearDown` 或真实 GPU/ffmpeg 集成测试。
- `MUT-AP01`～`MUT-AP16` 必须命中对应断言（AP14 检查读取去锁，AP16 注入错误池容量）；10-bit 窗口变异 `MUT-10B5` 跟随预算 helper。删除作业里的池设置是等价变异，因为帧源构造时已按同一预算设置容量，不能靠源码接线变红冒充 AP10 行为检出。
- 以上不能证明真实 GPU、音画同步或性能提升。实机验收需同谱面/同编码参数前后对照：1080p 与 4K、WholeScreen/CleanCamera、慢编码器、取消/切场景、帧序/帧数/时长/音画锚点和内存稳定性。代码已按用户请求部署到本机模组目录，但未启动游戏做实机视觉验收；不运行硬件矩阵或硬件 HDR 探针。

跑一遍：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify.ps1
```

四个参数：`-SkipPreview` / `-SkipDeploy`（游戏在跑时 dll 会被锁，
用 `-SkipDeploy` 跳过部署那一节）/ `-SkipAudits`（跳过只读审计那一节）/
`-Ci`（跳过两项依赖本机安装的检查：Steam 部署一致性、上游工作区干净。

> ⚠️ **`-SkipDeploy` 只跳过「部署动作」，不跳过后面的 sha256 比对。** 真没部署过时它必然红，
> 看着像代码坏了。那种机器上要跑绿得用 `-Ci`；语义上正确的做法是「要么真部署一次，
> 要么用 `-Ci`」，别用 `-SkipDeploy` 假装跳过。
> CI 里这两项不是"没部署"就是"目录不存在"，长期假红会淹掉真问题；
> 其余各项在 CI 里照常全跑）。
>
> **2026-10-25 更正上面这条的旧解释。** 它原先写的是「本机从没部署过（`Mods\SpectreReplay` 为空）」，
> 那个诊断是错的，而错的诊断比没有诊断更糟——它让这一项看起来天经地义地该红，于是长期用 `-Ci` 跳过。
>
> **2026-11-23 再更正：当时认为加载器扫的是 `UMMMods`，这个结论已作废。** 游戏日志
> `%USERPROFILE%\AppData\LocalLow\7th Beat Games\A Dance of Fire and Ice\Player.log` 的第一条
> `[Manager] Mods path:` 指向 `<game>\Mods`，并从那里加载了全部模组（13/13，含 SpectreReplay）；
> `UMMMods` 不被加载。原先引用的 `UnityModManager\Log.txt` 在游戏根目录已经不存在，不要再用它判断。
> 因此部署一致性检查比对的，就是游戏实际加载的那份 dll。
>
> - 解析顺序：`-ModsRoot` 参数 → `SRM_MODS_ROOT` 环境变量 → `Mods` → `UMMMods` → 默认 `Mods`。`UMMMods` 只是回退，加载器不加载它。
> - 判据是「该目录下有至少一个 `*\Info.json`」，**不是「目录存在」**：目录存在但没有模组时，加载器看不见它，只判存在会挑中它。
> - `deploy.ps1` / `verify.ps1` / `ffmpeg-probe.ps1` / `convert-probe.ps1` 全部点源引用 `tools\_gameroot.ps1`。
>
> 另：部署后若目录里残留 `SpectreReplay.dll.<pid>.cache*`，闸门现在会**告警**——
> UMM 启动时优先加载那个缓存，缓存没清掉时"dll 已更新、游戏仍跑旧代码"是最难查的形态。

> **控制台输出必须按 UTF-8 解码**，`verify.ps1` 开头已显式设置。
> 2026-10-19 实测过一次：Windows PowerShell 5.1 用 OEM 码页（936/437）
> 读 `dotnet` 的 UTF-8 输出，`✓`/`✗` 全成乱码，闸门印出
> **「断言 0 条，失败 0」**——与全绿肉眼无法区分，整套离线套件等于没跑。
> 现在「0 条断言」本身判红，并贴出原始输出末尾用于定位。

六件事绑成一次判定，任何一项红就返回非零：脚本编码、主项目构建（警告也判红）、
离线验证套件、**只读审计**（6 个离线审计脚本）、本仓库工作区干净、
线上 dll 与构建产物的 sha256 一致、上游 Spectre 工作区干净。
（后两项只在本地跑，`-Ci` 跳过；上游路径优先读 `SPECTRE_UPSTREAM`。）

> **当前打印 713 条断言 0 失败**（2026-11-28 原生输入 tick 状态修复后 `verify.ps1 -Ci` 实跑；Release 0 错误/0 警告、6 项只读审计通过；闸门退出码 1，唯一失败为本轮未提交改动，不宣称干净工作区全绿）。
> 这个数字会随轮次变，引用前先跑一遍 `verify.ps1` 看真实条数。
> **注意它是「✓ 行数」而不是判据数**——`UiLogicShapeCheck` 现有 195 条判据只印 1 行，
> 所以加判据这个数字不变。

## 套件构成

闸门在 `tools\UiPreview`，`Driver.cs` 汇总所有 `*Check.cs`。**新增 .cs 检查文件
会被 `EnableDefaultCompileItems` 自动收进来，但必须在 `Driver.cs` 里登记
`<类名>.Run(...)`**——不登记就是孤儿检查，一次都不跑而闸门只会更绿
（`PortedCompletenessCheck.NoOrphanChecks` 守这件事，变异 `MUT-L2`）。

| 组 | 验的是什么 |
|---|---|
| LocCheck | 页面引用的键在两种语言下都齐；两张表键集合一致；中文/英文都能解析成文案、不返回键名本身 |
| HardTextCheck | 没有被写死的用户可见中文；文案表文件里没有漏网的中文字符串 |
| ReplayCheck | 链接真实 ReplayEncoder/Decoder 的回放格式往返（五种数据形状含巨大 count 被干净拒绝；**巨大 count 必须由 ReadCount 守卫拒、异常消息要核对**——2026-10-19 修，此前用裸 gzip 解新格式，在解压阶段就抛 InvalidDataException 被当成「已拒绝」，MUT-P2 把守卫全短路也照样绿；**⑹ v1 旧回放（41 B 记录）仍能解码**——守卫的最小记录长度必须按段版本取，合并成 42 会让所有 r149 及更早的回放被判「文件损坏」，2026-10-24 加） |
| WavRoundTripCheck | 键盘音 WAV 的写读往返：写侧头部契约**取自真源码**、读侧接受范围覆盖写侧产出、拒 6 种坏头（非 PCM/位深 12,64/声道 0,负/FormatTag 0）、四种合法位深全接受、位深下限常量与判定一致、**写侧多声道必须下混成单声道（⑥，2026-10-19 加）** |
| LocRuntimeCheck | 两个方向：**正向**——被取词的运行时键（`GetLocalizedText` 字面量 + `SetPhase` 第二实参）在全部 14 种语言下都齐；**反向**——表里定义的键必须真有人取，死键即为红（2026-10-17 加，此前表里有 315 个键、真正在用的只有 33 个） |
| PortedCompletenessCheck | 移植搬来的模块都真有调用点：ReplayAnalyzer 显示、DescribeEncoder 降级提示、playback.ready 装弹提示、VideoConverter 入口、**转换目标来自 `Settings.ConvertTarget` 且必须可编辑 + 双向持久化（⑦/⑦b/⑦c）**、回放列表走集中清单且只含新格式两种(⑧/⑧b/⑧c)、键盘音三项有界面入口（⑨a/⑨b）、回放驱动开关有界面入口（⑩/⑩b）、保存目录有界面入口（⑪/⑪b）、**「打开这一关」按钮（⑫/⑫b）+ 编辑器跳转等就绪后定位起始砖（⑬）+ 命中分布图复用缓存（⑭）+ 渲染时钟开关四件齐（⑮a~⑮f）**、**去特效总开关默认关（⑯）+ 中文文案不得把关卡称作存档（⑰）+ 键位重映射有总开关/对照表/写回三步（⑪c~⑪e）**、没有孤儿检查 |
| UiLogicShapeCheck | 界面控制流形状：停止录制不许借用「取消保存」文案、文本框必须**自绘**（不许用内建输入框）且宽度走 Gui.CtrlW、分组边框不许用 GetLastRect、**阻塞式原生目录选择框必须 Defer 到 OnGUI 之外（两个调用点各一条）**、**输入框底色必须比卡片更亮**、**按钮必须传自定义样式 + 滑条必须自绘 + 圆角贴图必须有缓存**（2026-10-12 用户报「UI 还是原生控件」后加的）、**混音轨 Render 容器必须精确**（⑧）、**卡片不许用 GUI.backgroundColor 染色**（⑨，乘算会抹平按钮 hover）、**更新检查三态不许合并 + 版本比较方向 + 读 ModEntry.Version + info.json 两个字段非空**（⑲a~⑲d，2026-10-17 加）、**拨开关必须当场刷新编辑器保存按钮**（⑳a/⑳b，2026-10-18 用户报「允许覆盖关卡开关后不会实时生效」）、**特殊按键两条输入路径都挂 Feature + Main 已注册 + Escape 不得放开**（㉑a~㉑c，2026-10-18 加）、**独立窗口投影必须用 9-slice 样式绘制**（⑬c18；2026-11-09 用户报阴影缺失，参考 StutterFix，`MUT-U107` 守）、**纯净相机渲染必须隐藏游戏判定飘字**（`ShowHitText` 常驻前缀只拦 CleanCamera + `CurrentSurface` 随帧源装/卸；2026-11-14 用户报成片全是判定文本，`MUT-U117`/`MUT-U118` 守）、**跨口径精准度标注（仅 3.4.0 展示 3.3.1 口径）**（结算精准度行内联 (3.3.1: xx.xx%)——Legacy 两位=旧显示惯例 + 回放信息面板跨口径行；3.3.1 本机**不展示** 3.4.0 口径（2026-11-14 用户裁定收敛）；`MUT-U120`/`MUT-U121`/`MUT-U122`/`MUT-U127` 守）、**跨版本判定分布重排**（分布按录制版枚举顺序存、按当前枚举读会错位；SpVersion/桶数判布局 → 按名重排到当前枚举，`MUT-U123`/`MUT-U124` 守）、**Legacy 口径公式按 r148 反编译校正**（分母=全部判定条数含多压（Multipress@0.0 只进分母）、Accuracy 分子不含多压、1e-4 扣减两版本同在（r148 扣 deadTiles——非判定档、无法从分布重建，旧口径缺失已记录）；中旋裁定（3.3.1 强制记 Perfect——r148 scrPlanet 源码实锤）保留在重排并桶；2026-11-14 用户裁定不做跨口径对照显示，公式校正保留；r148 源码 = adofai-libs feeed7081 CalculatePercentAcc，`MUT-U119`/`MUT-U125`/`MUT-U126`/`MUT-U135` 守（X-Acc 分母 = hitMargins.Count 全部判定条数，OverPress@0.0 与 Multipress 一样只进分母））、**星球时钟链路保持删除**（六版实测终局：v1/v2 钉扎层补偿=反馈回路整体推迟一帧、v3 方向反、v4/v5 提前一帧+判定钳制=同曲同段 A/B 实测星球恒定前冲一个可视步长+「停一帧跳两帧」、观感上就是飘移；星球与判定/砖块共用钉扎值=贴砖形态，快歌单帧大步进是帧率量化物理上限、时钟层无解；`PlanetSongPosition` 桥/`PinnedFrameLength`/`PlanetClampTick`/`TryPeekNextHitTime` 全部删除，`MUT-U131`/`MUT-U132`/`MUT-U133` 守） |
| MissingRuntimeKeyCheck | 运行时键必须有定义（`GetLocalizedText` 查不到时 `return key`，玩家会看到原始键名） |
| KeybdSoundTickCheck | 键盘音起始时间戳：起录块不许导体判空后 return、必须能补真值、回放侧拒非正基准 |
| ConfigMigrationCheck | 旧配置迁移：迁移真的被调用、不误判新版文件、每个旧键都有归属 |
| PatchTargetCheck | 补丁目标在**真程序集**上存在且形参对得上；解析覆盖率 == 源码声明数 |
| ReflectionTargetCheck | 按名字取的游戏成员存在：`Notification.SetupNotification` 形参、`Time` 5 属性 getter、`AudioSettings` 3 属性 |
| LevelProbeCheck | 关卡探测判据：现判据认得出 scnGame/scnEditor；三个历史错判据仍然错；认得出 4 个非游玩场景；移植后仍用场景名不许退回 `gameworld` |
| CrossThreadFieldCheck | 9 个跨线程字段都带 `volatile`（UI 线程读、编码线程写） |
| ReplayCryptoCheck | 加密往返、密文无明文 magic、同一明文两次加密结果必须不同、篡改正文首字节/IV 被 MAC 拒、**非本模组容器一律拒绝（上游旧格式回落已整体移除，不再做试探性解密）**、v2 容器仍可解 |
| EnumParseGuardCheck | 持久化枚举带 `Enum.IsDefined` 护栏（`Enum.TryParse("99")` 会成功并给出越界值） |
| LoadMarkerCheck | `Load()` 第一句是 Debug.Log 启动行且**在 try 之前**（异常路径也带得到） |
| LocFallbackCheck | 文案回退链每一级都活着：两张表对称、缺键时静默降级到另一种语言、双缺才露键名 |
| InstanceInjectionCheck | **16 处** `__instance` 全部作用于**实例方法**（Harmony 只对非静态目标注入）。⚠️ `tools\instance-injection-audit.ps1` 因不剥注释、把 `SpectrePatch.cs` 用法示例算进去，会印 17 处——以 C# 侧这条 16 为准 |
| CrossPlatformInputCheck | 回放输入是**真注入**而不是占位：`RDInput` 三入口（GetMain / GetState / GetStateKeys）都补上、补丁体真并进返回值、**去重绝不许看「另一条路的状态」**（`KeyboardSimulation.Available` / `Application.isFocused` 都不得出现在 `ManagedInput.Active` 里）、`holdKeys` 必须是真实 `AsyncKeyCode`（不许 `AnyKeyCode(null)`、也不许 `KeyCode`——装箱判等恒不等，每帧被剥光）、**原生异步链可用时三个覆盖点必须整体放行**（否则帧粒度抹平事件的 tick 粒度，一次按键被重复消费）、**「一瞬间全部模拟完」必须钉死**（注入侧的 `dspTimeSong` 未就绪不得入队、`evTicks` 必须落在 `nowTicks` 的 ±2 秒窗口内；回放侧 `Start` 必须按当前歌曲时间对齐游标、`PumpInput` 必须有单帧事件上限并在触顶后重新对齐）、**放行的判据必须是「实际入队成功」（`Healthy`）而不是「看起来可用」（`Usable`）**——`Inject` 的每条失败分支都要记到失败帧上，否则 conductor 未建好 / pitch 为 0 / keyQueue 被换掉时，游戏那条链读到永远空的 `keyMask`，而托管层已经放行，两条路同时失效、**广播判据与「游戏是否出队」必须分开**（`Injectable` 只看钩子活着，`Usable` 额外要求 `asyncKeyboard.isActive`；后者只在 PlayerControl 为真，混用会让直接订阅 `SkyHookManager.KeyUpdated` 的键位显示模组在非 PlayerControl 状态整段失明，`MUT-CI10` 守这条）、原生接管时 `holdKeys` 必须与 `ValidInputWasReleased` 比对的那份数据同源、按下集合逐帧过期、开始/停止/跳转三处清理、非 Windows 不碰 user32、**命中推进取本帧现算角度**（`GetAngleThisFrame`：星球角度是歌曲位置导出值、刷新跑在 controller 之后，字段直读=上一帧旧值→命中固定晚一帧→越界帧先冲过砖块再弹回录制角度的成片「新球飘移」；2026-11-15 修，`MUT-U134` 守） |
| CursorTrackCheck | 指针轨迹段（容器尾部可选段）：往返（含倒计时负区间）、旧文件无轨迹段→空轨迹且旧段完好、未知尾部整体忽略、段版本上界、count 走 ReadCount 防护、插值/夹取/单样本/空表行为 |
| LogPrefixCheck | 全部日志用 `[SpectreReplay]` 前缀（真实 Spectre 模组也装着会跑，前缀是区分来源的唯一依据） |
| MuxOffsetCheck | 音画偏移（2026-11-12 加，20 行）：mux 侧 `-itsoffset` 正负两分支都存在且由偏移参数驱动（负向必须走视频侧，对音频用负 itsoffset 会把起始 PTS 推到负数被 muxer 拒收）、零偏移命令行完整校验并包含 apad 补音、itsoffset 注入点恰好各 2 处（编码器与抢救命令）、快照必须带「-1 跟随校准」语义且在主线程落值、设置项四件套（字段/落盘/读取/界面）、抢救命令与 `MuxWith` 同参。变异 `MUT-MUX1`（正偏移分支失效）/`MUT-MUX2`（跟随分支读成 0）/`MUT-MUX3`（apad 缺失）守 |
| ApiSurfaceCheck | 回放按键查询 API 对外契约（2026-11-12 加）：`SpectreAPI` 六个成员在位且委托同源（拉取接口必须与补丁桥同一套键码换算）、`ReplayKeyChanged` 事件与 raiser 同在、`ManagedInput.Note` 在**状态写入之后**发事件、`GetHeldReplayKeys` 无回放分支永不返回 null、两参 Raise 走主线程封送 + 逐订阅者异常隔离、`ApiVersion` 随成员升级。变异 `MUT-API1`（Note 不再发事件）/`MUT-API2`（无回放分支返回 null）/`MUT-API3`（事件成员删除）守 |
| ReplayInputBridgeCheck | ReplayInput 推桥接线（2026-11-12 加，跨 KV 通用约定）：Start/Stop/PumpInput 边沿/Rebuild 重播种/Main 复位五处在位、**按类型名 `ReplayInput` 扫描全部程序集（不许绑死某一家程序集——同类 mod 多、接口通用）**、四方法全解析、VK→KeyCode 走 SkyHook 逆链（与 `KeyViewerBridge.ToNativeVk` 互逆）且保留 VK_APPS=93 ↔ KeyCode.Menu 特判。这类 KV 受控模式只认显式调用，桥断在游戏里毫无异常。变异 `MUT-RI1`（不喂边沿）/`MUT-RI2`（不发 OnEndInputs）守 |
| ReplayTimingContextCheck | 设置页分布图缓存含样本和窗口指纹，卸载清图。`MUT-U142` 守 |
| EffectSaveGuardCheck | 链接真实临时保护代码，六组故障注入覆盖六个必需钩子返回空、非空但未实际挂载、单 Harmony 幂等与按 owner 释放、动态第二 Harmony 的真实跨程序集反射卸载、卸载无效时拒绝成功及残留回调失能、安装/回滚双失败和恢复。仅使用内存补丁记录，不创建真实 detour。配 `MUT-SG01` 至 `MUT-SG07`，本轮实跑逐条核对源码还原哈希。 |
| ReviewRegressionCheck | 审查回归 38 组：真实文件写入验证恢复备份独立、备份失败保留旧文件；去特效后编辑冲突保护、禁用 Mod 后最终 `SaveLevel()` 与 `RDFile.WriteAllText` 路径保护、另存新路径放行、重载解除及撤销/重做对象快照校验；HDR10 组合、尾帧排空守恒、默认全长选区、末击 EndTile 证据；真实编码参数验证 AV1 冷目录、QSV/SVT/AMF 码控与实际软硬件区分；内存目录与预探测缓存验证仅硬件 AV1、pending、软件回退及预启动等待预算；配置快照、首次作业保存重试起点、普通关卡重开、忙碌启动返回值、文本草稿提交及公开旧签名。云恢复复制备份、缺尾帧分支退出、最终保存入口、对象快照复制、当前对象切换，以及 Mod 卸载后新建撤销副本的保护传播都限定在本方法/分支。真实硬链接和扩展路径验证别名拦截，覆盖原路径移除/替换、独立文件放行和目标探测失败；普通保存及复制钩子均挂载后才释放临时保护。同编辑器成功加载当前关卡后直接刷新按钮，仅当前对象和撤销/重做栈均无保护时释放临时 owner；失败加载和非当前关卡不触发清理。RV46 独立验证遗漏重做栈保护，不再重复 RV44 的复制钩子变异。配 `MUT-RV01` 至 `MUT-RV56`，包含关键动作的删除和反向变异。不运行硬件编码或 HDR 探针。 |

### 2026-12-04 审计修复回归

- `AuditHardeningCheck` 执行真实卸补丁方法与完整输入遮挡组件，覆盖逐目标失败、残留状态、半初始化清理及重试；真实 `BoundedFile` 覆盖上限、内容、截断及增长输入。回放 worker 检查真实文件/内存解码结果及工作线程身份；保留历史 v2/v3 兼容测试。`MUT-AH1`–`MUT-AH9` 对应这些行为与异步时钟校准接线，`MUT-AH15` 检查卸补丁重试成功后确实清除残留标志。
- `AuditLifecycleCheck` 执行生产 pin 清理协程与歌曲最终调度回调，覆盖单次调度、自主恢复、跨渲染代际隔离、暂停时 seek、最新请求及回放实例隔离。AH16 验证音频 scrub 后按目标砖块恢复每名玩家的 lastHit 与行星相位，避免仅音乐跳转而判定停在旧砖块。标记测试执行真实索引、`RefreshMarkers` 与 `AddMarker`，覆盖半开桶、最右端点、视口外查询与预热后零逐帧分配。对应 `MUT-AH10`–`MUT-AH14`、`MUT-AH16`、`MUT-AM1`–`MUT-AM3`。
- `AuditAsyncCloudCheck` 执行生产恢复协程与单份下载状态机，Steam 和解码完成是受控边界，文件实际写入独立临时目录。覆盖等待验证、坏容器拒绝、取消、等待期间出现本地文件、安全名称/大小上限、单份下载的就绪检查，以及仅补 WAV 后刷新缓存。真实 worker 另测，不把这份可控完成任务冒充原生 Steam/线程集成。对应 `MUT-AC1`–`MUT-AC7`。
- 以上均为离线检查，不等同于 Unity 原生 detour、设备热切换、编辑器 seek 的画面/音画同步实机验收。完整闸门仍要求保留现有构建、静态审计及工作区检查；本轮按用户要求不提交，工作区未提交门须单独如实报告，不能略过或伪称全绿。
- 另于隔离的 Unity 6000.3.25f1 / UMM 0.33.4.0 游戏副本实测：真实 native detour 注入两次 Dispose 失败后，无新 Install 即自主释放残留，Unity 非缩放时钟恢复推进。官方 1-X 实录 36 次命中，以同一回放连续播放为对照，暂停后 8.375 秒跳转、连续重开至 11.625 秒、停止后跳转至 5.375 秒再重开均通过校准后的 AudioSource/歌曲时钟、砖块、行星角度与位置检查，并在 0.7 秒后继续推进。修前真实运行出现音乐时钟正常但行星落后；修后移除探针的代修分支仍通过。证据为外部隔离目录的 `reports/runtime-probe.log`（PIN_PASS）及 `reports-seek11-product-fix/runtime-probe.log`（SEEK_ACCEPTANCE_PASS）。这不覆盖所有谱面、编辑器路径、视频编码/mux 或设备热切换；本机只有一个音频输出，热切换待具备第二端点后实测。

### 2026-11-27 收尾回归

- 退出保存：`ReplaySaveShutdown` 在 `Main.Load` 挂到 `Application.wantsToQuit`，有已接受的保存便暂缓退出，保留正常帧循环；凭据在等待录音封头前登记，直到真实写盘及主线程保存事件/云入口发布完才释放。独立等待器在全部释放后重新调用 `Application.Quit`，继续尊重游戏及其它模组的否决，不在 Unity 主线程 Join。`ShippingReplayCheck` 的 F28 覆盖排队线程、未完成封头、重复退出/重复装配、排队失败释放凭据，并启动独立 .NET 子进程，确认正常结束后父进程仍能解密读取完整回放和嵌入录音。`MUT-SFIX2/3/4` 分别撤掉退出订阅、把凭据登记延至线程启动、删除排队失败释放；均检出行为失败并核对源码 SHA256 还原。引擎边界为替身，原生 Unity 退出事件、MonoBehaviour 生命周期与真实 Steam 顺序仍待实机验收。
- 退出重入：F29 验证保存完成后玩家主动重试退出会取消旧的自动重试；新一轮退出按代际作废旧等待器，避免在其它处理器取消确认后重复弹出退出请求。修前失败、修后通过，`MUT-SFIX5/6` 分别恢复旧自动重试与遗漏旧代际回收。死代码审计仅在 `Main` 的真实事件订阅存在时把 `WantsToQuit` 认作回调入口，漏订阅仍会报错。
- 异步同局重启：`AsyncRepairCheck` 的 AS13 覆盖未取得歌曲时钟时捕获完整 DOWN/UP、关闭并再次开启，时钟分别在重启前/后恢复；两个边沿均保留并只消费一次。修前失败，修后通过；`MUT-SFIX1` 恢复开启时无条件丢弃队列，AS13 失败。新局仍由 `BeginRecording` 清队列，局外开启不保留旧输入。
- `AsyncRepairCheck` 的 AS11 以真实异步录制器覆盖失焦/输入停用、有/无导体四种断档：局外按键仍丢弃，恢复无新事件时也补齐旧持键的松开，清理来源去重与同步轮询基线，保住回焦首键并保持事件有序。AS12 验证新录制清除旧断档，不误释放新局同步种下的持键。对应 `MUT-SHR10` 至 `MUT-SHR14`，不启动游戏或全局键盘监听。
- `ShippingRenderCheck` 的 F17 用实际 `Flush` 和三条协程调用路径验证保留帧：编码器泵回调不能提前回池，只能由保留帧所有者释放。`MUT-U111` 恢复裸 `Recycle`，对应三项行为失败；不是以夹具编译失败充作检出。`MUT-U33` 已更新到当前 `RowHotkey`，仍由原行距检查检出。
- `ShippingReplayCheck` 的 F21R 提取真实手动保存、普通过关、无失误过关和失败保存调用方，实际制造目录为文件的双重写盘失败，再经真实保存热键重试；请求接受与失败均不能清 `PendingSave`，成功完成才清。另验证旧作业完成不能修改替换实例或原地 `Reset` 后的新会话，失败不能重新开启已取消的待保存。对应 `MUT-SHR2` 至 `MUT-SHR9`；仅使用临时目录和受控 Unity 边界，不接触真实设备、游戏或云端。
- `ShippingRenderCheck` 的 F20 当前9项：提取真实视频时钟接管函数及 `TearDown → ReleaseGameControl → UnpinVideoPlayers` 调用，保留释放入口的幂等守卫。验证已激活/未激活播放器切换 `GameTime`，不抢跑或改写游戏播放状态、pitch/time，受控游戏启动门仍按阈值初始化 `vidOffset/pitch/time`，收尾逐个恢复原模式，无视频关卡可走完生命周期，并保留作业帧率快照。旧代码六项行为红；`MUT-SHV1` 至 `MUT-SHV8` 均有效检出，其中SHV6验证不能把各播放器原模式统一记为DSPTime。这里没有独立的重复收尾行为断言；调用提取不保留完整协程顺序、分支及所有退出路径，假VideoPlayer也不推进时间或解码。因此不能据此证明准备/寻帧、反压等待期间的视频时间冻结、画面连续性或音画同步；这些仍待实机验收。独立专项审查未发现高置信度新增缺陷，但不作原始视觉问题已修复的保证。
- 键盘多来源映射：`ManagedInput` 为合成按下事件保留原生 tick 记录；当不同来源键映射到同一 VK 时，按 tick 暂时退出原生 HashSet 接管并由托管来源计数补齐按下沿，同 tick 两个来源则保留双计数。`ProcessKeyInputs` 的 Prefix/Finalizer 设置并清理 tick 上下文；记录保留到对应 tick 消费完，过期两秒后清理未消费事件（此两句为设计语义，暂无变异背书——掏空 EndNativeTick 或删 Prune 调用现有断言不会红，残留边被精确 tick 匹配天然过滤，实际风险低）。F12/F13 分别覆盖不同 tick 与同 tick；F14覆盖碰撞 tick 的动作状态查询，既阻止看到后续 tick 的按下，也保留当前 tick 中仍按住、稍后才抬起的状态。`MUT-SFIX19`、`20`、`21` 分别击穿计数、动作查询与 Prefix 接线断言；`22`（Count 的 tick 匹配反号）与 `23`（TryGetNativeTickPresses 失效）击穿 F13 的 tick 计数与 Append/holdKeys 路径。未启动游戏或真实按键注入。

- `ReadbackLifetimeCheck` 编译完整生产 `VideoFrameSource` 与 `FrameBufferOwnership`，仅替换 Unity/GPU 边界，按 Unity 文档模拟成功原生数据下一帧过期。RF01–09 验证背压式延迟消费、已有成功帧时不误顶替、乱序完成仍 FIFO、真失败仅使用已交付前帧、关闭后晚回调、8/16-bit及HDR半浮点字节数/行序、捕获时光标快照、复制异常与长度异常。旧实现 RF01/02/03/06/07 五项行为红，修复后九项全过。对应 `MUT-RFL1`–`MUT-RFL5` 退化。原缓冲 pin 检查随新租借时序增加「旧源退役后、复制尚未完成前的下一次在途租借」，并核对原始样本内容，继续用 `MUT-RRR1/2` 验证提前复用及丢失延迟回收。此夹具不运行编码器、GPU或实际帧循环，不能证明原成片微卡顿已全部消除，也不把旧顶替汇总等同于逐请求原始 GPU 错误。

- `EffectEditorLifetimeCheck` 抽取生产 `EffectRemover` 的场景加载补丁、当前谱面选择、保存/导出/直写入口与按钮刷新方法，连同真实 `EffectDataSafety` 执行；假游戏 getter 保留 r150 的 `levelData => customLevel.levelData` 语义。EL01–04 覆盖 `Start` 前空编辑器、游戏单例已创建但尚未绑定、传入编辑器与全局单例不同时的对象/路径一致性，以及初始化后的覆盖保护、显式允许、另存与干净谱面。旧实现前三项行为失败，修复后四项通过；`MUT-EL1`–`MUT-EL5` 分别恢复不安全 getter、漏掉游戏单例回退、用错编辑器刷新、遗漏显式覆盖开关，以及直写入口的旧当前谱面读取。离线夹具没有启动 Unity，修后真实编辑器加载日志尚待实机复测。

- `ShippingReplayCheck` 的 F14b–g 执行生产 `ManagedInput`、实际注入循环与清队列 Postfix：覆盖帧末松键前的 tick 级 Count/Append、后续 DOWN/UP 注入失败不泄漏、已消费持键基线、超过两秒仍未消费的碰撞、消费与原生清队列后的清理、跳转恢复持键但不伪造按下沿。独立执行现有 `Patch_MirrorEchoSuppressor.Prefix`，验证回放期物理键/镜像回声被隔离，Esc 与非回放输入放行；不为合并真人输入改变产品策略。原代码 F14b/c/d 共五项行为失败，修后通过。新增 `MUT-NT1`–`MUT-NT9` 均被相关行为断言检出；本轮另重跑 `MUT-SFIX19`–`MUT-SFIX23` 与调整锚点后的 `MUT-U116`，全部检出。15 项串行执行，每项后核对生产源码 SHA256 还原；没有跑全历史矩阵。离线边界不替代 Unity/SkyHook 实机验收。

**总数以 `verify.ps1` 实跑为准**（2026-11-28 原生输入 tick 状态修复后离线套件实跑 713 条 `✓` 行、0 失败；CI 闸门退出码 1，唯一失败为本轮未提交改动；`-Ci` 跳过部署一致性与本机上游工作区检查）。
这个数字会随轮次变；引用前先跑一遍。**它是「✓ 行数」而不是判据数**，
`UiLogicShapeCheck` 的 195 条判据只印 1 行，所以加判据这个数字不变。

> **口径修正（2026-10-12）：`✓ 行数 ≠ 断言单元数`，早先"两者相等"的说法是错的。**
> 实测有两处**折叠**：`PortedCompletenessCheck` 有 15 个判据却只印 2 行
> （「随移植搬来的模块都已被接上」+ 孤儿检查），`UiLogicShapeCheck` 有 **176 个判据**
> 只印 1 行（「68 条界面形状判据都成立」）。其余 *Check 基本一行一判据。
> 于是加判据**不会**让 `mutate.ps1` 印的「断言 N 条」变大——2026-10-12 加了
> ⑪/⑪b/④ 三条后该数字仍是 57，而三条都由 MUT-P12/P13/U6 证明会红。
> **引用条数时说明是"✓ 行数"还是"判据数"，别把前者当日志里的真值。**

每加一条断言，**必须用 `tools\mutate.ps1 -Which MUT-X` 证明它会红**（自动还原）。
已累计 10 条以上假断言、2 条假变异——形态见 `docs\SPECTRE_COMPARISON.md`
与记忆库的「六条铁律」。`-ExpectGreen` 是反向对照（证明"全绿"本身可达）。
`tools\mutate-regression.ps1` 全量回归 **298 条**变异（2026-11-16 实测；以脚本打印的 M 为准。计数口径：`mutate.ps1` 里 `'MUT-XXX' {` 块的去重数，**标签允许小写**，`MUT-K4b` 就是这个形式；2026-10-23 实测 150 个唯一名（另有 3 块把 `}` 与标签写在同一行，粗扫会数成 153）；本轮加 `MUT-CI1`~`MUT-CI10` 守跨平台回放输入，`MUT-CI10` 专守「广播判据不能用 Usable」；`MUT-KM1`/`MUT-KM2` 守键位重映射界面的调用形状与写回三步；`MUT-V15`/`MUT-V16` 守 `LimitKey` 真的改变映射表末态（分别对应历史上让它失效的两道兜底循环）。这个数字一直在漂：10-19 加 `MUT-W2` 后记成 117，加 `MUT-D15`/`MUT-D16`/`MUT-CR4` 后记成 120，加 `MUT-D17`/`MUT-D18` 后记成 122——**三次记录都比当时的真实块数小**，因为写文档时只数了「这轮新增的」。所以别再往上加着数了：跑 `mutate-regression.ps1` 时它会自己打印「通过 N / M」，以那个 M 为准。`MUT-D15` 守悬停说明必须以鼠标为锚点、`MUT-D16` 守详情面板同时显示 Accuracy 与 X-Accuracy、`MUT-CR4` 守 v2 容器仍可解密（迭代次数回落）、`MUT-D17` 守镜头缩放滑条必须挂缩放开关（否则拖了不生效）、`MUT-D18` 守去特效三颗「全选本组」按钮都挂总开关（只改最后一处，防判据只认首次命中）、`MUT-D19` 守按钮只许长在 visual/track/planet 三组（把 visual 那颗搬进 audio，总数不变）、`MUT-D20` 守全选必须双向（第一颗退回单向）、`MUT-D21` 守「移除全部装饰」挂两个父项、`MUT-D22` 守等待回放的预算必须按真实秒数记（改回 `fps * 10` 帧计数就红）、`MUT-D23` 守等待放行必须承认倒计时阶段（把 `States.Countdown` 改成别的状态就红，成段缺 GET READY / 3 2 1 / GO）、`MUT-D24` 守倒计时长度必须按谱面派生（把拍数写死成 4，等于假设所有谱都是 4 拍 145 BPM，慢歌长倒计时又会切掉开头）、`MUT-D25` 守倒计时放行不许再出现绝对秒数窗口（把 `-2.0` 下界加回放行条件就红）、`MUT-D26` 守「录制鼠标指针」开关必须接 `RenderCursorOn`（改成接回 `RenderClockOn` 就红）、`MUT-D27` 守渲染作业必须把开关交给画面源（写死 `true` 就红）、`MUT-D28` 守没有指针设备时不许画箭头（删掉 `Input.mousePresent` 就红）、`MUT-D29` 守鼠标指针叠加必须默认关（改回 `= true` 就红——它是往画面里加东西，不是录得更全）。新增 `MUT-V11` 守「Render 容器必须精确尺寸」；
`MUT-V12`/`MUT-V13` 分别守判据⑨的两半（卡片底图必须是卡色贴图、
不许再出现 `GUI.backgroundColor` 赋值——乘算会抹平按钮 hover）。
2026-10-17 另加两条：`MUT-U34` 守「去特效总开关必须默认关」（⑯）、
`MUT-U35` 守「中文文案不得把关卡称作存档」（⑰）。
`MUT-K3` 守 LocRuntimeCheck 的反向那一半（往表里塞一条没人取的键 ⇒ 必须红）。
`MUT-K4`~`MUT-K7` 守更新检查的几条判据（⑲a 已最新必须依据「查过没有」而非 `newest != null`、⑲a2 必须真读 `Params.LastUpdateCheck`、⑲b 比较方向、⑲c 读 ModEntry.Version、⑲d info.json 两个字段非空）。

2026-10-18 另加五条：MUT-U40（⑳a 删掉「允许覆盖关卡」拨动后的刷新）、MUT-U41（⑳b 总开关只留「关掉→恢复」那一半）、MUT-U42（㉑a 摘掉异步那条补丁的 Feature）、MUT-U43（㉑b 删掉 Main 里的 SpecialKeys 注册）、MUT-U44（㉑c 删掉键盘侧的 Escape 守卫）。

2026-10-24 另加三条：MUT-U45（⑧c 把旧扩展名塞回可读清单）、MUT-U46（⑧b 把 `.psprp` 从可读清单删掉）、MUT-U47（**⑳c** 给保存拦截挂回 `Feature` = 让「改写残留态在功能关闭后仍被拦住」随总开关卸载，专守 D-F2 的修复；当时 111 条断言里恰好它变红）。

> ⚠️ **MUT-U42 修过一次假变异**：第一版把参数改成 ...SpecialKeys_DISABLED，而原串仍是它的**前缀**，子串计数判据照样命中 ⇒ 代码改了、闸门没红，被误判成「判据是假的」。现在两边都收紧：判据用 CountClosedArgs（要求实参后紧跟 ) 或 ,），变异整段删参数并自带「是否真的改动了字节」的自检。与本项目早前 playback.openlevel 前缀假判据是同一形态。

> **⑲a 的判据本身改过一次，值得记下来。** 第一版要求「已最新」挂在 `newest != null` 上，
> 它能通过，但守的语义是错的——反编译 IL 证明 `ParseRepository` 只在
> `current < release` 时才 `stfld NewestVersion`，**版本相等时保持 null**。
> 于是「已最新」永远亮不起来，界面一直停在「未检查」，玩家刚查完也看不到结果。
> 判据若只验「三态文案都出现过」，就会替这个错误设计背书。
> 现在钉的是**分界条件本身**（必须是 `checkedOnce`）。这是「判据不能只验存在、要验语义形状」的又一例。

> **变异锚点会跟着代码改而失效，且失效的样子是 exit 2 而不是红。** 删掉
> `GUILayout.TextField` 那次，MUT-U2 的锚点（`TextField` + `CtrlW` 那一行）
> 直接命中 0 次、脚本 `throw`——闸门没红，是变异自己跑不起来。改完生产代码
> 记得回头核对被它钉住的那几条变异名，`-Which` 单跑一遍。

> **MUT-PORT1 已随 port-diff-audit 一并移除（2026-10-30）。** 那套「与上游逐文件
> 比对 + 差异挂记录」的移植保真度门禁退役了：本模组与上游 Spectre 早已大幅分叉
> （架构、数据模型、功能集都不同），比对只剩噪音。上游仓库保留作参照，闸门继续
> 核对它未被本模组污染，但不再做内容比对。

## 只读审计（闸门第 3 节，`-SkipAudits` 可跳过）

| 脚本 | 验什么 |
|---|---|
| `tools\harmony-shape-audit.ps1` | 补丁方法签名形状：Prefix 返回 void/bool、Finalizer 返回 Exception、Transpiler 返回 `IEnumerable<CodeInstruction>` |
| `tools\instance-injection-audit.ps1` | `__instance` 只对实例方法（同上 InstanceInjectionCheck，另给非 C# 视角） |
| `tools\patch-sig-audit.ps1` | 普通形参与目标方法同名同型 |
| `tools\result-injection-audit.ps1` | `__result` 的目标都有返回类型（void 上配 `__result` 拿不到值） |
| `tools\deadcode-audit.ps1` | 零调用点的静态方法，按「设计使然 / Spectre 有调用方但按裁决不补 / 自己造成的」三分，**退出码只对第三类敏感** |
| `tools\settings-ui-audit.ps1` | 每个设置项是否有界面入口（报告型，恒 exit 0） |

审计脚本在闸门里**只印一行摘要**，出问题才贴详情（`deadcode-audit` 是报告型脚本，
一次吐上百行，全量贴会把真正的 ✗ 埋掉）。

## 手动真跑脚本（不在闸门里，需手动跑）

改编码/转换参数后跑，它们调**游戏自带那个真 ffmpeg.exe**：

| 脚本 | 验什么 |
|---|---|
| `tools\ffmpeg-probe.ps1` | 编码参数四容器端到端：真 BGRA → 滤镜链 → 中间文件 → mux，产物音画双流俱在；奇数宽高 33×25 跑通 `pad`（裸 `vflip` 会 exit -542398533、产物 0 字节） |
| `tools\convert-probe.ps1` | 转换参数四容器；**目标为 mov 时视频必须重编码**——mov 复用 movenc 且拒绝 VP9 |
| `tools\deadcode-audit.ps1` | 零调用点的静态方法（同时也在闸门第 3 节跑，报告型） |

## 验不了的

只有一件，而且只有这一件：

**回放与视频渲染的最终效果只能在游戏里实跑确认。** 闸门守的是"不会静默废掉
整条链路"那类规则（用真 ffmpeg 跑参数、用真程序集反射核对补丁目标），
不是"画面好看"。离线全绿之后仍要按 `AGENT.md` §12 的实机路径跑一遍。

## 改完记得跑

预览器绿灯**不等于**主项目能编译：预览器是 `net10.0-windows`，只链接
`Ui\Loc.cs`、`Features\Replay` 下若干纯逻辑文件与检查自身；主项目是
`netstandard2.1`。两者编译的不是同一份源码集。
`verify.ps1` 把两边绑在一起就是为了这个。

另外两个会反复咬人的工具坑（改之前必读）：

1. `edit` 工具写 `tools\*.ps1` 会剥掉 UTF-8 BOM，PowerShell 5.1 按 ANSI 读会
   中文乱码报 ParserError，且常伪装成"被测对象全有问题"（脚本读到 0 字节）。
2. 注释剥离器（`HardTextCheck.StripComments` 与 `SrcUtil.Clean`）必须让
   `inStr` 优先于 `inChar`——字符串内的撇号（如 `"the game's"`）若切了
   `inChar`，其后整个文件的注释都剥不掉。
