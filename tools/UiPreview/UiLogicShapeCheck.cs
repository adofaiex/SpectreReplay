// 界面层的控制流/接线断言。
//
// 为什么单独一组：上一轮（偏差 25）11 条界面缺陷在 116 条断言全绿的情况下
// 全部漏网，原因是闸门没有界面层。补上的 UiLogicCheck 那 6 组盯着"控制流形状"，
// 但那一轮之后又长出新形态，本组盯三件新事：
//
//   ① 按钮文案必须与它触发的动作相符。曾把 record.cancelsavekey「取消保存」
//      当"停止录制"按钮用——两个是不同的动作（后者是 CancelSave：丢掉本局
//      待存数据）。玩家点它想停录，本局回放却永远不出现。
//   ② 控件列宽必须走 Gui.CtrlW。写死 360 的那一行比别的行宽一截，
//      而且 LabelW+360 在窄窗口下先溢出（页面整体包在 ScrollView 里）。
//   ③ 分组边框不许用 GetLastRect()。它返回的是"最后一个控件的矩形"而非组的
//      矩形，描边会画在最后一个子控件的位置上（卡片矮一截），而紧跟 Begin*
//      调用还会直接抛异常。
//
// 三条都落在"源码形状"上而不是"画面看起来对"——前者能离线跑，后者不能。
using System;
using System.IO;

namespace UiPreview
{
    internal static class UiLogicShapeCheck
    {
        internal static int Run(string projectRoot)
        {
            Console.WriteLine("  ── 界面控制流/接线 ──");
            int fail = 0;
            fail += Check(projectRoot,
                "① 停止录制按钮不许借用「取消保存」文案",
                "Pages\\Pages.cs",
                // 判据必须精确到**按钮那行**。第一版写的是"文件里不许出现
                // record.cancelsavekey"——那是假断言：Pages.cs:65 的热键绑定行
                // 合法使用同一个键（它就是取消保存热键），于是判据与代码无关地
                // 常红。只有 GUILayout.Button(...) 里的 caption 才要求是 record.stop。
                s => RegexButtonCaption(s, "record.cancelsavekey") == 0
                    && RegexButtonCaption(s, "record.stop") == 1);
            // ② 这条盯的是**皮肤来源**，不只是一个数字。2026-10-12 用户截图报
            //    「输出目录那一行是黑的」：内建 GUILayout.TextField 是本页唯一
            //    没被 UMM 重设皮肤的控件——UMM 的 PrepareGUI/ScaleGUI 只重设
            //    label/button/horizontalSlider/horizontalSliderThumb/toggle
            //    （UnityModManager.decompiled.cs:3467-3472 与 :3508-3519），
            //    **从不碰 GUI.skin.textField**，于是它沿用 ADOFAI 自己的深色皮肤，
            //    在深色卡片上就是一条黑框。其余控件要么被 UMM 重设过，要么由
            //    Gui 克隆 label 后自绘。
            //    判据因此是两条同时成立：不许出现内建输入框 + 宽度必须走 Gui.CtrlW。
            //    宽度那条保留（写死 360 会让这一行的控件比上下行宽一截，
            //    窄窗口下 LabelW+360 先溢出），只是不再单独作为判据。
            fail += Check(projectRoot,
                "② 文本框必须自绘（不许用内建输入框）且宽度走 Gui.CtrlW",
                "Ui\\OnGui.cs",
                s => !s.Contains("360", StringComparison.Ordinal)
                    && s.Contains("GUILayout.Width(Gui.CtrlW)", StringComparison.Ordinal)
                    // 注释已被 SrcUtil.Clean 剥掉，所以这里命中的一定是真代码。
                    // 只查 OnGui.cs：自绘控件实现在 Ui\TextField.cs，那边合法地
                    // 提到这两个名字（在注释里说明为什么不用它们）。
                    && !s.Contains("GUILayout.TextField", StringComparison.Ordinal)
                    && !s.Contains("GUI.TextField", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "③ 分组边框不许用 GetLastRect（返回的是子控件而非组的矩形）",
                "Ui\\Gui.cs",
                s => !s.Contains("GetLastRect", StringComparison.Ordinal)
                    && s.Contains("BeginVertical", StringComparison.Ordinal));
            // ④ 阻塞式原生目录选择框必须在 OnGUI 之外调用。
            //    `FileBrowser.PickFolder` 走的是原生模态对话框
            //    （UnityFileDialog.decompiled.cs:340 → file_dialog_pick_folder），
            //    **调用即阻塞当前线程直到玩家选完**。若把它写在画控件的方法体里
            //    （这里是 DrawSaveDirRow），就是在 IMGUI 的 Layout/Repaint 那一趟
            //    中途钻进模态原生窗口——事件队列的配对会错位。
            //    正确形状：点击只置待办，真正调用交给 MainThread.Defer 在下一拍
            //    Update（OnGUI 之外）执行。
            //    这条判据是"接线"而不是"存在"：光检查 PickFolder 出现过没有用——
            //    它写在画控件的方法里同样"出现过"，而那正是要防的形态。
            fail += Check(projectRoot,
                "④ 阻塞式目录选择框不许画在控件方法体里（必须 Defer 到 OnGUI 之外）",
                "Pages\\Pages.cs",
                s => DefersPicker(s, "PickSaveDirDeferred")
                    && PickFolderNotInDrawingMethod(s, "DrawSaveDirRow"));
            // ④b 同一形态的第二个调用点（渲染输出目录的选择框在 OnGui 里）。
            //    一条判据只查一个文件就会漏掉后加的那处——所以每加一个
            //    PickFolder 调用点，这里就要跟着加一条，或者改成本条那种
            //    全文件扫的办法（这里用后者：直接扫两个文件的**全部**调用）。
            fail += Check(projectRoot,
                "④b 输出目录的选择框同样必须 Defer（不许出现在 RowInput 里）",
                "Ui\\OnGui.cs",
                s => DefersPicker(s, "PickOutDirDeferred")
                    && PickFolderNotInDrawingMethod(s, "RowInput"));
            // ⑤ 自绘输入框的底色必须**比承载它的卡片更亮**。
            //    2026-10-12 真事：我把 FieldBg 定成 (0.07,0.08,0.11)，而 CardBg 是
            //    (0.13,0.15,0.19)——输入框比卡片还暗，玩家看到的仍是一个黑洞，
            //    于是"黑框还在"被反馈回来。**控件确实是自绘的**（占位文案都画出来了），
            //    错的是颜色：凹槽不比平面亮，就读不出"这里可以输入"。
            //
            //    这一条能成立，是因为该缺陷**在算术上可判**——不比 GetLastRect
            //    那类要靠语义理解的坑。判据取 Rec.709 亮度，留一点余量（不要求
            //    严格大于 0，避免把"略亮"判死，但也不许相等）。
            //    解析失败一律判**不通过**：判据的默认姿态是不信。
            fail += Check(projectRoot,
                "⑤ 输入框底色必须比卡片更亮（暗于卡片 = 看着仍是个黑洞）",
                "Ui\\Gui.cs",
                s => FieldIsLighterThanCard(s));
            // ⑥ 按钮必须**传自定义样式**（不许吃内建皮肤的贴图）。
            //
            //    2026-10-12 用户第二次反馈「UI 还是用了 IMGUI 的原生控件，我要的是
            //    ADOFAIMacro 那种自定义控件」。根因与黑框同源但**范围大得多**：
            //    UMM 的 ScaleGUI 只改内建样式的 padding / fixedHeight / border /
            //    margin，**从不换贴图**（UnityModManager.decompiled.cs:3511-3518），
            //    所以内建 button / horizontalSlider 永远是 Unity 那套方角灰底圆头。
            //
            //    **判据形状订正（第一版写错了）。** 第一版写成"不许出现
            //    GUILayout.Button"——那是**假判据**：查参考实现（ADOFAIMacro
            //    UIUtils.cs:326/674）发现**它也在用 GUILayout.Button**，只是传了
            //    带圆角贴图的 GUIStyle。所以"用不用内建控件"根本不是缺陷所在，
            //    **"传不传自定义样式"才是**。内建 Button 只是个命中测试器，
            //    外观完全由传入的样式决定。这条第一版会把正确的代码判红
            //    （实测：Pages.cs 四处全都传了 Gui.ButtonStyle，照样报 ✗）。
            //
            //    判据：每个 GUILayout.Button( 调用的实参里必须出现 Gui.*Style。
            //    调用常跨行（样式在三元表达式里），所以往后看几行再判。
            fail += Check(projectRoot,
                "⑥ 按钮必须传自定义样式（吃内建皮肤 = 原生外观）",
                "Ui\\OnGui.cs",
                s => ButtonsUseCustomStyle(s));
            fail += Check(projectRoot,
                "⑥c 渲染/回放页的按钮同样必须传自定义样式",
                "Pages\\Pages.cs",
                s => ButtonsUseCustomStyle(s));
            // ⑥b 滑条必须完全自绘。**这条与按钮不同**：滑条的轨道/滑块贴图在
            //    内建样式里是分开的槽位，靠一个 GUIStyle 换不干净（参考实现
            //    ADOFAIMacro 的 M3HorizontalSlider 就是整个手绘的，UIUtils.cs:401）。
            fail += Check(projectRoot,
                "⑥b 滑条必须自绘（不许用内建 HorizontalSlider）",
                "Ui\\OnGui.cs",
                s => !s.Contains("GUILayout.HorizontalSlider", StringComparison.Ordinal)
                    && s.Contains("Gui.Slider(", StringComparison.Ordinal));
            // ⑥d 圆角贴图必须走缓存。每帧 new Texture2D 会持续泄漏显存
            //     （Unity 贴图不受 GC 管理），而控件每帧都重画。
            fail += Check(projectRoot,
                "⑥d 圆角贴图必须有缓存（不许每帧 new Texture2D）",
                "Ui\\RoundedTex.cs",
                s => s.Contains("Dictionary<Key, Texture2D>", StringComparison.Ordinal)
                    && s.Contains("Cache.TryGetValue", StringComparison.Ordinal)
                    && s.Contains("HideFlags.HideAndDontSave", StringComparison.Ordinal));
            // ⑧ 喂给 AudioRenderer.Render 的原生容器必须**精确等于本帧样本数**。
            //
            //    2026-10-16 真事：上游 c36e7b3（v0.4.1 第 150 轮审计）为消掉每帧
            //    重分配，把原生容器也改成 4096 对齐的分桶（长度 ≥ floats），
            //    注释写着"Unity 侧按容量足够判定"。**那个假设是错的**：
            //    Unity 按传入数组的长度推进采集环形缓冲的读指针，长度大于实际样本
            //    会把读指针推过写指针——此后 GetSampleCountForCaptureFrame() 恒为 0、
            //    AudioSettings.dspTime 冻结。于是走"静默→重启"，每次 Start() 只换来
            //    一个缓冲又立刻归零，三次预算用尽即判死。日志形态：
            //      mixdown started → silent frame=2 → restarted 1 → silent frame=123 …
            //    而"退回精确尺寸"的兜底分支**从不触发**，因为 Render 返回的是 true
            //    （证据：DeathReason 是 mixdown silent，不是 Render returned false）。
            //
            //    **判据的输入是外部事实**：上游成片在 c36e7b3 之前全部带音轨
            //    （09-19 及更早共 16 个，ffmpeg 逐个验过），之后再无一次成功过。
            //    不是环境漂移、也不是游戏更新。
            //
            //    正确形状：Render 的目标来自 RenderBuffer(floats)——长度严格等于
            //    本帧样本数、变化时重分配；分桶只允许给**托管数组**（managed/bytes
            //    只承接拷贝与落盘，长度不参与 Render 语义）。
            //    判据因此必须**限定在 RenderBuffer 方法体内**：SizeBuffers 里合法地
            //    写着 Math.Max(floats, 桶大小)，整文件搜 Math.Max 是假判据。
            fail += Check(projectRoot,
                "⑧ 混音轨 Render 容器必须精确（分桶会让捕获静默停住）",
                "Features\\VideoRender\\Pipeline\\VideoAudioTrack.cs",
                s => MixdownRenderBufferIsExact(s));
            // ⑧b Unity 文档明确要求：AudioRenderer.Render 必须**每帧**调用，
            //    包括 GetSampleCountForCaptureFrame()==0 的帧（传零长度缓冲）。
            //    否则采集停止产出样本。240fps 下每帧 200 样本 < dspBuffer 256，
            //    0 样本帧是常态；漏掉 Render 就是“从第 1 帧起恒为 0”的根因。
            fail += Check(projectRoot,
                "⑧b 零样本帧必须 Render 零长度缓冲（漏掉会让采集停摆）",
                "Features\\VideoRender\\Pipeline\\VideoAudioTrack.cs",
                s => MixdownRendersZeroSampleFrames(s));
            // ⑨ 分组卡片**不许用 GUI.backgroundColor 染色**（它乘算，会抹平按钮 hover）。
            //
            //    2026-10-16 真事：用户报「打开编辑器按钮鼠标放上去没有颜色变化」。
            //    按钮样式本身没错——hover.background 一直在设（Gui.cs MakeButton）。
            //    问题是它落在 Gui.Section 的卡片体里，而 Section 给整段设了
            //    GUI.backgroundColor = CardBg。**backgroundColor 是乘算的**：
            //    按钮底色烘在圆角贴图里，再乘一遍卡片色 ——
            //      BtnFace  (51,59,74) × CardBg(33,38,48) = 7,9,14
            //      BtnHover (71,82,99) × CardBg          = 9,12,19
            //    hover 与 normal 的色差从 20/23/26 被压到 3/3/5（≈1%），肉眼不可辨。
            //    ⇒ 现象是"没有 hover"，实际是"hover 被乘没了"。
            //
            //    同项目里这个坑**已经踩过一次**：页签当初正因"双重变暗"改成了
            //    独立样式，但 Section 内那些按钮没跟着改。所以判据必须钉在
            //    **Gui.cs 里不许出现 backgroundColor 赋值**，而不只是修那一颗按钮
            //    ——治形态，不治位置。
            //
            //    修法：卡片底色由 _pad 自带的**卡色贴图**提供（见 Ensure），
            //    颜色不再经过乘算。判据三件齐：
            //      ① 赋值语句为零（只查 `GUI.backgroundColor =`，注释已被剥掉）；
            //      ② _pad 的底图必须是卡色贴图而不是 texture2D.whiteTexture；
            //      ③ 还原语句也应当没有了（oldBg 这套随之消失）。
            fail += Check(projectRoot,
                "⑨ 卡片不许用 GUI.backgroundColor 染色（乘算会抹平按钮 hover）",
                "Ui\\Gui.cs",
                s => !s.Contains("GUI.backgroundColor =", StringComparison.Ordinal)
                    && !s.Contains("GUI.backgroundColor=", StringComparison.Ordinal)
                    // 卡底升级为 Panel3D 立体面（描边 + 顶光 + 柔影），
                    // 平涂色贴图被替换。判据仍钉"底图必须是卡色贴图"，
                    // 并额外要求确实是 Panel3D（不是白 texture）。
                    && s.Contains("RoundedTex.Panel3D(", StringComparison.Ordinal)
                    // 只钉 _pad 那一处：Fill() 里合法地用 whiteTexture 画纯色块
                    // （它随后自己还原 GUI.color），整文件禁 whiteTexture 会假红。
                    && !s.Contains("_pad.normal.background = Texture2D.whiteTexture", StringComparison.Ordinal));
            // ⑩ 滑条右侧的数值必须是**可编辑输入框**，不能退回只读显示。
            //
            //    2026-10-17 用户要求：「把滑动条右边的数字显示改为输入框」。
            //    理由与「只读展示行」那一族同源但方向相反：数值**显示出来了**、
            //    滑条**也能拖**，看起来什么都不缺——所以它不是"界面缺失"那类
            //    缺陷，而是"精度不够用"。
            //
            //    **为什么必须用自绘输入框而不是 GUILayout.TextField**：
            //    同页那个内建输入框会沿用 ADOFAI 深色皮肤（UMM 从不重设
            //    GUI.skin.textField），在深色卡片上就是一条黑框——判据 ② 已经
            //    为 OnGui.cs 钉死了这一点，这里的滑条数值框必须走同一条路。
            //
            //    判据三件齐：
            //      ① RowSlider 方法体里出现了自绘控件的 Draw（而不是 GUILayout.Label）；
            //      ② 一行滑条的数值框调了 GetField/字段缓存（否则每帧新建控件、
            //         编辑状态每帧丢失，打一个字就掉一个）；
            //      ③ 解析失败时必须**复位**（st.Text = NumberOf(full)），
            //         否则输入框会留着一段永远提交不上去的乱码。
            fail += Check(projectRoot,
                "⑩ 滑条右侧数值必须是可编辑输入框（不许退回只读显示）",
                "Ui\\OnGui.cs",
                s => SliderValueIsEditable(s));
            // ⑪ 滑条 / 输入框 / 开关都必须有 hover 反馈。
            //
            //    2026-10-17 用户要求：「滑条 输入框 开关 等控件都像按钮那样
            //    做成鼠标移到上面时变化」。**按钮的 hover 来自样式里烘好的
            //    normal/hover 两张贴图**（Gui.MakeButton），而这三个是纯自绘的，
            //    没有任何机制替它们判鼠标位置——不主动做，鼠标移上去毫无反应，
            //    整页只有按钮"活"着，读起来像坏了一半。
            //
            //    判据钉的是**形态**（用没用 Gui.Hover + hover 色），不是具体色值：
            //    数字可以调，机制不能丢。分别判三个文件/方法，避免"改一处算全篇"。
            fail += Check(projectRoot,
                "⑪ 滑条必须有 hover 反馈（自绘控件不会自动获得 hover）",
                "Ui\\Gui.cs",
                s => MethodUsesHover(s, "Slider", "SliderTrackHover"));
            fail += Check(projectRoot,
                "⑪b 开关必须有 hover 反馈",
                "Ui\\Gui.cs",
                s => MethodUsesHover(s, "SwitchAt", "Lighten(face, 0.12f)"));
            fail += Check(projectRoot,
                "⑪c 输入框必须有 hover 反馈",
                "Ui\\TextField.cs",
                s => s.Contains("Gui.Hover(box)", StringComparison.Ordinal)
                    && s.Contains("FieldBgHover", StringComparison.Ordinal));
            // ⑫ 每个控件标签都必须有悬停说明(.<key>.tip 中英两套齐)。
            //
            //    2026-10-17 用户要求：「鼠标移到功能上 自动弹出功能的介绍」。
            //    这条判据守的不是"画得出框"(那是 Gui.DrawTooltip 的事)，而是
            //    **每一项功能都真的写了说明**--没写的那个控件悬停上去毫无反应，
            //    而玩家分不清"这行没有说明"和"说明功能坏了"，只会重复悬停。
            //
            //    **为什么按标签键判而不是按控件个数判**：说明是挂在 labelKey 上的
            //    (见 Gui.Tip)，同一个键在两处用到只需要写一条说明;反过来按
            //    调用行数判，会把"同一键两处用"误报成漏写。
            fail += Check(projectRoot,
                "⑫ 每个控件标签都必须有悬停说明(中英两套齐)",
                "Pages\\Pages.cs",
                s => EveryControlHasTip(s, projectRoot));
            // ⑬ 悬停说明必须**真的接上**(⑫ 只管"说明写了没有")。
            //
            //    ⑫ 与 ⑬ 的分工正好是"内容"与"接线"：说明文案写得再齐，
            //    只要 DrawTooltip 没被调用、或者 ResetTips 没在帧首清空，
            //    悬停上去照样毫无反应 -- 而那正是本项目反复栽的
            //    「有数据、链路断、界面没效果」那一族。
            fail += Check(projectRoot,
                "⑬c 开关必须登记悬停说明",
                "Ui\\\\Gui.cs",
                s => { var body = MethodBody(s, "Switch"); return body != null && body.Contains("Tip(", StringComparison.Ordinal); });
            fail += Check(projectRoot,
                "⑬c2 现代 IMGUI 视觉层必须保留灰色主强调、圆角卡底和页签滑轨",
                "Ui\\\\Gui.cs",
                s => s.Contains("new Color(0.086f, 0.090f, 0.105f, 1f)", StringComparison.Ordinal)
                    // "圆角卡底"已升级为 Panel3D（描边+顶光+柔影），判据同步。
                    && s.Contains("RoundedTex.Panel3D(", StringComparison.Ordinal)
                    && s.Contains("_btnPrimary = MakeButton(", StringComparison.Ordinal)
                    && s.Contains("Fill(new Rect(head.x + 14f, head.y + 11f, 3f, 3f), accent)",
                        StringComparison.Ordinal)
                    && s.Contains("internal static int SegmentTabs(",
                        StringComparison.Ordinal)
                    && s.Contains("internal static Vector2 ModernScrollView(",
                        StringComparison.Ordinal)
                    && !s.Contains("Frame(card, LineCol)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "⑬c3 现代 IMGUI 必须是独立游戏内窗口，不依赖 UMM 窗口",
                "Ui\\\\ModernSettingsWindow.cs",
                s => IndependentlyHostedImGuiWindow(s));
            fail += Check(projectRoot,
                "⑬c19 OnToggle 成功启用前必须创建设置窗口；Initialize 不创建，Teardown 要撤销",
                "Main.cs",
                s => MethodBody(s, "OnToggle") is string toggle
                    && CountOccurrences(s, "Ui.ModernSettingsWindow.Ensure();") == 1
                    && System.Text.RegularExpressions.Regex.IsMatch(toggle,
                        @"Ui\.ModernSettingsWindow\.Ensure\(\);\s*IsEnabled\s*=\s*true;\s*return true;\s*\}\s*catch\b")
                    && !(MethodBody(s, "Initialize") ?? "").Contains("Ui.ModernSettingsWindow.Ensure();",
                        StringComparison.Ordinal)
                    && (MethodBody(s, "Teardown") ?? "").Contains("Ui.ModernSettingsWindow.Destroy();",
                        StringComparison.Ordinal));
            fail += Check(projectRoot,
                "⑬c20 设置窗禁用须同步撤销旧监听；延迟 OnDestroy 不得清掉新窗口的共享状态",
                "Ui\\ModernSettingsWindow.cs",
                s => MethodBody(s, "Ensure") is string ensure
                    && System.Text.RegularExpressions.Regex.IsMatch(ensure,
                        @"\{\s*if \(_instance != null\) return;")
                    && !ensure.Contains("SetOpen(", StringComparison.Ordinal)
                    && !(MethodBody(s, "OpenFromUmm") ?? "").Contains("Ensure();", StringComparison.Ordinal)
                    && !(MethodBody(s, "Toggle") ?? "").Contains("Ensure();", StringComparison.Ordinal)
                    && (MethodBody(s, "ResetWindowState") ?? "").Contains("_instance = null;", StringComparison.Ordinal)
                    && (MethodBody(s, "ResetWindowState") ?? "").Contains("UiInputBlock.Destroy();", StringComparison.Ordinal)
                    && System.Text.RegularExpressions.Regex.IsMatch(MethodBody(s, "Destroy") ?? "",
                        @"go\.SetActive\(false\);\s*Destroy\(go\);\s*ResetWindowState\(\);")
                    && System.Text.RegularExpressions.Regex.IsMatch(MethodBody(s, "OnDestroy") ?? "",
                        @"\{\s*if \(_instance == this\) ResetWindowState\(\);\s*ReleaseGlass\(\);\s*\}"));
            fail += Check(projectRoot,
                "⑬c4 独立 IMGUI 窗口必须有开合与页切换动画",
                "Ui\\\\ModernSettingsWindow.cs",
                s => s.Contains("_show = Mathf.MoveTowards", StringComparison.Ordinal)
                    && s.Contains("AdvanceWindowFade(Time.realtimeSinceStartupAsDouble)", StringComparison.Ordinal)
                    && s.Contains("EventType.Repaint && !_presented", StringComparison.Ordinal)
                    && s.Contains("_pageT = Mathf.MoveTowards", StringComparison.Ordinal)
                    && s.Contains("(1f - _pageT) * 6f", StringComparison.Ordinal)
                    && s.Contains("StartCoroutine(CaptureGlass())", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "⑬c18 抓帧期间隐藏窗口，避免模糊自己的控件",
                "Ui\\\\ModernSettingsWindow.cs",
                s => (MethodBody(s, "OnGUI") ?? "").Contains("|| _awaitingCapture) return;", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "⑬c5 独立 IMGUI 窗口内容必须复用 OnGui.DrawPanel，不许复制页面状态机",
                "Ui\\\\ModernSettingsWindow.cs",
                // DrawPanel 带上了 fixedSubTabs 命名参数——仍是复用页面状态机，
                // 只是把二级页签条搬到窗口层固定画（页签条不参与滑动动画）。
                s => s.Contains("OnGui.DrawPanel(false", StringComparison.Ordinal)
                    && s.Contains("OnGui.CurrentTab = i;", StringComparison.Ordinal)
                    && s.Contains("OnGui.TabCount", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "⑬c9 现代窗口页面必须只画一遍，避免一级/二级内容重叠",
                "Ui\\\\OnGui.cs",
                s => CountOccurrences(s, "DrawPage();") == 1);
            fail += Check(projectRoot,
                "⑬c10 帧末抓游戏合成画面，做高斯滤波再铺满窗口",
                "Ui\\\\ModernSettingsWindow.cs",
                // **不许把游戏相机重新渲染一遍当玻璃底。** 重渲染只有相机原始
                // 输出：后处理、UI、backgroundFlash 之类按当前状态叠的效果全丢，
                // 玩家看到的是画面里根本不存在的背景。只允许
                // CaptureScreenshotIntoRenderTexture 抓已合成的当前屏幕。
                s => s.Contains("ScreenCapture.CaptureScreenshotIntoRenderTexture(full)", StringComparison.Ordinal)
                    && !s.Contains("TryCaptureScene", StringComparison.Ordinal)
                    && !s.Contains("SceneCameras", StringComparison.Ordinal)
                    && s.Contains("yield return new WaitForEndOfFrame()", StringComparison.Ordinal)
                    && s.Contains("new Vector2(0.5f / w, 0.5f / h)", StringComparison.Ordinal)
                    && s.Contains("pair < 4", StringComparison.Ordinal)
                    && s.Contains("Graphics.Blit(reduced, scratch, Vector2.one, halfTexel);", StringComparison.Ordinal)
                    && s.Contains("Graphics.Blit(scratch, reduced, Vector2.one, -halfTexel);", StringComparison.Ordinal)
                    && !s.Contains(".ReadPixels(", StringComparison.Ordinal)
                    && s.Contains("RenderTexture.ReleaseTemporary(_glass)", StringComparison.Ordinal)
                    && s.Contains("new Vector2(1f, flip ? -1f : 1f)", StringComparison.Ordinal)
                    && s.Contains("GUI.DrawTexture(_windowRect, _glass, ScaleMode.StretchToFill, false)", StringComparison.Ordinal));
            fail += Check(projectRoot, "全屏回放文件列表按剩余空间展开", "Pages/PlaybackPage.cs",
                s => s.Contains("Gui.ModernMode ? GUILayout.ExpandHeight(true) : GUILayout.Height(300f)", StringComparison.Ordinal)
                    && s.Contains("Gui.ScrollArea(\"playback.files\", listHeight", StringComparison.Ordinal));
            // 2026-11-06 用户报热键关窗后鼠标失效。
            //
            //    根因形状是“视觉已请求关闭，但 _open 要等动画结束才翻假”：
            //    DrawWindow 在这段时间仍会重新 Place 透明 uGUI 挡板，关闭链路
            //    因而和真实鼠标行为分叉。判据必须同时钉住“请求当拍翻假并 Clear”
            //    与“关闭动画期间 DrawWindow 不许再 Place”，少一边都会复发。
            fail += Check(projectRoot,
                "⑬c11 热键关窗必须当拍撤挡板，关闭动画期间不许重新铺",
                "Ui\\\\ModernSettingsWindow.cs",
                s => CloseReleasesInputBlock(s));
            // Toast 位置是配置里的离散锚点；少一个 case 就会让该选项静默退回
            // 默认右上，玩家看到的下拉框与实际弹出位置也会分叉。
            fail += Check(projectRoot,
                "⑬c12 Toast 必须支持左上、右下、左下三个新增锚点",
                "Ui\\\\Toast.cs",
                s => ToastCornerPositions(s));
            // 正文背景必须是“深色但非全黑”的半透明层；把它改成 1.0 或删掉
            // 都会改变用户要求的层次：前者盖死玻璃，后者让正文透回外层。
            // 0.52 是第二次截图反馈后的偏透明值，避免深色底显得死黑。
            fail += Check(projectRoot,
                "⑬c13 独立窗口正文背景必须是半透明深色底",
                "Ui\\\\ModernSettingsWindow.cs",
                s => ModernBodyBackground(s));
            // 长消息曾经只按单行 CalcSize 取高，第二行会被固定矩形裁掉；
            // 判据同时钉住标题/详情的按宽换行和底部首卡的实际高度锚点。
            fail += Check(projectRoot,
                "⑬c14 Toast 长文本必须按宽度换行并按内容增高",
                "Ui\\\\Toast.cs",
                s => ToastLongTextFits(s));
            fail += Check(projectRoot,
                "⑬c15 Toast 配置默认位置必须是左上",
                "State\\\\Settings.cs",
                s => s.Contains("public static int NotificationPos = 3;",
                    StringComparison.Ordinal));
            fail += Check(projectRoot,
                "⑬c16 Toast 绘制默认位置必须同步为左上",
                "Ui\\\\Toast.cs",
                s => s.Contains("internal static int Pos = 3;",
                    StringComparison.Ordinal));
            fail += Check(projectRoot,
                "⑬c17 两种侧栏布局均按分类绘制内嵌图标，不画白色占位方块",
                "Ui\\\\ModernSettingsWindow.cs",
                MenuIconsDrawn);
            fail += Check(projectRoot,
                "5d Menu 键兜底必须先探测 SkyHook，不能再无条件覆盖",
                "Features\\Replay\\Runtime\\KeyViewerBridge.cs",
                s => { string b = MethodBody(s, "CachedNativeVk"); return b != null
                    && b.Contains("k == KeyCode.Menu && SkyHook.SkyHookKeyMapper.UnityKeyToSkyHookKey(k)", StringComparison.Ordinal)
                    && b.Contains("== SkyHook.KeyLabel.Unknown", StringComparison.Ordinal)
                    && b.Contains("table[ci] = 93;", StringComparison.Ordinal)
                    && (MethodBody(s, "ToNativeVk") ?? "").IndexOf("Menu", StringComparison.Ordinal) < 0; });
            fail += Check(projectRoot,
                "5e 托管输入的 Menu 兜底已集中进共享缓存（本地无 Menu 分支，纯委托）",
                "Features\\\\Replay\\\\Runtime\\\\ManagedInput.cs",
                s => { string b = MethodBody(s, "ToNativeVk"); return b != null
                    && b.Contains("KeyViewerBridge.CachedNativeVk(k)", StringComparison.Ordinal)
                    && b.IndexOf("Menu", StringComparison.Ordinal) < 0; });
            fail += Check(projectRoot,
                "⑬c7 现代模式不得重复画 Section 标题",
                "Ui\\\\Gui.cs",
                s => s.Contains("if (!ModernMode)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "⑬c8 窗口选中态不得换亮底",
                "Ui\\\\ModernSettingsWindow.cs",
                s => s.Contains("DrawFadingWindow, GUIContent.none, GUIStyle.none)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "⑬c6 现代行必须交给 GUILayout 排布，避免固定高度截断/空白",
                "Ui\\\\OnGui.cs",
                s => s.Contains("Gui.BeginModernRow()", StringComparison.Ordinal)
                    && s.Contains("Gui.EndModernRow()", StringComparison.Ordinal)
                    && s.Contains("private static void DrawModernTextStack(", StringComparison.Ordinal)
                    && s.Contains("GUILayout.Label(desc, Gui.ModernDescStyle", StringComparison.Ordinal)
                    && !s.Contains("private static float TextBlockHeight(", StringComparison.Ordinal)
                    && !s.Contains("private static Rect ModernRowRect(", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "⑬d 五种行控件都必须登记悬停说明(slider/dropdown/hotkey/input/button)",
                "Ui\\\\OnGui.cs",
                s => AllRowControlsTip(s));
            fail += Check(projectRoot,
                "⑬e 说明框必须只在 Repaint 画且高度按内容算",
                "Ui\\\\Gui.cs",
                s => TooltipBodyIsSane(s));
            // ⑬g 说明框的边界必须是「我们所在的那个窗口」，不能是 Screen。
            //
            //    2026-10-18 用户截图报「tip显示超过UMM的界面了」。根因不是配色
            //    也不是宽度，而是坐标系搞错了：我们的 OnGUI 是 UMM 用 GUI.Window
            //    回调起来的，控件矩形与鼠标位置**全是窗口内局部坐标**，而原实现
            //    拿 Screen.width/height 判越界。窗口宽约 700、屏幕 1920 ⇒
            //    `x + W > 1920 - 8` 恒不成立，贴边翻折那段**形同不存在**。
            //
            //    这条特别值得固化成判据：它不报错、不抛异常、不改变任何布局，
            //    只在窗口窄于屏幕时把框画到窗口外——而绝大多数玩家的屏幕都宽于
            //    UMM 窗口，所以它稳定复现却完全不像代码问题。
            //    判据钉两件事：不许再用 Screen 判边界；必须去取可视矩形。
            fail += Check(projectRoot,
                "⑬g 说明框边界必须按窗口可视区算(用 Screen 判越界会画出面板被裁)",
                "Ui\\Gui.cs",
                s => TooltipBoundsUseViewport(s));
            // ⑬f 行与行之间必须留竖向间距。
            //
            //    圆角贴图半径 8、按钮高 22~28：两行紧贴时上一颗的下圆角与
            //    下一颗的上圆角正好咬合，中间没有卡片底色透出来，一列按钮
            //    连成一根粗色条（2026-10-17 用户截图报「按钮的布局似乎
            //    融合到了一起」）。**逐方法判**：只查文件里出现过 RowGap(
            //    的话，写一处就全绿，其余五处漏掉照样看不出来。
            fail += Check(projectRoot,
                "⑬f 五种行控件与整行按钮都必须留出行距(否则圆角咬合成一根)",
                "Ui\\\\OnGui.cs",
                s => AllRowsHaveGap(s));
            // ⑱ 总开关关掉时，它下面的子设置必须压暗（2026-10-17 用户要求：
            //    「如果 且不能调整一个子功能的总开关被关闭了 那么 子设置应为灰色」）。
            //
            //    **这条守的不是"有没有灰色常量"**，而是"子设置到底接没接上总开关"。
            //    三种形态各自都会出问题，而且都"看着像做了"：
            //      ① 整块分组没传总开关 ⇒ 总开关关了，子项照样能点（等于没做）；
            //      ② 传了但传的是 `true` 常量 ⇒ 看着写了、永远不生效；
            //      ③ 传了别的字段 ⇒ 灰的时机全错，比不灰更糟。
            //    所以判据要**逐个分组/逐行**钉住那个实参，不是数"出现过 Dim("。
            //
            //    **为什么放在这个文件而不是 PortedCompletenessCheck**：那一个要读
            //    Pages.cs，而 Pages.cs 没链进它的源码集，CheckPredicate 会因为
            //    "找不到文件"判红——那个红与代码无关，是假红。本套件已在读
            //    Pages.cs（⑫ 就是），放在这里才真的测到。
            fail += Check(projectRoot,
                "⑱b 去特效六个子分组必须挂总开关(关掉时整块压暗)",
                "Pages\\Pages.cs",
                s => EffectsSectionsDimWithMaster(s));
            fail += Check(projectRoot,
                "⑱c 录制页保存策略必须挂录制总开关",
                "Pages\\Pages.cs",
                s => RecordRowsDimWithReplay(s));
            fail += Check(projectRoot,
                "⑱d 渲染参数整块必须挂渲染总开关",
                "Pages\\Pages.cs",
                s => s.Contains("Gui.Dim(!RenderOn, DrawRenderOptions)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "⑱e 键盘音两项必须挂录音开关",
                "Pages\\Pages.cs",
                s => KeybdRowsDimWithRecord(s));
            fail += Check(projectRoot,
                "⑱f 去特效「全选本组」只许长在 visual/track/planet 三组且都挂总开关",
                "Pages\\Pages.cs",
                s => ToggleAllPerSection(s));
            fail += Check(projectRoot,
                "⑱f2 去特效「全选本组」必须是双向切换(否则批量打开后无法批量撤销)",
                "Pages\\Pages.cs",
                s => ToggleAllBidirectional(s));
            fail += Check(projectRoot,
                "⑱g 镜头缩放：开关挂「镜头移动」，滑条再挂该开关(否则拖了没用)",
                "Pages\\Pages.cs",
                s => CameraZoomGatedByParent(s));
            fail += Check(projectRoot,
                "⑱i「移除全部装饰」挂两个父项(它是清除口径,父项关着时拨了没用)",
                "Pages\\Pages.cs",
                s => RemoveAllDecorGatedByParent(s));
            // ⑲ 更新检查：三种态必须分开说，且版本比较方向不能反。
            //
            //    2026-10-17 用户要求「关于列表里加一个检测更新的功能 并且用上UMM
            //    自带的 Repository HomePage」。这条功能真正的风险不是「没做」，
            //    而是**做了但在撒谎**：
            //      ① NewestVersion 为 null 有两种含义——「已是最新」与「UMM 根本没查」
            //         （玩家关了 CheckUpdates / 没网）。把后者说成前者，玩家会以为
            //         自己已经是最新，永远等不到更新，而且没有任何迹象。
            //      ② 版本比较写成 `newest < current` 或 `newest == current` 时，
            //         「有新版」永远不显示——功能看着在、永远不响。
            //      ③ 把 Info.Version（string）拿去比 Version：编译就会挡，但只测
            //         到「能编译」不够，要钉住它读的是 ModEntry.Version。
            //
            //    判据必须**判分支结构**而不是「出现过 NewestVersion」——后者在把
            //    整个 else 分支删掉时照样绿。
            fail += Check(projectRoot,
                "⑲a 更新状态：有新版/已最新/未检查三态必须分开（已最新必须依据「查过没有」，不是 newest!=null）",
                "Pages\\Pages.cs",
                s => UpdateStatesAreDistinct(s));
            fail += Check(projectRoot,
                "⑲a2 必须真去读 UMM 的 Params.LastUpdateCheck(区分查过与没查过的唯一旁证)",
                "../SpectreReplay.Loader.UMM/UmmEntry.cs",
                s => UpdateReadsLastUpdateCheck(s)
                    && s.Contains("CheckPerformed = LastUpdateCheckSeen()", StringComparison.Ordinal)
                    && (MethodBody(SrcUtil.SourcePages(projectRoot), "LastUpdateCheckSeen") ?? "")
                        .Contains("Main.Loader?.UpdateStatus?.CheckPerformed", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "⑲b 版本比较方向必须是 newest > current",
                "Pages\\Pages.cs",
                s => UpdateVersionCompareDirection(s));
            fail += Check(projectRoot,
                "⑲c 当前版本必须读 ModEntry.Version(Version 类型),不是 Info.Version(string)",
                "Pages\\Pages.cs",
                s => UpdateUsesModEntryVersion(s));
            fail += Check(projectRoot,
                "⑲d info.json 必须填 Repository 与 HomePage(UMM 靠这两个字段检查更新)",
                "info.json",
                s => InfoJsonHasUpdateFields(s));
            // ⑳ 拨开关必须**当场**刷新编辑器保存按钮（2026-10-18 用户报的缺陷：
            //    「为什么去特效的允许覆盖关卡开关后不会实时生效？」）。
            //
            //    形态：`Commit()` 只做「落盘 + 重挂补丁」，`SpectrePatchHub.Refresh()`
            //    只重挂补丁——**两者都不碰任何 UI 状态**。而全仓唯一写
            //    `buttonSave.interactable` 的是 `EffectRemover.SetEditorSaveButtons`，
            //    它只被 `scnEditor.LoadGameScene` 的 Postfix 调一次。于是按钮态是
            //    **进编辑器那一刻定死的**，之后拨开关纹丝不动。
            //
            //    最坏的后果不是「按钮没变」，而是**两边脱节**：`EffectRemoverEnableSave`
            //    已改成允许、`SaveLevelEditorAction.Execute` 的 Prefix 也已放行，
            //    但按钮仍是禁用态 ⇒ 玩家根本点不动；反过来按钮亮着、Prefix 在拦，
            //    点了没反应且不报错。
            //
            //    ⑳a 与 ⑳b 分开判：单看「文件里出现过 RefreshEditorSaveButtons」
            //    是假判据——总开关那一处的 RestoreEditorSaveButtons 也在同一段附近，
            //    漏掉「允许覆盖关卡」那一处照样绿。
            fail += Check(projectRoot,
                "⑳a 「允许覆盖关卡」拨动后必须当场刷新保存按钮(Commit 只落盘、不碰 UI)",
                "Pages\\Pages.cs",
                s => RowOnChangeCalls(s, "effects.enablesave", "RefreshEditorSaveButtons"));
            fail += Check(projectRoot,
                "⑳b 去特效总开关 onChange 两半都要刷新按钮(只接关掉那一半会留下脱节)",
                "Pages\\Pages.cs",
                s => EffectMasterToggleRefreshesButtons(s));
            // ⑳c 2026-10-24 全项目审计 D-F2：「谱面已被就地改写」比总开关活得久。
            //   玩家开去特效进关（Decode 已改完内存里的谱面）之后把开关关掉——
            //   保存拦截若随 Feature 一起卸载，Ctrl+S 就会把剥过的数据写回原文件，
            //   原谱直接没了。所以这两条补丁必须常开，由 EditorSaveEnabled 自己判。
            fail += Check(projectRoot,
                "⑳c 去特效的数据保护/保存入口不许挂总开关(改写残留态要求在功能关闭后仍被拦住)",
                "Features\\EffectRemover\\Patch_EffectRemover.cs",
                s => SaveGuardNotFeatureGated(s));
            // ㉑ 特殊按键过滤必须**真的会生效**（2026-10-18 接线）。
            //
            //    这功能的失败方式是本项目最典型的一种：补丁、界面、配置三段全在，
            //    只差 `FeatureKeys` 与 `SetFeatureToggle` —— PatchHub 对未注册的
            //    功能按「关闭」处理、只打一行告警，于是玩家勾了一堆键、回放里照样
            //    没有，而这个现象与「游戏本来就不录这些键」一模一样。
            //
            //    ㉑a 两条输入路径**各自**都要挂 Feature —— 只挂一条时，玩家切到
            //    另一种输入模式就静默失效，现象与「根本没实现」无法区分。
            //    ㉑b Main 必须注册谓词（否则 ㉑a 挂的 Feature 永远不会被求值成真）。
            //    ㉑c Escape 不能被放开 —— 它来自同一个返回列表里的 `Cancel()`，
            //    放开会让回放真的按下取消键、打断进关流程。
            fail += Check(projectRoot,
                "㉑a 特殊按键两条输入路径都要挂 Feature(轮询 + 异步，缺一是静默半残)",
                "Features\\Replay\\Patches\\Patch_SpecialKeys.cs",
                s => BothInputPathsHaveFeature(s));
            fail += Check(projectRoot,
                "㉑b Main 必须注册 SpecialKeys 的谓词(未注册 = 按关闭处理)",
                "Main.cs",
                s => s.Contains("FeatureKeys.SpecialKeys,", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㉑c Escape 不得进入允许集(它是取消键，放开会打断进关流程)",
                "Features\\Replay\\Patches\\Patch_SpecialKeys.cs",
                s => s.Contains("KeyCode.Escape", StringComparison.Ordinal)
                    && s.Contains("\"Escape\"", StringComparison.Ordinal));
            // ㉒ 「删除回放文件」必须是**两段式**（2026-10-18 用户要求新增该按钮）。
            //
            //    这条按钮的失败方式与别的不同：它不是「没反应」，而是**删错**。
            //    回放文件是玩家唯一产出，不走回收站、不可撤销，而它旁边就是
            //    「回放」主按钮——单点即删时手滑一次那局就没了。所以判据不看
            //    「有没有删除调用」，只看「删除是不是发生在第二次点击之后」。
            //
            //    ㉒a 必须真的删文件（否则按钮是个摆设）；
            //    ㉒b 第一次点击**不许**出现 File.Delete——这是两段式的全部意义；
            //    ㉒c 删的若是当前载入那份，必须连带清 _loadedPath（否则界面
            //        一直写着「已载入」一个不存在的文件，看起来像删除失败）；
            //    ㉒d 删完必须刷列表缓存（1 秒缓存会把已删的行再挂 1 秒，
            //        玩家再点一下就是删一个不存在的路径）。
            fail += Check(projectRoot,
                "㉒a 每行要有删除按钮且真的调 File.Delete",
                "Pages\\Pages.cs",
                s => s.Contains("DrawDeleteFileButton(captured)", StringComparison.Ordinal)
                    && MethodBody(s, "DrawDeleteFileButton") is string db
                    && db.Contains("File.Delete(path)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㉒b 删除必须两段式：第一次点击不许删文件",
                "Pages\\Pages.cs",
                s => DeleteIsTwoStep(MethodBody(s, "DrawDeleteFileButton")));
            fail += Check(projectRoot,
                "㉒c 删掉当前载入的回放要连带卸载(否则界面还显示已载入一个不存在的文件)",
                "Pages\\Pages.cs",
                s => MethodBody(s, "AfterReplayDeleted") is string ab
                    && ab.Contains("_loadedPath = \"\"", StringComparison.Ordinal)
                    && ab.Contains("UnloadReplay", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㉒d 删完要刷列表缓存(1 秒缓存会让已删的行还在，再点就是删不存在的路径)",
                "Pages\\Pages.cs",
                s => MethodBody(s, "AfterReplayDeleted") is string ab2
                    && ab2.Contains("_replayCache = null", StringComparison.Ordinal));
            // 云端列表与本地列表的按钮同口径（2026-11-07 用户实测：云端载入后
            //    按钮不变成卸载）：已载入那份的「回放」按钮必须变成「卸载」，
            //    且卸载要同时清 _loadedPath 与 _loadedCloudName 两个来源字段——
            //    只清一个，另一侧列表会继续把已卸载的回放标成「已载入」。
            fail += Check(projectRoot,
                "云端行的回放按钮必须与本地同口径：已载入变卸载，卸载清两个来源字段",
                "Pages\\Pages.cs",
                s => MethodBody(s, "DrawCloudReplays") is string cb
                    && cb.Contains("Loc.T(loaded ? \"playback.unload\" : \"playback.replay\")", StringComparison.Ordinal)
                    && cb.Contains("PlayActions.UnloadReplay();", StringComparison.Ordinal)
                    && cb.Contains("_loadedPath = \"\";", StringComparison.Ordinal)
                    && cb.Contains("_loadedCloudName = \"\";", StringComparison.Ordinal));
            // 单行标签族必须显式 wordWrap=false（2026-11-07 用户截图：长文件名
    //        在 wordWrap=true 的运行时环境里折成两行，撑开固定行高、整列按钮
    //        错位）。克隆继承的是运行时皮肤的属性，默认值不可依赖。
            fail += Check(projectRoot,
                "单行标签样式必须显式禁用 wordWrap——皮肤继承的环境差异会把列表行撑开",
                "Ui\\Gui.cs",
                s => s.Contains("_label = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip, wordWrap = false };", StringComparison.Ordinal)
                    && s.Contains("_bold = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, fontStyle = FontStyle.Bold, clipping = TextClipping.Clip, wordWrap = false };", StringComparison.Ordinal));
            // 渲染启动链分段计时（2026-11-07 排查「用户开始后卡一段时间」）：
            //    等待期帧间隙、关卡启动观测、回放接管、采集初始化各段与首帧
    //        必须落 render timing 行——没有这些数，卡顿定位只能靠猜。
            fail += Check(projectRoot,
                "渲染启动链必须有分段计时（render timing）",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => s.Contains("private void LogTiming(string stage, string detail = null)", StringComparison.Ordinal)
                    && s.Contains("\"gap-wait\"", StringComparison.Ordinal)
                    && s.Contains("\"level-start\"", StringComparison.Ordinal)
                    && s.Contains("\"takeover-countdown\"", StringComparison.Ordinal)
                    && s.Contains("\"capture-ready\"", StringComparison.Ordinal)
                    && s.Contains("\"frame\"", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "渲染点击校验必须计时（Locate/Verify 的缓存命中与否要可见）",
                "Features\\VideoRender\\Pipeline\\VideoRender.cs",
                s => s.Contains("render timing [click-verified]", StringComparison.Ordinal));
            // NVENC/编码器探测超时（2026-11-07 严重卡顿实测）：spawn 一次
    //        ffmpeg 在拥挤的系统盘上要 ~5 秒，5 秒超时会在它起跑前杀掉——
    //        NVENC 永远探测失败、永远回退 CPU 编码拖累帧率。
            fail += Check(projectRoot,
                "ffmpeg 探测超时必须 ≥15 秒——spawn 本身就能吃掉 5 秒",
                "Features\\VideoRender\\Pipeline\\VideoEncoder.cs",
                s => s.Contains("if (p.WaitForExit(15000))", StringComparison.Ordinal)
                    && s.Contains("if (!probe.WaitForExit(15000))", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "渲染页打开必须预热编码器（Locate + NVENC + 文件缓存）",
                "Pages\\Pages.cs",
                s => s.Contains("Features.VideoRender.VideoEncoder.WarmUp();", StringComparison.Ordinal));
            // 渲染成功会卸载回放（一次性消费），但列表徽章读的是 Pages 的
    //        两个来源字段——卸载后必须同步清掉，否则列表一直显示「已载入」。
            fail += Check(projectRoot,
                "渲染成功的卸载必须同步回放页「已载入」标记",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => s.Contains("SpectreReplay.Pages.Pages.NotifyReplayUnloaded();", StringComparison.Ordinal));
            // 中间开始按键提前的排查桩（2026-11-07）：FastForward 对齐日志要
    //        同时给出 entryTime 与判定开始点（entryTimeAfterExtraBeats），
    //        首键注入要带偏差毫秒——没有这些数，提前/延迟只能靠猜。
            fail += Check(projectRoot,
                "回放首键必须有对齐与偏差诊断（FastForward 锚点 + 注入偏差）",
                "Features\\Replay\\Runtime\\ReplayPlayer.cs",
                s => s.Contains("判定开始=", StringComparison.Ordinal)
                    && s.Contains("double targetTime = ADOBase.lm.listFloors[targetFloor].entryTimeAfterExtraBeats;", StringComparison.Ordinal)
                    && s.Contains("回放首键注入：键时间 ", StringComparison.Ordinal)
                    && s.Contains("_pendingFirstKeyLog = true;", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "键游标对齐必须无条件执行——起点相同的检查点开始也有前导期按键要跳过",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => s.Contains("if (is_playing)\r\n                ReplayPlayer.FastForward(GCS.checkpointNum, runStartAlignment: true);", StringComparison.Ordinal)
                    || s.Contains("if (is_playing)\n                ReplayPlayer.FastForward(GCS.checkpointNum, runStartAlignment: true);", StringComparison.Ordinal));
            // 详情面板的长文本在滚动区里必须换行（2026-11-07 实测：不换行按
    //        内容宽度排开，撑出一条默认皮肤的水平滚动条）；列表滚动区不开
    //        alwaysShowHorizontal。
            fail += Check(projectRoot,
                "详情面板歌名与文件行必须用换行样式，列表滚动区不开水平条",
                "Pages\\ReplayInfoPanel.cs",
                s => s.Contains("Gui.BoldWrapStyle", StringComparison.Ordinal)
                    && s.Contains("Gui.SmallWrapStyle", StringComparison.Ordinal))
                + Check(projectRoot,
                "列表滚动区不强制显示水平滚动条",
                "Ui\\Gui.cs",
                s => (MethodBody(s, "ScrollArea") ?? "").Contains("BeginScrollView(pos, false, false, height)", StringComparison.Ordinal));
            // 内容溢出时水平条也必须使用私有皮肤；只配置样式但 ScrollArea 不使用它仍应报错。
            fail += Check(projectRoot,
                "横向滚动条必须与竖向同一套自绘外观（ScrollArea 进区换装、出区还原）",
                "Ui\\Gui.cs",
                s =>
                {
                    string setup = MethodBody(s, "UseScrollSkin") ?? "";
                    return (MethodBody(s, "ScrollArea") ?? "").Contains("using (UseScrollSkin())", StringComparison.Ordinal)
                        && setup.Contains("skin.horizontalScrollbar = _barH;", StringComparison.Ordinal)
                        && setup.Contains("skin.horizontalScrollbarThumb = _barHThumb;", StringComparison.Ordinal)
                        && setup.Contains("skin.horizontalScrollbarLeftButton = _barBtn;", StringComparison.Ordinal)
                        && setup.Contains("skin.horizontalScrollbarRightButton = _barBtn;", StringComparison.Ordinal)
                        && s.Contains("public void Dispose() => GUI.skin = _previous;", StringComparison.Ordinal);
                });
            fail += Check(projectRoot,
                "胶囊开关共用主题配色，圆形滑块左右移动表示状态",
                "Ui\\Gui.cs",
                s => MethodBody(s, "SwitchAt") is string paint
                    && paint.Contains("Mathf.Lerp(track.x + inset, track.xMax - inset - diameter, k)", StringComparison.Ordinal)
                    && paint.Contains("new Rect(x, track.y + inset, diameter, diameter)", StringComparison.Ordinal)
                    && paint.Contains("FillRounded(track, hot ? Lighten(face, 0.12f) : face, track.height * 0.5f)", StringComparison.Ordinal)
                    && paint.Contains("FillRounded(thumb, Color.Lerp(Theme(AppearanceColor.Description), SettingsAccent, k), diameter * 0.5f)", StringComparison.Ordinal)
                    && (MethodBody(s, "Switch") ?? "").Contains("SwitchAt(labelKey, hitArea, value)", StringComparison.Ordinal));
            // 去特效预设（2026-11-08 用户要求「多配置」）：白名单必须恰好覆盖
            // 26 个可预设项（25 个 bool + 缩放值）。少一个 = 导入静默漏项，
            // 多一个 = 有人把授权类开关（总开关/允许覆盖存盘）混了进来。
            // 另外钉住：应用按 settings 节走、文件名拒绝带路径、缩放值夹在
            // 滑条范围内、保存写 UTF-8 无 BOM（与 Configs.json 同口径）。
            fail += Check(projectRoot,
                "去特效预设：白名单必须恰好覆盖 26 个预设项，云同步/重命名/防路径必须接线",
                "Features\\EffectRemover\\EffectPresets.cs",
                s => CountOccurrences(s, "case \"EffectRemover") == 26
                    && s.Contains("root[\"settings\"] as JObject", StringComparison.Ordinal)
                    && s.Contains("fileName == Path.GetFileName(fileName)", StringComparison.Ordinal)
                    && s.Contains("Mathf.Clamp((float)zoom.Value, 100f, 1000f)", StringComparison.Ordinal)
                    && s.Contains("new UTF8Encoding(false)", StringComparison.Ordinal)
                    && s.Contains("SteamCloud.Upload(", StringComparison.Ordinal)
                    && s.Contains("SteamCloud.List(", StringComparison.Ordinal)
                    && s.Contains("SteamCloud.Download(", StringComparison.Ordinal)
                    && s.Contains("File.Move(", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "去特效预设：页面必须接线应用/保存/重命名/删除/上传/拉取全部路径",
                "Pages\\Pages.cs",
                s => s.Contains("Gui.Section(\"effects.presets\"", StringComparison.Ordinal)
                    && s.Contains("EffectPresets.Apply(", StringComparison.Ordinal)
                    && s.Contains("EffectPresets.Save(", StringComparison.Ordinal)
                    && s.Contains("EffectPresets.Delete(", StringComparison.Ordinal)
                    && s.Contains("EffectPresets.Rename(", StringComparison.Ordinal)
                    && s.Contains("EffectPresets.UploadToCloud(", StringComparison.Ordinal)
                    && s.Contains("EffectPresets.PullFromCloud(", StringComparison.Ordinal)
                    && s.Contains("EffectPresets.OpenFolder(", StringComparison.Ordinal));
            // 现代窗按「Section key == 二级页签 key」过滤分组；预设不登记进
            // SubTabKeys[去特效] 就整块不可见——用户报「找不到 UI 配置设置」
            // 正是这一种（2026-11-08）。页签必须紧挨主开关。
            fail += Check(projectRoot,
                "去特效预设必须注册为现代窗二级页签（漏登记 = 整组不可见）",
                "Ui\\OnGui.cs",
                s => s.Contains("\"effects.master\", \"effects.presets\",", StringComparison.Ordinal));
            // 录键音的质量告诫（2026-11-07 用户要求）：必须存在且用 WarnCol
            // 黄色——黄色是「这是警告不是说明」的唯一信号，换成普通色就白说了。
            fail += Check(projectRoot,
                "录制键盘音必须带黄色警告提示（可能不完美、不建议录键盘音乐）",
                "Pages\\Pages.cs",
                s => s.Contains("OnGui.Note(\"record.keybd.warn\", Gui.WarnCol);", StringComparison.Ordinal));
            // 镜像松键门槛（2026-11-07）：Stop 必须在 is_playing 翻假**之前**
            // 取好松键决定。ManagedInput.Mirror 含 is_playing，事后判就是
            // 死代码，OS 层按键滞留到玩家物理再按同一个键。判据钉住取值
            // 表达式、取值时机（先于翻假）与门槛的实际使用，三缺一即红。
            fail += Check(projectRoot,
                "镜像松键门槛必须在 is_playing 翻假之前取好（否则 Stop 松键块恒死）",
                "Features\\Replay\\Runtime\\ReplayPlayer.cs",
                s =>
                {
                    string body = MethodBody(s, "Stop") ?? "";
                    int gate = body.IndexOf(
                        "bool releaseMirrorKeys = _mirrorUsedThisPlayback;",
                        StringComparison.Ordinal);
                    int flip = body.IndexOf("is_playing = false;", StringComparison.Ordinal);
                    return gate >= 0 && flip >= 0 && gate < flip
                        && body.Contains("if (releaseMirrorKeys)", StringComparison.Ordinal)
                        && body.Contains("_mirrorUsedThisPlayback = false;", StringComparison.Ordinal)
                        && !body.Contains("if (PlayMode && ManagedInput.Mirror)", StringComparison.Ordinal);
                });
            // Quartz 实时桥（2026-11-07）：石英雨滴的唯一活水是它打在
            // HookCallback 上的前缀，与回声抑制器同槽竞争注册顺序——谁先注册
            // 谁先跑，这就是「Windows API 对石英有概率不生效」的根因。桥必须
            // 走它的公共外部驱动（Begin/Key/End）+ HookKeys 兜底源，渲染期让路，
            // 泵与 seek 重建两处都要喂边。
            fail += Check(projectRoot,
                "Quartz 实时桥必须存在：外部驱动接管 + HookKeys 兜底 + 渲染让路",
                "Features\\Replay\\Runtime\\QuartzLiveBridge.cs",
                s => s.Contains("KvExternalDriver", StringComparison.Ordinal)
                    && s.Contains("Quartz.Game.HookKeys", StringComparison.Ordinal)
                    && s.Contains("Stopwatch.GetTimestamp", StringComparison.Ordinal)
                    && s.Contains("VideoRender.Active", StringComparison.Ordinal)
                    && s.Contains("internal static void Edge(ushort vk, bool down)", StringComparison.Ordinal)
                    && s.Contains("internal static void SeedHeld()", StringComparison.Ordinal)
                    && s.Contains("internal static void ResetLive()", StringComparison.Ordinal)
                    && s.Contains("internal static void Shutdown()", StringComparison.Ordinal));
            // 结算「最大同时按键数」（2026-11-08）：游戏默认只在 >10 时显示。
            // 判据要同时盯住四处：Transpiler 的精确 IL 匹配（按 maximumUsedKeys
            // 字段，不按裸常量 10——同方法里还有 HitMargin 枚举 10）、Feature
            // 注册、设置行、以及 IL 未命中时必须写警告。
            fail += Check(projectRoot,
                "结算最大按键数：Transpiler 必须按 maximumUsedKeys 字段匹配且漏配可诊断",
                "Features\\Results\\Patch_AlwaysShowMaxUsedKeys.cs",
                s => s.Contains("typeof(DetailedResults), \"GenerateResults\"", StringComparison.Ordinal)
                    && s.Contains("field.Name != \"maximumUsedKeys\"", StringComparison.Ordinal)
                    && s.Contains("!(list[i + 1].operand is sbyte threshold)", StringComparison.Ordinal)
                    && s.Contains("list[i + 1].operand = (sbyte)-1;", StringComparison.Ordinal)
                    && s.Contains("Debug.LogWarning", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "结算最大按键数：Feature 已注册且设置行已接线",
                "Main.cs",
                s => s.Contains("SetFeatureToggle(FeatureKeys.AlwaysShowMaxUsedKeys,", StringComparison.Ordinal)
                    && s.Contains("() => Settings.AlwaysShowMaxUsedKeys", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "结算最大按键数：回放页必须有设置行并走 i18n",
                "Pages\\Pages.cs",
                s => s.Contains("OnGui.Row(\"replay.maxusedkeys\", Settings.AlwaysShowMaxUsedKeys,", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "Quartz 实时桥：泵喂实时边沿；重建只播种净按住态（历史边沿会变成开局假雨）",
                "Features\\Replay\\Runtime\\ReplayPlayer.cs",
                s =>
                {
                    // PumpInput 有无参包装与真泵两个重载，MethodBody 只认第一个，
                    // 所以这里按调用计数而不是按方法体收窄。Edge 恰好一处（泵）；
                    // 重建走 SeedHeld 播种净态——历史边沿会变成开局假雨。
                    return CountOccurrences(s, "QuartzLiveBridge.Edge(aggregateVk, ev.IsPressed);") == 1
                        && CountOccurrences(s, "QuartzLiveBridge.SeedHeld();") == 1
                        && CountOccurrences(s, "QuartzLiveBridge.TryInstall();") == 1
                        && CountOccurrences(s, "QuartzLiveBridge.Shutdown();") == 1;
                });
            // CT 键位显示（2026-11-08）：CheryTools 的 KvRuntimeHost 每帧直接
            // 轮询 Unity Input，没有外部驱动。桥必须在它轮询之后改写结果，
            // 且不能只改按住态——按下沿与 _hasTrackedPressed 漏掉就会出现
            // 「键亮了但雨滴/统计不跟」的半截状态（MUT-D47）。
            fail += Check(projectRoot,
                "CT 键位桥：必须先开 Update 轮询门，再后置改写按住/按下沿并同步 _hasTrackedPressed",
                "Features\\Replay\\Runtime\\CheryToolsKvBridge.cs",
                s => s.Contains("KvRuntimeHost", StringComparison.Ordinal)
                    && s.Contains("PatchType.Postfix", StringComparison.Ordinal)
                    && s.Contains("PatchType.Prefix", StringComparison.Ordinal)
                    && s.Contains("Update_Prefix", StringComparison.Ordinal)
                    && s.Contains("_hasTrackedPressed.SetValue(__instance, true);", StringComparison.Ordinal)
                    && s.Contains("_polledKeys", StringComparison.Ordinal)
                    && s.Contains("_hasTrackedPressed", StringComparison.Ordinal)
                    && s.Contains("ManagedInput.IsHeldVk", StringComparison.Ordinal)
                    && s.Contains("ManagedInput.WasPressedThisFrame", StringComparison.Ordinal)
                    && s.Contains("_pollStateDown.SetValue(state, down);", StringComparison.Ordinal)
                    && s.Contains("Debug.LogWarning", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "CT 键位桥：回放开始挂载、模组重装复位",
                "Features\\Replay\\Runtime\\ReplayPlayer.cs",
                s => CountOccurrences(s, "CheryToolsKvBridge.TryInstall();") == 1)
                + Check(projectRoot,
                "CT 键位桥：Main 重装时复位静态安装标志",
                "Main.cs",
                s => s.Contains("Features.Replay.CheryToolsKvBridge.Reset();", StringComparison.Ordinal));
            // 开局对齐的按键重建（2026-11-07）：预备阶段的暖手输入是判定未开
            // 时的真实按键，游戏不认；回放开局若把它们重建成净按住态，判定
            // 开启一刻仍按着的键（实测 Nostalgia：Q/2/=/Back/Del）会从第一帧
            // 起亮成按住——「刚开始播放就有按键被按下」。锚点跳过必须同时
            // 作用于注入与重建两处，重建退回全前缀即红（MUT-D45）。
            fail += Check(projectRoot,
                "开局对齐必须让按键重建同样跳过判定开始前的前缀（预备阶段不许有假按住）",
                "Features\\Replay\\Runtime\\ReplayPlayer.cs",
                s =>
                {
                    string body = MethodBody(s, "FastForward") ?? "";
                    return body.Contains("bool runStartAlignment = false", StringComparison.Ordinal)
                        && body.Contains("int restoreFrom = runStartAlignment ? KeyEventIndex : 0;", StringComparison.Ordinal)
                        && body.Contains("RebuildHeldInputs(restoreFrom);", StringComparison.Ordinal);
                });
            // ㉓ 回放详情面板（2026-10-18 用户要求「点击回放文件可以看信息」）。
            //
            //    这块最容易出的错不是「没画出来」，而是**为了拿数据把文件装载了**：
            //    载入路径里那句 TryLoadKeybdSound 会无条件改写全局键盘音，
            //    于是「看一眼信息」就把当前正放的回放的键盘音顶掉——没有报错、
            //    现象是「播放到一半突然没键盘声了」，几乎追不到是点了详情。
            fail += Check(projectRoot,
                "㉓a 点文件名要能展开详情(ClickableLabel + Toggle + Draw)",
                "Pages\\Pages.cs",
                s => s.Contains("Gui.ClickableLabel(", StringComparison.Ordinal)
                    && s.Contains("ReplayInfoPanel.Toggle(captured)", StringComparison.Ordinal)
                    && s.Contains("ReplayInfoPanel.Draw(captured)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㉓b 读详情必须无副作用(走 ReadReplayData，不许 LoadReplay)",
                "Features\\Replay\\Data\\ReplayFileInfo.cs",
                s => s.Contains("ReplayManager.ReadReplayData(", StringComparison.Ordinal)
                    && !s.Contains("ReplayManager.LoadReplay(", StringComparison.Ordinal)
                    && !s.Contains("LoadReplayAuto(", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㉓c 删掉文件后要收起展开位(否则下一帧去读不存在的路径)",
                "Pages\\Pages.cs",
                s => MethodBody(s, "AfterReplayDeleted") is string ab
                    && ab.Contains("ReplayInfoPanel.Forget(", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㉓d 判定分布文案键必须是字面量表(动态拼键会被判成死键)",
                "Features\\Replay\\Data\\ReplayFileInfo.cs",
                s => CountOccurrences(s, "\"playback.judge.") >= 16
                    && s.Contains("JudgmentLocaleKeys", StringComparison.Ordinal));
            // ㉔ 官方关卡回放必须记录**真实 BPM**（2026-10-18 用户截图报「官方关卡
            //    的 BPM 怎么是个问号」）。
            //
            //    根因不在面板：录制时 `if (ADOBase.isOfficialLevel)` 那一段把
            //    `data.Bpm` 硬写成 0.0，面板再把 `<= 0` 渲染成「?」。
            //    面板的显示规则本身是对的（0 确实不该显示成 0 BPM）——所以
            //    修的地方在录制侧，判据也必须钉在录制侧，否则改面板只会把
            //    「?」变成「0」，仍然是错的。
            //
            //    **为什么填真值不会破坏校验**：TryStartPlayback 里的 Pitch/Bpm
            //    比对整段包在 `!ADOBase.isOfficialLevel &&` 后面，官方关卡从不比
            //    这两个值。判据因此要同时钉住两件事：写入的是活的取值函数，
            //    且该函数走 conductor（scnGame.instance 可能为 null）。
            fail += Check(projectRoot,
                "㉔ 官方关卡回放必须记录真实 BPM(硬写 0 会让详情面板显示「?」)",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => OfficialLevelBpmIsReal(s));
            // ㉕ 详情面板必须同时给 Accuracy 与 X-Accuracy（2026-10-18 用户报
            //    「有X-ACC少了ACC」）。
            //
            //    **为什么这不算"多加一行好看"**：两者不是同一指标的两种精度。
            //    xacc 按档位加权（TooEarly 也有 0.2 分），Accuracy 只数完美占比
            //    再加内档奖励——同一局可以 99.83% 与 96.5% 并存。只显示 xacc
            //    会让玩家以为"我几乎全完美，怎么才 97%"，且与游戏结算面板对不上。
            //
            //    判据钉两件事：① 面板真的两行都画；② Accuracy 不是另存字段，
            //    而是由判定分布按官方公式还原（老回放没有这个字段，另存必然
            //    对旧文件显示占位符）——所以必须走 HitMarginCompat.Accuracy。
            fail += Check(projectRoot,
                "㉕ 详情面板必须同时显示 Accuracy 与 X-Accuracy",
                "Pages\\ReplayInfoPanel.cs",
                s => MethodBody(s, "DrawStats") is string ds
                    && ds.Contains("playback.info.acc", StringComparison.Ordinal)
                    && ds.Contains("playback.info.xacc", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㉕b Accuracy 必须由判定分布还原(老回放没存这个字段，另存会显示占位符)",
                "Features\\Replay\\Data\\ReplayFileInfo.cs",
                s => s.Contains("HitMarginCompat.Accuracy(info.JudgmentCounts)", StringComparison.Ordinal));
            string timingState = SrcUtil.Source(projectRoot, "State/SpectreState.cs");
            string timingMain = SrcUtil.Source(projectRoot, "Main.cs");
            fail += Check(projectRoot,
                "㉕c 命中误差分析按回放与判定上下文缓存，不能在每个 IMGUI 绘制趟重算",
                "Pages\\Pages.cs",
                s => MethodBody(s, "DrawTimingSummary") is string timing
                    && timing.Contains("data == null || is_recording", StringComparison.Ordinal)
                    && MethodBody(s, "InvalidateTimingAnalysisCache") is string clearCache
                    && clearCache.Contains("timingAnalysisData = null;", StringComparison.Ordinal)
                    && clearCache.Contains("timingAnalysisReport = null;", StringComparison.Ordinal)
                    && MethodBody(s, "ApplyLoadedReplay").Contains("InvalidateTimingAnalysisCache();", StringComparison.Ordinal)
                    && MethodBody(timingState, "UnloadReplay").Contains("Pages.InvalidateTimingAnalysisCache();", StringComparison.Ordinal)
                    && MethodBody(timingState, "StartRecording").Contains("Pages.InvalidateTimingAnalysisCache();", StringComparison.Ordinal)
                    && MethodBody(timingMain, "Teardown").Contains("Pages.InvalidateTimingAnalysisCache();", StringComparison.Ordinal)
                    && timing.Contains("if (!cacheHit)", StringComparison.Ordinal)
                    && timing.Contains("ReplayAnalyzer.Analyze(data, out _)", StringComparison.Ordinal)
                    && timing.Contains("ReferenceEquals(timingAnalysisData, data)", StringComparison.Ordinal)
                    && timing.Contains("ReferenceEquals(timingAnalysisFloors, floors)", StringComparison.Ordinal)
                    && timing.Contains("ReferenceEquals(timingAnalysisConductor, conductor)", StringComparison.Ordinal)
                    && timing.Contains("timingAnalysisFloorFingerprint == floorFingerprint", StringComparison.Ordinal)
                    && timing.Contains("floorFingerprint = floorFingerprint * 31 + (floor?.speed.GetHashCode() ?? 0)", StringComparison.Ordinal)
                    && timing.Contains("timingAnalysisDifficulty == difficulty", StringComparison.Ordinal)
                    && timing.Contains("timingAnalysisSpeedTrial.Equals(speedTrial)", StringComparison.Ordinal)
                    && timing.Contains("timingAnalysisBpm.Equals(bpm)", StringComparison.Ordinal)
                    && timing.Contains("timingAnalysisPitch.Equals(pitch)", StringComparison.Ordinal)
                    && timing.Contains("timingAnalysisRecordingGeneration == data.RecordingGeneration", StringComparison.Ordinal)
                    && timing.Contains("timingAnalysisHitCount == data.HitSnapshots.Count", StringComparison.Ordinal)
                    && CountOccurrences(timing, "ReplayAnalyzer.Analyze(") == 1);
            // ㉖ 渲染必须**自己**把回放记录的倍速装回编辑器（2026-10-18 用户报
            //    「等待回放开始超时」且画面没变慢）。
            //
            //    根因在游戏源码里：`scnEditor.Play()` 对程序化调用无条件写
            //    `playbackSpeed = holdingControl ? shortcut/100f : 1f`
            //    （scnEditor.cs:7204-7205，holdingControl 只有真按住 Ctrl 才为真），
            //    紧接着 `RemakePath → SetupConductorWithLevelData` 用它推导
            //    `song.pitch`（scrConductor.cs:378-395）。而 TryStartPlayback 的
            //    倍速校验拿它与录像比对，于是**每次渲染都判 1x ≠ 1.5x 并拒绝**，
            //    StartPlaying 从未执行——关卡自己跑起来，10 秒后报超时。
            //
            //    修法不能是"让用户先按住 Ctrl 再点渲染"：渲染是自己重建关卡的，
            //    条件必须由渲染准备。判据钉三件事，缺一条都会退回原样：
            //      ① 注入点必须在 `RemakePath` 的 Prefix（Play() 内部唯一经过的钩子，
            //         早于 Play() 会被覆盖、晚于 Play() 时 pitch 已算错）；
            //      ② 写回的是回放数据里的 `PlaybackSpeed`，且受 `QuickPitched` 门控
            //         （非飙速录像写 1.5 会让校验按 1.0 通过、时间轴却已拉高）；
            //      ③ 作业收尾必须撤销武装（否则倍速泄漏到之后的手动重开关卡）。
            fail += Check(projectRoot,
                "㉖a 渲染必须自己装回录像倍速(Play() 会把程序化调用的倍速压成 1x)",
                "Features\\VideoRender\\Patches\\VideoRenderPatches.cs",
                // **必须锚到带 scnEditor 形参的那个 Prefix。** 本文件里还有
                // Patch_VideoPinSet.Prefix 等同名方法，MethodBody 取到的是第一个
                // （实测：第一版写成 MethodBody(s, "Prefix") 直接假红）。
                s => s.Contains("internal static void Prefix(scnEditor __instance)", StringComparison.Ordinal)
                    && s.Contains("ApplySpeedOverrideTo", StringComparison.Ordinal)
                    && s.Contains("nameof(scnEditor.RemakePath)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㉖b 倍速来源必须是录像的 PlaybackSpeed 且受 QuickPitched 门控",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => SpeedOverrideComesFromReplay(s));
            fail += Check(projectRoot,
                "㉖c 渲染收尾必须撤销倍速钉扎(否则泄漏到之后的手动重开关卡)",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                // 2026-10-19 收尾后台化后，这行随其余的"交还游戏"动作一起搬进了
                // ReleaseGameControl（原先直接写在 TearDown 体里）。
                // **判据跟着改，但原意不变**：撤销动作必须真实存在于收尾路径上——
                // 所以既要求 ReleaseGameControl 体里有它，又要求 TearDown 真的调用它。
                // 只查"文件里出现过 SpeedOverrideArmed = false"会把一处死代码也算通过。
                s => MethodBody(s, "ReleaseGameControl") is string rb
                    && rb.Contains("SpeedOverrideArmed = false", StringComparison.Ordinal)
                    && MethodBody(s, "TearDown") is string tb
                    && tb.Contains("ReleaseGameControl", StringComparison.Ordinal));
            // ㉖d 收尾后台化**之前**必须先交还游戏控制。
            //
            //    **这条守的是 2026-10-19 真实踩到的回归**：渲染期有三个虚拟时钟
            //    （PinnedSongPosition / UnscaledDeltaPin / RenderClockSource），
            //    它们的推进全在捕获循环里。原先收尾同步阻塞主线程，游戏没机会跑；
            //    把收尾搬到后台后，主线程空出来带着**冻结的时钟**继续跑游戏循环，
            //    现象就是「渲染结束后星球直接停住」——进度条已走完，星球不动。
            //
            //    判据钉的是**顺序**：Phases 里 ReleaseGameControl 必须出现在
            //    StartFinalizeOnWorker 之前。只查"两个名字都出现过"是假判据——
            //    顺序反了照样命中，而顺序反了正是这个 bug 的形态。
            fail += Check(projectRoot,
                "㉖d 后台收尾启动前必须已交还游戏控制(否则冻结时钟让星球停住)",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => MethodBody(s, "Phases") is string pb
                    && pb.IndexOf("ReleaseGameControl", StringComparison.Ordinal) >= 0
                    && pb.IndexOf("StartFinalizeOnWorker", StringComparison.Ordinal) >= 0
                    && pb.IndexOf("ReleaseGameControl", StringComparison.Ordinal)
                       < pb.IndexOf("StartFinalizeOnWorker", StringComparison.Ordinal));
            // ㉗ 「等待回放开始超时」必须**带出真正原因**（同一次用户报障）。
            //
            //    原先失败路径只有一句 wait_timeout；而日志里其实早有
            //    `拒绝: ... actual=1`——只是没人把它和超时联系起来。
            //    更糟的是 `!is_playing` 那条 continue 把后面两个接受条件全屏蔽，
            //    于是哪怕关卡已经在跑（songLive / PlayerControl），也只能空转到
            //    10 秒。判据：拒绝原因要接线到失败通知，且早退必须同时要求
            //    「关卡已在跑」——只看拒绝记录会误杀连发 Start_Rewind 中后一发成功的轮次。
            fail += Check(projectRoot,
                "㉗a 等待失败时必须报出真实拒绝原因(不许只说超时)",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => s.Contains("playbackRejectReason", StringComparison.Ordinal)
                    && s.Contains("Patch_StartRewind.LastReject", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㉗b 早退必须同时要求「关卡已在跑」+「有拒绝记录」(只看其一会误杀)",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => AwaitReplayAliveRequiresBoth(s));
            // ㉘ 等待回放开始的那段预算必须是**真实秒数**，不能是帧数。
            //
            //    2026-10-20 现场：scnGame 视频渲染报「等待回放开始超时」，日志里
            //    is_playing=True / songLive=True / state=Countdown。倒计时本身没坏，
            //    是预算算错了：SaveGlobalState 在等待之前就设好了
            //    Time.captureFramerate=fps / vSyncCount=0 / targetFrameRate≥1000，
            //    等待循环每帧只花亚毫秒级，旧版 600 帧不到一秒就跑完；而进
            //    PlayerControl 的判决（beatNumber 追上 adjustedCountdownTicks）走的是
            //    真实 AudioSettings.dspTime：buffer 0.5s + 4 拍 ≈ 2.1s，必然误报。
            //
            //    两条一起判，缺一条都能被「看起来改了」骗过：
            //    ① 方法体里不许再有按帧的循环预算（旧形态是 fps*10）；
            //    ② 必须真的用 System.Diagnostics.Stopwatch 计时。
            //    也不许改用 Time.realtimeSinceStartup / Time.unscaledTime——它们已被
            //    UnscaledDeltaPin 换成虚拟时钟，推进它的 TickFrame() 只在捕获循环里，
            //    等待期读到的值是冻住的，那等于把「太快误报」改成「永不超时」。
            fail += Check(projectRoot,
                "㉘ 等待回放的预算必须按真实秒数记(按帧算会在倒计时没走完时误报超时)",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => MethodBody(s, "AwaitReplayAlive") is string ab
                    && !ab.Contains("fps * 10", StringComparison.Ordinal)
                    && ab.Contains("System.Diagnostics.Stopwatch", StringComparison.Ordinal));
            // ㉙ 等待放行必须承认「倒计时也算回放已接管」。
            //
            //    2026-10-20 成片 Render_20261020_023143_再生.mp4 整段没有倒计时：
            //    旧闸要求 state==PlayerControl，而 scrController.Countdown_Update
            //    是「beatNumber 追上 adjustedCountdownTicks」才切 PlayerControl，
            //    beatNumber 又靠 songposition 逐拍 +1（每帧最多一拍），切状态时
            //    songposition 已经 ≈1.24 s ⇒ 捕获起点永远在倒计时之后。
            //
            //    判据拆成两半，缺一条都能被「看起来改了」骗过：
            //    ① 计数阶段的门必须真的是 States.Countdown（改成别的状态就红，
            //       这正是 MUT-D23 的手法）；
            //    ② 原来那两道 PlayerControl + 连续两帧正位置的闸必须保留——
            //       检查点开局 / forceNoCountdown 的谱面没有倒计时，全靠它挡
            //       「seek 还没把位置写回」的瞬间。
            fail += Check(projectRoot,
                "㉙ 等待放行必须允许倒计时阶段(否则倒计时整段录不到)且保留 PlayerControl 那道闸",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => CountdownReleaseKeepsPlayGate(s));
            // ㉚ 渲染选项里的「鼠标指针」开关必须真的通到像素上。
            //
            //    这一项最容易做成假功能：界面上加一行、Settings 加个字段，两边都
            //    编译过，但**没人把开关读到画帧的地方**——这正是本项目反复栽的
            //    「有开关、有说明、没实现」。三段分开判，红了能直接看出断在哪：
            //    ① 界面上有 `render.cursor` 这一行且回调真的写 RenderCursorOn；
            //    ② 渲染作业把设置交给画面源（frames.DrawCursor）；
            //    ③ 画面源在像素交付路径上真的调 CursorOverlay.Draw，且指针位置
            //       是 Grab 那一刻采样的（交付时现读会甩尾两三帧）。
            fail += Check(projectRoot,
                "㉚ 渲染选项里的鼠标指针开关必须接到 Settings.RenderCursorOn",
                "Pages\\Pages.cs",
                s => s.Contains("OnGui.Row(\"render.cursor\", !RenderBga && RenderCursorOn,", StringComparison.Ordinal)
                    && s.Contains("RenderCursorOn = v;", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㉛ 渲染作业必须把「录不录指针」交给画面源(否则开关只在界面上存在)",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => s.Contains("frames.DrawCursor = options.Cursor && !tenBit && !hdr10;", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㉜ 指针要在像素交付路径上画且位置随 Grab 采样(交付时现读会甩尾)",
                "Features\\VideoRender\\Pipeline\\VideoFrameSource.cs",
                s => CursorInkedIntoFrame(s));
            // ㉝ 渲染起点必须取**玩家点渲染时选中的砖块**，不许回退录像的 data.StartTile。
            //
            //    2026-10-21 现场：在第 N 块点「渲染」，成片却从第 0 块开始——必须在
            //    选中的地板上先手动播一次、退出，再渲染才正确。成因是起点取的是
            //    SpectreState.data.StartTile（录像里记的**录制时**起点），而玩家这次
            //    想从哪开始跟录像无关。
            //
            //    判据拆成四段，红了能直接看出断在哪一段：
            //    ① 起点由 ResolveRequestedStartFloor() 解析，且**抓取发生在重启之前**
            //       ——SwitchToPlayMode/Play() 会重开关卡，之后选区已经不是玩家原来那个；
            //    ② 解析只认 editor.selectedFloors[0].seqID（与 scnEditor.Play() 的
            //       SelectionIsSingle 分支同式），**不许读 GCS.checkpointNum**——那是
            //       Play() 写入的「上次播过哪里」，首次打开关卡时是 0，正是本 bug 的形态；
            //    ③ Phases 里不许再出现 StartTile：出现即回退；
            //    ④ 起点要真的送进 Play()：Clamp → SelectFloor → checkpointNum → Play 的顺序。
            fail += Check(projectRoot,
                "㉝ 渲染起点必须取玩家当前选区(不许回退录像的 data.StartTile)",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => RenderStartFloorComesFromSelection(s));
            // ㉞ 检查点开局（= 从中间砖块渲染）必须在 States.Checkpoint 放行。
            //
            //    2026-10-21 现场：从第 N 块点渲染，成片开头没有倒计时。根因不在倒计时
            //    长度，而在**放行条件**：从中间开局走的是 scrController.OnMusicScheduled
            //    的检查点分支（:1611 置 hasSongStarted=true → Scrub 到该砖块 entryTime
            //    − 4 拍 → :1613 ChangeState(States.Checkpoint)），**整段倒计时都在
            //    States.Checkpoint 里放完**，状态机从不经过 States.Countdown；而旧闸
            //    只认 Countdown / PlayerControl，于是一路等到 PlayerControl 才放行——
            //    那正好是倒计时结束的瞬间，开头必然丢失。
            //
            //    四段缺一不可，每段对应一种「看起来改了」的假修：
            //    ① checkpointing 这个活变量真的从 controller.state 取 States.Checkpoint；
            //    ② levelRunning 把 checkpointing 算作「关卡在跑」，否则等待期会被
            //       LastReject 早退判死，还没放行就先报失败；
            //    ③ hasSongStarted 那条放行路要**同时**认 checkpointing——只做 ①② 不做
            //       这里，状态认得出来却仍然不放行（这正是本 bug 的半修形态）；
            //    ④ 那条路保留 freshStartPosition 新鲜度闸：hasSongStarted 一旦为真就
            //       永远为真，不做新鲜度判断的话，上一轮播完位置停在结尾，下一轮等待
            //       会立刻误放行（录到一段空转画面）。
            fail += Check(projectRoot,
                "㉞ 检查点开局(从中间渲染)必须在 Checkpoint 放行(否则倒计时整段录不到)",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => CheckpointStartCanRelease(s));
            // ㉟ 控件宽度必须按**实测文案**算，不许写死。
            //
            //    2026-10-27 用户截图：云配置备份那两颗按钮的英文文案
            //    「Upload Config to Cloud」被截成「Jpload Config to Clouc」——
            //    按钮矩形写死 150f，而文案比 150 宽。同类写法当时还有 10 处
            //    （回放/删除/卸载/打开关卡/换目录…），全部在长文案语言下裁字。
            //
            //    为什么判据是「禁止写死」而不是「把 150 调成 190」：调数字只对
            //    当下这一种语言有效，14 张语言表里还有更长的（西语
            //    「Confirmar eliminación」、俄语「Подтвердить удаление」）。唯一
            //    不随语言失效的做法是量出来。
            //
            //    ① Pages.cs 里不许再出现 GUILayout.Width(数字：按钮、徽章、
            //       尺寸标签一律走 Gui.ButtonW / Gui.BadgeRect；
            //    ② 按钮文案不许内联 Loc.*：不先取到变量就无从测宽，这一条正好
            //       卡住「看着改了、其实还是老写法」的半修形态；
            //    ③ 测宽工具必须真的走 GUIStyle.CalcSize，而不是又一张常量表。
            fail += Check(projectRoot,
                "㉟a 布局宽度不许写死(GUILayout.Width(数字) 一律禁止：长文案语言会裁字)",
                "Pages\\Pages.cs",
                s => NoNumericLayoutWidth(s));
            fail += Check(projectRoot,
                "㉟b 按钮文案不许内联 Loc.*(必须先取变量才谈得上按文案测宽)",
                "Pages\\Pages.cs",
                s => ButtonsHoistCaption(s));
            fail += Check(projectRoot,
                "㉟c 测宽工具必须走 GUIStyle.CalcSize(ButtonW/BadgeRect)",
                "Ui\\Gui.cs",
                s => WidthToolsMeasureText(s));
            // ㊱ label 派生样式必须**逐个显式** clipping=Clip。
            //
            //    2026-10-29 用户截图：回放列表里长文件名的尾部「钻进」右侧
            //    「回放」按钮底下，字面消失。根因是 UMM 把 skin.label 的 clipping
            //    改成了 Overflow（Gui.cs Ensure 的注释里有来历），克隆自它的样式
            //    全部继承：超出矩形的文字不是裁掉，而是**继续画出去**；同一行
            //    右侧的按钮是后画的，底色正好盖在溢出的字上。同一根因此前已经
            //    各修过一轮局部：输入框用 BeginClip 自剪、说明文字显式设了 Clip
            //    ——都是哪疼修哪，其余八个 label 派生样式一直漏着。
            //
            //    判据逐个初始化器检查：每个 new GUIStyle(GUI.skin.label) 的
            //    大括号里必须写明 clipping = TextClipping.Clip。只写 clipping
            //    不写值、或写成 Overflow，都算失败——这条防的是「新加一个样式
            //    忘了设」和「顺手把显式设置删掉当冗余」两种回归。
            fail += Check(projectRoot,
                "㊱ label 派生样式必须逐个显式 Clip(继承 Overflow 会把字画进后画控件底下)",
                "Ui\\Gui.cs",
                s => LabelStylesExplicitlyClip(s));
            // ㊲ 顶栏状态徽章必须按文案实测宽度（右缘对齐、向左生长）。
            //
            //    ㉟ 那轮把列表徽章/按钮全改成了实测宽（写死 46f/150f 在长文案
            //    语言下裁字），但 Header 里的状态徽章漏网：写死 122×20，而状态
            //    是一整句话（status.all_off 最长 22 个字 ≈ 240px），文字会从
            //    胶囊两边溢出。判据钉在 Header 方法体内：宽度必须来自
            //    _smallC.CalcSize，且写死的 -132f 定位不许回来。只查整个文件
            //    是假判据——BadgeRect 里合法地有 CalcSize，会把没修的 Header
            //    陪绿。
            fail += Check(projectRoot,
                "㊲ 顶栏徽章必须按文案实测宽(写死 122 时长状态句从胶囊两边溢出)",
                "Ui\\Gui.cs",
                s => HeaderBadgeMeasuresText(s));
            // ㊳ OnGui 的行助手同样不许写死布局宽度。㉟a 只扫 Pages.cs，而
            //    行助手里有一批写死宽度的按钮：2026-10-30 用户截图，键位重映射
            //    行的「Delete」在英文下比写死的 56px 内容区宽，按钮样式把词折成
            //    两行，22px 高的按钮装不下两行，字被拦腰裁断——「Clear」短所以
            //    没事，看上去就像随机坏。键位槽写死 74 同理：长键名
            //    （PrintScreen）与等待提示（按下任意键…）都会折行。宽度纪律与
            //    Pages.cs 同一套：要么 Gui.ButtonW 实测，要么走具名常量。
            fail += Check(projectRoot,
                "㊳ OnGui 行助手布局宽度不许写死(重映射行 Delete 折行被拦腰裁断)",
                "Ui\\OnGui.cs",
                s => NoNumericLayoutWidth(s));
            // ㊴ 渲染期雨滴时钟换轨（RenderOverlayCapture）。
            //
            //    0.1.6 用户观察：JRP 雨滴动画吃 KeyViewer.CurrentTicks——Stopwatch
            //    墙钟；渲染期游戏时间钉到虚拟时钟后，「游戏画面」来源的成片里
            //    雨滴全是快放废片（屏幕观察：渲染时雨速不变）。
            //    修法与画面来源无关：会话开始即给 CurrentTicks 挂手工前缀
            //    （PatchManager.RegisterManualPrefix），渲染期返回「Stopwatch 锚点
            //    + UnscaledDeltaPin 虚拟时钟增量」——与画面同一权威时钟。
            //    两段接线缺一就是「雨速不对」：
            //    ① 帧源必须调 InstallClockOverride（**无条件**，纯净相机/游戏画面
            //       都要），且必须在 surface 分支**之前**——放 CleanCamera 分支里
            //       等于「游戏画面」来源永远走不到（2026-10-31 实测修过的错位）；
            //       InstallCameraCapture 则只在纯净相机分支里；
            //    ② 前缀必须真走 RegisterManualPrefix + 虚拟时钟读数。
            fail += Check(projectRoot,
                "㊴a 帧源必须无条件调 RenderOverlayCapture.InstallClockOverride，且在 surface 分支之前（两种来源的雨速都依赖它）",
                "Features\\VideoRender\\Pipeline\\VideoFrameSource.cs",
                s => s.Contains("RenderOverlayCapture.InstallClockOverride(overlayExcludeTypes)", StringComparison.Ordinal)
                    && s.Contains("RenderOverlayCapture.InstallCameraCapture(", StringComparison.Ordinal)
                    && s.IndexOf("RenderOverlayCapture.InstallClockOverride(overlayExcludeTypes)", StringComparison.Ordinal)
                        < s.IndexOf("if (surface == VideoSurface.CleanCamera)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊴b 雨滴时钟必须换轨到虚拟时钟（墙钟雨滴在慢放成片里是快放废片）",
                "Features\\VideoRender\\Pipeline\\RenderOverlayCapture.cs",
                s => s.Contains("PatchManager.RegisterManualPrefix", StringComparison.Ordinal)
                    && s.Contains("UnscaledDeltaPin.CurrentUnscaledF", StringComparison.Ordinal));
            // Quartz ships its own KeyViewer and wall-clock rain timeline. Its
            // public KvExternalDriver is the intended offline-render bridge:
            // Begin supplies the virtual clock, Key supplies replay edges, End
            // restores physical input. Missing any one leaves the same visible
            // symptom (rain speed or key highlights wrong) with a different cause.
            fail += Check(projectRoot,
                "㊴c Quartz KeyViewer 必须接入外部时钟、按键流并在收尾恢复",
                "Features\\VideoRender\\Pipeline\\RenderOverlayCapture.cs",
                s => s.Contains("Quartz.Features.KeyViewer.KvExternalDriver", StringComparison.Ordinal)
                    && s.Contains("AccessTools.Method(driver, \"Begin\"", StringComparison.Ordinal)
                    && s.Contains("AccessTools.Method(driver, \"Key\"", StringComparison.Ordinal)
                    && s.Contains("AccessTools.Method(driver, \"End\"", StringComparison.Ordinal)
                    && s.Contains("quartzBegin.Invoke", StringComparison.Ordinal)
                    && s.Contains("quartzKey.Invoke", StringComparison.Ordinal)
                    && s.Contains("quartzEnd?.Invoke", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊴d 回放按键与跳转重建必须同步喂给 Quartz KeyViewer（它不读 ManagedInput/SkyHook）",
                "Features\\Replay\\Runtime\\ReplayPlayer.cs",
                s => s.Contains("RenderOverlayCapture.QuartzKey(aggregateVk, ev.IsPressed)", StringComparison.Ordinal)
                    && s.Contains("RenderOverlayCapture.ResetQuartzKeys()", StringComparison.Ordinal)
                    && HasMethodSpan(s, "private static void RebuildHeldInputs(int restoreFrom = 0)",
                        "internal static void SyncQuartzHeld()", out string rebuildBody)
                    && rebuildBody.Contains("RenderOverlayCapture.ResetQuartzKeys()", StringComparison.Ordinal)
                    && rebuildBody.Contains("RenderOverlayCapture.QuartzKey(vk, true)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊴e SeekToTime 必须复用同一份按键重建（跳转中途按下/抬起不能只改一端）",
                "Features\\Replay\\Runtime\\ReplayPlayer.cs",
                s => MethodBody(s, "SeekToTime") is string body
                    && body.Contains("RebuildHeldInputs()", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊴f 私有 PumpInput 必须把回放按键边界注入 Quartz（同名无参重载不算）",
                "Features\\Replay\\Runtime\\ReplayPlayer.cs",
                s => HasMethodSpan(s, "private static void PumpInput(double songPosition",
                    "internal static bool ReplayHitOld",
                    out string pumpBody)
                    && pumpBody.Contains("RenderOverlayCapture.QuartzKey(aggregateVk, ev.IsPressed)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊴g 首帧必须在 Quartz 丢弃初始化队列后重新补按住键，且先于 Grab",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => IndexBefore(s,
                    "if (frameIndex == 0)\n                ReplayPlayer.SyncQuartzHeld();",
                    "frames.Grab(capturedFrames++, frameSongPosition);"));
            fail += Check(projectRoot,
                "㊴h 帧源构造失败必须回滚 Quartz/时钟、相机目标和预览纹理",
                "Features\\VideoRender\\Pipeline\\VideoFrameSource.cs",
                s => s.Contains("catch\n        {\n            CleanupOnConstructionFailure();\n            throw;\n        }", StringComparison.Ordinal)
                    && MethodBody(s, "CleanupOnConstructionFailure") is string cleanup
                    && cleanup.Contains("RestoreTargets()", StringComparison.Ordinal)
                    && cleanup.Contains("texture.Release()", StringComparison.Ordinal));
            // 判定飘字隐藏（2026-11-14 用户报：纯净相机成片里全是判定文本）。
            // 游戏判定飘字是世界空间 TMP（sortingOrder 100），主相机直接画进
            // 捕获纹理——画布 opt-in 罩不住；游戏侧全部调用点汇入
            // scrHitTextManager.ShowHitText 唯一入口。两处接线缺一就是
            // 「纯净成片带判定文本」：
            // ① 常驻前缀 + 体内早退门（只在 CleanCamera 来源生效）；
            // ② 帧源构造上报 CurrentSurface，构造失败与 Dispose 都清——
            //    泄漏会误判下一轮渲染的来源。
            fail += Check(projectRoot,
                "判定飘字：ShowHitText 前缀常驻早退，且只拦纯净相机来源",
                "Features\\VideoRender\\Patches\\VideoRenderPatches.cs",
                s => s.Contains("typeof(scrHitTextManager), nameof(scrHitTextManager.ShowHitText)", StringComparison.Ordinal)
                    && s.Contains("VideoRender.Active && VideoRender.CurrentSurface == VideoSurface.CleanCamera", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "判定飘字：CurrentSurface 随帧源装/卸（构造上报、失败与 Dispose 都清）",
                "Features\\VideoRender\\Pipeline\\VideoFrameSource.cs",
                s => s.Contains("VideoRender.CurrentSurface = surface;", StringComparison.Ordinal)
                    && MethodBody(s, "CleanupOnConstructionFailure") is string hitTextCleanup
                    && hitTextCleanup.Contains("VideoRender.CurrentSurface = null;", StringComparison.Ordinal)
                    && MethodBody(s, "Dispose") is string hitTextDispose
                    && hitTextDispose.Contains("VideoRender.CurrentSurface = null;", StringComparison.Ordinal));
            // Legacy（r148）口径公式按反编译校正（2026-11-14，feeed7081
            // CalculatePercentAcc）：旧 X-Acc 分母 = 全部判定条数（Multipress@0.0
            // 只进分母）、旧 Accuracy 分子不含多压、1e-4 扣减两版本都在
            //（r148 扣 deadTiles——不是判定档、无法从分布重建，旧口径缺失已记录）。
            fail += Check(projectRoot,
                "Legacy 口径公式按 r148 反编译校正（Multipress 只进分母/分子不含多压/扣减无条件）",
                "Features\\Compat\\HitMarginCompat.cs",
                s => s.Contains("Add(0.0, \"Multipress\");", StringComparison.Ordinal)
                    && s.Contains("Add(1.0, \"XPerfect\", \"PerfectMinus\", \"Perfect\", \"PerfectPlus\", \"Auto\", \"Midspin\");", StringComparison.Ordinal)
                    && s.Contains("HasXPerfect ? PerfectFamily : LegacyAccuracyFamily", StringComparison.Ordinal)
                    && s.Contains("        acc -= SumSet(counts, FailedFloorFamily) * 0.0001;", StringComparison.Ordinal)
                    && s.Contains("return HasXPerfect ? sum + SumSet(counts, FailedFloorFamily) : sum;", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "Legacy 口径：X-Acc 分母必须含无权重判定档（OverPress 同 Multipress，只进分母）",
                "Features\\Compat\\HitMarginCompat.cs",
                s => s.Contains("Add(0.0, \"OverPress\");", StringComparison.Ordinal)
                    && s.Contains("foreach (var pair in LegacyXAccWeights)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "跨口径精准度：结算详情必须内联另一口径值（仅 3.4.0 展示，同开关，xacc 惩罚与官方同规则）",
                "Features\\Results\\Patch_CrossEraAccuracy.cs",
                s => s.Contains("typeof(DetailedResults), \"GenerateResults\", PatchType.Postfix", StringComparison.Ordinal)
                    && s.Contains("Feature = FeatureKeys.CrossEraAccuracy", StringComparison.Ordinal)
                    && s.Contains("if (!SpectreReplay.Features.Compat.HitMarginCompat.HasXPerfect)", StringComparison.Ordinal)
                    && s.Contains("Persistence.showXAccuracy", StringComparison.Ordinal)
                    && s.Contains("scnEditor.instance == null", StringComparison.Ordinal)
                    && s.Contains("HitMarginCompat.LegacyXAcc", StringComparison.Ordinal)
                    && s.Contains("HitMarginCompat.LegacyAccuracy", StringComparison.Ordinal)
                    && s.Contains("marginTracker.hitMarginsCount", StringComparison.Ordinal)
                    && s.Contains("text.Insert(pct + 1", StringComparison.Ordinal)
                    && s.Contains("status.results.xAccuracy", StringComparison.Ordinal)
                    && s.Contains("ToString(\"0.00\", CultureInfo.InvariantCulture)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "跨口径精准度：回放摘要必须带跨口径字段（仅 3.4.0 展示，惩罚规则与现役口径行一致）",
                "Features\\Replay\\Data\\ReplayFileInfo.cs",
                s => s.Contains("internal double CrossXacc = -1.0;", StringComparison.Ordinal)
                    && s.Contains("internal double CrossAccuracy = -1.0;", StringComparison.Ordinal)
                    && s.Contains("if (SpectreReplay.Features.Compat.HitMarginCompat.HasXPerfect)", StringComparison.Ordinal)
                    && s.Contains("HitMarginCompat.LegacyXAcc(", StringComparison.Ordinal)
                    && s.Contains("HitMarginCompat.LegacyAccuracy(", StringComparison.Ordinal)
                    && s.Contains("info.CrossXacc = crossX;", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "跨口径精准度：回放信息面板必须接跨口径行（仅 3.4.0 展示，无分布不画）",
                "Pages\\ReplayInfoPanel.cs",
                s => s.Contains("if (Settings.CrossEraAccuracy && (info.CrossAccuracy >= 0.0 || info.CrossXacc >= 0.0))", StringComparison.Ordinal)
                    && s.Contains("Gui.KeyValueNarrow(CrossAccKey(), AccText(info.CrossAccuracy), Gui.TextCol);", StringComparison.Ordinal)
                    && s.Contains("Gui.KeyValueNarrow(CrossXaccKey(), XaccText(info.CrossXacc), Gui.TextCol);", StringComparison.Ordinal)
                    && s.Contains("playback.info.acc.legacy", StringComparison.Ordinal)
                    && s.Contains("playback.info.xacc.legacy", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "跨口径开关必须注册 FeatureToggle（Main.SetFeatureToggle）",
                "Main.cs",
                s => s.Contains("SetFeatureToggle(FeatureKeys.CrossEraAccuracy,", StringComparison.Ordinal)
                    && s.Contains("() => Settings.CrossEraAccuracy);", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "跨口径开关必须有设置行（回放页 OnGui.Row + Commit）",
                "Pages\\Pages.cs",
                s => s.Contains("OnGui.Row(\"replay.crosseraacc\", Settings.CrossEraAccuracy,", StringComparison.Ordinal)
                    && s.Contains("Settings.CrossEraAccuracy = v; Commit(); });", StringComparison.Ordinal));
            // 跨版本判定分布重排（2026-11-14 用户追问发现）：分布按录制版本
    //        枚举顺序存、按当前枚举读，0–3 之外整体错位。两处接线缺一就是
    //        「升级游戏后旧回放的判定分布/重算精准度/跨口径行全错位」：
            // ① 兼容层：SpVersion（"r149"）优先、无版本戳按桶数（12=Legacy、
    //        ≥16=Modern）判录制布局，按名重排到当前枚举（旧 Perfect→
    //        PerfectMinus；三档落旧枚举并回 Perfect 桶；缺名丢弃计数入日志）；
            // ② 回放摘要：ParseJudgments 结果必须过 RemapJudgments（带 SpVersion），
    //        且旧的「不需要转换」过度承诺注释必须已经移除。
            fail += Check(projectRoot,
                "跨版本分布重排：兼容层必须按 SpVersion/桶数判布局并按名重排到当前枚举",
                "Features\\Compat\\HitMarginCompat.cs",
                s => s.Contains("internal const int XPerfectSinceBuild = 150;", StringComparison.Ordinal)
                    && s.Contains("DistributionEra", StringComparison.Ordinal)
                    && s.Contains("RemapJudgments", StringComparison.Ordinal)
                    && s.Contains("LegacyLayout", StringComparison.Ordinal)
                    && s.Contains("ModernLayout", StringComparison.Ordinal)
                    && s.Contains("return build >= XPerfectSinceBuild ? AccEra.Modern : AccEra.Legacy;", StringComparison.Ordinal)
                    && s.Contains("|| name == \"Midspin\"))", StringComparison.Ordinal)
                    && s.Contains("判定分布重排：", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "跨版本分布重排：回放摘要必须带 SpVersion 过 RemapJudgments，过度承诺注释已移除",
                "Features\\Replay\\Data\\ReplayFileInfo.cs",
                s => s.Contains("HitMarginCompat.RemapJudgments(ParseJudgments(data.JudgmentList ?? \"\"), data.SpVersion)", StringComparison.Ordinal)
                    && !s.Contains("自动对上本版语义", StringComparison.Ordinal));
            // 星球读值修正（2026-11-15，第六版 = 全部回退，星球读钉扎原值）。
            // 同曲同段 A/B 实测：旧成片（无补丁）星球贴砖；v4/v5（提前一帧+判定
            // 钳制）星球恒定前冲一个可视步长（60fps/快图一帧 16°+）再叠「停一帧
            // 跳两帧」，观感上就是飘移。判定走 hitTick 与星球无相位冲突，快歌
            // 单帧大步进是帧率量化（物理上限），时钟层无解。本判据钉住：
            // ① 星球读值就是钉扎原值（不许任何提前/钳制/偏移）；
            // ② 星球补丁类已删除（不许复活）；
            // ③ 钉扎纯等步长（v1/v2 的教训）。
            fail += Check(projectRoot,
                "星球读值必须等于钉扎原值（五版补偿全部实测有害，不许任何提前/钳制）",
                "Features\\VideoRender\\Pipeline\\VideoRender.cs",
                s => !s.Contains("PlanetSongPosition", StringComparison.Ordinal)
                    && !s.Contains("PinnedFrameLength", StringComparison.Ordinal)
                    && !s.Contains("PlanetClampTick", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "星球时钟补丁必须保持删除（提前一帧 A/B 实测导致星球前冲飘移）",
                "Features\\Replay\\Runtime\\ReplayPlayer.cs",
                s => !s.Contains("TryPeekNextHitTime", StringComparison.Ordinal)
                    && !s.Contains("PlanetClampTick", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "渲染钉扎必须纯等步长（相位补偿两版均实测失败，不许再加回时钟调制）",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => s.Contains("VideoRender.PinnedSongPosition = anchorSongPosition + (elapsed - pinnedElapsed) * pitch;", StringComparison.Ordinal)
                    && !s.Contains("PinResidual", StringComparison.Ordinal)
                    && !s.Contains("AlignPinToKeyEvent", StringComparison.Ordinal)
                    && !s.Contains("TryPeekNextEventTime", StringComparison.Ordinal));
            // 渲染健壮性（2026-11-08 他人日志）：① 分辨率中止必须打印新旧尺寸，
            // 否则无法定位是谁改了窗口；② 重锚顶满 4 次 = 游戏时钟没跟上，继续
            // 渲染只会产出冻结画面+黑帧，必须明确中止；③ 黑帧攒到 10 个要给
            // 「改用纯净相机」的建议（2026-11-12 起黑帧只剩开局连败形态，
            // 正常失败已由帧源用上一帧顶替，阈值相应收紧）。④ 旧"兼容路径警告"
            // 子句已随确定性时钟重构移除（不再有 fallback 路径），由 ⑮f 钉装配不变量。
            fail += Check(projectRoot,
                "渲染健壮性：分辨率中止带新旧尺寸、重对齐循环中止、黑帧建议",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => s.Contains("渲染中止：窗口分辨率 ", StringComparison.Ordinal)
                    && s.Contains("frames.SrcWidth + \"x\" + frames.SrcHeight", StringComparison.Ordinal)
                    && s.Contains("if (reAnchors >= 4)", StringComparison.Ordinal)
                    && s.Contains("rendervideo.reanchor_loop", StringComparison.Ordinal)
                    && s.Contains("failedReadbacks == 10", StringComparison.Ordinal));
            // 混音静音日志限流 + WAV 写缓冲（2026-11-12 性能审查）：240fps 下
            // 帧长短于 dsp 缓冲，约 1/5 的帧天然 0 样本（数据无损、分帧不均），
            // 孤立静音逐条打在他人日志里刷出 3956 条（每条 Debug.Log 都带堆栈
            // 捕获与 IO）。判据：①孤立静音必须限流（isolated 采样，0.5s 预算）；
            // ②静音累计必须进判死汇总（限流后密度信息只在这里可见）；
            // ③WAV 写缓冲必须显式放大（默认 4KB 在 240fps 下几乎每帧进内核）。
            fail += Check(projectRoot,
                "混音静音日志限流、累计进汇总、WAV 写缓冲放大",
                "Features\\VideoRender\\Pipeline\\VideoAudioTrack.cs",
                s => s.Contains("bool isolated = silentFrames == 1;", StringComparison.Ordinal)
                    && s.Contains("frameNo - lastSilentLogFrame >= System.Math.Max(1, fps / 2)", StringComparison.Ordinal)
                    && s.Contains("silentSeen++", StringComparison.Ordinal)
                    && s.Contains("\" silentTotal=\"", StringComparison.Ordinal)
                    && s.Contains("FileShare.Read, 65536", StringComparison.Ordinal));
            // 回读失败顶替（2026-11-12 他人日志：Intel Iris Xe + 240fps 下
            // AsyncGPUReadback 间歇 hasError，439/18081 帧（2.43%）被黑帧顶替
            // ——正是「成片一闪一闪」的根因）。修复 = 帧源**引用保留**上一个
            // 成功帧（首版常驻副本每帧一次 8MB BlockCopy，240fps 下烧掉 ~10%
            // 帧预算，2026-11-12 性能审查撤换），失败帧复制它顶替；上个成功帧
            // 缺位才黑帧。判据钉四处：
            // ① 完成回调在 CopyTo 后发布像素，FIFO 交付才更新保留源；
            // ② 在途回读租独立缓冲，不能借用尚未退役的保留帧；
            // ③ 泵写完保留帧必须 hold（RecycleOrHold 的 ==heldFrame 分支）；
            // ④ 完成日志必须带顶替统计（排查「画面微顿」的第一现场）。
            fail += Check(projectRoot,
                "回读失败必须引用保留上一帧顶替而非黑帧（零每帧拷贝）",
                "Features\\VideoRender\\Pipeline\\VideoFrameSource.cs",
                s => IndexBefore(s, "data.CopyTo(pixels);", "flight.Pixels = pixels;")
                    && s.Contains("buffers.HoldFrame(pixels);", StringComparison.Ordinal)
                    && s.Contains("buffers.RecycleOrHold(pixels);", StringComparison.Ordinal)
                    && s.Contains("buffers.TryRentSubstitute(frameBytes, out byte[] source, out pixels)", StringComparison.Ordinal)
                    && s.Contains("Buffer.BlockCopy(source, 0, pixels, 0, frameBytes);", StringComparison.Ordinal)
                    && s.Contains("finally { buffers.ReleaseSubstituteSource(source); }", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "回读顶替统计必须进完成日志",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => s.Contains("回读顶替统计：重复上一帧 ", StringComparison.Ordinal)
                    && s.Contains("frames.SubstituteCount", StringComparison.Ordinal)
                    && IndexBefore(s, "回读顶替统计：重复上一帧 ", "replay video complete"));
            // 成功帧的回收必须走 RecycleOrHold：裸 Recycle 会把保留帧提前回池，
            // 被复用覆盖后顶替读到的就是新画面（顶替语义被静默破坏）。
            fail += Check(projectRoot,
                "成功帧回收必须走 RecycleOrHold（保留帧不提前回池）",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => s.Contains("pendingRecycle = frames.RecycleOrHold", StringComparison.Ordinal)
                    && s.Contains("encoder.TrySubmit(pendingPixels, pendingPixels.Length, pendingRepeats, pendingRecycle", StringComparison.Ordinal)
                    && !s.Contains("frames.Recycle,", StringComparison.Ordinal));
            // 渲染期歌曲排程推迟（2026-11-08 用户实测：画面源冷启动 1.3s 实时
            // 烧掉剩余倒计时，成片从歌曲 0 拍开始，倒计时整段丢失）。三条硬序：
            // ① Arm 必须在 SwitchToPlayMode 之前——rewind 链在场景加载中就会调
            //   StartMusic，晚了第一发就漏掉；
            // ② Release 必须在 dsp 钉扎与 captureFramerate 之后——排程读到的才是
            //   虚拟时钟，从释放帧起与原生音频逐帧锁定；
            // ③ 三者都在，顺序错了等于没做（冷启动窗口照样烧倒计时）。
            fail += Check(projectRoot,
                "渲染期 StartMusic 必须推迟到捕获就绪（Arm 先于 SwitchToPlayMode，Release 在钉扎之后）",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => s.Contains("Patch_VideoDeferStartMusic.Arm();", StringComparison.Ordinal)
                    && s.IndexOf("Patch_VideoDeferStartMusic.Arm();", StringComparison.Ordinal)
                        < s.IndexOf("SpectreState.PlayActions.SwitchToPlayMode();", StringComparison.Ordinal)
                    && s.IndexOf("UnscaledDeltaPin.InstallDsp();", StringComparison.Ordinal)
                        < s.IndexOf("Patch_VideoDeferStartMusic.Release();", StringComparison.Ordinal)
                    && s.IndexOf("Time.captureFramerate = fps;", StringComparison.Ordinal)
                        < s.IndexOf("Patch_VideoDeferStartMusic.Release();", StringComparison.Ordinal));
            // JRP 雨滴时钟（2026-11-08 用户报「渲染成片雨滴快很多」）：JRP 1.6
            // 的 get_CurrentTicks 带 aggressiveinlining，JIT 可能把值内联进雨滴
            // 循环，只补 getter 管不到内联副本。必须把 RainManager.Update /
            // ToStopwatchTicks / KeyViewerUpdater.Update 三处调用点也替换成
            // RainClockTicks，并配手动 Transpiler 的注册/还原 API。
            fail += Check(projectRoot,
                "JRP 雨滴时钟：必须替换 RainManager.Update 等三处 get_CurrentTicks 调用点（防 aggressiveinlining）",
                "Features\\VideoRender\\Pipeline\\RenderOverlayCapture.cs",
                s => s.Contains("InstallCallSitePatch(kv, \"ToStopwatchTicks\")", StringComparison.Ordinal)
                    && s.Contains("InstallCallSitePatch(kv, \"OnKeyEvent\")", StringComparison.Ordinal)
                    && s.Contains("InstallCallSitePatch(rain, \"Update\")", StringComparison.Ordinal)
                    && s.Contains("InstallCallSitePatch(updater, \"Update\")", StringComparison.Ordinal)
                    && s.Contains("AccessTools.Method(type, methodName)", StringComparison.Ordinal)
                    && s.Contains("PatchManager.RegisterManualTranspiler(", StringComparison.Ordinal)
                    && s.Contains("internal static long RainClockTicks()", StringComparison.Ordinal)
                    && s.Contains("RainClockToStopwatchTicks(long eventTicks)", StringComparison.Ordinal)
                    && s.Contains("callee.Name == \"get_CurrentTicks\"", StringComparison.Ordinal)
                    && s.Contains("callee.Name == \"ToStopwatchTicks\"", StringComparison.Ordinal)
                        && s.Contains("list[i].operand = bridgeLong;", StringComparison.Ordinal)
                    && s.Contains("PrimeAnchor();", StringComparison.Ordinal)
                    && s.Contains("ClearQuartzHeldOnUninstall();", StringComparison.Ordinal)
                    && s.Contains("JRP 雨滴时钟：调用点替换 0 处", StringComparison.Ordinal)
                    // 时钟域必须是 JRP 自己的 Elapsed 相对域；GetTimestamp 的绝对
                    // QPC 域会与 ToStopwatchTicks 的 _eventOffsetTicks 错位，
                    // 让雨滴在一帧内消失（2026-11-08 二次实测）。
                    && s.Contains("long jrp = ReadJrpClockTicks();", StringComparison.Ordinal)
                    && s.Contains("* 10_000_000L", StringComparison.Ordinal)
                    && s.Contains("watch.ElapsedTicks", StringComparison.Ordinal)
                    && !s.Contains("anchorStopwatchTicks", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "JRP 雨滴时钟：手动 Transpiler 必须有注册与还原两个 API",
                "Patch\\Shared\\PatchManager.cs",
                s => s.Contains("RegisterManualTranspiler(", StringComparison.Ordinal)
                    && s.Contains("UnpatchManualTranspiler(", StringComparison.Ordinal));
            // ㊵ 开放 API：其它 mod 的画布经 SpectreAPI 登记进同一注册表。
            //    门面必须真转发到注册表（RenderOverlayCapture 的
            //    RegisterExternal/UnregisterExternal）——只加门面不接线，
            //    别人登记了画布也进不了片（有开关、没实现的 API 版）。
            fail += Check(projectRoot,
                "㊵ SpectreAPI 的画布登记必须真转发到合成注册表（Register/Unregister 成对）",
                "State\\SpectreAPI.cs",
                s => s.Contains("RenderOverlayCapture.RegisterExternal(canvas)", StringComparison.Ordinal)
                    && s.Contains("RenderOverlayCapture.UnregisterExternal(canvas)", StringComparison.Ordinal));
            // ㊵b 回放期用户的物理键盘必须整体退出判定（Esc 除外）。用户确认：
            //    JRP+JKV 并存时回放多判定一次——按下 JRP/JKV 配置的按键就会
            //    直达游戏判定（镜像回声、JKV 键位模拟、实键，条条通）。合成
            //    事件不经 HookCallback，全吞的永远不会是判定正主；kv 显示走
            //    KeyUpdated 合成广播不受影响。第一版只吞「回放键集」——用户
            //    实按的其它键照样漏进去，概率性多按（实测）。
            fail += Check(projectRoot,
                "㊵b 回放期物理键盘必须整体隔离（Esc 除外）——任何钩子按键都会污染判定",
                "Features\\Replay\\Patches\\Patch_MirrorEchoSuppressor.cs",
                s => s.Contains("if (!SpectreReplay.SpectreState.is_playing || ev.Key == PauseKey)", StringComparison.Ordinal)
                    && s.Contains("return false;", StringComparison.Ordinal));
            // ㊶ 播放失败的提示必须走 Warning（红色警告图标）。TriggerMessage 的
            //    Info 缺省是 completeIcon——2026-10-31 用户实测：「回放数据为空，
            //    无法播放!」顶着绿色大对勾出场，成功与失败视觉上无法区分。两处
            //    data_empty（快照为空 / 快照跳穿）都要钉住，漏一处就复发。
            fail += Check(projectRoot,
                "㊶ 播放失败提示必须配 Warning 图标——两处 data_empty 都不许走 Info 绿勾",
                "Features\\Replay\\Patches\\Patch_Playback.cs",
                s => CountOccurrences(s, "GetLocalizedText(\"note.data_empty\"), type: NotifType.Warning") == 2);
            // ㊷ 录制诊断必须钉在 Patch_Hit 的三道静默跳过门与首个快照上，且
            //    ReplayRecorder.Start 复位。2026-10-31 实测一类坏回放：KeyEvents
            //    记满整首歌、HitSnapshots 却 0 条——三道门 return true 不影响玩法
            //    唯独不记，离线无法判定是哪一道（或前缀根本没上链）。这组日志让
            //    下一局录制的 Player.log 直接给出答案：全无 = 前缀没触发；
            //    「命中被跳过」= 门的问题（带现场值）；「首个快照已记」= 链路通。
            fail += Check(projectRoot,
                "㊷ 录制诊断四行必须钉在 Hit 前缀的三道静默门与首快照上，Start 时复位",
                "Features\\Replay\\Patches\\Patch_Recording.cs",
                s => s.Contains("录制诊断：Hit 前缀收到首个录制命中", StringComparison.Ordinal)
                    && s.Contains("录制诊断：命中被跳过——data.SceneName 为 null", StringComparison.Ordinal)
                    && s.Contains("录制诊断：命中被跳过——活动场景", StringComparison.Ordinal)
                    && s.Contains("录制诊断：命中被跳过——命中玩家", StringComparison.Ordinal)
                    && s.Contains("录制诊断：首个命中快照已记", StringComparison.Ordinal)
                    && s.Contains("internal static void ResetDiagnostics()", StringComparison.Ordinal))
                + Check(projectRoot,
                "㊷ 录制诊断复位必须接在 ReplayRecorder.Start（每局录制起点）",
                "Features\\Replay\\Runtime\\ReplayRecorder.cs",
                s => s.Contains("Patch_Hit.ResetDiagnostics();", StringComparison.Ordinal));
            // ㊷b 判定计数去重基线必须随新一局重置，不能与上一局残留状态比较。
            fail += Check(projectRoot,
                "㊷b 每局录制起点必须重置去重状态（HitMarginCounts）",
                "Features\\Replay\\Runtime\\ReplayRecorder.cs",
                s => s.Contains("CurrentHitFloor = null;", StringComparison.Ordinal)
                    && s.Contains("Array.Clear(HitMarginCounts, 0, HitMarginCounts.Length);", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊷c 只有同格且判定计数未变化的重复 Hit 才替换上一条快照",
                "Features\\Replay\\Patches\\Patch_Recording.cs",
                s => s.Contains("HitSnapshotDeduplicator.ShouldDiscardPrevious(data.HitSnapshots", StringComparison.Ordinal)
                    && s.Contains("CurrentHitFloor == controller.chosenPlanet.currfloor", StringComparison.Ordinal)
                    && s.Contains("data.HitSnapshots.RemoveAt(data.HitSnapshots.Count - 1);", StringComparison.Ordinal));
            // ㊸ 录制/回放启动前必须运行时核对关键补丁仍在目标上。2026-10-31 实测：
            //    JALib（Jipper 全家桶公共库，自动联网更新）的 JAPatcher 按捕获
            //    快照重写目标方法的整套补丁集（JRP 的 Bpm.OnHit 两个 JAPatch 正压
            //    在 scrPlayer.Hit 上），快照取早于我们的挂载时我们的前缀直接消失
            //    ——探针显示挂载成功、整局一次没执行，HitSnapshots 录成 0 条，
            //    回放报「数据为空」。补挂只能发生在账面缺失时：0Harmony 的 Add
            //    只按 owner 追加不按方法去重，账面还在时重挂会翻倍。
            fail += Check(projectRoot,
                "㊸a 录制启动前必须核对四类录制数据来源补丁（心跳）",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => s.Contains("EnsureApplied(\"before-record\"", StringComparison.Ordinal)
                    && s.Contains("typeof(Patch_Hit), typeof(Patch_UpdateInputConsumeAsync)", StringComparison.Ordinal)
                    && s.Contains("typeof(Patch_PlayerControlUpdate), typeof(Patch_Won_Update)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊸b 回放启动前必须核对五类判定输入链补丁（心跳）",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => s.Contains("EnsureApplied(\"before-play\"", StringComparison.Ordinal)
                    && s.Contains("typeof(Patch_RDInput), typeof(Patch_PlayerControlUpdate)", StringComparison.Ordinal)
                    && s.Contains("typeof(Patch_MirrorEchoSuppressor), typeof(Patch_Hit)", StringComparison.Ordinal)
                    && s.Contains("typeof(Patch_HoldStateInjection))", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊸c EnsureApplied 必须查现行补丁集、只补挂缺失项并落摘要行",
                "Patch\\Shared\\SpectrePatchHub.cs",
                s => s.Contains("public static int EnsureApplied(string context, params Type[] patchClasses)", StringComparison.Ordinal)
                    && s.Contains("InfoContains(info, s.Attr.PatchType, s.PatchMethod)", StringComparison.Ordinal)
                    && s.Contains("PatchOneTarget(s, target)", StringComparison.Ordinal)
                    && s.Contains("补丁核对（\" + label", StringComparison.Ordinal));
            // ㊸e UMMBridge 双 Harmony：桥在场时核对必须先查 HarmonyX 账本
            //    （Patch 经 ProxyPatch 落在 MelonLoader 世界），否则每次启动都
            //    误判缺失并重复挂载——同一前缀追加 N 份、每帧执行 N 遍。
            fail += Check(projectRoot,
                "㊸e 桥接世界核对必须先查 HarmonyX 账本、0Harmony_UMM 只作兜底",
                "Patch\\Shared\\SpectrePatchHub.cs",
                s => s.Contains("bool bridge = TryGetHarmonyXReader(out _)", StringComparison.Ordinal)
                    && s.Contains("bool present = BridgeContains(target, s.PatchMethod, s.Attr.PatchType)", StringComparison.Ordinal)
                    && s.Contains("present = InfoContains(info, s.Attr.PatchType, s.PatchMethod)", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊸f 挂载返回 null 必须当失败——ProxyPatch 失败不抛异常，吞掉会永远等不到补上",
                "Patch\\Shared\\SpectrePatchHub.cs",
                s => s.Contains("replacement = spec.Owner.Patch(target, patch, null, null, guard)", StringComparison.Ordinal)
                    && s.Contains("if (replacement == null)", StringComparison.Ordinal));
            // ㊸ HarmonyX 读者的认定必须靠行为验证（写一圈读一圈），不许按类型名
            //    猜布局——同一版本号的不同构建里 PatchManager 的命名空间都不同
            //    （net472: HarmonyLib / net35: HarmonyLib.Public.Patching），
            //    2026-11-01 实测猜名字静默落空，心跳退化回误判补挂。
            fail += Check(projectRoot,
                "㊸ HarmonyX 读者必须行为验证认定，不许按类型名猜布局",
                "Patch\\Shared\\SpectrePatchHub.cs",
                s => s.Contains("if (!ReaderCanSeeOurWrite(a, m)) continue;", StringComparison.Ordinal)
                    && s.Contains("nameof(ProbeTarget)", StringComparison.Ordinal)
                    && !s.Contains("GetType(\"HarmonyLib.PatchManager\")", StringComparison.Ordinal));
            // ㊸g 同账必须跳过、告警不得断言 MelonLoader（2026-11-12 用户实测
            //    误诊）：没装 MelonLoader 的环境，名叫 0Harmony 的候选很可能就
            //    是我们自己绑定落账的那本——探针看得见自己的写，行为无害，但
            //    旧文案无条件宣称「UMMBridge 双 Harmony 桥（MelonLoader…）」，
            //    玩家被误导去排查不存在的加载器。判据钉两半：①读者=我们绑定的
            //    程序集时必须 continue；②告警文本必须带程序集身份且不得再写死
            //    「检测到 UMMBridge 双 Harmony 桥」。
            fail += Check(projectRoot,
                "㊸g 同账候选必须跳过，双账告警不得写死 MelonLoader 来历",
                "Patch\\Shared\\SpectrePatchHub.cs",
                s => s.Contains("if (ReferenceEquals(a, ourHarmony)) continue;", StringComparison.Ordinal)
                    && s.Contains("Assembly ourHarmony = typeof(Harmony).Assembly;", StringComparison.Ordinal)
                    && s.Contains("检测到第二本 0Harmony 账（", StringComparison.Ordinal)
                    && !s.Contains("检测到 UMMBridge 双 Harmony 桥", StringComparison.Ordinal));
            // ㊸d JALib 在场探测：在场与否都必须落日志（缺任何一条，日志里
            //    「没有在场行」都无法区分「没探测」与「不在场」），且必须挂在
            //    EnsureApplied 内（首次核对时点 = 所有 mod 已加载，Load() 时
            //    JALib 可能还没装）。
            fail += Check(projectRoot,
                "㊸d JALib 在场探测必须两态落日志且挂在首次核对时点",
                "Patch\\Shared\\SpectrePatchHub.cs",
                // 钉**调用点**（带分号）而不是方法名：方法定义里同样有
                // `ReportJalibPresence()`，只钉名字的话删掉调用照样全绿
                // （MUT-U69 首轮实测——存在性判据被定义骗过）。
                s => s.Contains("ReportJalibPresence();", StringComparison.Ordinal)
                    && s.Contains("JALib（Jipper 全家桶公共库）在场", StringComparison.Ordinal)
                    && s.Contains("未检测到 JALib（Jipper 公共库）", StringComparison.Ordinal)
                    && s.Contains("AppDomain.CurrentDomain.GetAssemblies()", StringComparison.Ordinal));
            // ㊹ 「录制开始」与「游戏版本」必须在 TryStartRecording 当场戳上。
            //    StartTime/SpVersion 整条链（模型/编码器/解码器/信息页）原本都在场，
            //    唯独录制侧从来没人赋值 ⇒ 每份回放恒为 (无)/空（2026-11-01 用户
            //    两张截图）。钉在 data.Reset() 之后：Reset 会清掉它们，戳晚了会
            //    被上一局的残留顶掉。
            fail += Check(projectRoot,
                "㊹ 录制启动必须当场戳 StartTime/SpVersion——整链在场但没人赋值的字段就是永远空着",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => s.Contains("data.Reset();", StringComparison.Ordinal)
                    && s.Contains("data.StartTime = DateTimeOffset.UtcNow;", StringComparison.Ordinal)
                    && s.Contains("data.SpVersion = SpectrePatchHub.Release > 0", StringComparison.Ordinal));
            // ㊺ 结构校验（StructureHash）：楼层校验只盖 angleData，而长按/多压/
            //    行星数/自由漫游/倒计时 tick 全部来自事件表（游戏载入路径
            //    scnGame.cs:498/586/717/1212）——只改事件不动角度的谱面改动
            //    楼层校验看不出来，回放会照播而楼层结构已经变了。录制必须算
            //    并存，播放必须在 HasValue 时比对（旧回放没有字段 = 没有记录，
            //    不能当成「结构一致」）。
            fail += Check(projectRoot,
                "㊺a 录制必须计算并存 StructureHash（事件表产物的按楼层哈希）",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => s.Contains("data.StructureHash = ComputeFloorStructureHash();", StringComparison.Ordinal)
                    && s.Contains("private static int ComputeFloorStructureHash()", StringComparison.Ordinal)
                    && s.Contains("f.holdLength).Append('|')", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊺b 播放必须在 StructureHash.HasValue 时比对现算值——没有记录不是结构一致",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => s.Contains("if (data.StructureHash.HasValue)", StringComparison.Ordinal)
                    && s.Contains("structureHash != data.StructureHash.Value", StringComparison.Ordinal));
            // ㊻ 退役的校验不得留尸体（2026-11-01 清理）：官方/自制不匹配与
            //    「编辑器飙速模式」两道检查早被禁用，只剩空 if 壳 + 一条 14 语言
            //    全量维护的死文案。判据钉「彻底不在」：键与空壳条件谁回来了都红。
            fail += Check(projectRoot,
                "㊻a 退役的编辑器飙速提示键不得回潮",
                "State\\LocalizationManager.cs",
                s => !s.Contains("play_error6", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊻b 被禁用校验的空 if 壳不得回潮",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => !s.Contains("data.IsOfficialLevel != ADOBase.isOfficialLevel", StringComparison.Ordinal)
                    && !s.Contains("data.SpeedTrailMode == true || data.QuickPitched == true", StringComparison.Ordinal));
            // ㊼ 渲染起锚（2026-11-01 用户实测：倒计时中起锚，成片音乐比画面
            //    恒定快 0.408s）。倒计时里 songposition_minusi 走压缩时间轴，且
            //    渲染期间它还被我们自己的 VideoPinSet/PinGet 钉着（读它=读自己
            //    时间轴的回声，第一版「进拍重锚」就栽在这里——把锚往回拉 0.787s
            //    后与阈值巡检打架）。起锚必须取 dsp 公式值=音乐实际发声的轴。
            fail += Check(projectRoot,
                "㊼a 渲染起锚必须取 dsp 公式值——songposition_minusi 在倒计时里是压缩时间轴，渲染期还被自己的 Pin 补丁钉着",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => s.Contains("double audioAnchor = (AudioSettings.dspTime - conductor.dspTimeSong", StringComparison.Ordinal)
                    && !s.Contains("double audioAnchor = conductor.songposition_minusi;", StringComparison.Ordinal)
                    && !s.Contains("playEntrySnapped", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊼b 倒计时期间必须跳过阈值巡检——不在倒计时里烧重锚次数",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => s.Contains("bool countingNow = scrController.instance != null", StringComparison.Ordinal)
                    // 钉扎前锚点还不存在（StartMusic 推迟释放后，巡检只在
                    // timelinePinned 之后才有比较对象），两个条件必须同时在。
                    && s.Contains("if (!countingNow && timelinePinned)", StringComparison.Ordinal));
            // ㊽ 谱面哈希的跨运行时稳定化（审计 A-F1）：录制必须双写（旧字段保持
            //    运行时哈希供旧构建、稳定四件套进 HashesV2 尾段），播放必须段
            //    优先、缺席回落旧字段——只换算法不迁移，存量回放会被误判
            //    「关卡数据错误」。
            fail += Check(projectRoot,
                "㊽a 录制必须双写稳定哈希（旧字段运行时值 + HashesV2 四件套）",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => s.Contains("data.FloorHashS = ADOBase.isOfficialLevel", StringComparison.Ordinal)
                    && s.Contains("data.SpeedHashS = ComputeDoubleListHashS(speeds);", StringComparison.Ordinal)
                    && s.Contains("data.StructureHashS = ComputeFloorStructureHashS();", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊽b 播放门 HashesV2 在场优先、缺席回落旧字段；楼层/速度/时间三哈希已按用户裁定退出播放门",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => s.Contains("if (data.FloorHashS.HasValue)", StringComparison.Ordinal)
                    && s.Contains("细节 floorHash: 录=", StringComparison.Ordinal)
                    && !s.Contains("data.SpeedHashS.HasValue", StringComparison.Ordinal)
                    && !s.Contains("data.TimeHashS.HasValue", StringComparison.Ordinal)
                    && !s.Contains("floorHashS != data.FloorHashS.Value", StringComparison.Ordinal));
            // ㊾ 内存放大上限（审计 A-F2）：解压上限 64MB（512MB 允许几 MB 的
            //    未加密文件换出 GB 级内存）+ ReadCount 绝对条数上限（比例校验
            //    挡不住大密文体量：8B 最小记录时 64MB 流可声明 800 万条）。
            fail += Check(projectRoot,
                "㊾a 解压上限必须收敛到 64MB——真实回放离它还有 8 倍以上余量",
                "Features\\Replay\\Codec\\ReplayCompression.cs",
                s => s.Contains("MaxDecompressed = 64L * 1024 * 1024", StringComparison.Ordinal)
                    && !s.Contains("512L * 1024 * 1024", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊾b ReadCount 必须有绝对条数上限——比例校验挡不住大密文体量",
                "Features\\Replay\\Codec\\ReplayDecoder.cs",
                s => s.Contains("MaxRecords = 1_000_000", StringComparison.Ordinal)
                    && s.Contains("if (raw > MaxRecords)", StringComparison.Ordinal)
                    && s.Contains("exceeds absolute cap", StringComparison.Ordinal));
            // ㊿ 版本政策（审计 A-F3，用户裁定）：fail-open 于新版本——不做整体
            //    停用；fail-closed 于实际挂载失败——录制/回放入口按 IsAvailable
            //    拦截并给玩家明确提示。两个门共享 IsAvailable 文本：录制门有独
            //    立局部变量可钉，播放门靠「Reject 标记前 240 字符内必有门」的
            //    邻接窗口钉——只盯共享文本谁也抓不住另一头的变异。
            fail += Check(projectRoot,
                "㊿a 录制入口必须按 IsAvailable(Replay) 拦截挂载失败（独立局部变量门）",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => s.Contains("bool replayPatchesUsable = SpectrePatchHub.IsAvailable(FeatureKeys.Replay);", StringComparison.Ordinal)
                    && s.Contains("if (!replayPatchesUsable)", StringComparison.Ordinal)
                    && s.Contains("note.patches_broken", StringComparison.Ordinal)
                    && s.Contains("录制拒绝：Replay 核心补丁存在挂载错误", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "㊿b 播放入口必须按 IsAvailable(Replay) 拦截挂载失败（邻接窗口钉门）",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => GateNear(s, "\"ReplayPatchUnavailable\"",
                    "if (!SpectrePatchHub.IsAvailable(FeatureKeys.Replay))"));
            // 51 xacc 检查点惩罚（审计 D-F8）：录制存次数并乘 0.9875^n（官方
            //    scrMarginTracker.cs:216 口径），信息页重算时次数在场才乘——
            //    旧回放不知道次数，不伪造。
            fail += Check(projectRoot,
                "51a 录制收尾必须存 checkpointsUsed 并乘官方惩罚",
                "Features\\Replay\\Runtime\\ReplayRecorder.cs",
                s => s.Contains("data.CheckpointsUsed = Math.Max(0, scrController.checkpointsUsed);", StringComparison.Ordinal)
                    && s.Contains("System.Math.Pow(0.9875, data.CheckpointsUsed.Value);", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "51b 信息页重算 xacc 必须次数在场才乘惩罚——旧回放不伪造",
                "Features\\Replay\\Data\\ReplayFileInfo.cs",
                s => s.Contains("data.CheckpointsUsed is int used && used > 0", StringComparison.Ordinal)
                    && s.Contains("recomputed *= System.Math.Pow(0.9875, used);", StringComparison.Ordinal));
            // 52 ffmpeg 进程边界（审计）：①NVENC 探测重定向了管道却从不排空——
            //    输出超 ~4KB 就死锁，有硬件的机器被误判无 NVENC，排空必须先于
            //    等待启动；②RunAndWait 的 stderr 无锁无上限、超时路径可能边写
            //    边读；③ffmpeg 只 File.Exists 不验能力，坏编码器要到劫持相机后
            //    才暴露——Locate/gate/UI 三处统一走 VerifyEncoder（-version）。
            fail += Check(projectRoot,
                "52a NVENC 探测必须在等待前启动管道排空——否则输出撑爆缓冲把探测卡死",
                "Features\\VideoRender\\Pipeline\\VideoEncoder.cs",
                s => IndexBefore(s, "probe.BeginErrorReadLine();", "probe.WaitForExit(15000)"));
            fail += Check(projectRoot,
                "52b RunAndWait 的 stderr 必须有锁和 8KB 上限，退出后无参 WaitForExit 排尾",
                "Features\\VideoRender\\Pipeline\\CancellableProcessRunner.cs",
                s => s.Contains("if (stderr.Length > 8192)", StringComparison.Ordinal)
                    && s.Contains("lock (stderrLock) stderrText = stderr.ToString();", StringComparison.Ordinal)
                    && s.Contains("process.WaitForExit();", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "52c ffmpeg 必须启动前验能力——Locate 过滤坏候选，渲染/转换/ UI 三门统一 VerifyEncoder",
                "Features\\VideoRender\\Pipeline\\VideoEncoder.cs",
                s => s.Contains("File.Exists(candidate) && VerifyEncoder(candidate)", StringComparison.Ordinal))
                + Check(projectRoot,
                "52c 渲染启动门必须 VerifyEncoder",
                "Features\\VideoRender\\Pipeline\\VideoRender.cs",
                s => s.Contains("probe.State != VideoEncoder.ProbeState.Ready", StringComparison.Ordinal)
                    && s.Contains("string encoderPath = probe.Path", StringComparison.Ordinal))
                + Check(projectRoot,
                "52c UI 的就绪显示与转换门必须 VerifyEncoder",
                "Pages\\RenderPage.cs",
                s => s.Contains("bool ready = probe.State == VideoEncoder.ProbeState.Ready", StringComparison.Ordinal)
                    && s.Contains("probe.State == VideoEncoder.ProbeState.Pending", StringComparison.Ordinal));

            // 录制中补丁看门狗（2026-11-07 空回放事故）：「录制前核对」与首个
            // 命中之间存在被 JAPatcher 重写的窗口，泵前缀必须低频复核并在缺失
            // 时当场补挂——只靠启动期核对挡不住核对之后才动手的重写者。
            fail += Check(projectRoot,
                "录制泵必须带补丁看门狗——录制前核对之后的重写窗口只有逐帧复核守得住",
                "Features\\Replay\\Patches\\Patch_InputInjection.cs",
                s => s.Contains("try { RecordPatchWatchdog(); }", StringComparison.Ordinal)
                    && s.Contains("SpectrePatchHub.EnsureAppliedQuiet(typeof(Patch_Hit)", StringComparison.Ordinal)
                    && s.Contains("if (++_watchdogTick < 30) return;", StringComparison.Ordinal)
                    && s.Contains("Checkpoint_Update", StringComparison.Ordinal)
                    && s.Contains("if (data.HitSnapshots.Count > 0) return;", StringComparison.Ordinal)
                    && s.Contains("if (controller.currFloor.seqID <= (data.StartTile ?? 0)) return;", StringComparison.Ordinal)
                    && s.Contains("SpectrePatchHub.ForceRebuild(typeof(Patch_Hit));", StringComparison.Ordinal));
            // 空壳保存拦截（2026-11-07 空回放事故）：跑出进度却 0 命中 = 命中
            // 前缀被挤掉，这种文件回放必然「数据为空」；必须拒存 + 说明 + 自愈。
            fail += Check(projectRoot,
                "空壳保存必须拦截——跑出进度却 0 命中时拒存、说明并当场复核补挂",
                "State\\SpectreState.cs",
                s => s.Contains("if (data.HitSnapshots.Count == 0 && (data.EndTile ?? 0) > (data.StartTile ?? 0))", StringComparison.Ordinal)
                    && s.Contains("note.save_skip_nohits", StringComparison.Ordinal)
                    && s.Contains("SpectrePatchHub.EnsureApplied(\"after-empty-record\"", StringComparison.Ordinal)
                    && s.Contains("SpectrePatchHub.ForceRebuild(typeof(Patch_Hit));", StringComparison.Ordinal)
                    && s.Contains("if (!EmptySaveBlocked)", StringComparison.Ordinal));

            fail += Check(projectRoot,
                "时间轴状态必须与 ReplayData 分离并保存动态区间",
                "Features\\Replay\\Timeline\\ReplayTimeline.cs",
                s => s.Contains("internal sealed class ReplayTimelineState", StringComparison.Ordinal)
                    && s.Contains("TimelineSelection Selection", StringComparison.Ordinal)
                    && s.Contains("internal void MoveSelectionStart", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "关卡载入后必须刷新时间轴楼层时间",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => s.Contains("TimelineController.RefreshCurrentLevel();", StringComparison.Ordinal));

            fail += Check(projectRoot,
                "回放载入与卸载必须接通时间轴状态",
                "Features\\Replay\\Runtime\\ReplayManager.cs",
                s => s.Contains("TimelineController.Load(loaded, null);", StringComparison.Ordinal)
                    && s.Contains("TimelineController.Clear();", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "回放必须支持任意歌曲时间 seek",
                "Features\\Replay\\Runtime\\ReplayPlayer.cs",
                s => s.Contains("internal static bool SeekToTime(double targetSongPosition)", StringComparison.Ordinal)
                    && s.Contains("FastForward(targetFloor);", StringComparison.Ordinal)
                    && s.Contains("KeyEventIndex = keyIndex;", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "时间轴必须使用独立 UGUI Canvas 与批量标记图形",
                "Ui\\Timeline\\TimelineOverlay.cs",
                s => s.Contains("RenderMode.ScreenSpaceOverlay", StringComparison.Ordinal)
                    && s.Contains("TimelineMarkersGraphic", StringComparison.Ordinal)
                    && s.Contains("TimelineController.SetInputCaptured(true);", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "拖动时间轴时必须隔离玩法输入查询",
                "Features\\Replay\\Patches\\Patch_InputInjection.cs",
                s => CountOccurrences(s, "TimelineController.InputCaptured") >= 4);
            fail += Check(projectRoot,
                "渲染必须从时间轴选择区间启动",
                "Features\\VideoRender\\Pipeline\\VideoRender.cs",
                s => s.Contains("internal readonly struct RenderRange", StringComparison.Ordinal)
                    && s.Contains("StartRender(RenderRange.FromTimeline())", StringComparison.Ordinal)
                    && s.Contains("Job = VideoRenderJob.Launch(encoderPath, range, CpuRetrySettings);", StringComparison.Ordinal));
            fail += Check(projectRoot,
                "渲染作业必须把区间传入作业实例",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => s.Contains("job.renderRange = range;", StringComparison.Ordinal));

            fail += Check(projectRoot,
                "渲染作业必须按区间起点选砖并按区间终点停止",
                "Features\\VideoRender\\Pipeline\\VideoRenderJob.cs",
                s => s.Contains("VideoRender.RenderRange range = renderRange.Enabled", StringComparison.Ordinal)
                    && s.Contains("ResolveRangeStartFloor(range)", StringComparison.Ordinal)
                    && s.Contains("replayEndSongPosition = range.Enabled", StringComparison.Ordinal)
                    && s.Contains("replayEndSong = replayEndSongPosition;", StringComparison.Ordinal));

            // LateSave 的三个落盘触发点必须都在：切到选关/加载/主菜单场景、
            // 开录下一局、编辑器退出试玩（SwitchToEditMode）。漏掉最后一个时，
            // 编辑器里过关后置上的 LateSaveMode 没有任何落盘出口——退出试玩
            // 只走 StopAll（纯停录），本局录制被直接丢掉，唯一剩下的保存入口
            // 只剩结算后手动按保存热键（2026-11-07 用户实测"必须按快捷键才保存"
            // 正是这个缺口）。
            fail += Check(projectRoot,
                "编辑器退出试玩必须接上 LateSave 落盘（否则试玩过关不回存）",
                "Features\\Replay\\Patches\\Patch_Lifecycle.cs",
                s => s.Contains("internal class Patch_SwitchToEditMode", StringComparison.Ordinal)
                    && CountOccurrences(s, "LateSaveMode = false;") == 3
                    && CountOccurrences(s, "if (LateSaveMode)") == 2
                    && s.Contains("if (!LateSaveMode) break;", StringComparison.Ordinal));

            if (fail == 0)
                Console.WriteLine("    ✓ " + _checksRun + " 条界面形状判据都成立");
            return fail;
        }


        private static bool IndependentlyHostedImGuiWindow(string code)
        {
            return code.Contains("internal sealed class ModernSettingsWindow : MonoBehaviour",
                    StringComparison.Ordinal)
                && code.Contains("private void OnGUI()", StringComparison.Ordinal)
                && code.Contains("GUI.Window(0x53524D", StringComparison.Ordinal)
                && code.Contains("Input.GetKeyDown((KeyCode)Settings.WindowButton)", StringComparison.Ordinal)
                && code.Contains("Gui.ViewportOverride = area;", StringComparison.Ordinal)
                && code.Contains("new Rect(0f, 0f, Screen.width / scale, Screen.height / scale)", StringComparison.Ordinal)
                && code.Contains("DrawNavigation(new Rect(margin, top, left - margin", StringComparison.Ordinal)
                && code.Contains("new Rect(left, top, area.width - left - margin", StringComparison.Ordinal)
                && !code.Contains("UnityModManager.ModEntry", StringComparison.Ordinal);
        }

        private static bool CloseReleasesInputBlock(string code)
        {
            string setOpen = MethodBody(code, "SetOpen");
            string drawWindow = MethodBody(code, "DrawWindow");
            if (setOpen == null || drawWindow == null) return false;

            int closeFlag = setOpen.IndexOf("_open = false;", StringComparison.Ordinal);
            int closeClear = setOpen.IndexOf("UiInputBlock.Clear();", StringComparison.Ordinal);
            return closeFlag >= 0
                && closeClear > closeFlag
                && drawWindow.Contains("if (_open) BlockScreen();", StringComparison.Ordinal);
        }

        private static bool ToastCornerPositions(string code)
        {
            return code.Contains(
                    "case 3: x = 20f; ty = 18f; enter = new Vector2(-24f, 0f); break;",
                    StringComparison.Ordinal)
                && code.Contains(
                    "case 4: x = sw - tw - 20f; ty = sh - 18f; dir = -1f; enter = new Vector2(24f, 0f); break;",
                    StringComparison.Ordinal)
                && code.Contains(
                    "case 5: x = 20f; ty = sh - 18f; dir = -1f; enter = new Vector2(-24f, 0f); break;",
                    StringComparison.Ordinal);
        }

        private static bool ModernBodyBackground(string code)
        {
            return code.Contains("Gui.Theme(AppearanceColor.Panel)", StringComparison.Ordinal)
                && code.Contains("Gui.FillRounded(body, Panel, Gui.PanelRadius);", StringComparison.Ordinal);
        }

        private static bool ToastLongTextFits(string code)
        {
            return code.Contains(
                    "wordWrap = true,", StringComparison.Ordinal)
                && code.Contains(
                    "_title.CalcHeight(new GUIContent(titleText), textW)",
                    StringComparison.Ordinal)
                && code.Contains(
                    "_detail.CalcHeight(new GUIContent(t.Detail), textW)",
                    StringComparison.Ordinal)
                && code.Contains(
                    "float targetY = dir > 0f ? ty : ty - cardH;",
                    StringComparison.Ordinal);
        }

        private static bool MenuIconsDrawn(string code)
        {
            string flat = MethodBody(code, "DrawNavigation") ?? "";
            string tree = MethodBody(code, "DrawMenuRows") ?? "";
            string draw = MethodBody(code, "DrawMenuIcon") ?? "";
            return flat.Contains("DrawMenuIcon(OnGui.Menu[i].Key,", StringComparison.Ordinal)
                && tree.Contains("DrawMenuIcon(row.Node.Key,", StringComparison.Ordinal)
                && draw.Contains("ImageConversion.LoadImage(icon,", StringComparison.Ordinal)
                && draw.Contains("icon, ScaleMode.ScaleToFit)", StringComparison.Ordinal);
        }

        /// <summary>
        /// 页面里不许出现 <c>GUILayout.Width(数字</c>。
        ///
        /// <para>Clean() 已经剥掉注释，所以注释里提到宽度不会假红；这个判据盯的是
        /// **布局代码**：控件宽度要么按文案实测（<see cref="Gui"/> 的 ButtonW /
        /// BadgeRect），要么用 Gui.LabelW / Gui.CtrlW 这类统一的列宽常量。</para>
        /// </summary>
        private static bool NoNumericLayoutWidth(string s)
        {
            const string Key = "GUILayout.Width(";
            int at = 0;
            while ((at = s.IndexOf(Key, at, StringComparison.Ordinal)) >= 0)
            {
                int i = at + Key.Length;
                if (i < s.Length && s[i] >= '0' && s[i] <= '9') return false;
                at = i;
            }
            return true;
        }

        /// <summary>
        /// 按钮文案不许内联 <c>Loc.T(...)</c>／<c>Loc.F(...)</c>：必须先取到局部
        /// 变量，才能把同一份文案喂给测宽工具。内联等于「宽度只能写死」。
        ///
        /// <para>两种按法不同：<c>GUI.Button(rect, caption, style)</c> 的文案是
        /// 第 2 个实参，<c>GUILayout.Button(caption, style)</c> 的是第 1 个。</para>
        ///
        /// <para>切实参必须**按括号深度**：<c>Loc.F("a", b)</c> 自己带逗号，
        /// 按逗号二分会把一条文案切成两半、于是漏判。</para>
        /// </summary>
        private static bool ButtonsHoistCaption(string s)
        {
            return CaptionArg(s, "GUI.Button(", 1) == null
                && CaptionArg(s, "GUILayout.Button(", 0) == null;
        }

        /// <summary>
        /// 扫一遍 <paramref name="head"/> 的每次出现，返回**第一个内联了 Loc. 的文案实参**；
        /// 全都先取变量则返回 <c>null</c>。
        /// </summary>
        private static string CaptionArg(string s, string head, int captionIndex)
        {
            int at = 0;
            while ((at = s.IndexOf(head, at, StringComparison.Ordinal)) >= 0)
            {
                int i = at + head.Length;
                int depth = 0;
                int arg = 0;
                int start = i;
                int end = -1;
                for (; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c == '(')
                    {
                        depth++;
                    }
                    else if (c == ')')
                    {
                        // depth == 0 表示这个右括号收的是按钮调用本身
                        if (depth == 0) { end = i; break; }
                        depth--;
                    }
                    else if (c == ',' && depth == 0)
                    {
                        if (arg == captionIndex) { end = i; break; }
                        arg++;
                        start = i + 1;
                    }
                }
                if (end < 0) { at += head.Length; continue; }
                string caption = s.Substring(start, end - start);
                if (caption.Contains("Loc.")) return caption.Trim();
                at = end;
            }
            return null;
        }

        /// <summary>测宽工具必须真的量文字（GUIStyle.CalcSize），不能又是一张常量表。</summary>
        private static bool WidthToolsMeasureText(string s)
            => s.Contains("internal static float ButtonW(", StringComparison.Ordinal)
               && s.Contains("internal static Rect BadgeRect(", StringComparison.Ordinal)
               && s.Contains("CalcSize(new GUIContent(label))", StringComparison.Ordinal)
               && s.Contains("CalcSize(new GUIContent(s))", StringComparison.Ordinal);

        /// <summary>
        /// 「删除」是不是**两段式**：第一下只进入待确认态、第二下才删。
        ///
        /// 判法：在方法体里找到 <c>File.Delete</c> 的位置，它之前必须既有
        /// 「记录待确认路径」又有「未处于待确认就 return」的早退。只判
        /// 「有 _pendingDelete」不够——把它赋值放在 File.Delete 之后也能过，
        /// 而那等价于单点即删。
        /// </summary>
        /// <summary>
        /// 官方关卡分支是否记录了**真实**的 BPM。
        ///
        /// 三条一起判，缺一条都能被"看起来改了"骗过：
        /// ① `data.Bpm = 0.0;` 这一行**必须消失**——只判"有没有赋值"
        ///    的话，硬写 0 那行照样命中；
        /// ② 必须改成调用 <c>CurrentBpm()</c>；
        /// ③ 那个助手必须走 <c>ADOBase.conductor</c>，不许碰
        ///    <c>scnGame.instance</c>（它在编辑器/重开时点可能为 null，
        ///    而这段代码在 try 里，一抛就是整次录制失败）。
        /// </summary>
        private static bool OfficialLevelBpmIsReal(string code)
        {
            if (!code.Contains("data.Bpm = CurrentBpm();", StringComparison.Ordinal))
                return false;
            string body = MethodBody(code, "CurrentBpm");
            if (body == null) return false;
            return body.Contains("ADOBase.conductor", StringComparison.Ordinal)
                && !body.Contains("scnGame.instance", StringComparison.Ordinal);
        }

        /// <summary>
        /// 渲染的倍速来源必须是录像的 <c>PlaybackSpeed</c>，且受 <c>QuickPitched</c> 门控。
        ///
        /// <c>QuickPitched</c> 这道门是**正确性**要求而不是整洁：校验式的期望值是
        /// `QuickPitched ? PlaybackSpeed : 1.0`。非飙速录像若也写 1.5，校验仍按
        /// 1.0 通过，但 <c>song.pitch</c> 已被拉高——成片会整体音画不同步，
        /// 而这种坏只在成片里看得出来。
        /// </summary>
        private static bool SpeedOverrideComesFromReplay(string code)
        {
            string body = MethodBody(code, "Phases");
            if (body == null) return false;
            return body.Contains("SpeedOverride", StringComparison.Ordinal)
                && body.Contains("PlaybackSpeed", StringComparison.Ordinal)
                && body.Contains("QuickPitched", StringComparison.Ordinal);
        }

        /// <summary>
        /// 等待阶段的早退条件是否**同时**包含两条判据。
        ///
        /// 只看到拒绝记录就退出会误杀：<c>Start_Rewind</c> 会连发多次，
        /// 前一发被拒、后一发成功是常态（这正是超时现场里
        /// `is_playing` 会闪的来源）。只看到关卡在跑就退出也同样错——
        /// 非渲染的普通游玩本来就会让关卡跑起来。
        /// </summary>
        private static bool AwaitReplayAliveRequiresBoth(string code)
        {
            string body = MethodBody(code, "AwaitReplayAlive");
            if (body == null) return false;
            int at = body.IndexOf("levelRunning", StringComparison.Ordinal);
            if (at < 0) return false;
            // 早退那一段必须把两个条件写在同一个判断里
            int guard = body.IndexOf("if (levelRunning", at, StringComparison.Ordinal);
            if (guard < 0) return false;
            int close = body.IndexOf(')', guard);
            if (close < 0) return false;
            string cond = body.Substring(guard, close - guard);
            return cond.Contains("LastReject", StringComparison.Ordinal);
        }

        /// <summary>
        /// 等待放行里必须有一条「倒计时就放行」的路，且不许顺手砍掉
        /// PlayerControl + 连续两帧正位置那道闸。
        ///
        /// 判法用**具体 token**，不判「有没有 States.Countdown 这个词」——
        /// 方法体里注释也会出现它，而注释在判据跑之前已被 SrcUtil.Clean 剥掉，
        /// 所以这里比对的是活代码：`controller.state == States.Countdown`
        /// 只出现在计数阶段的定义里，把它换成别的状态（MUT-D23）就红。
        ///
        /// ③ 倒计时长度必须按谱面派生：方法体里要出现 conductor.countdownTicks /
        ///    countdownSpeedMultiplier / crotchetAtStart 三个读数。把拍数写死成
        ///    常数（MUT-D24）就红——那正是「倒计时不一定只有两秒」的反面。
        ///
        /// ④ 放行条件必须只有 `if (conductor != null && counting)`，且方法体里
        ///    不许再出现 `CountdownWindowFrom` / `CountdownWindowTo` 这类绝对
        ///    秒数窗口：加回 `-2.0` 下界（MUT-D25）就红。
        /// </summary>
        private static bool CountdownReleaseKeepsPlayGate(string code)
        {
            string body = MethodBody(code, "AwaitReplayAlive");
            if (body == null) return false;
            bool hasCountdown = body.Contains("controller.state == States.Countdown", StringComparison.Ordinal);
            // 窗口长度必须按谱面派生（读 countdownTicks / crotchetAtStart /
            // countdownSpeedMultiplier），不许写死秒数——2026-10-20 用户指出
            // 「倒计时不一定只有两秒」，写死会在慢歌长倒计时上切掉开头。
            bool hasDerived = body.Contains("conductor.countdownTicks", StringComparison.Ordinal)
                && body.Contains("conductor.countdownSpeedMultiplier", StringComparison.Ordinal)
                && body.Contains("conductor.crotchetAtStart", StringComparison.Ordinal);
            bool hasRelease = body.Contains("render starts during countdown", StringComparison.Ordinal);
            // 放行条件必须**只有**「在倒计时态」这一条；再加回任何写死的秒数
            // 下界/上界（MUT-D25 的手法）都会让这里的整串比对失败。
            bool releaseUnconditional = body.Contains("if (conductor != null && counting)",
                StringComparison.Ordinal);
            bool noFixedWindow = !body.Contains("CountdownWindowFrom", StringComparison.Ordinal)
                && !body.Contains("CountdownWindowTo", StringComparison.Ordinal);
            bool hasPlayGate = body.Contains("controller.state == States.PlayerControl", StringComparison.Ordinal)
                && body.Contains("sawPositivePosition", StringComparison.Ordinal);
            return hasCountdown && hasDerived && hasRelease && hasPlayGate
                && releaseUnconditional && noFixedWindow;
        }

        /// <summary>
        /// 检查点开局（= 从中间砖块渲染）能不能在 <c>States.Checkpoint</c> 放行。
        ///
        /// 判法全在 <c>AwaitReplayAlive</c> 的**活代码**里取具体 token：注释在判据
        /// 跑之前已被 SrcUtil.Clean 剥掉，所以这里比对的是真代码而不是说明文字。
        ///
        /// 四段缺一不可，每段对应一种「看起来改了」的假修：
        /// ① <c>controller.state == States.Checkpoint</c> 真的被读进一个布尔量；
        /// ② <c>levelRunning</c> 的定义句里带上 checkpointing——否则等待期会被
        ///    「关卡在跑 + 有 LastReject」早退判死，还没放行就先报失败；
        /// ③ <c>hasSongStarted</c> 那条放行路的**条件里**同时有 checkpointing——
        ///    只做 ①② 不做这里，状态认得出来却仍然不放行（本 bug 的半修形态）；
        /// ④ 同一条件里保留 freshStartPosition，且它的定义读的是 songNow 的区间
        ///    而不是常数：<c>hasSongStarted</c> 一旦为真就永远为真，去掉新鲜度
        ///    判断后，上一轮停在结尾的位置会让下一轮等待立刻误放行。同时不许
        ///    把旧的「必须 songNow &gt; 0」加回条件——检查点前导位置是负的，
        ///    加回它等于把这条路关掉。
        /// </summary>
        private static bool CheckpointStartCanRelease(string code)
        {
            string body = MethodBody(code, "AwaitReplayAlive");
            if (body == null) return false;

            // ① 检查点状态真的从 controller.state 取
            if (!body.Contains("controller.state == States.Checkpoint", StringComparison.Ordinal))
                return false;

            // ② levelRunning 把检查点算作「关卡在跑」
            int running = body.IndexOf("bool levelRunning =", StringComparison.Ordinal);
            if (running < 0) return false;
            int runningEnd = body.IndexOf(';', running);
            if (runningEnd < 0) return false;
            if (!body.Substring(running, runningEnd - running)
                     .Contains("checkpointing", StringComparison.Ordinal))
                return false;

            // ③ hasSongStarted 那条放行路。锚点带 if 前缀：levelRunning 里也有一处
            //    conductor.hasSongStarted，但它只是「关卡在跑」的判断，不是放行点。
            const string release = "if (conductor != null && conductor.hasSongStarted";
            int releaseAt = body.IndexOf(release, StringComparison.Ordinal);
            if (releaseAt < 0) return false;
            // 按括号配平取**完整条件文本**，而不是「到下一个 yield break 为止」：
            // 后面那段 Debug.Log 的三元式里也写着 checkpointing，混进来会把
            // 「条件里删掉 checkpointing、日志里留着」这种假修判绿。
            int open = body.IndexOf('(', releaseAt);
            if (open < 0) return false;
            int depth = 0, close = -1;
            for (int i = open; i < body.Length; i++)
            {
                if (body[i] == '(') depth++;
                else if (body[i] == ')')
                {
                    depth--;
                    if (depth == 0) { close = i; break; }
                }
            }
            if (close < 0) return false;
            string cond = body.Substring(releaseAt, close - releaseAt + 1);
            if (!cond.Contains("checkpointing", StringComparison.Ordinal)) return false;

            // ④ 新鲜度闸还在，且读的是 songNow 的区间
            if (!cond.Contains("freshStartPosition", StringComparison.Ordinal)) return false;
            int fresh = body.IndexOf("freshStartPosition =", StringComparison.Ordinal);
            if (fresh < 0) return false;
            int freshEnd = body.IndexOf(';', fresh);
            if (freshEnd < 0) return false;
            string freshDef = body.Substring(fresh, freshEnd - fresh);
            if (!freshDef.Contains("songNow", StringComparison.Ordinal)
                || !freshDef.Contains(">=", StringComparison.Ordinal)
                || !freshDef.Contains("<", StringComparison.Ordinal))
                return false;

            // 不许把「必须 songNow > 0」加回放行条件
            return !cond.Contains("positiveNow", StringComparison.Ordinal);
        }

        /// <summary>
        /// 指针是不是**在像素交付路径上**画进去的，且位置采在正确的时刻。
        ///
        /// 三条缺一不可：
        /// ① <c>Grab</c> 里读 <c>Input.mousePosition</c>——回读是异步的，位置必须在
        ///    画面被截下的那一帧采样；交付时才读会把两三帧之后的位置画进这一帧，
        ///    快速移动时指针明显甩在画面后面。
        /// ② <c>Grab</c> 里用 <c>Input.mousePresent</c> 把「没有鼠标」挡掉，否则
        ///    无鼠标设备时会往 (0,0) 画一个指针。
        /// ③ <c>TryTake</c>（像素真正交付的地方）调 <c>CursorOverlay.Draw</c>。
        ///    只在 Grab 里读位置、却不在这里画，等于开关没有任何效果。
        /// </summary>
        private static bool CursorInkedIntoFrame(string code)
        {
            string grab = MethodBody(code, "Grab");
            string take = MethodBody(code, "TryTake");
            if (grab == null || take == null) return false;
            return grab.Contains("Input.mousePosition", StringComparison.Ordinal)
                && grab.Contains("Input.mousePresent", StringComparison.Ordinal)
                && grab.Contains("DrawCursor", StringComparison.Ordinal)
                && take.Contains("CursorOverlay.Draw", StringComparison.Ordinal);
        }

        /// <summary>
        /// 渲染起点是不是**玩家当前的选择**，而不是录像里记的起点。
        ///
        /// 四段缺一不可，任何一段塌掉都会退回「从第 0 块开始」这个现场：
        /// ① 抓取时机：<c>requestedStartFloor = ResolveRequestedStartFloor()</c> 必须
        ///    在 <c>SwitchToPlayMode</c> **之前**——重启会换掉关卡与选区，晚抓等于白抓；
        /// ② 来源：解析式走 <c>SelectionIsSingle()</c> + <c>selectedFloors[0].seqID</c>，
        ///    且体里不许出现 <c>checkpointNum</c>（那是 Play() 写的残留值，首次打开
        ///    关卡时恒 0，正是本 bug 的形态）；
        /// ③ 不留回退：Phases 里出现 <c>StartTile</c> 即判红；
        /// ④ 送达：<c>Clamp(requestedStartFloor</c> / <c>SelectFloor(</c> /
        ///    <c>GCS.checkpointNum = floor</c> / <c>ADOBase.editor.Play()</c> 齐备，
        ///    且选中必须**先于** Play()——Play() 是用当前选区推导起点的。
        /// </summary>
        private static bool RenderStartFloorComesFromSelection(string code)
        {
            string phases = MethodBody(code, "Phases");
            string resolve = MethodBody(code, "ResolveRequestedStartFloor");
            if (phases == null || resolve == null) return false;

            // ① 抓取点在重启之前
            int capture = phases.IndexOf("requestedStartFloor = options.StartFloor ?? ResolveRequestedStartFloor()", StringComparison.Ordinal);
            int restart = phases.IndexOf("SwitchToPlayMode", StringComparison.Ordinal);
            if (capture < 0 || restart < 0 || capture > restart) return false;

            // ③ 不许回退录像起点
            if (phases.Contains("StartTile", StringComparison.Ordinal)) return false;

            // ② 来源必须是当前选区，且不读残留的 checkpointNum
            if (!resolve.Contains("SelectionIsSingle()", StringComparison.Ordinal)) return false;
            if (!resolve.Contains("selectedFloors[0].seqID", StringComparison.Ordinal)) return false;
            if (resolve.Contains("checkpointNum", StringComparison.Ordinal)) return false;

            // ④ 真的送进 Play()，且选中先于 Play()
            int clamp = phases.IndexOf("Mathf.Clamp(requestedStartFloor", StringComparison.Ordinal);
            int select = phases.IndexOf("SelectFloor(", StringComparison.Ordinal);
            int setCp = phases.IndexOf("GCS.checkpointNum = floor", StringComparison.Ordinal);
            int play = phases.IndexOf("ADOBase.editor.Play()", StringComparison.Ordinal);
            return clamp >= 0 && select >= 0 && setCp >= 0 && play >= 0 && select < play;
        }

        private static bool DeleteIsTwoStep(string body)
        {
            if (body == null) return false;
            int del = body.IndexOf("File.Delete(path)", StringComparison.Ordinal);
            if (del < 0) return false;
            int mark = body.IndexOf("_pendingDelete = path;", StringComparison.Ordinal);
            if (mark < 0 || mark > del) return false;   // 记录待确认必须发生在删除之前
            // 早退：`if (!pending)` 里 return，且该 return 在 File.Delete 之前
            int guard = body.IndexOf("if (!pending)", StringComparison.Ordinal);
            if (guard < 0 || guard > del) return false;
            int ret = body.IndexOf("return;", guard, StringComparison.Ordinal);
            return ret > guard && ret < del;
        }

        /// <summary>
        /// 某个 <c>OnGui.Row(&quot;key&quot;, ...)</c> 的 **onChange 回调体**里是否调用了
        /// <paramref name="call"/>。
        ///
        /// **必须限定在这条调用的范围内**，不能整段 Contains：那一行收尾还有
        /// <c>, EffectRemoverOn</c> 这种门控实参，整段搜会把「挂了开关」当成
        /// 「刷新了按钮」。做法：从键名那行扫到收尾 <c>);</c>，在拼起来的整段里找。
        ///
        /// 键名要带引号一起匹配：<c>("effects.on"</c> 不加尾引号的话会命中
        /// <c>OnGui.Note("effects.on.note")</c>——前缀重叠，锚点就飘了。
        /// </summary>
        private static bool RowOnChangeCalls(string code, string key, string call)
        {
            string body = CallBody(code, "(\"" + key + "\"");
            return body != null && body.Contains(call, StringComparison.Ordinal);
        }

        /// <summary>
        /// 取出以 <paramref name="open"/> 开头的那一条调用的**完整实参文本**。
        ///
        /// **不能靠「某一行以 <c>);</c> 结尾」找收尾**：本文件第一版就是那么写的，
        /// 而 onChange 体里第一句 <c>Commit();</c> 恰好以 <c>);</c> 结尾，循环当场
        /// 停在它上面，后面的 <c>RefreshEditorSaveButtons();</c> 根本没被扫到
        /// ⇒ 判据恒红，而红的样子看起来像「代码真没接刷新」（实测）。
        /// 真正的收尾只能按**括号深度**判。
        ///
        /// 返回 null 表示找不到锚点。判据的默认姿态是不信：找不到更可能是
        /// 锚点失效（有人改了调用形状），而不是「全都合规」。
        /// </summary>
        private static string CallBody(string code, string open)
            => CallBody(code, open, 0);

        /// <summary>
        /// 同上，但从 <paramref name="from"/> 起找锚点。遍历**多个**同名调用点
        /// （比如三颗「全选本组」）时必须用这个重载：不带偏移的版本每次都从文件头
        /// 找起，循环里三次拿到的是同一颗按钮的体——第三颗单向 `= true` 也照样绿。
        /// 这不是假想：<see cref="ToggleAllBidirectional"/> 第一版就是这么写的（实测）。
        /// </summary>
        private static string CallBody(string code, string open, int from)
        {
            int at = from <= 0
                ? code.IndexOf(open, StringComparison.Ordinal)
                : code.IndexOf(open, from, StringComparison.Ordinal);
            if (at < 0) return null;
            // open 的**首字符就是那个 '('**。这里第一版写成从 at + open.Length - 1
            // 往后找 '('，结果落到了收尾引号之后、命中括号体里的 `Commit(`，
            // 深度从那里起算 ⇒ 判据恒红而看起来像代码没接刷新（实测）。
            int start = at;
            int depth = 0, i = start;
            for (; i < code.Length; i++)
            {
                char c = code[i];
                if (c == '(') depth++;
                else if (c == ')')
                {
                    depth--;
                    if (depth == 0) { i++; break; }
                }
            }
            return code.Substring(at, i - at);
        }

        /// <summary>
        /// 去特效总开关的 onChange 是否**两半都**刷新了保存按钮。
        ///
        /// 只判「出现过 RestoreEditorSaveButtons」是假判据——原先就只接了那一半，
        /// 而它恰好就是这个缺陷的形态。必须同时看到「关掉→恢复」与「打开→按设置重算」。
        /// </summary>
        private static bool EffectMasterToggleRefreshesButtons(string code)
        {
            string body = CallBody(code, "(\"effects.on\"");
            if (body == null) return false;
            return body.Contains("RestoreEditorSaveButtons", StringComparison.Ordinal)
                && body.Contains("RefreshEditorSaveButtons", StringComparison.Ordinal);
        }

        private static int CountOccurrences(string s, string needle)
        {
            int n = 0, i = 0;
            while (true)
            {
                int at = s.IndexOf(needle, i, StringComparison.Ordinal);
                if (at < 0) return n;
                n++;
                i = at + needle.Length;
            }
        }

        /// <summary>
        /// 数「**完整闭合**的实参」出现次数：<paramref name="needle"/> 之后必须紧跟
        /// <c>)</c> 或 <c>,</c>（允许中间有空白）。
        ///
        /// **为什么不能直接用 <c>CountOccurrences</c>**：那是子串计数，把
        /// <c>Feature = FeatureKeys.SpecialKeys</c> 改成
        /// <c>...SpecialKeys_DISABLED</c> 之后，前者仍是后者的**前缀**，
        /// 计数照样是 2 ⇒ 变异改了代码而判据仍绿（MUT-U42 实测踩到，
        /// 与本项目早前「playback.openlevel 前缀假判据」同一形态）。
        /// </summary>
        /// <summary>
        /// ㉑a 的判据：**按两个补丁类切段**，每段都必须出现 Feature 绑定。
        ///
        /// **不能用「全文出现 N 次」。** 异步侧因 r150 把 <c>GetSpecialInput</c> 从
        /// <c>List&lt;AsyncKeyCode&gt; GetSpecialInput()</c> 改成
        /// <c>void GetSpecialInput(List&lt;AsyncKeyCode&gt; keys)</c>，拆成
        /// <c>PostfixOld</c>/<c>PostfixNew</c> 两条版本分叉补丁 ⇒ 同一个接入点上
        /// 有 2 次绑定，全文共 3 次。写死 2 会把正确的分叉判红（实测就这条挂）；
        /// 放宽成「&gt;= 2」又会让「键盘侧挂了、异步侧整段没挂」照样绿——而那正是
        /// 这条判据要抓的静默半残。分段计数对两种情况都对：一段里分叉成几条都行，
        /// 但**每段至少要有一条**。
        /// </summary>
        private static bool BothInputPathsHaveFeature(string s)
        {
            const string needle = "Feature = FeatureKeys.SpecialKeys";
            int kb = s.IndexOf("class Patch_KeyboardSpecialKeys", StringComparison.Ordinal);
            int ac = s.IndexOf("class Patch_AsyncSpecialKeys", StringComparison.Ordinal);
            if (kb < 0 || ac < 0 || ac < kb)
                return false;   // 两个补丁类缺一 / 顺序变了 ⇒ 判红，不静默通过
            return CountClosedArgs(s.Substring(kb, ac - kb), needle) >= 1
                && CountClosedArgs(s.Substring(ac), needle) >= 1;
        }

        private static int CountClosedArgs(string s, string needle)
        {
            int n = 0, i = 0;
            while (true)
            {
                int at = s.IndexOf(needle, i, StringComparison.Ordinal);
                if (at < 0) return n;
                int k = at + needle.Length;
                while (k < s.Length && (s[k] == ' ' || s[k] == '\t' || s[k] == '\r' || s[k] == '\n')) k++;
                if (k >= s.Length || s[k] == ')' || s[k] == ',') n++;
                i = at + needle.Length;
            }
        }

        // ── ⑱ 系列：总开关关掉时子设置必须压暗 ─────────────────────
        //
        // 这几条判的**都是同一个形状**：某个分组/某几行的末参必须是那个总开关
        // 字段本身。共同的三条注意：
        //   ① 必须剥注释再判——解释"为什么挂这个开关"的注释里当然写着字段名，
        //      不剥的话把实参删掉、注释留着，判据照样绿（本项目栽过的老形态）；
        //   ② 必须判**实参位置**，不能只判"这一行包含 X"：字段名会出现在
        //      onValue lambda 里（`v => X = v`），那不是门控。d
        //   ③ 不能数"出现了几次"：漏掉一个分组的同一句话在其��分组里还有五份。

        /// <summary>去特效六个子分组是否都挂 <c>EffectRemoverOn</c>。</summary>
        private static bool EffectsSectionsDimWithMaster(string code)
        {
            string[] titles =
            {
                "effects.visual", "effects.decor", "effects.track",
                "effects.planet", "effects.audio", "effects.gameplay",
            };
            foreach (string title in titles)
            {
                if (!SectionEndsWith(code, title, "EffectRemoverOn")) return false;
            }
            return true;
        }

        /// <summary>录制页的保存策略行是否都挂了 <c>ReplayOn</c>。</summary>
        private static bool RecordRowsDimWithReplay(string code)
        {
            string[] keys =
            {
                "record.autosave", "record.completesave", "record.dontsavewhenauto",
                "record.dontsavewhenmiss", "record.latesave", "record.failsave",
                "record.backup", "record.manualsave",
            };
            foreach (string k in keys)
            {
                if (!RowCallEndsWith(code, k, "ReplayOn")) return false;
            }
            return true;
        }

        /// <summary>键盘音的音量/偏移是否挂了 <c>KeybdSoundRecordActive</c>。</summary>
        private static bool KeybdRowsDimWithRecord(string code)
        {
            foreach (string k in new[] { "record.keybd.volume", "record.keybd.offset" })
            {
                if (!RowCallEndsWith(code, k, "KeybdSoundRecordActive")) return false;
            }
            return true;
        }

        /// <summary>
        /// 「全选本组」按钮的**分区口径**与门控。
        ///
        /// ① 该有的三组（visual / track / planet）各有一个，不该有的四组
        ///    （master / decor / audio / gameplay）一个都没有；
        /// ② 每个都挂总开关 <c>EffectRemoverOn</c>，且调用点数量正好是 3。
        ///
        /// 为什么不能用 <c>RowCallEndsWith</c>：它只找**第一处**出现——轨道组挂对了、
        /// 行星组漏了照样绿。这里逐个调用点判末参，并要求数量。
        ///
        /// 为什么判「哪个分区里有」而不是只判数量：数量对上但长错了分区
        /// （比如给 decor 加一个、给 planet 删一个）是同一句话的另一种错法，
        /// 只判数量的话它照样绿。分区判断用 <see cref="CallBody"/> 取整段
        /// `Gui.Section(...)` 实参（含 lambda 体），看里面有没有那颗按钮。
        /// </summary>
        private static bool ToggleAllPerSection(string code)
        {
            foreach (string title in new[] { "effects.visual", "effects.track", "effects.planet" })
            {
                string body = CallBody(code, "(\"" + title + "\"");
                if (body == null || !body.Contains("effects.toggleall", StringComparison.Ordinal))
                    return false;
            }
            foreach (string title in new[]
            {
                "effects.master", "effects.decor", "effects.audio", "effects.gameplay",
            })
            {
                string body = CallBody(code, "(\"" + title + "\"");
                if (body == null) return false;
                if (body.Contains("effects.toggleall", StringComparison.Ordinal)) return false;
            }
            return AllCallsEndWith(code, "effects.toggleall", "EffectRemoverOn", 3);
        }

        /// <summary>
        /// 每颗「全选本组」都必须是**双向**的：本组已有一项开着时按下去是全部关掉。
        ///
        /// 单向 `= true` 的版本能通过前一条判据（门控、分区都对），但玩家批量
        /// 打开后没有任何办法批量撤销——只能逐项去点，而按钮名叫「全选」。
        /// 判法：每个调用点体内必须有 `bool on = !(` 这个形状，且有 `= on;` 赋值。
        /// 只判「出现过 !」不够（`!EffectRemoverOn` 在外层 Dim 里到处都是）。
        /// </summary>
        private static bool ToggleAllBidirectional(string code)
        {
            string open = "(\"effects.toggleall\"";
            int seen = 0;
            int from = 0;
            while (true)
            {
                int at = code.IndexOf(open, from, StringComparison.Ordinal);
                if (at < 0) break;
                string body = CallBody(code, open, at);
                if (body == null) return false;
                if (!body.Contains("bool on = !(", StringComparison.Ordinal)) return false;
                if (!body.Contains("= on;", StringComparison.Ordinal)) return false;
                seen++;
                from = at + open.Length;
            }
            return seen == 3;
        }

        /// <summary>
        /// 「移除全部装饰」是否挂在两个父项上：<c>EffectRemoverOn &amp;&amp; EffectRemoverDecorations</c>。
        ///
        /// 它是「移除装饰物」的清除口径，不是独立动作：全仓只有
        /// <c>EffectRemover.RemoveDecorations</c> 读它，而那个方法只在
        /// <c>if (Settings.EffectRemoverDecorations)</c> 里被调。父项关着时它
        /// 拨到哪都不改变任何字节，不压暗就是「拨得动、没反应」。
        /// </summary>
        private static bool RemoveAllDecorGatedByParent(string code)
            => AllCallsEndWith(code, "effects.removealldecor",
                   "EffectRemoverOn && EffectRemoverDecorations", 1);

        /// <summary>
        /// 「移除镜头移动」的配套控件是否按父子关系门控：
        ///   ① 缩放开关受「总开关 ∧ 移除镜头移动」管；
        ///   ② 缩放滑条再受「缩放开关」管——<c>EffectRemover.RemoveCameras</c>
        ///      一进来就判这个字段，关着直接 return，滑条拖到哪都不会写进谱面。
        ///
        /// 只判"源码里出现过 EffectRemoverSetCameraZoom"不够：字段名也在开关那行
        /// 的 onValue lambda 里（<c>v =&gt; EffectRemoverSetCameraZoom = v</c>），把滑条
        /// 的门控删掉照样绿。所以判**滑条这一行真正的末参表达式**。
        /// </summary>
        private static bool CameraZoomGatedByParent(string code)
            => AllCallsEndWith(code, "effects.setcamerazoom",
                   "EffectRemoverOn && EffectRemoverCameras", 1)
               && AllCallsEndWith(code, "effects.camerazoom",
                   "EffectRemoverOn && EffectRemoverCameras && EffectRemoverSetCameraZoom", 1);

        /// <summary>
        /// 每一个 <c>("key"</c> 调用点的末参是否都等于 <paramref name="arg"/>，
        /// 且调用点数量正好是 <paramref name="expected"/>。
        ///
        /// 数量也要判：只判"每个都挂对"的话，按钮被整个删掉会得到零个调用点，
        /// 循环一次都不进、直接返回 true——判据绿着而控件没了。
        /// </summary>
        private static bool AllCallsEndWith(string code, string key, string arg, int expected)
        {
            string open = "(\"" + key + "\"";
            int seen = 0;
            int at = code.IndexOf(open, StringComparison.Ordinal);
            while (at >= 0)
            {
                seen++;
                if (!string.Equals(LastArgOfCall(code, at), arg, StringComparison.Ordinal))
                    return false;
                at = code.IndexOf(open, at + open.Length, StringComparison.Ordinal);
            }
            return seen == expected;
        }

        /// <summary>
        /// 从某个左括号起，取这个调用的**最后一个实参**原文（两端去空白）。
        ///
        /// 按深度走：`(`/`[`/`{` 加一，`)`/`]`/`}` 减一，回到 0 即收尾。
        /// 只记深度 1 处的逗号——嵌套 lambda 里的逗号在深度 2，记进来会把真正的
        /// 末参分隔符覆盖掉（`}, false, EffectRemoverOn` 就会被读成 `false`）。
        /// 字符串内的括号要跳过，否则 `"("` 这类字面量会把深度带偏。
        /// </summary>
        private static string LastArgOfCall(string code, int openParen)
        {
            int depth = 0;
            int lastComma = openParen;
            bool inStr = false, esc = false;
            for (int i = openParen; i < code.Length; i++)
            {
                char c = code[i];
                if (esc) { esc = false; continue; }
                if (c == '\\') { esc = true; continue; }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '(' || c == '[' || c == '{') { depth++; continue; }
                if (c == ')' || c == ']' || c == '}')
                {
                    depth--;
                    if (depth == 0) return code.Substring(lastComma + 1, i - lastComma - 1).Trim();
                    continue;
                }
                if (c == ',' && depth == 1) lastComma = i;
            }
            return "";
        }

        /// <summary>
        /// 找到 <c>Gui.Section(&quot;title&quot;</c> 那一行，往后找**本组**的收尾
        /// <c>}, X);</c>，判断 X 是否等于 <paramref name="arg"/>。
        ///
        /// **只在这一组的范围内找**：六个分组的收尾长得一模一样，从全文件找
        /// `}, EffectRemoverOn);` 的话，六个里挂了一个就全绿。
        ///
        /// **收尾必须按花括号深度认，不能认「第一个以 `},` 开头的行」。**
        /// 分组体里可以有嵌套的 lambda（比如「全选本组」按钮
        /// `OnGui.Button("effects.toggleall", () => {...}, false, EffectRemoverOn);`），
        /// 它的收尾行 `}, false, EffectRemoverOn));` 同样以 `},` 开头，却比整组的
        /// 收尾早出现----按行首前缀找就会把按钮的实参当成分组的实参，判据恒红，
        /// 而红的样子像是「分组没挂总开关」（2026-10-18 实测就是这么误报的）。
        /// 正确地找：从 `Gui.Section(` 的左括号起数深度，回到 0 的那一对就是本组；
        /// 紧跟其后的 `, X)` 才是总开关实参。
        /// </summary>
        private static bool SectionEndsWith(string code, string title, string arg)
        {
            string open = "Gui.Section(\"" + title + "\"";
            int at = code.IndexOf(open, StringComparison.Ordinal);
            if (at < 0) return false;
            // 定位到 `Gui.Section(` 的那个左括号本身。
            int paren = code.IndexOf('(', at);
            if (paren < 0) return false;

            // 从括号起数：`(`/`[`/`{` 加一，`)`/`]`/`}` 减一。
            // 必须跳过字符串内的括号，否则 `"("` 这类字面量会把深度带偏。
            //
            // `Gui.Section("t", Gui.Accent, () => { ... }, X)` 的形状里，**只记
            // 深度 1 处的逗号**：嵌套 lambda 里的逗号在深度 2，记进来就会把
            // `EffectRemoverOn` 前面那个逗号覆盖掉。深度回到 0 时，最后一个
            // 深度 1 逗号与收尾右括号之间就是最后一个实参 X。
            int depth = 0, lastComma = -1;
            bool inStr = false, esc = false;
            for (int i = paren; i < code.Length; i++)
            {
                char c = code[i];
                if (esc) { esc = false; continue; }
                if (c == '\\') { esc = true; continue; }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '(' || c == '[' || c == '{') { depth++; continue; }
                if (c == ')' || c == ']' || c == '}') { depth--; if (depth != 0) continue; }
                else if (c == ',' && depth == 1) { lastComma = i; continue; }
                else continue;

                // 深度回到 0：本调用的收尾右括号。
                if (lastComma < 0) return false;
                string last = code.Substring(lastComma + 1, i - lastComma - 1).Trim();
                return string.Equals(last, arg, StringComparison.Ordinal);
            }
            return false;
        }

        /// <summary>
        /// 找到 <c>OnGui.Row(&quot;key&quot;</c> 起的一段，看它的最后一个实参是不是
        /// <paramref name="arg"/>。这一段可能跨多行（RowSlider 的 fmt / onChange
        /// 各占一行），所以判到**语句结束**为止：以 `);` 结尾的那行就是收尾。
        /// </summary>
        private static bool RowCallEndsWith(string code, string key, string arg)
        {
            string[] lines = code.Replace("\r\n", "\n").Split('\n');
            // **锚点只认键名，不认助手名。** 原先写成 `OnGui.Row("key"`，
            // 而键盘音那两行实际是 `OnGui.RowSlider("key"` —— `Row(` 不是
            // `RowSlider(` 的前缀，于是永远找不到起点、判据恒红，而红的样子
            // 像是"代码没挂开关"（实测就是这么误判的）。
            // 改成只认 `("key"`：键名本身在项目里唯一，助手是哪个不影响。
            string open = "(\"" + key + "\"";
            int start = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains(open, StringComparison.Ordinal)) { start = i; break; }
            }
            if (start < 0) return false;
            var sb = new System.Text.StringBuilder();
            for (int i = start; i < lines.Length; i++)
            {
                string t = lines[i].Trim();
                sb.Append(t).Append(' ');
                if (t.EndsWith(");", StringComparison.Ordinal)) break;
            }
            string call = sb.ToString();
            int close = call.LastIndexOf(");", StringComparison.Ordinal);
            if (close < 0) return false;
            string head = call.Substring(0, close).TrimEnd();
            return head.EndsWith(", " + arg, StringComparison.Ordinal);
        }

        /// <summary>
        /// 混音轨是否用**精确尺寸**的原生容器调 <c>AudioRenderer.Render</c>。
        ///
        /// 判据四件齐（缺一件就能让 4096 分桶悄悄回来）：
        ///   ① Render 的目标来自 <c>RenderBuffer(floats)</c>——按本帧样本数取容器；
        ///   ② <c>RenderBuffer</c> 内部只按 <c>floats</c> 分配——精确值；
        ///   ③ 该分配行不得出现分桶值（<c>need</c> / <c>Math.Max</c>）——
        ///      这正是 c36e7b3 的形态；只查①会漏掉"RenderBuffer 里又分桶"。
        ///   ④ 不得再有 <c>AudioRenderer.Render(native)</c> 这种直传字段的旧形态。
        ///
        /// **判据限定在 RenderBuffer 方法体内**，不做整文件 Contains：
        /// SizeBuffers 里合法地写着 <c>Math.Max(floats, 桶大小)</c>，整文件搜会假红。
        ///
        /// 找不到 RenderBuffer 一律判**不通过**：判据的默认姿态是不信——
        /// "一处都没有"更可能是判据自己失效（有人改了方法名/形状），
        /// 而不是"全都合规"。
        /// </summary>
        private static bool MixdownRenderBufferIsExact(string code)
        {
            if (!code.Contains("RenderBuffer(floats)", StringComparison.Ordinal))
                return false;
            if (code.Contains("AudioRenderer.Render(native)", StringComparison.Ordinal))
                return false;

            // 定位 RenderBuffer 方法体（从方法签名到下一个成员声明为止）
            string[] lines = code.Replace("\r\n", "\n").Split('\n');
            int start = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("NativeArray<float> RenderBuffer(int floats)", StringComparison.Ordinal))
                {
                    start = i;
                    break;
                }
            }
            if (start < 0) return false;

            var body = new System.Text.StringBuilder();
            for (int i = start + 1; i < lines.Length; i++)
            {
                string line = lines[i].TrimStart();
                // 方法体在本类里结束于下一个成员声明（注释已被 SrcUtil.Clean 剥掉）
                if (line.StartsWith("private ", StringComparison.Ordinal)
                    || line.StartsWith("internal ", StringComparison.Ordinal)
                    || line.StartsWith("public ", StringComparison.Ordinal))
                {
                    break;
                }
                body.AppendLine(lines[i]);
            }
            string b = body.ToString();
            // 必须按 floats 精确分配
            if (!b.Contains("new NativeArray<float>(floats,", StringComparison.Ordinal))
                return false;
            // 不许出现分桶值或取大运算
            if (b.Contains("need", StringComparison.Ordinal)
                || b.Contains("Math.Max", StringComparison.Ordinal)
                || b.Contains("bucket", StringComparison.Ordinal))
                return false;
            return true;
        }

        /// <summary>
        /// 零样本帧是否按 Unity 要求调 <c>AudioRenderer.Render</c>：
        /// 先拿到长度为 0 的缓冲，再调用 Render，最后释放。
        ///
        /// 这是 240fps 渲染的必要形状：<c>48000 / 240 = 200</c> 样本帧，
        /// 小于 <c>dspBufferSize=256</c>，会有大量 0 样本帧。漏掉 Render
        /// 会让 Unity 停止产出样本，表现为 mixdown 恒静音。
        /// </summary>
        private static bool MixdownRendersZeroSampleFrames(string code)
        {
            return code.Contains("if (floats == 0)", StringComparison.Ordinal)
                && code.Contains("NativeArray<float> zeroRenderBuffer = new NativeArray<float>(0, Allocator.Temp);", StringComparison.Ordinal)
                && code.Contains("AudioRenderer.Render(zeroRenderBuffer)", StringComparison.Ordinal)
                && code.IndexOf("AudioRenderer.Render(zeroRenderBuffer)", StringComparison.Ordinal)
                    < code.IndexOf("OnSilence(perChannel)", StringComparison.Ordinal);
        }

        /// <summary>
        /// 每个 <c>GUILayout.Button(</c> 的实参里是否都出现了自定义样式
        /// （<c>Gui.…Style</c>）。
        ///
        /// 调用常跨行，样式落在三元表达式里（如
        /// <c>on ? Gui.AccentButtonStyle : Gui.QuietButtonStyle</c>），
        /// 所以从调用行起往后扫几行。
        ///
        /// 找不到任何 Button 调用时返回 false——判据的默认姿态是不信：
        /// "一处都没有"更像是判据自己失效（比如有人把调用改了名），
        /// 而不是"全都合规"。
        /// </summary>
        private static bool ButtonsUseCustomStyle(string code)
        {
            string[] lines = code.Replace("\r\n", "\n").Split('\n');
            int found = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains("GUILayout.Button(", StringComparison.Ordinal))
                {
                    continue;
                }
                found++;
                bool custom = false;
                // 往后看 3 行：够覆盖跨行的三元样式；遇到分号就停，别把下一个控件算进来
                for (int j = i; j < lines.Length && j < i + 4; j++)
                {
                    if (System.Text.RegularExpressions.Regex.IsMatch(lines[j], @"\bGui\.\w*Style\b"))
                    {
                        custom = true;
                        break;
                    }
                    if (j > i && lines[j].Contains(";", StringComparison.Ordinal))
                    {
                        break;
                    }
                }
                if (!custom)
                {
                    return false;
                }
            }
            return found > 0;
        }

        /// <summary>
        /// 取某个调色板常量的 Rec.709 亮度；解析不到返回 NaN。
        /// 只认 <c>Name = new Color(r, g, b</c> 这种写法（本项目调色板全是这一种）。
        /// </summary>
        private static double ColorBrightness(string code, string name)
        {
            var m = System.Text.RegularExpressions.Regex.Match(code,
                @"\b" + name + @"\s*=\s*new\s+Color\(\s*([0-9.]+)f\s*,\s*([0-9.]+)f\s*,\s*([0-9.]+)f");
            if (!m.Success)
            {
                return double.NaN;
            }
            double r = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            double g = double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            double b = double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
            return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }

        /// <summary>FieldBg 是否真的比 CardBg 亮（两者都得解析得到）。</summary>
        private static bool FieldIsLighterThanCard(string code)
        {
            double card = ColorBrightness(code, "CardBg");
            double field = ColorBrightness(code, "FieldBg");
            if (double.IsNaN(card) || double.IsNaN(field))
            {
                return false;
            }
            return field > card;
        }

        /// <summary>
        /// <c>FileBrowser.PickFolder(</c> 是否**不在**画控件的方法体里。
        ///
        /// 做法：找到调用那一行，往回找最近的**成员声明行**（private/internal/
        /// public/protected 开头），看它的方法名是不是 <paramref name="drawingMethod"/>。
        /// 本项目的成员都直接挂在 static class 下（没有局部函数），所以"最近
        /// 的成员声明"就是它真正的宿主方法，不需要括号配对。
        ///
        /// **调用方必须点名它要防的那个方法**（不能写死一个名字）：这个形态有
        /// 两个调用点（Pages.DrawSaveDirRow 与 OnGui.RowInput），把宿主名写死在
        /// 辅助函数里的话，第二个调用点根本不可能被拦住。
        ///
        /// 找不到调用、或找不到宿主方法，一律判**不通过**——判据的默认姿态是
        /// 不信（与"不许出现 X"那几条相反，这里是"必须出现在 Y 里"，找不到
        /// 就是接线断了，而不是"没问题"）。
        /// </summary>
        // 同时接受旧的方法组和捕获版本戳的延迟调用；不能只搜 picker 名称，
        // 否则直接在 OnGUI 同步调用它也会被误认为已延后。
        private static bool DefersPicker(string code, string picker)
        {
            string name = System.Text.RegularExpressions.Regex.Escape(picker);
            return System.Text.RegularExpressions.Regex.IsMatch(code,
                @"MainThread\.Defer\(\s*(?:" + name + @"\s*|\(\s*\)\s*=>\s*" + name + @"\(\s*\w+\s*\))\s*\)");
        }

        private static bool PickFolderNotInDrawingMethod(string code, string drawingMethod)
        {
            string[] lines = code.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains("FileBrowser.PickFolder(", StringComparison.Ordinal))
                    continue;
                for (int j = i; j >= 0; j--)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(lines[j],
                        @"^\s*(?:private|internal|public|protected)\s+[\w<>\[\],\.\s]+\s+(\w+)\s*\(");
                    if (!m.Success) continue;
                    // 宿主是画控件那个方法 ⇒ 在 IMGUI 趟里弹模态窗 ⇒ 不通过
                    return m.Groups[1].Value != drawingMethod;
                }
                return false;
            }
            return false;
        }

        /// <summary>
        /// 统计 <c>GUILayout.Button(...)</c> 的 caption 里出现了某个 Loc 键几次。
        ///
        /// 只看 caption 位：热键行（RowHotkey）合法复用"取消保存"这个键，
        /// 只有按钮上的文字才必须与它触发的动作相符。
        /// </summary>
        private static int RegexButtonCaption(string code, string key)
        {
            // 正则必须用逐字字符串 @"..."：普通字符串里写 \" 是 CS1009
            // （无法识别的转义序列），而 [TF]\( 这类反斜杠会让转义更难读。
            const string Pattern = @"GUILayout\.Button\(\s*Loc\.[TF]\(""([^""]+)""";
            // 2026-10-27 起按钮文案改成「先取变量、再按实测宽度」：
            // string label = Loc.T("k"); ... GUILayout.Button(label, ...)。
            // 只认内联形态会让这两条判据在改造后与代码无关地常红——
            // 假红和假绿一样是缺陷，都得修判据。
            const string Assign = @"string\s+(\w+)\s*=\s*Loc\.[TF]\(""([^""]+)""";
            int n = 0;
            var hits = System.Text.RegularExpressions.Regex.Matches(code, Pattern);
            foreach (System.Text.RegularExpressions.Match m in hits)
            {
                if (m.Groups[1].Value == key)
                    n++;
            }

            // ② 先取变量再交给按钮的形态。变量名回代进正则，避免把
            //    "某个叫 label 的变量" 误当成"这个键的按钮"。
            foreach (System.Text.RegularExpressions.Match m
                in System.Text.RegularExpressions.Regex.Matches(code, Assign))
            {
                if (m.Groups[2].Value != key) continue;
                string v = System.Text.RegularExpressions.Regex.Escape(m.Groups[1].Value);
                if (System.Text.RegularExpressions.Regex.IsMatch(
                        code, @"GUILayout\.Button\(\s*" + v + @"\b"))
                    n++;
            }
            return n;
        }

        /// <summary>
        /// 滑条右侧的数值是否真的是**可编辑自绘输入框**。
        ///
        /// 判据落在 <c>RowSlider</c> 方法体内，不整文件搜：OnGui.cs 别处
        /// 合法地出现 <c>GUILayout.Label</c>（标签列就是），整文件判会假绿。
        ///
        /// 三件必须同时成立：
        ///   ① 调了自绘输入的 <c>.Draw(</c>——数值框是自绘的；
        ///   ② 用了按 key 缓存的字段（<c>GetField(</c> / <c>_fields</c>）——
        ///      不缓存的话每帧新建 TextField，编辑状态每帧归零，
        ///      **打一个字掉一个**，比只读还难用；
        ///   ③ 解析失败有复位路径（<c>NumberOf(</c>）——否则框里会留一段
        ///      永远提交不上去的乱码。
        ///
        /// 找不到 RowSlider 一律判**不通过**：判据默认姿态是不信，
        /// "一处都没有"更可能是判据自己失效（有人改了方法名）。
        /// </summary>
        private static bool SliderValueIsEditable(string code)
        {
            string row = MethodBody(code, "RowSlider");
            string modern = MethodBody(code, "ModernSlider");
            string draw = MethodBody(code, "DrawSliderField");
            string register = MethodBody(code, "RegisterSliderField");
            string commit = MethodBody(code, "Commit");
            if (row == null || modern == null || draw == null || register == null || commit == null) return false;
            // 两种布局必须接到同一真实提交链，不能靠别处一个闲置 Draw/GetField 蒙混过关。
            const string Call = "DrawSliderField(labelKey, field, value, now, sliderInput, min, max, fmt, onChange)";
            return row.Contains(Call, StringComparison.Ordinal) && modern.Contains(Call, StringComparison.Ordinal)
                && draw.Contains("RegisterSliderField(key, value, min, max, format, changed)", StringComparison.Ordinal)
                && draw.Contains("TextField field = draft.Field;", StringComparison.Ordinal)
                && draw.Contains("field.Draw(", StringComparison.Ordinal)
                && draw.Contains("draft.Commit(field.Text)", StringComparison.Ordinal)
                && register.Contains("Field = GetField(key)", StringComparison.Ordinal)
                // 无论解析成功与否都归一化显示；失败不调用 Apply，保留当前值。
                && commit.Contains("if (TryParse(text, out float typed)) Apply(Mathf.Clamp(typed, Min, Max));", StringComparison.Ordinal)
                && commit.Contains("Field.Text = NumberOf(Format(Value));", StringComparison.Ordinal)
                && !row.Contains("GUILayout.TextField", StringComparison.Ordinal)
                && !draw.Contains("GUILayout.TextField", StringComparison.Ordinal);
        }

        /// <summary>
        /// 某个方法体内是否**同时**出现了 hover 判定与 hover 色。
        ///
        /// 两个都要：只写了 hover 色不判鼠标位置 = 恒不生效（等于没做）；
        /// 只判鼠标位置不换色 = 判了也没用。这正是"变异形状要对准判据"那条——
        /// 只查其一的话，把另一半删掉判据照样绿。
        /// </summary>
        private static bool MethodUsesHover(string code, string method, string hoverColor)
        {
            string body = MethodBody(code, method);
            return body != null
                && body.Contains("Hover(", StringComparison.Ordinal)
                && body.Contains(hoverColor, StringComparison.Ordinal);
        }

        /// <summary>
        /// 取某方法的体（从签名行到下一个成员声明为止）。
        /// 本项目的成员都直接挂在 static class 下（没有局部函数），
        /// 所以"最近的成员声明"就是真正的宿主方法，不需要括号配对。
        /// 返回 null = 没找到该方法。
        /// </summary>
        private static string MethodBody(string code, string method)
        {
            string[] lines = code.Replace("\r\n", "\n").Split('\n');
            int start = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                // 匹配 `... method(` 且该行是成员声明（不是调用）
                if (!System.Text.RegularExpressions.Regex.IsMatch(lines[i],
                        @"^\s*(?:private|internal|public|protected)\s+[\w<>\[\],\.\s]+\s+" +
                        System.Text.RegularExpressions.Regex.Escape(method) + @"\s*\("))
                {
                    continue;
                }
                start = i;
                break;
            }
            if (start < 0) return null;

            var sb = new System.Text.StringBuilder();
            for (int i = start; i < lines.Length; i++)
            {
                if (i > start && System.Text.RegularExpressions.Regex.IsMatch(lines[i],
                        @"^\s*(?:private|internal|public|protected)\s+[\w<>\[\],\.\s]+\s+\w+\s*\("))
                {
                    break;
                }
                sb.AppendLine(lines[i]);
            }
            return sb.ToString();
        }

        private static bool HasMethodSpan(string code, string signature, string endSignature,
            out string body)
        {
            body = string.Empty;
            int start = code.IndexOf(signature, StringComparison.Ordinal);
            if (start < 0) return false;
            int end = code.IndexOf(endSignature, start, StringComparison.Ordinal);
            if (end < 0) return false;
            body = code.Substring(start, end - start);
            return true;
        }

        /// <summary>
        /// 页面里每一个控件标签键，是否都有对应的 `<key>.tip` 说明(中英两套齐)。
        ///
        /// **判据的输入是外部事实**(Loc.cs 的两张表与页面源码)，不是"我自己以为
        /// 写了"。提取方式按调用形状匹配 `OnGui.Row*("<key>"` 与
        /// `OnGui.Button("<key>"`--键都在**第一个实参**，与后续参数无关。
        ///
        /// 三种失败都要能抓：
        ///   ① 某个控件**根本没有** .tip(悬停无反应，玩家分不清是没写还是坏了);
        ///   ② 只有中文有、英文没有(英文界面下弹不出说明);
        ///   ③ 只有英文有、中文没有(中文界面下弹不出说明)。
        ///
        /// 找不到任何控件调用时返回 false--判据的默认姿态是不信："一处都没
        /// 匹配到"更可能是判据自己失效(有人改了调用形状)，而不是"全都合规"。
        /// </summary>
        private static bool EveryControlHasTip(string pagesCode, string projectRoot)
        {
            var keys = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            // Row / RowSlider / RowDropdown / RowHotkey / RowInput / Button
            // 共用同一个形状：OnGui.<Method>("<key>", ...
            var hits = System.Text.RegularExpressions.Regex.Matches(
                pagesCode,
                @"OnGui\.(?:Row|RowSlider|RowDropdown|RowHotkey|RowInput|Button)\(\s*""([a-z][a-z0-9_.]+)""");
            foreach (System.Text.RegularExpressions.Match m in hits)
            {
                keys.Add(m.Groups[1].Value);
            }
            if (keys.Count == 0) return false;

            // 文案表在 LocData.cs（Loc.cs 只剩选择逻辑）。
            //
            // **2026-10-19 这里差点变成假绿**：文案从 Loc.cs 搬走之后，本函数仍读
            // 旧文件，`Index.Of("Dictionary<string, string> Zh") < 0` 直接 return false
            // ——那样会"碰巧"还是红的，看起来判据没事。但反过来的情形才是真危险：
            // 若判据写成"找不到表就跳过"，搬家当天它就会静默全绿，而 13 种语言的
            // 说明一条都没验。所以这里找不到文件必须**判红**，不能放行。
            string locPath = Path.Combine(projectRoot, "Ui", "LocData.cs");
            if (!File.Exists(locPath)) return false;
            string loc = SrcUtil.Clean(File.ReadAllText(locPath));

            // 逐语言切块：`["<lang>"] = new System.Collections.Generic.Dictionary...`
            // 只在**整文件**搜 "<key>.tip" 会让"只写了一种语言"蒙混过关，
            // 而玩家在另外 13 种语言下看不到说明。
            var langBlocks = new System.Collections.Generic.Dictionary<string, string>(
                StringComparer.Ordinal);
            var marks = new System.Collections.Generic.List<(string Lang, int Start)>();
            var langHits = System.Text.RegularExpressions.Regex.Matches(
                loc, @"\[""([a-z\-]+)""\]\s*=\s*new\s+System\.Collections\.Generic\.Dictionary");
            foreach (System.Text.RegularExpressions.Match m in langHits)
            {
                marks.Add((m.Groups[1].Value, m.Index));
            }
            if (marks.Count == 0) return false;
            for (int i = 0; i < marks.Count; i++)
            {
                int end = i + 1 < marks.Count ? marks[i + 1].Start : loc.Length;
                langBlocks[marks[i].Lang] = loc.Substring(marks[i].Start, end - marks[i].Start);
            }

            // 14 种语言**每一种**都要有这条说明。
            // 为什么要全查而不是抽查中英：漏翻最常发生在小语种上，
            // 而那正是"作者永远看不见"的那一侧。
            string[] langs = LocCheck.Languages;
            foreach (string k in keys)
            {
                string tip = k + ".tip";
                // 比较的是**带引号的键名**（"<key>.tip"），不是裸键名：
                // 裸串会让 "render.fps.tip" 命中 "render.fps.tip.extra" 这类前缀重叠，
                // 而本项目已经栽过一次前缀假判据（playback.openlevel）。
                string want = "\"" + tip + "\"";
                foreach (string lang in langs)
                {
                    if (!langBlocks.TryGetValue(lang, out string table)) return false;
                    if (!table.Contains(want, StringComparison.Ordinal)) return false;
                }
            }
            return true;
        }
        /// <summary>
        /// 说明框是否画在整页**之后**(DrawPage 之后、Space 之前)。
        ///
        /// 顺序是这条判据的全部内容：IMGUI 按调用顺序画，先画的会被后画的盖住。
        /// 把 DrawTooltip 挪到 DrawPage 前面，说明框就会压在页签与卡片底下--
        /// 而"完全看不见"与"没写说明"在玩家眼里是同一件事。
        ///
        /// 同时要求 ResetTips 出现在 DrawPage 之前：清空必须早于登记，
        /// 否则本帧登记完又被自己清掉，永远弹不出来。
        /// </summary>
        private static bool TooltipDrawnAfterPage(string code)
        {
            int page = code.IndexOf("DrawPage();", StringComparison.Ordinal);
            int tip = code.IndexOf("Gui.DrawTooltip();", StringComparison.Ordinal);
            int reset = code.IndexOf("Gui.ResetTips();", StringComparison.Ordinal);
            return page >= 0 && tip >= 0 && reset >= 0 && page < tip && reset < page;
        }

        /// <summary>
        /// 五种行控件(RowSlider / RowDropdown / RowHotkey / RowInput / 整行 Button)
        /// 是否都在自己的方法体里登记了悬停说明。
        ///
        /// **逐个方法判而不是整文件搜 <c>Tip(</c>**：整文件搜的话，只要有一处
        /// 调了 Tip，其余四处漏写也会绿--正是"改一处算全篇"那种假判据。
        /// </summary>
        private static bool AllRowControlsTip(string code)
        {
            foreach (string m in new[] { "RowSlider", "RowDropdown", "RowHotkey", "RowInput", "Button" })
            {
                string body = MethodBody(code, m);
                if (body == null || !body.Contains("Tip(", StringComparison.Ordinal)) return false;
            }
            return true;
        }

        /// <summary>
        /// 是否每个行助手在收尾时都补了行距。
        ///
        /// **必须逐个方法判。** 整文件搜 <c>RowGap();</c> 的话，只要有一处
        /// 调了它就全绿——而"其余行照旧咬在一起"正是这条判据要拦的形态，
        /// 也正是 ⑬d（悬停说明）必须逐方法判的同一个理由。
        ///
        /// <c>Row</c> 也在这里：它只是一行开关，没有任何按钮，但它同样
        /// 参与"行与行要不要分开"——开关 pill 与下面那颗按钮贴在一起时，
        /// 视觉上会被读成同一组的延续。
        /// </summary>
        private static bool AllRowsHaveGap(string code)
        {
            string[] rows =
            {
                "Row", "RowSlider", "RowDropdown", "RowHotkey", "RowInput", "Button",
            };
            foreach (string m in rows)
            {
                string body = MethodBody(code, m);
                if (body == null || !body.Contains("RowGap();", StringComparison.Ordinal)) return false;
            }
            return true;
        }

        // ── ⑲ 系列：更新检查不许「看着在、其实在撒谎」 ─────────────
        //
        // 这一族的核心风险不是没做，而是**说错话**：
        //   · NewestVersion 为 null 同时代表「已最新」与「UMM 没查」；
        //     把后者说成前者，玩家永远等不到更新且毫无迹象；
        //   · 版本比较方向写反，则「有新版」永不显示；
        //   · 拿 Info.Version（string）当 Version 比，编译就会挡，
        //     但只测「能编译」不够，要钉住它读的是 ModEntry.Version。

        /// <summary>
        /// 三种态必须各自独立成支，且「已最新」「未检查」的分界是
        /// <c>checkedOnce</c>（UMM 是否真的查过），**不是** <c>newest != null</c>。
        ///
        /// 这条判据在实现过程中改过一次，原因值得记下来：反编译 IL 证明
        /// <c>ParseRepository</c> 只在 `current &lt; release` 时才 `stfld NewestVersion`
        /// ——**版本相等时它保持 null**。所以第一版判据（「已最新」挂在
        /// `newest != null` 上）虽然能通过，但它守的语义是错的：「已最新」
        /// 永远亮不起来，界面会一直停在「未检查」。
        /// 判据如果只验「三态都出现过」，就会替这个错误设计背书。
        ///
        /// 因此这里钉的是**分界条件本身**：
        ///   ① 三个文案键都在；
        ///   ② `else if` 的条件是 `checkedOnce`，不能是 `newest != null`；
        ///   ③ 未检查是最后那支（else）。
        /// </summary>
        private static bool UpdateStatesAreDistinct(string code)
        {
            string body = MethodBody(code, "DrawUpdateRow");
            if (body == null) return false;
            bool hasAvailable = body.Contains("about.update.available", StringComparison.Ordinal);
            bool hasLatest = body.Contains("about.update.latest", StringComparison.Ordinal);
            bool hasUnknown = body.Contains("about.update.unknown", StringComparison.Ordinal);
            if (!hasAvailable || !hasLatest || !hasUnknown) return false;

            // ② 「已最新」必须挂在 checkedOnce 上。挂回 newest != null 就是退回
            //    那个「永远不亮」的错误设计。
            if (!body.Contains("else if (checkedOnce)", StringComparison.Ordinal)) return false;
            if (body.Contains("else if (newest != null)", StringComparison.Ordinal)) return false;

            // ③ 未检查只对 UMM 显示其启动检查提示。其它加载器仍保留主页入口。
            int unknownIdx = body.IndexOf("about.update.unknown", StringComparison.Ordinal);
            int latestIdx = body.IndexOf("about.update.latest", StringComparison.Ordinal);
            if (unknownIdx < latestIdx || !body.Contains("LoaderName == \"UMM\"", StringComparison.Ordinal)) return false;
            return true;
        }

        /// <summary>
        /// 必须真的去读 UMM 的 <c>Params.LastUpdateCheck</c>——那是区分「查过」与
        /// 「没查过」的唯一旁证。没有它，「已最新」这一态就无从判断，只能退回
        /// 「未检查」。
        ///
        /// 两点必须同时成立：① 按名字取 <c>Params</c>；② 读 <c>LastUpdateCheck</c>。
        /// 只判前者会放过「取了 Params 但没用它」的空实现。
        /// </summary>
        private static bool UpdateReadsLastUpdateCheck(string code)
        {
            string body = MethodBody(code, "LastUpdateCheckSeen");
            if (body == null) return false;
            if (!body.Contains("LastUpdateCheck", StringComparison.Ordinal)) return false;
            if (!body.Contains("\"Params\"", StringComparison.Ordinal)) return false;
            // 必须包在 try 里：反射失败时不能把整个设置页带走。
            string outer = MethodBody(code, "LastUpdateCheckSeen");
            return outer != null && outer.Contains("catch", StringComparison.Ordinal);
        }

        /// <summary>
        /// 比较方向必须是 <c>newest &gt; current</c>。
        ///
        /// 写成 <c>newest &lt; current</c>、<c>newest == current</c> 或干脆省掉比较
        /// （只判 newest != null）时，「有新版」这条永远不亮——功能看着接好了，
        /// 却从不响，而玩家只会以为自己一直是最新。
        /// </summary>
        private static bool UpdateVersionCompareDirection(string code)
        {
            string body = MethodBody(code, "DrawUpdateRow");
            if (body == null) return false;
            // 允许 newest > current 与 current < newest 两种等价写法，但**不许**反向。
            bool forward = body.Contains("newest > current", StringComparison.Ordinal)
                        || body.Contains("current < newest", StringComparison.Ordinal);
            if (!forward) return false;
            // 排除「反差方向也写了一遍」这种破坏对称性的写法。
            if (body.Contains("newest < current", StringComparison.Ordinal)) return false;
            if (body.Contains("current > newest", StringComparison.Ordinal)) return false;
            return true;
        }

        /// <summary>
        /// 当前版本必须由共享 loader host 提供为 <c>Version</c>，
        /// 不得从 loader-specific string metadata 直接推导。
        ///
        /// 这两者名字像、类型不同：拿 Info.Version 去跟 Version 比必然编译不过，
        /// 但若有人为了让它编译通过而改成 `new Version(Info.Version)`，
        /// 那就在「版本字符串不合规」时抛异常——而 OnGUI 抛异常的后果是
        /// 整个设置面板被 UMM 收掉。
        /// </summary>
        private static bool UpdateUsesModEntryVersion(string code)
        {
            string body = MethodBody(code, "CurrentVersionOrNull");
            if (body == null) return false;
            if (!body.Contains("Main.Loader?.UpdateStatus?.Current", StringComparison.Ordinal)) return false;
            if (body.Contains("Info.Version", StringComparison.Ordinal)) return false;
            return true;
        }

        /// <summary>
        /// <c>info.json</c> 必须同时有 <c>Repository</c> 与 <c>HomePage</c>，
        /// 且都是非空字符串。
        ///
        /// 这两个字段是 UMM 检查更新的**唯一入口**：
        ///   · 没有 Repository → UMM 根本不去下载版本清单，NewestVersion 永远 null；
        ///   · 没有 HomePage → UMM 列表里不显示那颗主页按钮，关于页的「打开主页」
        ///     也会因为拿不到 URL 而不画。
        /// 判「字段存在且非空」：只判存在会让 `"Repository": ""` 蒙混过关，
        /// 而那与没填等价（UMM 那边 IsNullOrEmpty 直接跳过）。
        /// </summary>
        private static bool InfoJsonHasUpdateFields(string code)
        {
            return HasNonEmptyJsonField(code, "Repository")
                && HasNonEmptyJsonField(code, "HomePage");
        }

        /// <summary>JSON 里是否有 <c>"name": "非空"</c>。宽容空格与顺序。</summary>
        private static bool HasNonEmptyJsonField(string code, string name)
        {
            int at = code.IndexOf("\"" + name + "\"", StringComparison.Ordinal);
            if (at < 0) return false;
            int colon = code.IndexOf(':', at);
            if (colon < 0) return false;
            int q1 = code.IndexOf('"', colon + 1);
            if (q1 < 0) return false;
            int q2 = code.IndexOf('"', q1 + 1);
            if (q2 < 0) return false;
            return q2 > q1 + 1;
        }

        /// <summary>
        /// 说明框的实现是否三件齐：只在 Repaint 画、高度按内容算、宽度不随内容膨胀。
        ///
        /// ① **只在 Repaint**：Layout 趟画的东西会被丢掉，文字测量还会多算一遍;
        /// ② **高度按内容**：写死高度会让长句被裁掉半句，而"说明只显示半句话"
        ///    玩家不会当成缺陷报回来，只会以为说明就这么点内容;
        /// ③ **宽度写死**：跟着内容走会让长说明撑满整行甚至溢出窗口。
        /// </summary>
        /// <summary>
        /// 说明框的越界判定是否用了**窗口可视区**而不是屏幕尺寸，且锚点是否鼠标。
        ///
        /// 判法有三条，缺一不可：
        /// ① <c>DrawTooltip</c> 体内**不许**再出现 <c>Screen.width</c>/<c>Screen.height</c>
        ///    ——它们判的是整块屏幕，而我们在窗口里，比较必然不成立；
        /// ② 必须真的去取可视矩形（<c>Viewport()</c>），且它内部要落到
        ///    <c>GUIClip.visibleRect</c> 上。只判 ① 会放过"删掉了越界判断、
        ///    什么夹取都不做"的写法——那同样会把框画到窗口外。
        /// ③ 锚点必须是 <c>Event.current.mousePosition</c>，不许再用静态的
        ///    控件矩形（<c>_tipAnchor</c>）。
        ///
        /// **③ 是 2026-10-18 用户第二次报同一处的根因。** 第一次只修了边界
        /// 用的坐标系（① ②），但锚点仍是控件矩形：鼠标在一行里移动框不动，
        /// 而 UMM 的 ScrollView 让控件矩形与可视区不同系，滚动后框被夹到
        /// 视口顶部——现象是"说明永远出现在模组名称那一行"。修法照 UMM 自己：
        /// 反编译 :3714-3722 用的就是 mousePosition。
        /// </summary>
        private static bool TooltipBoundsUseViewport(string code)
        {
            string body = MethodBody(code, "DrawTooltip");
            if (body == null) return false;
            // ① 不许拿屏幕尺寸当窗口边界。
            if (body.Contains("Screen.width", StringComparison.Ordinal)) return false;
            if (body.Contains("Screen.height", StringComparison.Ordinal)) return false;
            // ② 必须取可视区，且那个助手真的去问 GUIClip。
            if (!body.Contains("CurrentViewport", StringComparison.Ordinal)) return false;
            string vp = MethodBody(code, "Viewport");
            if (vp == null || !vp.Contains("visibleRect", StringComparison.Ordinal)) return false;
            // ③ 锚点必须是鼠标；静态控件矩形会让框不跟手。
            if (!body.Contains("Event.current.mousePosition", StringComparison.Ordinal)) return false;
            return !body.Contains("_tipAnchor", StringComparison.Ordinal);
        }

        private static bool TooltipBodyIsSane(string code)
        {
            string body = MethodBody(code, "DrawTooltip");
            if (body == null) return false;
            return body.Contains("EventType.Repaint", StringComparison.Ordinal)
                && body.Contains("CalcHeight(", StringComparison.Ordinal)
                && body.Contains("const float W =", StringComparison.Ordinal);
        }
        /// <summary>本文件已执行的判据条数。汇总行按它印，不写字面量——
        /// 原先硬编码的「四十八条」在加判据后就是一句谎话，而且没人会记得改。</summary>
        private static int _checksRun;

        /// <summary>
        /// 去特效的「保存拦截」与「按钮刷新」两条补丁**不许挂 Feature**（⑳c，2026-10-24 审计 D-F2）。
        ///
        /// <para>挂上就会随总开关一起卸载，而「谱面已被就地改写」这件事比开关活得久：
        /// 玩家开去特效进关（<c>LevelData.Decode</c> 已把内存里那份改完）→ 关掉开关 →
        /// 补丁随之下线 → Ctrl+S 把剥过的数据写回原文件，原谱就没了。</para>
        ///
        /// <para><c>LoadGameScene</c> 那条同理：关掉开关后重新进关，若没人再刷新，
        /// 保存按钮会停在上一局留下的禁用态。两条都必须常开，由
        /// <c>EffectRemover.EditorSaveEnabled</c> 自己判断。</para>
        ///
        /// <para>判据形状：找到这两条 <c>[SpectrePatch(...)]</c>，断言其参数里没有
        /// <c>Feature</c>，且两条都要真的存在（删掉整条也不会白绿）。</para>
        /// </summary>
        private static bool SaveGuardNotFeatureGated(string code)
        {
            bool sawSave = false, sawLoad = false;
            foreach (string raw in code.Split('\n'))
            {
                string line = raw.Trim();
                if (!line.Contains("[SpectrePatch(", StringComparison.Ordinal)) continue;
                if (line.Contains("SaveLevel", StringComparison.Ordinal)
                    && line.Contains("scnEditor", StringComparison.Ordinal))
                {
                    sawSave = true;
                    if (line.Contains("Feature", StringComparison.Ordinal)) return false;
                }
                if (line.Contains("LoadGameScene", StringComparison.Ordinal))
                {
                    sawLoad = true;
                    if (line.Contains("Feature", StringComparison.Ordinal)) return false;
                }
            }
            return sawSave && sawLoad;
        }

        /// <summary>
        /// ㊱ 的判定：每个克隆自 skin.label 的样式，初始化器里必须显式写
        /// <c>clipping = TextClipping.Clip</c>。对象初始化器可能跨行
        /// （_tipStyle 就是），用 <c>[^}]</c> 配 Singleline 一次取到大括号内容。
        /// 一个匹配都找不到同样判失败：判据的默认姿态是不信。
        /// </summary>
        private static bool LabelStylesExplicitlyClip(string s)
        {
            var matches = System.Text.RegularExpressions.Regex.Matches(
                s, @"new GUIStyle\(GUI\.skin\.label\)\s*\{(?<init>[^}]*)\}",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            if (matches.Count == 0)
            {
                return false;
            }
            foreach (System.Text.RegularExpressions.Match m in matches)
            {
                if (!m.Groups["init"].Value.Contains(
                    "clipping = TextClipping.Clip", StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// ㊲ 的判定：只看 Header 方法体（从签名到第一个 8 空格缩进的收括号），
        /// 徽章宽度必须来自 _smallC.CalcSize，写死的 -132f 定位不许回来。
        /// </summary>
        private static bool HeaderBadgeMeasuresText(string s)
        {
            int at = s.IndexOf("internal static void Header", StringComparison.Ordinal);
            if (at < 0)
            {
                return false;
            }
            int end = s.IndexOf("\n        }", at, StringComparison.Ordinal);
            if (end < 0)
            {
                return false;
            }
            string body = s.Substring(at, end - at);
            return body.Contains("_smallC.CalcSize", StringComparison.Ordinal)
                && !body.Contains("- 132f", StringComparison.Ordinal);
        }

        /// <summary>first 的首次出现必须早于 second 的首次出现。</summary>
        private static bool IndexBefore(string s, string first, string second)
        {
            int a = s.IndexOf(first, StringComparison.Ordinal);
            int b = s.IndexOf(second, StringComparison.Ordinal);
            return a >= 0 && b >= 0 && a < b;
        }

        /// <summary>
        /// 邻接窗口判定：<paramref name="marker"/> 首次出现位置之前的 240 个字符
        /// 内必须出现 <paramref name="gate"/>。给「两个门共享同一文本」的场景用
        /// ——只 Contains 共享文本时，另一头的门会替被变异的门供给判据（U75
        /// 首轮实测的假绿），窗口把判据钉到具体某一门的现场。
        /// </summary>
        private static bool GateNear(string s, string marker, string gate)
        {
            int at = s.IndexOf(marker, StringComparison.Ordinal);
            if (at <= 0) return false;
            int from = Math.Max(0, at - 240);
            return s.Substring(from, at - from).IndexOf(gate, StringComparison.Ordinal) >= 0;
        }

        private static int Check(string projectRoot, string name, string rel,
            Func<string, bool> predicate)
        {
            _checksRun++;
            // 页面源码是**逻辑路径**（见 SrcUtil.PagesSelector）：拆分后它对应
            // Pages\*.cs 全部文件，判据因此覆盖每一个页面，而不是只剩某一个。
            bool isPages = SrcUtil.IsPagesSelector(rel);
            string ok = isPages ? "" : Path.Combine(projectRoot, rel);
            if (!isPages && !File.Exists(ok))
            {
                Console.WriteLine("    ✗ " + name + "：找不到 " + rel);
                return 1;
            }
            if (isPages && SrcUtil.PageFiles(projectRoot).Length == 0)
            {
                Console.WriteLine("    ✗ " + name + "：Pages 目录里一个源文件都没有");
                return 1;
            }
            // **必须先剥注释。** 这三条判据全是"不许出现 X"，而说明"为什么不许"
            // 的注释里必然要写出 X 本身（本例中"360" 与 "GetLastRect" 都写在
            // 注释里解释这个坑）。不剥的话三条会同时变红——看上去像判据全中，
            // 实际是把说明文字当成了缺陷（这就叫自证的同义反复）。
            string code = SrcUtil.Source(projectRoot, rel);
            if (!predicate(code))
            {
                Console.WriteLine("    ✗ " + name + "（" + rel + "）");
                return 1;
            }
            return 0;
        }
    }
}
