using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

// 只执行产品真方法/真分支；引擎、目录框及云端均为无副作用替身，不是视觉验收。
internal static class ShippingUiCheck
{
    internal static int Run()
    {
        int failed = 0;
        void Check(bool ok, string label)
        {
            Console.WriteLine("  " + (ok ? "✓ " : "✗ ") + label);
            if (!ok) failed++;
        }
        void Execute(Func<bool[]> test, string[] labels)
        {
            try
            {
                bool[] results = test();
                for (int i = 0; i < labels.Length; i++) Check(results[i], labels[i]);
            }
            catch (Exception ex)
            {
                Check(false, string.Join(" / ", labels) + ": " + (ex.InnerException ?? ex).Message);
            }
        }
        Execute(() =>
        {
            var output = Class("Ui/OnGui.cs", "OnGui").Members.OfType<MethodDeclarationSyntax>()
                .Where(m => m.Identifier.ValueText is "QueueOutDirPick" or "PickOutDirDeferred");
            var picker = Class("Ui/FolderPicker.cs", "FolderPicker");
            var native = picker.Members.OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == "WindowsDialog");
            // 只替换弹窗，保留真实分流、路径校验和传给 IFileDialog.SetOptions 的位掩码。
            var flags = native.Members.OfType<FieldDeclarationSyntax>().Where(f => f.Declaration.Type.ToString() == "uint");
            var setOptions = native.DescendantNodes().OfType<InvocationExpressionSyntax>().Single(call =>
                call.Expression is InvocationExpressionSyntax { Expression: GenericNameSyntax name }
                    && name.TypeArgumentList.Arguments.SingleOrDefault()?.ToString() == "SetOptions");
            return RunFixture(FolderFixture
                .Replace("__PICKER__", string.Join("\n", picker.Members.OfType<MethodDeclarationSyntax>()))
                .Replace("__FLAGS__", string.Join("\n", flags))
                .Replace("__OPTIONS__", setOptions.ArgumentList.Arguments.Last().Expression.ToString())
                .Replace("__SAVE_QUEUE__", Method("Pages/RecordPage.cs", "DrawPickSaveDirDeferred").ToString())
                .Replace("__SAVE_PICK__", Method("Pages/RecordPage.cs", "PickSaveDirDeferred").ToString())
                .Replace("__OUTPUT__", string.Join("\n", output)));
        }, new[] {
            "UI-FOLDER-SAVE 回放目录按钮延迟打开文件夹选择器，保存一次并刷新列表",
            "UI-FOLDER-OUTPUT 渲染目录按钮延迟选择文件夹，正确同步设置与编辑框",
            "UI-FOLDER-STALE 恢复配置、关闭渲染或开始录制后丢弃过期结果",
            "UI-FOLDER-CANCEL 两个选择框取消时保留配置、编辑状态和回放列表",
            "UI-FOLDER-FILE 拒绝文件和不存在的目录并记录警告",
            "UI-FOLDER-MODE Windows 设置文件夹模式并保留原有选项",
            "UI-FOLDER-OTHER 其他平台沿用游戏目录选择器"
        });
        Execute(() =>
        {
            string[] fields = { "_outDir", "_outDirLoaded", "_outDirBaseline", "_pickOutDirPending", "_outDirPickVersion", "_openRow", "_openSeq", "_capturing", "_tab", "_subSel", "Menu", "TabKeys", "SubTabKeys", "_fields", "_fieldCommitters", "_fieldValues", "_sliderDrafts", "FieldW", "InlineLabelW", "LabelW" };
            string[] methods = { "GetField", "SyncField", "TryParse", "NumberOf", "UnitOf", "CommitText", "RefreshAfterConfigRestore", "CancelPendingInteraction", "HandleEscape", "CancelText", "RegisterSliderField", "DrawSliderField", "RowSlider", "ModernSlider", "RowDropdown", "RowInput", "QueueOutDirPick", "PickOutDirDeferred", "SetSubTab", "OnShow", "RefreshForModernWindow", "DrawPage", "IsModernSectionVisible" };
            var members = Class("Ui/OnGui.cs", "OnGui").Members.Where(m =>
                m is FieldDeclarationSyntax f && f.Declaration.Variables.Any(v => fields.Contains(v.Identifier.ValueText))
                || m is MethodDeclarationSyntax method && methods.Contains(method.Identifier.ValueText)
                || m is PropertyDeclarationSyntax p && new[] { "CurrentTab", "CurrentTabKey", "CapturingTarget", "PatchFailures", "PatchFailuresPublic" }.Contains(p.Identifier.ValueText)
                || m is FieldDeclarationSyntax pf && pf.Declaration.Variables.Any(v => v.Identifier.ValueText == "PatchFailures")
                || m is ClassDeclarationSyntax c && c.Identifier.ValueText == "SliderDraft");
            var window = Class("Ui/ModernSettingsWindow.cs", "ModernSettingsWindow");
            var escape = Method("Ui/ModernSettingsWindow.cs", "FinishEscape").Body;
            var close = window.Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "SetOpen")
                .DescendantNodes().OfType<IfStatementSyntax>().Single(s => s.Parent is ElseClauseSyntax && s.Condition.ToString() == "_open").Statement;
            var ummLauncher = Class("Ui/OnGui.cs", "OnGui").Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "OnUmmOpen");
            string pageMethods = string.Join("\n", new[] { "Pages/Pages.cs", "Pages/RecordPage.cs" }.SelectMany(p => Class(p, "Pages").Members)
                .Where(m => m is MethodDeclarationSyntax method && new[] { "CancelCaptures", "RefreshAfterConfigRestore" }.Contains(method.Identifier.ValueText)
                    || m is PropertyDeclarationSyntax prop && prop.Identifier.ValueText == "KeyRemapCapturing"));
            string code = CoreFixture.Replace("__MEMBERS__", string.Join("\n", members) + "\n" + ummLauncher, StringComparison.Ordinal)
                .Replace("__ESCAPE__", escape.ToString(), StringComparison.Ordinal)
                .Replace("__CLOSE__", close.ToString(), StringComparison.Ordinal)
                .Replace("__FINISH_CLOSE__", Method("Ui/ModernSettingsWindow.cs", "FinishClose").Body.ToString(), StringComparison.Ordinal)
                .Replace("__PAGE_METHODS__", pageMethods, StringComparison.Ordinal);
            return RunFixture(code + "\n" + Class("Ui/SettingsMenuNode.cs", "SettingsMenuNode"));
        }, new[] {
            "SU16 live补丁故障计数随Hub变化且兼容Main旧赋值，不残留旧数",
            "SU22 恢复B取代未编辑/正在编辑A草稿，关窗不写回A且取消旧捕获",
            "SU23 一级/二级切页撤热键、重映射和下拉捕获，Escape先取消再可关窗",
            "SU25 两种滑条关窗等退场收尾再解析夹取，仅提交一次、非法值不提交、Escape丢弃",
            "SU28 两种布局Dim下已展开下拉/输出目录不回调，也不排原生对话框",
            "SU30 UMM 仅点击启动一次，恢复选中页的连续重绘不能再打开设置",
            "UI-RF-DRAFT 独立窗退场中打开 UMM 不覆盖尚未落盘的输出目录",
            "UI-RF-SLIDER 点同一行滑轨时新位置优先，点原位置也清除旧草稿",
            "UI-DROPDOWN-ANCHOR 画面来源选项紧跟同宽按钮，说明换行不拉开间距，选择后收起",
            "UI-MENU-KEYS 按键音紧接去特效并位于关于上方，正文和外观分组随菜单正确切换"
        });
        Execute(() =>
        {
            var methods = new[] { "DrawSubTabs", "DrawBody" }.Select(name => Method("Ui/ModernSettingsWindow.cs", name));
            return RunFixture(LayoutFixture.Replace("__METHOD__", string.Join("\n", methods), StringComparison.Ordinal));
        }, new[] {
            "SU26 窄栏长译文导航换行且给故障提示留位，所有选项都在正文上方",
            "UI-SUBTAB-LINE 顶部二级菜单点击后仅移动下划线，选中和悬停都不铺底色",
            "UI-SUBTAB-HOVER 顶部二级菜单仅指针所在项使用强调文字，移出恢复且布局不跳动",
            "UI-DETAIL-PAINT 树形详情的标题和设置行按同一进度移动、淡入，绘制后恢复窗口状态",
            "UI-MENU-FOOTER 键盘试听仅出现在按键音页，两种布局均跟随切页"
        });
        Execute(() =>
        {
            string[] methods = { "MenuProgress", "AdvanceMenu", "AdvanceNavigation", "OnMenuAnimationActive", "AdvanceDetails", "SyncDetailRow", "ResetPage", "SelectMenuRow", "CollapseMenuBranch", "RevealSelection" };
            string[] fields = { "_expanded", "_expandProgress", "_lastSubTabs", "_followDetailRow", "_pageT", "_detailFrom", "_bodyScroll", "_navScroll", "_autoScrollSelection", "MenuDuration" };
            var motion = Class("Ui/ModernSettingsWindow.cs", "ModernSettingsWindow").Members.Where(m =>
                m is MethodDeclarationSyntax method && methods.Contains(method.Identifier.ValueText)
                || m is PropertyDeclarationSyntax property && property.Identifier.ValueText == "DetailReveal"
                || m is FieldDeclarationSyntax field && field.Declaration.Variables.Any(v => fields.Contains(v.Identifier.ValueText)));
            return RunFixture(TreeFixture.Replace("__MOTION__", string.Join("\n", motion), StringComparison.Ordinal)
                + Class("Ui/SettingsMenuNode.cs", "SettingsMenuNode"));
        }, new[] {
            "UI-TREE 四级分组能展开到指定叶子，折叠隐藏后代且不改变页面索引",
            "UI-TREE-REVERSE 展开中途反向时箭头和各行保持当前位置，再次展开沿原路径返回",
            "UI-TREE-STAGGER 长分组依次展开，收起时最后一项先退场",
            "UI-DETAIL-SYNC 恢复嵌套叶子时详情逐帧跟随；中途收起不倒放，再展开不重播",
            "UI-MENU-ELAPSED 切页在 15 和 60 FPS 按同一实际时间推进，长帧不积压动画",
            "UI-RF-SCROLL 单帧展开结束仍滚到选中项，重新展开与向上定位同样可用"
        });
        Execute(() =>
        {
            var draw = Method("Ui/ModernSettingsWindow.cs", "DrawDisclosure");
            var calls = draw.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(call => call.Expression.ToString()).ToArray();
            bool usesWindowTransform = !draw.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                .Any(member => member.ToString() == "GUI.matrix");
            return new[] { usesWindowTransform && calls.Count(call => call == "GUI.DrawTexture") == 1
                && !calls.Contains("GUIUtility.RotateAroundPivot") && !calls.Contains("DrawMenuSegment") };
        }, new[] { "UI-RF-DISCLOSURE 展开箭头整枚绘制并沿用侧栏的缩放与滚动裁剪变换" });
        Execute(() =>
        {
            string[] names = { "PrepareFirstLayout", "FloatingRect", "BlockScreen", "PrepareWindowLayout", "ResizeGrip", "DrawFloatingChrome", "BuildCaption", "FormatCaption", "HandleWindowGesture",
                "MoveWindowGesture", "EndWindowGesture", "LogWindowGestureDiagnostic", "LogWindowOpened", "LogRootPointerEvent", "OnApplicationFocus", "OnGUI", "DrawFadingWindow", "DrawWindow", "DrawWindowShadow", "WindowShadowStyle" };
            string[] fields = { "Gap", "DefaultWindowWidth", "MinimumWindowWidth", "WindowMargin", "WindowGestureDiagnosticLimit", "_windowed", "_windowShadowStyle",
                "_windowGestureControl", "_windowGestureDiagnosticCount", "_scale", "_layoutScreenWidth", "_layoutScreenHeight", "_gestureMouse", "_resizeStart", "_windowRect", "_panelRect", "_heading" };
            var members = Class("Ui/ModernSettingsWindow.cs", "ModernSettingsWindow").Members.Where(member =>
                member is MethodDeclarationSyntax method && names.Contains(method.Identifier.ValueText)
                || member is FieldDeclarationSyntax field && field.Declaration.Variables.Any(variable => fields.Contains(variable.Identifier.ValueText)));
            var radii = Class("Ui/Gui.cs", "Gui").Members.OfType<FieldDeclarationSyntax>()
                .Single(field => field.Declaration.Variables.Any(v => v.Identifier.ValueText == "PanelRadius"));
            return RunFixture(FloatingWindowFixture.Replace("__MEMBERS__", string.Join("\n", members), StringComparison.Ordinal)
                .Replace("__RADII__", radii.ToString(), StringComparison.Ordinal));
        }, new[] {
            "UI-WINDOW-BOUNDS 保存的窗口在小屏、超宽屏及非法坐标下仍留在屏幕内",
            "UI-WINDOW-GESTURE 拖动缩放即时生效，松手或失焦释放捕获且只保存一次",
            "UI-WINDOW-BLOCK 窗口模式只挡窗口范围，全屏模式覆盖整屏",
            "UI-WINDOW-POINTER 两种手势经窗口回调使用局部坐标，多种缩放倍率命中准确且排除关闭和正文",
            "UI-WINDOW-LAYOUT 切换窗口模式仍完成本次Layout，下一次Repaint有对应布局且拖动不误触正文",
            "UI-WINDOW-INPUT-CAPTURE 旧窗手势先于正文处理，拖动和缩放按下捕获鼠标、松手及失焦归还",
            "UI-WINDOW-GRIP 缩放标记完整落在右下圆角内，点击标记可以开始缩放",
            "UI-WINDOW-CLOSE 右上角关闭按钮在普通和悬停时使用居中透明文字，点击原热区可关窗",
            "UI-WINDOW-WARM 只在空闲选关布局准备一次字体，提前开窗和渲染期间不预绘控件",
            "UI-WINDOW-SKIN 字体准备异常恢复宿主皮肤，不干扰正常开窗"
        });
        Execute(() =>
        {
            string[] names = { "DrawWindowGlass", "WindowGlassUv", "ReleaseGlass" };
            string[] fields = { "_glass", "_windowGlass" };
            var members = Class("Ui/ModernSettingsWindow.cs", "ModernSettingsWindow").Members.Where(member =>
                member is MethodDeclarationSyntax method && names.Contains(method.Identifier.ValueText)
                || member is FieldDeclarationSyntax field && field.Declaration.Variables.Any(variable => fields.Contains(variable.Identifier.ValueText)));
            var results = RunFixture(GlassFixture.Replace("__MEMBERS__", string.Join("\n", members), StringComparison.Ordinal)
                + Class("Ui/LiveBackdrop.cs", "LiveBackdrop"));
            results[0] &= Method("Ui/ModernSettingsWindow.cs", "OnGUI").ToString().Contains("_glass = LiveBackdrop.Capture()");
            results[1] &= Method("Ui/ModernSettingsWindow.cs", "DrawFloatingChrome").Body.ToString().Contains("DrawWindowGlass(area)", StringComparison.Ordinal);
            var toast = Class("Ui/Toast.cs", "Toast").DescendantNodes().OfType<MethodDeclarationSyntax>();
            results[3] &= toast.Single(m => m.Identifier.ValueText == "OnGUI").ToString().Contains("LiveBackdrop.Capture()")
                && toast.Single(m => m.Identifier.ValueText == "Panel").ToString().Contains("LiveBackdrop.Crop(glass, ref _cardGlass[slot], uv)");
            return results;
        }, new[] {
            "UI-WINDOW-CAPTURE 窗口模式仍抓取合成背景并滤波，完成后恢复渲染目标",
            "UI-WINDOW-GLASS 浮窗移动时正确裁切，静止时复用纹理并更新内容",
            "UI-WINDOW-GLASS-RELEASE 缩放、关闭及捕获异常释放临时纹理，不重复归还",
            "UI-WINDOW-LIVE 设置与通知每帧共用一次采样，关窗后通知独自刷新，抓取失败下一帧可恢复"
        });
        Execute(() =>
        {
            string shadow = Method("Ui/ModernSettingsWindow.cs", "DrawWindowShadow").ToString()
                + Method("Ui/ModernSettingsWindow.cs", "WindowShadowStyle");
            string glass = Method("Ui/ModernSettingsWindow.cs", "DrawWindowGlass").ToString();
            return new[] { shadow.Contains("_windowShadowStyle.normal.background = RoundedTex.Shadow();", StringComparison.Ordinal)
                && shadow.Contains("border = new RectOffset(48, 48, 48, 48)", StringComparison.Ordinal)
                && shadow.Contains("style.Draw(new Rect(_panelRect.x - 34f, _panelRect.y - 22f", StringComparison.Ordinal)
                && glass.Contains("GUI.DrawTexture(area, _windowGlass, ScaleMode.StretchToFill, false", StringComparison.Ordinal) };
        }, new[] { "UI-WINDOW-SHADOW 浮动窗口保留旧版 9-slice 软阴影与不透明玻璃底" });
        Execute(() =>
        {
            var caption = Method("Ui/ModernSettingsWindow.cs", "BuildCaption");
            var format = Method("Ui/ModernSettingsWindow.cs", "FormatCaption");
            return RunFixture(CaptionFixture.Replace("__METHODS__", caption + "\n" + format, StringComparison.Ordinal));
        }, new[] {
            "UI-WINDOW-VERSION 标题显示程序集信息版本",
            "UI-WINDOW-VERSION-FALLBACK 版本缺失或空白时仅显示品牌名"
        });
        Execute(() =>
        {
            var gui = Class("Ui/Gui.cs", "Gui");
            var members = gui.Members.Where(member =>
                member is MethodDeclarationSyntax method && new[] { "ShadowLabel", "ShadowStyle" }.Contains(method.Identifier.ValueText)
                || member is FieldDeclarationSyntax field && field.Declaration.Variables.Any(variable => variable.Identifier.ValueText == "TextShadowStyles"));
            return RunFixture(TextShadowFixture.Replace("__MEMBERS__", string.Join("\n", members), StringComparison.Ordinal));
        }, new[] {
            "UI-TEXT-SHADOW 文字先绘制柔和偏移阴影，再绘制原位前景",
            "UI-TEXT-SHADOW-STYLE 共用文字样式变化后阴影同步字号与粗细"
        });
        Execute(() =>
        {
            var methods = Class("Ui/Toast.cs", "Toast").Members.OfType<MethodDeclarationSyntax>();
            var style = methods.Single(m => m.Identifier.ValueText == "ShadowStyle");
            var panel = methods.Single(m => m.Identifier.ValueText == "Panel");
            var bounds = panel.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(i => i.Expression.ToString() == "ShadowStyle().Draw").ArgumentList.Arguments[0].Expression;
            return RunFixture(ToastShadowFixture.Replace("__STYLE__", style.ToString()).Replace("__RECT__", bounds.ToString()));
        }, new[] { "UI-TOAST-SHADOW 单行和多行通知的上下阴影切片不重叠，两侧不出现横线" });
        Execute(() =>
        {
            string[] names = { "ModernScrollView", "ScrollArea", "ReleaseScrollSkin", "UseScrollSkin" };
            var members = Class("Ui/Gui.cs", "Gui").Members.Where(m =>
                m is MethodDeclarationSyntax method && names.Contains(method.Identifier.ValueText)
                || m is StructDeclarationSyntax scope && scope.Identifier.ValueText == "ScrollSkinScope");
            return RunFixture(ScrollFixture.Replace("__MEMBERS__", string.Join("\n", members), StringComparison.Ordinal));
        }, new[] { "UI-SCROLL-CACHE 菜单、正文和内层列表复用同一滚动皮肤，异常也不污染宿主" });
        Execute(() =>
        {
            var save = Class("State/Settings.cs", "Settings").Members.Where(m =>
                m is MethodDeclarationSyntax method && method.Identifier.ValueText == "CommitSafe"
                || m is FieldDeclarationSyntax field && field.Declaration.Variables.Any(v => v.Identifier.ValueText == "ConfigSavePending"));
            var flush = Class("Ui/OnGui.cs", "OnGui").Members.OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == "FlushConfig");
            return RunFixture(WindowFixture
                .Replace("__FADE__", Method("Ui/ModernSettingsWindow.cs", "AdvanceWindowFade").ToString(), StringComparison.Ordinal)
                .Replace("__FLUSH__", flush.ToString(), StringComparison.Ordinal)
                .Replace("__SAVE__", string.Join("\n", save), StringComparison.Ordinal));
        }, new[] {
            "UI-WINDOW-STEP 背景就绪后首个窗口帧就推进淡入，低帧率与反转进度连续",
            "UI-WINDOW-SAVE 只浏览不写盘；待办、保存失败重试、缺文件和显式保存均能落地"
        });
        Execute(() =>
        {
            var start = Method("Pages/RenderPage.cs", "StartRender").ToString()
                .Replace("ModernSettingsWindow.", "Fixture.", StringComparison.Ordinal);
            var drawGuards = Method("Ui/ModernSettingsWindow.cs", "OnGUI").Body.Statements
                .TakeWhile(statement => statement is IfStatementSyntax)
                .Select(statement => statement.ToString().Replace("return;", "return false;", StringComparison.Ordinal));
            return RunFixture(RenderCloseFixture
                .Replace("__START__", start, StringComparison.Ordinal)
                .Replace("__OPEN_FROM_HOST__", Method("Ui/ModernSettingsWindow.cs", "OpenFromHost").ToString(), StringComparison.Ordinal)
                .Replace("__CLOSE__", Method("Ui/ModernSettingsWindow.cs", "CloseForRender").ToString(), StringComparison.Ordinal)
                .Replace("__SET_OPEN__", Method("Ui/ModernSettingsWindow.cs", "SetOpen").ToString(), StringComparison.Ordinal)
                .Replace("__TOGGLE__", Method("Ui/ModernSettingsWindow.cs", "Toggle").ToString(), StringComparison.Ordinal)
                .Replace("__UPDATE__", Method("Ui/ModernSettingsWindow.cs", "Update").ToString(), StringComparison.Ordinal)
                .Replace("__FINISH__", Method("Ui/ModernSettingsWindow.cs", "FinishClose").ToString(), StringComparison.Ordinal)
                .Replace("__DRAW_GUARDS__", string.Join("\n", drawGuards), StringComparison.Ordinal));
        }, new[] {
            "UI-RF-RENDER 启动接受当帧隐藏并收窗，重试结束后恢复原生设置宿主，拒绝或异常保持设置窗",
            "UI-RF-REOPEN 整屏渲染期间热键不能重开，结束后恢复窗口入口",
            "UI-RF-TYPING 文本输入时字母键不关窗，功能键仍可关窗"
        });
        Execute(() =>
        {
            var assignments = Class("State/ConfigManager.cs", "ConfigManager").DescendantNodes()
                .OfType<AssignmentExpressionSyntax>().ToArray();
            var field = Class("State/Settings.cs", "Settings").Members.OfType<FieldDeclarationSyntax>()
                .Single(member => member.Declaration.Variables.Any(variable => variable.Identifier.ValueText == "WindowButton"));
            return RunFixture(HotkeyFixture
                .Replace("__DEFAULT__", field.ToString(), StringComparison.Ordinal)
                .Replace("__SAVE__", assignments.Single(a => a.Left.ToString() == "window_button").ToString(), StringComparison.Ordinal)
                .Replace("__LOAD__", assignments.Single(a => a.Left.ToString() == "Settings.WindowButton").ToString(), StringComparison.Ordinal));
        }, new[] { "UI-RF-HOTKEY 保存的 Insert、F8 和其他键可重载，缺键时使用 F8" });
        Execute(() =>
        {
            string update = Method("Ui/ModernSettingsWindow.cs", "Update").Body.ToString();
            string capture = Class("Ui/OnGui.cs", "OnGui").Members.OfType<MethodDeclarationSyntax>()
                .Single(method => method.Identifier.ValueText == "CaptureKey").Body.ToString();
            return new[] { update.Contains("OnGui.CapturingTarget == 0", StringComparison.Ordinal)
                && capture.Contains("k.ToString().StartsWith(\"Mouse\", StringComparison.Ordinal)", StringComparison.Ordinal) };
        }, new[] { "UI-RF-HOTKEY-CAPTURE 改键捕获优先于窗口热键，所有鼠标键都被排除" });
        Execute(() =>
        {
            string nav = Method("Ui/ModernSettingsWindow.cs", "DrawNavigation").Body.ToString();
            string rows = Method("Ui/ModernSettingsWindow.cs", "DrawMenuRows").Body.ToString();
            string sub = Method("Ui/ModernSettingsWindow.cs", "DrawSubTabs").Body.ToString();
            return new[] { nav.Contains("Gui.FillRounded(tab, HoverFill, Gui.RowRadius)", StringComparison.Ordinal)
                && nav.Contains("_navRailY = _navRailY < 0f ? activeY : Mathf.Lerp(_navRailY, activeY, k);", StringComparison.Ordinal)
                && rows.Contains("Gui.FillRounded(hit, hover, Gui.RowRadius)", StringComparison.Ordinal)
                && rows.Contains("_treeRootRailY = Mathf.Lerp(_treeRootRailY, rootTargetY, k);", StringComparison.Ordinal)
                && rows.Contains("_treeLeafRailY = Mathf.Lerp(_treeLeafRailY, leafTargetY, k);", StringComparison.Ordinal)
                && sub.Contains("_subRailX = Mathf.Lerp(_subRailX, selX, k);", StringComparison.Ordinal)
                && sub.Contains("_subRailW = Mathf.Lerp(_subRailW, selW, k);", StringComparison.Ordinal) };
        }, new[] { "UI-MENU-HOVER-ROUND 左侧平铺/树形菜单与顶部二级页签横线均平滑滑动" });
        Execute(() =>
        {
            string panel = Class("Ui/ModernSettingsWindow.cs", "ModernSettingsWindow").Members.OfType<PropertyDeclarationSyntax>()
                .Single(property => property.Identifier.ValueText == "Panel").ToString();
            string appearance = Class("Ui/Gui.cs", "Gui").Members.OfType<MethodDeclarationSyntax>()
                .Single(method => method.Identifier.ValueText == "ApplyAppearance").Body.ToString();
            string makeButton = Class("Ui/Gui.cs", "Gui").Members.OfType<MethodDeclarationSyntax>()
                .Single(method => method.Identifier.ValueText == "MakeButton").Body.ToString();
            string viewport = Class("Ui/Gui.cs", "Gui").Members.OfType<PropertyDeclarationSyntax>()
                .Single(property => property.Identifier.ValueText == "CurrentViewport").ToString();
            return new[] { panel.Contains("color.a *= 0.55f;", StringComparison.Ordinal)
                && appearance.Contains("row.a *= 0.58f;", StringComparison.Ordinal)
                && appearance.Contains("rowHover.a *= 0.68f;", StringComparison.Ordinal)
                && makeButton.Contains("fontSize = 13,", StringComparison.Ordinal)
                && makeButton.Contains("margin = new RectOffset(4, 4, 0, 0),", StringComparison.Ordinal)
                && viewport.Contains("clip.width > ViewportOverride.Value.width", StringComparison.Ordinal) };
        }, new[] { "UI-ROW-GLASS 正文容器与功能行卡片均按半透明玻璃层衰减不透明度且按钮显式固定字号" });
        Execute(() =>
        {
            string replayList = Class("Pages/Pages.cs", "Pages").Members.OfType<MethodDeclarationSyntax>()
                .Single(method => method.Identifier.ValueText == "ReplayList").Body.ToString();
            string clickable = Class("Ui/Gui.cs", "Gui").Members.OfType<MethodDeclarationSyntax>()
                .Single(method => method.Identifier.ValueText == "ClickableLabel").Body.ToString();
            string paint = Class("Ui/TextField.cs", "TextField").Members.OfType<MethodDeclarationSyntax>()
                .Single(method => method.Identifier.ValueText == "Paint").Body.ToString();
            return new[] { replayList.Contains("dirInfo.GetFiles(", StringComparison.Ordinal)
                && !replayList.Contains("File.GetLastWriteTimeUtc(", StringComparison.Ordinal)
                && clickable.Contains("GUI.Button(r, GUIContent.none, GUIStyle.none);", StringComparison.Ordinal)
                && clickable.Contains("WarmTextGlyphs(text);", StringComparison.Ordinal)
                && paint.Contains("float usableH = Mathf.Max(1f, inner.height - 3f);", StringComparison.Ordinal)
                && paint.Contains("float phY = (usableH - phLine) * 0.5f;", StringComparison.Ordinal)
                && paint.Contains("_hoverAnim = Mathf.MoveTowards(_hoverAnim", StringComparison.Ordinal)
                && paint.Contains("_focusAnim = Mathf.MoveTowards(_focusAnim", StringComparison.Ordinal)
                && paint.Contains("_placeholderAnim = Mathf.MoveTowards(_placeholderAnim", StringComparison.Ordinal)
                && paint.Contains("float phX = (1f - phEase) * 8f + hoverEase * 2f;", StringComparison.Ordinal)
                && paint.Contains("if (a != b && focusEase > 0.001f)", StringComparison.Ordinal)
                && paint.Contains("float focusW = Mathf.Max(2f, fullW * focusEase);", StringComparison.Ordinal) };
        }, new[] { "UI-REPLAY-LIST-PERF 回放文件列表复用目录元数据排序并裁剪视口外文本与预热字形" });
        Execute(() =>
        {
            string[] names = { "SingleLine", "Draw" };
            var field = Class("Ui/TextField.cs", "TextField");
            var members = field.Members.Where(member =>
                member is MethodDeclarationSyntax method && names.Contains(method.Identifier.ValueText)
                || member is FieldDeclarationSyntax declaration
                    && declaration.Declaration.Variables.Any(variable => variable.Identifier.ValueText.StartsWith("_singleLine", StringComparison.Ordinal)));
            return RunFixture(TextInputFixture.Replace("__MEMBERS__", string.Join("\n", members), StringComparison.Ordinal));
        }, new[] {
            "UI-RF-FOCUS HEX 框吃掉鼠标事件后，RGBA 草稿仍在失焦时提交一次",
            "UI-RF-INK 共用样式原地调色时，已有输入框更新字色并复用单行样式"
        });
        Execute(() =>
        {
            var project = System.Xml.Linq.XDocument.Load(Path.Combine(Driver.ProjectDir, "SpectreReplay.csproj"));
            bool embedded = project.Descendants("EmbeddedResource").Any(item => (string)item.Attribute("Include") == "Ui/MenuIcons/*.png"
                && (string)item.Attribute("LogicalName") == "SpectreReplay.MenuIcons.%(Filename)%(Extension)");
            var menu = Class("Ui/OnGui.cs", "OnGui").Members.OfType<FieldDeclarationSyntax>()
                .SelectMany(field => field.Declaration.Variables).Single(v => v.Identifier.ValueText == "Menu");
            var roots = menu.Initializer.Value.DescendantNodes().OfType<ImplicitObjectCreationExpressionSyntax>()
                .Where(node => !node.Ancestors().OfType<ImplicitObjectCreationExpressionSyntax>().Any()).ToArray();
            bool assets = roots.Length > 0 && roots.All(node =>
            {
                string key = ((LiteralExpressionSyntax)node.ArgumentList.Arguments[0].Expression).Token.ValueText;
                using var icon = new System.Drawing.Bitmap(Path.Combine(Driver.ProjectDir, "Ui", "MenuIcons", key + ".png"));
                return icon.Width == 96 && icon.Height == 96 && icon.GetPixel(0, 0).A == 0
                    && Enumerable.Range(0, icon.Width).Any(x => icon.GetPixel(x, icon.Height / 2).A > 128);
            });
            return new[] { embedded && assets };
        }, new[] { "UI-ICONS 一级分类均有有效透明图标并已登记为嵌入资源" });
        Execute(() =>
        {
            string[] methods = { "LoadReplayFile", "LoadReplayFileRoutine", "CompleteReplayFileLoad", "LoadReplayFromCloud",
                "LoadReplayCloudRoutine", "CompleteReplayCloudLoad", "NotifyReplayLoaded", "StartFileOperation",
                "RunFileOperation", "FinishFileOperation", "DownloadCloudReplay", "DownloadCloudReplayRoutine",
                "DeleteCloudReplay", "DeleteCloudReplayRoutine" };
            var members = Class("Pages/PlaybackPage.cs", "Pages").Members.Where(member =>
                member is MethodDeclarationSyntax method && methods.Contains(method.Identifier.ValueText)
                || member is FieldDeclarationSyntax field && field.Declaration.Variables.Any(v =>
                    v.Identifier.ValueText is "_activeFileOperation" or "_activeDownload"));
            return RunFixture(PlaybackFixture.Replace("__METHODS__", string.Join("\n", members), StringComparison.Ordinal));
        }, new[] {
            "SU24 本地/云端装载在总开关off时明确未启用（包括缺键音），不偷偷开启",
            "SU31 云端下载启动异常与删除协程结束都会解除操作忙碌锁"
        });
        Execute(() => RunFixture(CloudFixture.Replace("__METHOD__", Method("Pages/CloudPanel.cs", "QueueCloudAction").ToString() + "\n" + Method("Pages/CloudPanel.cs", "ReportUpload") + "\n" + Method("Pages/CloudPanel.cs", "ReportRestore"), StringComparison.Ordinal)),
            new[] { "SU29 上传/恢复部分成功同时汇报成功数、失败数、错误，采用警告级别",
                "UI-CLOUD-SYNC-END 上传与回填首拍即完成只提示一次，泵缺失仍报错" });
        Execute(() =>
        {
            var menu = Class("Ui/OnGui.cs", "OnGui").Members.OfType<FieldDeclarationSyntax>()
                .SelectMany(field => field.Declaration.Variables).Single(variable => variable.Identifier.ValueText == "Menu");
            var render = menu.Initializer.Value.DescendantNodesAndSelf()
                .OfType<ImplicitObjectCreationExpressionSyntax>()
                .Single(node => node.ArgumentList.Arguments[0].Expression.ToString() == "\"page.render\"");
            var leaves = render.ArgumentList.Arguments.Skip(1)
                .Select(argument => argument.Expression.ToString().Trim('"')).ToArray();
            var renderPage = Class("Pages/RenderPage.cs", "Pages").Members
                .OfType<MethodDeclarationSyntax>().Single(method => method.Identifier.ValueText == "DrawRenderTools")
                .DescendantNodes().OfType<ArgumentListSyntax>()
                .SelectMany(arguments => arguments.Arguments)
                .Select(argument => argument.Expression.ToString().Trim('"')).ToArray();
            return new[] { leaves.Contains("render.queue.title") && leaves.Contains("render.recovery.title")
                && renderPage.Contains("render.queue.title") && renderPage.Contains("render.recovery.title") };
        }, new[] { "UI-RENDER-SECTIONS 队列与故障恢复分组在现代渲染导航中可达，不被 section filter 隐藏" });
        Execute(() => RunFixture(RecoveryFixture.Replace("__RETRY__", Method("Pages/RenderPage.cs", "RetryRecovery").ToString(), StringComparison.Ordinal)),
            new[] { "UI-RECOVERY-PROBE 检测中与失败分别提示，只有就绪时启动恢复" });
        Execute(() => RunFixture("""
using System;
using System.Globalization;
using System.Text;
static class ProbeClock
{
    internal const long Frequency = 1000;
    internal static long Ticks = 1;
    internal static long GetTimestamp() => Ticks;
}
public static class Fixture
{
    public static bool[] Run()
    {
        UiStartupTiming.Reset();
        bool silent = UiStartupTiming.Start() == 0 && UiStartupTiming.Collect(10) == null;
        UiStartupTiming.Begin(10);
        long start = UiStartupTiming.Start();
        ProbeClock.Ticks += 7;
        UiStartupTiming.End(UiStartupTiming.Phase.FontAsset, start);
        bool deferred = UiStartupTiming.Collect(10) == null && UiStartupTiming.Collect(11) == null;
        UiStartupTiming.Painted();
        string first = UiStartupTiming.Collect(11);
        bool once = first != null && first.Contains("opening=1") && first.Contains("FontAssetMs=7.00")
            && UiStartupTiming.Collect(12) == null && UiStartupTiming.Start() == 0;
        UiStartupTiming.Begin(20);
        ProbeClock.Ticks += 5;
        UiStartupTiming.Painted();
        string second = UiStartupTiming.Collect(21);
        bool reset = second != null && second.Contains("opening=2") && second.Contains("FontAssetMs=0.00");
        UiStartupTiming.Begin(30);
        bool limited = UiStartupTiming.Start() == 0 && UiStartupTiming.Collect(31) == null;
        UiStartupTiming.Reset();
        UiStartupTiming.Begin(40);
        bool timeout = UiStartupTiming.Collect(69) == null && UiStartupTiming.Collect(70) != null;
        UiStartupTiming.Reset();
        return new[] { silent && deferred && once && reset && limited && timeout };
    }
}
""" + Class("Ui/UiStartupTiming.cs", "UiStartupTiming").ToString()
            .Replace("System.Diagnostics.Stopwatch", "ProbeClock", StringComparison.Ordinal)),
            new[] { "UI-STARTUP-TIMING 前两次开窗分段计时只报告一次，后续静默且卸载重置" });
        return failed;
    }

    private const string RecoveryFixture = """
public class Fixture
{
    static class VideoEncoder
    {
        public enum ProbeState { Pending, Ready, Failed }
        public static ProbeState State;
        public static (ProbeState State, string Path) ReadProbeSnapshot() => (State, "encoder");
    }
    static class RenderRecovery
    {
        public static string Started;
        public static void Start(string marker, string path) => Started = marker + path;
    }
    static class Status
    {
        public static string Warning;
        public static void Warn(string key) => Warning = key;
    }
    __RETRY__
    public static bool[] Run()
    {
        RetryRecovery("job");
        bool pending = Status.Warning == "render.ffmpeg.probing" && RenderRecovery.Started == null;
        VideoEncoder.State = VideoEncoder.ProbeState.Failed;
        RetryRecovery("job");
        bool failed = Status.Warning == "render.ffmpeg.missing" && RenderRecovery.Started == null;
        VideoEncoder.State = VideoEncoder.ProbeState.Ready;
        Status.Warning = null;
        RetryRecovery("job");
        return new[] { pending && failed && Status.Warning == null && RenderRecovery.Started == "jobencoder" };
    }
}
""";

    private static ClassDeclarationSyntax Class(string path, string name)
        // SrcUtil 的 Pages/Pages.cs 是整组 partial 聚合选择器；这里需要指定文件的真类体。
        => CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(Driver.ProjectDir, path))).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>().Single(c => c.Identifier.ValueText == name);
    private static MethodDeclarationSyntax Method(string path, string name)
        => Class(path, path.StartsWith("Pages/", StringComparison.Ordinal) ? "Pages" : "ModernSettingsWindow")
            .Members.OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == name);
    private static bool[] RunFixture(string code)
    {
        if (code.Contains("UiStartupTiming", StringComparison.Ordinal) && !code.Contains("class UiStartupTiming", StringComparison.Ordinal))
            code += Class("Ui/UiStartupTiming.cs", "UiStartupTiming").ToString()
                .Replace("new StringBuilder", "new System.Text.StringBuilder", StringComparison.Ordinal)
                .Replace("CultureInfo.InvariantCulture", "System.Globalization.CultureInfo.InvariantCulture", StringComparison.Ordinal);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
            .Where(p => !string.Equals(p, typeof(Driver).Assembly.Location, StringComparison.OrdinalIgnoreCase))
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("ShippingUi_" + Guid.NewGuid().ToString("N"), new[] { CSharpSyntaxTree.ParseText(code) },
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        if (!result.Success) throw new InvalidOperationException(string.Join("; ", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(8)));
        return (bool[])Assembly.Load(image.ToArray()).GetType("Fixture").GetMethod("Run").Invoke(null, null);
    }

    private const string FolderFixture = """
using System;
using System.IO;
using UnityFileDialog;
using static Settings;
public static class Fixture
{
    static bool _pickSaveDirPending, is_recording;
    static int _saveDirPickVersion, _outDirPickVersion, _replayCacheTick;
    static object _replayCache = new();
    static string _outDirBaseline = "";
    static Field _outDir = new();
    static string SaveDirText() => SavePath;
    static void SaveNow() => Settings.CommitSafe();
    __SAVE_QUEUE__
    __SAVE_PICK__
    __OUTPUT__
    static void QueueSave()
    {
        _pickSaveDirPending = true;
        DrawPickSaveDirDeferred();
    }
    public static bool[] Run()
    {
        string file = typeof(object).Assembly.Location;
        string folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        SavePath = file;
        FolderPicker.Result = folder;
        QueueSave();
        bool save = MainThread.Pending != null && FolderPicker.Calls == 0;
        MainThread.Run();
        save &= FolderPicker.Calls == 1 && FolderPicker.Start == Path.GetDirectoryName(file) && FolderPicker.Title == "record.savedir.pick"
            && SavePath == folder && Commits == 1 && _replayCache == null && _replayCacheTick == int.MinValue;

        SavePath = Path.Combine(folder, Guid.NewGuid().ToString("N"), "replays");
        FolderPicker.Calls = Commits = 0;
        QueueOutDirPick();
        bool output = MainThread.Pending != null && FolderPicker.Calls == 0;
        MainThread.Run();
        output &= FolderPicker.Calls == 1 && FolderPicker.Start == folder && FolderPicker.Title == "render.outdir.pick"
            && RenderOutputDir == folder && Commits == 1 && _outDir.Text == folder && _outDirBaseline == folder && !_outDir.Editing;

        object cache = new();
        void ResetState()
        {
            FolderPicker.Calls = Debug.Warnings = Commits = 0;
            SavePath = RenderOutputDir = Path.GetDirectoryName(file);
            _replayCache = cache;
            _replayCacheTick = 5;
            _outDir.Text = "draft";
            _outDir.Editing = true;
            _outDirBaseline = "baseline";
        }
        bool Unchanged() => Commits == 0 && SavePath == Path.GetDirectoryName(file) && RenderOutputDir == SavePath
            && _replayCache == cache && _replayCacheTick == 5 && _outDir.Text == "draft" && _outDir.Editing && _outDirBaseline == "baseline";
        ResetState();
        FolderPicker.DuringPick = () => _outDirPickVersion++;
        QueueOutDirPick();
        MainThread.Run();
        FolderPicker.DuringPick = () => RenderOn = false;
        QueueOutDirPick();
        MainThread.Run();
        RenderOn = true;
        FolderPicker.DuringPick = () => _saveDirPickVersion++;
        QueueSave();
        MainThread.Run();
        FolderPicker.DuringPick = () => is_recording = true;
        QueueSave();
        MainThread.Run();
        QueueSave();
        MainThread.Run();
        bool stale = is_recording && FolderPicker.Calls == 4 && Unchanged();
        is_recording = false;
        FolderPicker.DuringPick = null;
        bool TryBoth(string result, int warnings)
        {
            ResetState();
            FolderPicker.Result = result;
            QueueSave();
            MainThread.Run();
            QueueOutDirPick();
            MainThread.Run();
            return FolderPicker.Calls == 2 && Debug.Warnings == warnings && Unchanged();
        }
        bool cancel = TryBoth(null, 0) && TryBoth("", 0) && TryBoth("  ", 0);
        bool invalid = TryBoth(file, 2) && TryBoth(Path.Combine(folder, Guid.NewGuid().ToString("N")), 2);
        const uint required = 0x1000 | 0x20 | 0x40 | 0x8 | 0x800;
        bool mode = (FolderPicker.Options & required) == required;
        ResetState();
        Environment.OSVersion = new(PlatformID.Unix, new Version(1, 0));
        FileBrowser.Result = folder;
        QueueSave();
        MainThread.Run();
        bool other = FolderPicker.Calls == 0 && SavePath == folder && Commits == 1;
        return new[] { save, output, stale, cancel, invalid, mode, other };
    }
}
class Field { public string Text; public bool Editing = true; }
static class Settings
{
    public static bool RenderOn = true;
    public static string SavePath, RenderOutputDir = "";
    public static int Commits;
    public static void CommitSafe() => Commits++;
}
static class FolderPicker
{
    public static int Calls;
    public static uint Options;
    public static string Start, Title, Result;
    public static Action DuringPick;
    __PICKER__
    static class WindowsDialog
    {
        __FLAGS__
        public static string Pick(string start, string title)
        {
            uint options = 0x1000;
            Options = __OPTIONS__;
            Calls++;
            Start = start;
            Title = title;
            DuringPick?.Invoke();
            return Result;
        }
    }
}
static class Environment { public static OperatingSystem OSVersion = new(PlatformID.Win32NT, new Version(10, 0)); }
namespace UnityFileDialog
{
    static class FileBrowser
    {
        public static string Result = typeof(object).Assembly.Location;
        public static string PickFolder(string start, string filter, string[] extensions, string title) => Result;
    }
}
static class Gui { public static bool IsDim; public static void ShadowLabel(object rect,string text,object style) { } public static void ShadowLayoutLabel(string text,object style,params object[] options) { } }
static class Debug { public static int Warnings; public static void LogWarning(string message) => Warnings++; }
static class Loc { public static string T(string key) => key; }
static class MainThread
{
    public static Action Pending;
    public static void Defer(Action action) => Pending = action;
    public static void Run() { var task = Pending; Pending = null; task?.Invoke(); }
}
""";

    private const string FloatingWindowFixture = """
using System;
using System.Collections.Generic;
using System.Reflection;
[assembly: System.Reflection.AssemblyInformationalVersion("0.3.14")]
public class Fixture
{
    __MEMBERS__
    bool _open=true, _closing, _closeForRender, _presented, _warmGlyphs, _prepared;
    object _textLanguage;
    int warmed;
    bool failWarm;
    static HashSet<uint> InitialGlyphs() => new() { 0x4e2d };
    float _show=1;
    int Layouts, Repaints, BodyMouseEvents;
    object _glass, _textFont;
    static readonly Color Scrim=new(), Ink=new(), Quiet=new();
    static class LiveBackdrop { public static object Capture() => null; }
    void FinishEscape(bool consumed) { }
    GUISkin WindowSkin(GUISkin skin)
    {
        _textLanguage = "zh";
        return _textFont == null ? skin : new GUISkin { font = _textFont };
    }
    void WarmVisibleGlyphs(HashSet<uint> glyphs)
    {
        if (failWarm) throw new InvalidOperationException("font unavailable");
        if (GUI.skin.font == _textFont && glyphs.Contains(0x4e2d)) warmed++;
    }
    static GUIStyle TextStyle(int size,object color,FontStyle weight=FontStyle.Normal) => new();
    static void SetSubTabTextColor(GUIStyle style,object color) { }
    void DrawWindowGlass(Rect area) { }
    bool closed;
    void Close() => closed=true;
    void DrawNavigation(Rect area) { }
    void DrawBody(Rect area)
    {
        var e=Event.current;
        if(e.type==EventType.Layout) Layouts++;
        if(e.type==EventType.Repaint) Repaints++;
        if(e.type is EventType.MouseDown or EventType.MouseUp or EventType.MouseDrag)
        {
            BodyMouseEvents++;
            e.Use();
        }
    }
    static bool Near(float a,float b)=>Math.Abs(a-b)<0.02f;
    static Fixture Create(int width,int height)
    {
        Screen.width=width; Screen.height=height;
        Settings.WindowX=100; Settings.WindowY=100; Settings.WindowWOverride=780; Settings.WindowHOverride=500;
        Settings.Saves=0; Settings.ConfigSavePending=false; GUIUtility.hotControl=0;
        var f=new Fixture {_windowed=true}; f.PrepareWindowLayout(); return f;
    }
    static void Pointer(Fixture f,EventType type,float x,float y)
    {
        Event.current=new Event {type=type,mousePosition=new Vector2(x*f._scale,y*f._scale)};
        f.OnGUI();
    }
    static bool PointerGestures()
    {
        bool ok=true;
        foreach(var pixels in new[] {new Vector2(1280,720),new Vector2(1920,1080),new Vector2(3440,1440)})
        {
            var f=Create((int)pixels.x,(int)pixels.y);
            Pointer(f,EventType.MouseDown,180,120);
            ok &= f._windowGestureControl!=0 && !f._resizeWindow;
            Pointer(f,EventType.MouseDrag,260,170);
            ok &= Near(Settings.WindowX,180) && Near(Settings.WindowY,150) && Settings.Saves==0;
            Pointer(f,EventType.MouseDrag,265,180);
            ok &= Near(Settings.WindowX,185) && Near(Settings.WindowY,160);
            Pointer(f,EventType.MouseDrag,-100,-100);
            ok &= Settings.WindowX==WindowMargin && Settings.WindowY==WindowMargin;
            Pointer(f,EventType.MouseUp,-100,-100);
            ok &= f._windowGestureControl==0 && Settings.Saves==1;
            f=Create((int)pixels.x,(int)pixels.y);
            Pointer(f,EventType.MouseDown,878,598);
            ok &= f._windowGestureControl!=0 && f._resizeWindow;
            Pointer(f,EventType.MouseDrag,948,648);
            ok &= Near(Settings.WindowWOverride,850) && Near(Settings.WindowHOverride,550)
                && Settings.WindowX==100 && Settings.WindowY==100;
            Pointer(f,EventType.MouseDrag,898,608);
            ok &= Near(Settings.WindowWOverride,800) && Near(Settings.WindowHOverride,510);
            Pointer(f,EventType.MouseUp,898,608);
            ok &= f._windowGestureControl==0 && Settings.Saves==1;
            foreach(var p in new[] {new Vector2(850,120),new Vector2(400,300)})
            {
                f=Create((int)pixels.x,(int)pixels.y);
                Pointer(f,EventType.MouseDown,p.x,p.y);
                ok &= f._windowGestureControl==0 && f.BodyMouseEvents==1;
            }
            f=Create((int)pixels.x,(int)pixels.y); f._open=false; f._closing=true;
            Pointer(f,EventType.MouseDown,180,120); ok &= f._windowGestureControl==0;
        }
        return ok;
    }
    static bool Warmup(bool fail)
    {
        var host=GUI.skin;
        var f=Create(1920,1080);
        f._open=false;
        f._textFont=new object();
        f.failWarm=fail;
        RDString.initialized=false;
        Pointer(f,EventType.Layout,0,0);
        RDString.initialized=true;
        Pointer(f,EventType.Layout,0,0);
        scnLevelSelect.instance=new object();
        Pointer(f,EventType.Repaint,0,0);
        SpectreState.is_recording=true;
        Pointer(f,EventType.Layout,0,0);
        SpectreState.is_recording=false;
        SpectreState.is_playing=true;
        Pointer(f,EventType.Layout,0,0);
        SpectreState.is_playing=false;
        VideoRender.Active=true;
        Pointer(f,EventType.Layout,0,0);
        VideoRender.Active=false;
        bool idle=!f._prepared && f.warmed==0;
        Pointer(f,EventType.Layout,0,0);
        Pointer(f,EventType.Layout,0,0);
        bool prepared=f._prepared && f.warmed==(fail ? 0 : 1) && GUI.skin==host
            && (!fail || f._textLanguage==null) && f.Layouts==0 && f.Repaints==0;
        f.failWarm=false;
        f._open=true;
        Pointer(f,EventType.Layout,0,0);
        Pointer(f,EventType.Repaint,0,0);
        var early=Create(1920,1080);
        early._textFont=new object();
        Pointer(early,EventType.Layout,0,0);
        early._open=false;
        Pointer(early,EventType.Layout,0,0);
        scnLevelSelect.instance=null;
        return idle && prepared && f.Layouts==1 && f.Repaints==1 && GUI.skin==host && early.warmed==0;
    }
    static bool LayoutPasses()
    {
        var f=Create(1920,1080); f._windowed=false; AppearanceSettings.Windowed=true;
        Pointer(f,EventType.Layout,0,0);
        Pointer(f,EventType.Repaint,0,0);
        Pointer(f,EventType.MouseDown,180,120);
        Pointer(f,EventType.MouseDrag,230,150);
        return f.Layouts==1 && f.Repaints==1 && f._windowed && f.BodyMouseEvents==0
            && Near(Settings.WindowX,150) && Near(Settings.WindowY,130);
    }
    static bool TransparentClose()
    {
        var f = Create(1920,1080);
        Pointer(f, EventType.Repaint, 400, 300);
        var area = GUI.CloseArea;
        if (area != new Rect(f._panelRect.width - TitleHeight - Gap, Gap, TitleHeight, TitleHeight)
            || GUI.CloseStyle != f._subtab || GUI.CloseStyle.alignment != TextAnchor.MiddleCenter) return false;
        float x = f._panelRect.x + area.x + 2, y = f._panelRect.y + area.y + 2;
        Pointer(f, EventType.Repaint, x, y);
        if (GUI.CloseStyle != f._subtabHover || GUI.CloseStyle.alignment != TextAnchor.MiddleCenter) return false;
        Pointer(f, EventType.MouseDown, x, y);
        if (f.closed || f._windowGestureControl != 0) return false;
        Pointer(f, EventType.MouseUp, x, y);
        return f.closed;
    }
    static bool GripInsideWindow()
    {
        var f = Create(1920, 1080);
        var area = new Rect(0, 0, f._panelRect.width, f._panelRect.height);
        Event.current = new Event { type = EventType.Repaint };
        Gui.Marks.Clear();
        f.DrawFloatingChrome(area);
        if (Gui.Marks.Count == 0) return false;
        foreach (var mark in Gui.Marks)
        {
            // 右下角矩形最靠外的一点也必须留在圆弧内。
            float dx = Math.Max(0, mark.xMax - (area.xMax - Gui.PanelRadius));
            float dy = Math.Max(0, mark.yMax - (area.yMax - Gui.PanelRadius));
            if (dx * dx + dy * dy > Gui.PanelRadius * Gui.PanelRadius
                || mark.width <= 0 || mark.height <= 0 || !ResizeGrip(area).Contains(new Vector2(mark.x, mark.y))) return false;
            Pointer(f, EventType.MouseDown, f._panelRect.x + mark.x + mark.width / 2,
                f._panelRect.y + mark.y + mark.height / 2);
            if (!f._resizeWindow || f._windowGestureControl == 0) return false;
            f.OnApplicationFocus(false);
        }
        return true;
    }
    static bool EventCapture()
    {
        bool ok=true;
        foreach(bool resize in new[] {false,true})
        {
            var f=Create(1920,1080);
            Pointer(f,EventType.MouseDown,resize?878:180,resize?598:120);
            ok &= f._windowGestureControl==37 && f._resizeWindow==resize && GUIUtility.hotControl==37 && Event.current.type==EventType.Used;
            f._windowRect = new Rect(f._windowRect.x,f._windowRect.y,f._windowRect.width+0.0001f,f._windowRect.height);
            Pointer(f,EventType.Layout,0,0);
            ok &= f._windowGestureControl==37 && GUIUtility.hotControl==37;
            Pointer(f,EventType.MouseDrag,resize?928:230,resize?628:150);
            ok &= resize ? Near(Settings.WindowWOverride,830) && Near(Settings.WindowHOverride,530)
                : Near(Settings.WindowX,150) && Near(Settings.WindowY,130);
            Event.NextRawType=EventType.MouseUp;
            Pointer(f,EventType.Ignore,resize?936:238,resize?636:158);
            ok &= resize ? Near(Settings.WindowWOverride,838) && Near(Settings.WindowHOverride,538)
                : Near(Settings.WindowX,158) && Near(Settings.WindowY,138);
            ok &= f._windowGestureControl==0 && GUIUtility.hotControl==0 && Settings.Saves==1 && f.BodyMouseEvents==0;
            Pointer(f,EventType.MouseDown,Settings.WindowX+80,Settings.WindowY+20);
            ok &= GUIUtility.hotControl==37;
            f.OnApplicationFocus(false);
            ok &= f._windowGestureControl==0 && GUIUtility.hotControl==0 && Settings.Saves==1;
        }
        var changedResolution=Create(1920,1080);
        Pointer(changedResolution,EventType.MouseDown,180,120);
        Screen.width=1280;
        Pointer(changedResolution,EventType.Layout,0,0);
        ok &= changedResolution._windowGestureControl==0 && GUIUtility.hotControl==0
            && changedResolution._windowRect.width==Screen.width/changedResolution._scale;
        return ok;
    }
    static bool Inside(Rect viewport, Rect rect) => float.IsFinite(rect.x) && float.IsFinite(rect.y)
        && rect.width >= MinimumWindowWidth - 0.01f && rect.height >= MinimumWindowHeight - 0.01f
        && rect.x >= WindowMargin && rect.y >= WindowMargin
        && rect.xMax <= viewport.width - WindowMargin + 0.01f && rect.yMax <= viewport.height - WindowMargin + 0.01f;
    public static bool[] Run()
    {
        bool bounds = true;
        foreach (var pixels in new[] {new Vector2(800,600), new Vector2(1280,720), new Vector2(1920,1080), new Vector2(3440,1440), new Vector2(390,844)})
        {
            float scale = Math.Min(Math.Min(Math.Clamp(pixels.y/900f,0.75f,1.8f),pixels.x/(MinimumWindowWidth+16f)),pixels.y/(MinimumWindowHeight+16f));
            var viewport = new Rect(0,0,pixels.x/scale,pixels.y/scale);
            foreach(float value in new[] {-1f,0f,99999f,float.NaN,float.PositiveInfinity})
                bounds &= Inside(viewport,FloatingRect(viewport,value,value,value,value));
            var initial = FloatingRect(viewport,-1,-1,0,0);
            bounds &= Math.Abs(initial.x - (viewport.width-initial.width)/2f) < 0.01f
                && Math.Abs(initial.y - (viewport.height-initial.height)/2f) < 0.01f;
        }
        var f=Create(1280,720);
        Pointer(f,EventType.MouseDown,180,120);
        Pointer(f,EventType.MouseDrag,260,170);
        bool gestures = Near(Settings.WindowX,180) && Near(Settings.WindowY,150) && Settings.ConfigSavePending && Settings.Saves==0;
        Pointer(f,EventType.MouseUp,260,170);
        Pointer(f,EventType.MouseUp,260,170);
        gestures &= f._windowGestureControl==0 && Settings.Saves==1;
        f=Create(1280,720);
        Settings.WindowX=Settings.WindowY=-1;
        f.PrepareWindowLayout();
        var original=f._panelRect;
        Pointer(f,EventType.MouseDown,original.xMax-10,original.yMax-10);
        Pointer(f,EventType.MouseDrag,99999,99999);
        var resized = FloatingRect(f._windowRect,Settings.WindowX,Settings.WindowY,Settings.WindowWOverride,Settings.WindowHOverride);
        gestures &= Inside(f._windowRect,resized) && resized.x==original.x && resized.y==original.y
            && Near(resized.xMax,f._windowRect.width-WindowMargin) && Near(resized.yMax,f._windowRect.height-WindowMargin);
        f.OnApplicationFocus(false); f.OnApplicationFocus(false);
        gestures &= f._windowGestureControl==0 && GUIUtility.hotControl==0 && Settings.Saves==1;
        f=Create(1280,720);
        f._windowed = true; f.BlockScreen();
        bool blocker = UiInputBlock.Last == new Rect(80,80,624,400);
        f._windowed = false; f.BlockScreen();
        blocker &= UiInputBlock.Last == new Rect(0,0,Screen.width,Screen.height);
        return new[] {bounds,gestures,blocker,PointerGestures(),LayoutPasses(),EventCapture(),GripInsideWindow(),
            TransparentClose(),Warmup(false),Warmup(true)};
    }
}
record struct Rect(float x,float y,float width,float height) {
    public float xMax => x+width; public float yMax => y+height;
    public Vector2 size => new(width,height);
    public bool Contains(Vector2 p) => p.x>=x && p.y>=y && p.x<xMax && p.y<yMax;
}
record struct Vector2(float x,float y) {
    public static Vector2 operator -(Vector2 a,Vector2 b) => new(a.x-b.x,a.y-b.y);
    public static Vector2 operator /(Vector2 a,float b) => new(a.x/b,a.y/b);
}
record struct Vector3(float x,float y,float z);
record struct Matrix4x4(float Factor) {
    public static Matrix4x4 Scale(Vector3 v)=>new(v.x);
    public static Matrix4x4 Translate(Vector3 v)=>new(1);
    public static Matrix4x4 operator *(Matrix4x4 a,Matrix4x4 b)=>new(a.Factor*b.Factor);
}
static class Mathf {
    public static float Clamp(float v,float a,float b) => Math.Max(a,Math.Min(b,v));
    public static float Max(float a,float b) => Math.Max(a,b);
    public static float Min(params float[] v)=>System.Linq.Enumerable.Min(v);
    public static float SmoothStep(float a,float b,float v)=>v;
}
static class Screen { public static int width=1280,height=720; }
enum EventType { MouseDown, MouseUp, MouseDrag, Repaint,Layout,Used,KeyDown,Ignore }
enum KeyCode { Escape }
class Event { public static Event current; public static EventType? NextRawType; private readonly EventType? originalType=NextRawType; public Event() { NextRawType=null; } public EventType type; public EventType rawType=>originalType??type; public int button; public KeyCode keyCode; public Vector2 mousePosition; public void Use()=>type=EventType.Used; }
static class Debug { public static void Log(string text) { } public static void LogWarning(string text) { } }
enum FocusType {Passive}
static class GUIUtility {public static int hotControl; public static int GetControlID(FocusType type)=>GUI.InWindow?37:73;}
class GUISkin {public object font;}
enum FontStyle {Normal,Bold}
enum TextAnchor {MiddleCenter}
enum ScaleMode {StretchToFill}
struct Color {public static Color white; public Color(float r,float g,float b,float a) { }}
class RectOffset { public RectOffset(int l,int r,int t,int b) { } }
class GUIStyle {
    public static GUIStyle none=new();
    public class State {public object textColor, background;}
    public State normal=new(), hover=new(), focused=new();
    public RectOffset border, margin;
    public TextAnchor alignment;
    public void Draw(Rect rect,bool hover,bool active,bool on,bool focus) { }
    public void CalcSize(GUIContent content) { }
}
class GUIContent { public static object none; public GUIContent(string text) { } }
static class RDString { public static bool initialized; }
static class scnLevelSelect { public static object instance; }
static class SpectreState { public static bool is_recording, is_playing; }
static class Loc {
    public static HashSet<uint> LayoutGlyphs;
    public const string Brand="Spectre Replay";
    public static void RefreshLanguage() { }
    public static string T(string key) => key;
}
static class GUI {
    public static bool enabled=true, InWindow;
    public static GUISkin skin=new();
    public static Color color;
    public static Matrix4x4 matrix=new(1);
    public static void Label(Rect area,string text,GUIStyle style) { }
    public static Rect CloseArea;
    public static GUIStyle CloseStyle;
    public static bool Button(Rect area,string text,GUIStyle style)
    {
        if (text != "×") return false;
        CloseArea = area;
        CloseStyle = style;
        return Event.current.type == EventType.MouseUp && Gui.Hover(area);
    }
    public static void DrawTexture(Rect area,object texture,ScaleMode mode,bool alpha) { }
    public static void Window(int id,Rect area,Action<int> draw,object label,GUIStyle style)
    {
        var e=Event.current;
        var screen=e.mousePosition;
        e.mousePosition=screen/matrix.Factor-new Vector2(area.x,area.y);
        InWindow=true;
        try { draw(id); }
        finally { InWindow=false; e.mousePosition=screen; }
    }
}
static class Gui {
    __RADII__
    public static GUIStyle ModernTitleStyle=new();
    public static void ShadowLabel(Rect rect,string text,GUIStyle style) => GUI.Label(rect,text,style);
    public static void ShadowLayoutLabel(string text,object style,params object[] options) { }
    public static GUIStyle QuietButtonStyle = new();
    public static bool Hover(Rect area) => area.Contains(Event.current.mousePosition);
    public static readonly List<Rect> Marks = new();
    public static Rect? ViewportOverride;
    public static float WindowOpacity;
    public static Color Tint;
    public static void Fill(Rect area,object color)
    {
        if (Event.current.type == EventType.Repaint) Marks.Add(area);
    }
    public static void FillRounded(Rect area,object color,float radius)
    {
        if (radius != PanelRadius) Fill(area, color);
    }
}
static class RoundedTex { public static object Shadow() => new(); }
static class VideoRender {public static bool CapturesWholeScreen,Active;}
static class AppearanceSettings {public static bool Windowed=true; public static float WidthPercent=100,HeightPercent=100;}
static class OnGui { public static void CommitText() { } public static void CancelPendingInteraction(bool keepRecording = false) { } }
static class Settings {
    public static float WindowX,WindowY,WindowWOverride,WindowHOverride;
    public static bool ConfigSavePending;
    public static int Saves;
    public static void CommitSafe() { Saves++; ConfigSavePending=false; }
}
static class UiInputBlock { public static Rect Last; public static void Place(Rect rect) => Last=rect; }
""";

    private const string CaptionFixture = """
using System;
using System.Reflection;
[assembly: AssemblyInformationalVersion("0.3.14")]
static class Loc { public const string Brand = "Spectre Replay"; }
public class Fixture
{
    __METHODS__
    public static bool[] Run() => new[]
    {
        BuildCaption() == "Spectre Replay v0.3.14",
        FormatCaption(null) == "Spectre Replay" && FormatCaption("  ") == "Spectre Replay"
    };
}
""";

    private const string TextShadowFixture = """
using System.Collections.Generic;
public class Fixture
{
    __MEMBERS__
    public static bool[] Run()
    {
        var style = new GUIStyle();
        var rect = new Rect(10f, 20f, 100f, 30f);
        ShadowLabel(rect, "title", style);
        bool first = GUI.Calls.Count == 2
            && GUI.Calls[0].Rect.x == 11f && GUI.Calls[0].Rect.y == 21f
            && GUI.Calls[0].Style.normal.textColor.a == 0.48f
            && GUI.Calls[1].Rect.x == 10f && GUI.Calls[1].Rect.y == 20f
            && object.ReferenceEquals(GUI.Calls[1].Style, style);
        style.fontSize = 24;
        style.fontStyle = 1;
        ShadowLabel(rect, "title", style);
        return new[] { first, GUI.Calls.Count == 4 && GUI.Calls[2].Style.fontSize == 24
            && GUI.Calls[2].Style.fontStyle == 1 && object.ReferenceEquals(GUI.Calls[3].Style, style) };
    }
}
class GUIStyleState { public Color textColor; }
class GUIStyle
{
    public object font, alignment, contentOffset;
    public int fontSize, fontStyle, clipping;
    public bool wordWrap, richText;
    public GUIStyleState normal = new(), hover = new(), active = new(), focused = new();
    public GUIStyleState onNormal = new(), onHover = new(), onActive = new(), onFocused = new();
    public GUIStyleState disabled = new(), onDisabled = new();
    public GUIStyle() { }
    public GUIStyle(GUIStyle source) { }
}
record struct Rect(float x, float y, float width, float height);
record struct Color(float r, float g, float b, float a);
static class GUI
{
    public static List<(Rect Rect, GUIStyle Style)> Calls = new();
    public static void Label(Rect rect, string text, GUIStyle style) => Calls.Add((rect, style));
}
""";

    private const string ToastShadowFixture = """
public class Fixture
{
    static GUIStyle _shadowStyle;
    __STYLE__
    public static bool[] Run()
    {
        var style = ShadowStyle();
        var border = style.border;
        bool valid = style.normal.background != null && border.left >= 42 && border.top >= 42
            && border.left == border.right && border.top == border.bottom;
        foreach (float height in new[] { 40f, 46f, 62f, 104f })
        {
            var snapped = new Rect(20, 18, 272, height);
            var bounds = __RECT__;
            valid &= bounds.height > border.top + border.bottom && bounds.width > border.left + border.right;
        }
        return new[] {valid};
    }
}
record struct Rect(float x, float y, float width, float height);
record struct RectOffset(int left, int right, int top, int bottom);
class GUIStyle {
    public RectOffset border, margin;
    public class State { public object background; }
    public State normal = new();
}
static class RoundedTex { public static object Shadow() => new(); }
""";

    private const string GlassFixture = """
using System;
using System.Collections;
using System.Collections.Generic;
public class Fixture
{
    __MEMBERS__
    Rect _panelRect=new(100,150,800,500), _windowRect=new(0,0,1600,900);
    public static bool[] Run()
    {
        var f = new Fixture();
        var target = RenderTexture.active = new RenderTexture(16,16);
        f._glass=LiveBackdrop.Capture();
        bool captured = f._glass!=null && ScreenCapture.Captures==1 && Graphics.Blits==9 && RenderTexture.active==target;
        if (f._glass==null) return new[] {false,false,RenderTexture.Live.Count==0,false};
        var area=new Rect(0,0,800,500);
        f.DrawWindowGlass(area);
        var first=f._windowGlass;
        bool glass = GUI.Draws==1 && GUI.Texture==first && GUI.Area==area && GUI.Radius==Gui.PanelRadius
            && Graphics.Scale==new Vector2(0.5f,500f/900f) && Graphics.Offset==new Vector2(100f/1600f,1f-650f/900f)
            && RenderTexture.active==target;
        var shared=LiveBackdrop.Capture();
        bool live=shared==f._glass && ScreenCapture.Captures==1 && first.Frame==1;
        Time.frameCount++;
        f._glass=LiveBackdrop.Capture();
        f.DrawWindowGlass(area);
        glass &= first.Frame==2 && f._windowGlass==first;
        live &= first.Frame==2 && shared==f._glass && ScreenCapture.Captures==2;
        int blits=Graphics.Blits;
        f._panelRect=new Rect(300,250,800,500);
        f.DrawWindowGlass(area);
        glass &= Graphics.Blits==blits+1 && f._windowGlass==first
            && Graphics.Offset==new Vector2(300f/1600f,1f-750f/900f);
        f._panelRect=new Rect(300,250,900,550);
        f.DrawWindowGlass(new Rect(0,0,900,550));
        bool released=first.Released && f._windowGlass!=first;
        ModernSettingsWindow.IsOpen=false;
        f.ReleaseGlass(); f.ReleaseGlass();
        live &= !shared.Released;
        Time.frameCount++;
        Screen.width=1280;
        var toast=LiveBackdrop.Capture();
        live &= toast.Frame==3 && shared.Released && toast.width!=shared.width;
        Toast.HasCards=false;
        LiveBackdrop.ReleaseIfIdle();
        released &= f._glass==null && f._windowGlass==null && RenderTexture.Live.Count==0;
        ScreenCapture.Throw=true;
        released &= LiveBackdrop.Capture()==null && RenderTexture.Live.Count==0 && RenderTexture.active==target && Debug.Warnings==1;
        ScreenCapture.Throw=false;
        Time.frameCount++;
        live &= LiveBackdrop.Capture()?.Frame==4;
        LiveBackdrop.ReleaseIfIdle();
        return new[] {captured,glass,released,live};
    }
}
record struct Vector2(float x,float y) {
    public static Vector2 one=>new(1,1);
    public static Vector2 operator -(Vector2 v)=>new(-v.x,-v.y);
}
record struct Rect(float x,float y,float width,float height) {
    public float yMax=>y+height;
    public Vector2 size=>new(width,height);
    public Vector2 position=>new(x,y);
}
enum EventType { Repaint }
class Event { public static Event current=new(); public EventType type; }
enum RenderTextureFormat { ARGB32, RGB111110Float }
enum FilterMode { Bilinear }
enum TextureWrapMode { Clamp }
enum ScaleMode { StretchToFill }
class RenderTexture {
    public static RenderTexture active;
    public static HashSet<RenderTexture> Live=new();
    public int width,height,Frame;
    public bool Released;
    public RenderTextureFormat format;
    public FilterMode filterMode;
    public TextureWrapMode wrapMode;
    public RenderTexture(int w,int h) {width=w;height=h;}
    public static RenderTexture GetTemporary(int w,int h,int depth,RenderTextureFormat format) {
        var result=new RenderTexture(w,h) {format=format}; Live.Add(result); return result;
    }
    public static void ReleaseTemporary(RenderTexture texture) {
        if(!Live.Remove(texture)) throw new Exception("texture released twice"); texture.Released=true;
    }
}
static class Graphics {
    public static int Blits;
    public static Vector2 Scale,Offset;
    public static void Blit(RenderTexture src,RenderTexture dst,Vector2 scale,Vector2 offset) {
        if(src.Released || dst.Released) throw new Exception("released texture used");
        Blits++; Scale=scale; Offset=offset; RenderTexture.active=dst; dst.Frame=src.Frame;
    }
}
static class ScreenCapture {
    public static int Captures;
    public static bool Throw;
    public static void CaptureScreenshotIntoRenderTexture(RenderTexture target) {
        if(Throw) throw new Exception("capture failure"); Captures++; target.Frame=Time.frameCount;
    }
}
static class GUI {
    public static int Draws;
    public static RenderTexture Texture;
    public static Rect Area;
    public static float Radius;
    public static void DrawTexture(Rect area,RenderTexture texture,ScaleMode mode,bool alpha,float aspect,object tint,float border,float radius) {
        Draws++;Texture=texture;Area=area;Radius=radius;
    }
}
static class Gui {public static object Tint=new(); public const float PanelRadius=12; public static void ShadowLabel(object rect,string text,object style) { } public static void ShadowLayoutLabel(string text,object style,params object[] options) { }}
static class Screen {public static int width=1600,height=900;}
static class SystemInfo {public static bool graphicsUVStartsAtTop=true; public static bool SupportsRenderTextureFormat(RenderTextureFormat f)=>true;}
static class Time {public static int frameCount=1;}
static class Toast {public static bool HasCards=true;}
static class ModernSettingsWindow {public static bool IsOpen=true,IsClosing;}
static class Debug {public static int Warnings; public static void LogWarning(string message)=>Warnings++;}
static class Mathf {
    public static float Min(params float[] v)=>System.Linq.Enumerable.Min(v);
    public static int Max(int a,int b)=>Math.Max(a,b);
    public static int RoundToInt(float v)=>(int)Math.Round(v);
    public static int CeilToInt(float v)=>(int)Math.Ceiling(v);
}
""";

    private const string RenderCloseFixture = """
using System;
using Features.VideoRender;
using SpectreReplay.Loader;
public class Fixture
{
    static Fixture _instance = new();
    static bool _open, _closing;
    bool _closeForRender, _returnToHost, _escapeHeld, _presented, _followDetailRow, _prepared;
    void PrepareFirstLayout() { _prepared=true; }
    float _show = 1f, _pageT;
    double _lastFadeTime;
    float _scale;
    object _panelRect;
    int _windowGestureControl, _windowGestureDiagnosticCount;
    object _glass = new();
    void BlockScreen() { }
    bool _windowed, _movingWindow;
    void EndWindowGesture() => _movingWindow = false;
    void LogPhysicalPointerOnUpdate() { }
    void LogRootPointerEvent() { }
    void LogWindowGestureDiagnostic(string detail) { }
    void LogWindowOpened() { }
    void PrepareWindowLayout() { }
    void AdvanceWindowFade(double now) { }
    void AdvanceNavigation() { }
    void ReleaseGlass() { }
    bool DrawsWindow() { __DRAW_GUARDS__ return true; }
    __OPEN_FROM_HOST__
    __SET_OPEN__
    __TOGGLE__
    __CLOSE__
    __UPDATE__
    __FINISH__
    __START__

    public static bool[] Run()
    {
        OpenFromHost();
        bool handedOff = _open && !Main.Loader.NativeSettingsWindowOpen;
        StartRender();
        bool rejected = _instance.DrawsWindow() && _open;
        Features.VideoRender.VideoRender.Throw = true;
        StartRender();
        bool failed = _instance.DrawsWindow() && _open && Debug.Errors == 1;
        Features.VideoRender.VideoRender.Throw = false;
        Features.VideoRender.VideoRender.Accept = true;
        StartRender();
        bool hidden = !_instance.DrawsWindow() && _open;
        _instance.Update();
        _instance.Update();
        bool closed = !_instance.DrawsWindow() && !_open && !_closing && OnGui.Saves == 1 && !Main.Loader.NativeSettingsWindowOpen;
        Features.VideoRender.VideoRender.CapturesWholeScreen = true;
        Input.PressWindowKey = true;
        _instance.Update();
        bool blocked = !_open && !_instance.DrawsWindow();
        Input.PressWindowKey = false;
        Features.VideoRender.VideoRender.CapturesWholeScreen = false;
        Features.VideoRender.VideoRender.Active = false;
        Features.VideoRender.VideoRender.CpuRetryPending = true;
        _instance.Update();
        bool waiting = !Main.Loader.NativeSettingsWindowOpen;
        Features.VideoRender.VideoRender.CpuRetryPending = false;
        _instance.Update();
        bool restored = Main.Loader.NativeSettingsWindowOpen;
        Input.PressWindowKey = true;
        _instance.Update();
        bool reopened = blocked && _open;
        TextField.IsEditing = true;
        Settings.WindowButton = (int)KeyCode.A;
        _instance.Update();
        bool typing = _open;
        Settings.WindowButton = (int)KeyCode.F8;
        _instance.Update();
        return new[] { handedOff && rejected && failed && hidden && closed && waiting && restored, reopened, typing && !_open };
    }
}
namespace Features.VideoRender
{
    internal static class VideoRender
    {
        internal static bool Active, CpuRetryPending, CapturesWholeScreen, Accept, Throw;
        internal struct RenderRange { internal static RenderRange FromTimeline() => new(); }
        internal static void StartRender() => TryStartRender(RenderRange.FromTimeline());
        internal static bool TryStartRender(RenderRange range)
        {
            if (Throw) throw new InvalidOperationException();
            return Active = Accept;
        }
    }
}
namespace SpectreReplay.Loader
{
    public interface IModLoaderHost
    {
        bool HasNativeSettingsWindow { get; }
        bool NativeSettingsWindowOpen { get; }
        void SetNativeSettingsWindowOpen(bool open);
    }
}
sealed class LoaderStub : IModLoaderHost
{
    public bool Opened = true;
    public bool HasNativeSettingsWindow => true;
    public bool NativeSettingsWindowOpen => Opened;
    public void SetNativeSettingsWindowOpen(bool open) { Opened = open; }
}
static class Main { public static LoaderStub Loader = new(); }
enum KeyCode { Escape, Window, A = 97, Insert = 277, F1 = 282, F8 = 289, F15 = 296 }
static class TextField { public static bool IsEditing; }
enum EventType { Layout, Repaint, MouseDown, MouseDrag, MouseUp }
static class Event { public static CurrentEvent current = new(); public class CurrentEvent { public EventType type = EventType.Repaint; public EventType rawType=>type; public object mousePosition; } }
static class GUI { public static bool enabled=true; }
static class GUIUtility { public static int hotControl; }
static class Settings { public static int WindowButton; }
static class Input
{
    public static bool PressWindowKey;
    public static object mousePosition;
    public static bool GetKeyDown(KeyCode key) => PressWindowKey;
    public static bool GetMouseButtonDown(int button) => false;
    public static bool GetKeyUp(KeyCode key) => false;
    public static bool GetKey(KeyCode key) => false;
}
static class Screen { public static int width=1280,height=720; }
static class Application { public static bool isFocused = true; }
static class AppearanceSettings { public static bool Windowed; }
static class Debug { public static int Errors; public static void LogError(string message) => Errors++; public static void Log(string message) { } }
static class Time { public static int frameCount; public static double realtimeSinceStartupAsDouble; }
static class UiInputBlock { public static void Clear() { } }
static class OnGui
{
    public static int Saves;
    public static int CapturingTarget;
    public static void FlushConfig(bool onlyPending) => Saves++;
    public static void CommitText() { }
    public static void RefreshForModernWindow() { }
    public static void CancelPendingInteraction() { }
}
""";

    private const string HotkeyFixture = """
using System;
public class Fixture
{
    public static bool[] Run()
    {
        int initial = Settings.WindowButton;
        foreach (int key in new[] { 277, 289, 290 })
        {
            Settings.WindowButton = key;
            var ints = new Ints { __SAVE__ };
            Settings.WindowButton = initial;
            __LOAD__;
            if (Settings.WindowButton != key) return new[] { false };
        }
        Settings.WindowButton = initial;
        {
            var ints = new Ints();
            __LOAD__;
        }
        return new[] { initial == 289 && Settings.WindowButton == initial };
    }
}
static class Settings { __DEFAULT__ }
class Ints
{
    public int? window_button;
    public T Value<T>(string name) => name == "window_button" ? (T)(object)window_button : default;
}
""";

    private const string TextInputFixture = """
using System;
public class Fixture
{
    bool Editing, _dragging;
    string Text;
    int _caret, _anchor;
    const int PadX = 1;
    void SelectAll() { }
    void Touch() { }
    void EnsureBounds(GUIStyle style) { }
    void EnsureCaretVisible(float width) { }
    static int IndexAt(float x) => 0;
    static bool HandleKey(Event e) => false;
    static void Paint(Rect box, Rect inner, GUIStyle style, string placeholder) { }
    __MEMBERS__
    public static bool[] Run()
    {
        var rgb = new Fixture { Editing = true, Text = "17" };
        var hex = new Fixture();
        var style = new GUIStyle();
        var hexBox = new Rect(0, 0, 10, 4);
        var rgbBox = new Rect(0, 5, 10, 4);
        Event.current = new Event { type = EventType.MouseDown, rawType = EventType.MouseDown, mousePosition = new Vector2(1, 1) };
        hex.Draw(hexBox, style, "", out _);
        bool committed = rgb.Draw(rgbBox, style, "", out _);
        bool blur = hex.Editing && Event.current.type == EventType.Used && committed && !rgb.Editing
            && !rgb.Draw(rgbBox, style, "", out _);
        var line = SingleLine(style);
        style.normal.textColor = 7;
        AppearanceSettings.Revision++;
        var updated = SingleLine(style);
        return new[] { blur, ReferenceEquals(line, updated) && updated.normal.textColor == 7 };
    }
}
static class AppearanceSettings { public static int Revision; }
enum EventType { MouseDown, MouseUp, MouseDrag, KeyDown, Used }
enum KeyCode { Return, KeypadEnter, Escape }
enum TextAnchor { MiddleLeft }
enum TextClipping { Clip }
record struct Vector2(float x, float y);
record struct Rect(float x, float y, float width, float height)
{
    public bool Contains(Vector2 v) => v.x >= x && v.x < x + width && v.y >= y && v.y < y + height;
}
class Event
{
    public static Event current;
    public EventType type, rawType;
    public int button, clickCount;
    public Vector2 mousePosition;
    public bool shift;
    public KeyCode keyCode;
    public void Use() => type = EventType.Used;
}
static class GUI { public static (GUIStyle label, int unused) skin; }
static class Gui { public static bool IsDim; public static void ShadowLabel(object rect,string text,object style) { } public static void ShadowLayoutLabel(string text,object style,params object[] options) { } }
static class Mathf { public static float Max(float a, float b) => Math.Max(a, b); }
class GUIStyle
{
    public class Style { public int textColor; }
    public Style normal = new();
    public bool wordWrap, richText, stretchHeight;
    public TextAnchor alignment;
    public TextClipping clipping;
    public float fixedHeight;
    public GUIStyle() { }
    public GUIStyle(GUIStyle basis) => normal.textColor = basis.normal.textColor;
}
""";

    private const string WindowFixture = """
using System;
using System.IO;
using UnityEngine;
public class Fixture
{
    bool _open = true, _closing, _presented;
    float _show;
    double _lastFadeTime;
    __FADE__
    static int commits;
    static void CommitText() { commits++; }
    __FLUSH__

    static bool WindowClock()
    {
        var f = new Fixture();
        f._lastFadeTime = 1.0;
        f.AdvanceWindowFade(1.0 + 1.0/15);
        float slowFrame = f._show;
        f._show = 0f;
        f._lastFadeTime = 1.0;
        for (int i=1; i<=4; i++) f.AdvanceWindowFade(1.0 + i/60.0);
        if (slowFrame <= 0f || slowFrame >= 1f || Math.Abs(slowFrame-f._show)>0.0001f) return false;
        f._open = false; f._closing = true;
        f.AdvanceWindowFade(f._lastFadeTime + 0.02);
        if (f._show <= 0f || f._show >= slowFrame) return false;
        f._open = true; f._closing = false;
        f.AdvanceWindowFade(f._lastFadeTime + 1.0);
        if (f._show != 1f) return false;
        f._open = false; f._closing = true;
        f.AdvanceWindowFade(f._lastFadeTime + 1.0);
        return f._show == 0f;
    }

    static bool CloseWrites()
    {
        string dir=Directory.CreateTempSubdirectory("window-save-").FullName;
        try
        {
            Main.Loader.Path = dir;
            string path=Path.Combine(dir,"Configs.json");
            FlushConfig(onlyPending: true);
            if (!File.Exists(path) || ConfigManager.Attempts != 1) return false;
            FlushConfig(onlyPending: true);
            if (ConfigManager.Attempts != 1) return false;
            Pages.Pages.Pending = true;
            FlushConfig(onlyPending: true);
            if (ConfigManager.Attempts != 2 || Pages.Pages.Pending) return false;
            ConfigManager.Fail = true;
            Settings.CommitSafe();
            if (!Settings.ConfigSavePending) return false;
            ConfigManager.Fail = false;
            FlushConfig(onlyPending: true);
            if (ConfigManager.Attempts != 4 || Settings.ConfigSavePending) return false;
            FlushConfig();
            return ConfigManager.Attempts == 5 && commits == 5;
        }
        finally { Directory.Delete(dir,true); }
    }
    public static bool[] Run() => new[] {WindowClock(), CloseWrites()};
}
namespace UnityEngine
{
    static class Debug { public static void LogWarning(string message) {} }
    static class Mathf
    {
        public static float MoveTowards(float current,float target,float step)
            => Math.Abs(target-current)<=step ? target : current+Math.Sign(target-current)*step;
    }
}
class LoaderStub { public string Path; }
static class Main { public static LoaderStub Loader = new(); }
static class ConfigManager
{
    public static bool Fail;
    public static int Attempts;
    public static bool SaveConfigs(string path)
    {
        Attempts++;
        if (Fail) return false;
        File.WriteAllText(path, "{}");
        return true;
    }
}
static class Settings { __SAVE__ }
namespace Pages
{
    static class Pages
    {
        public static bool Pending;
        public static bool FlushPending(bool force)
        {
            if (!Pending || !force) return false;
            Pending = false;
            Settings.CommitSafe();
            return true;
        }
    }
}
""";

    private const string CoreFixture = """
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.IO;
using OnGui = Fixture;
public static class Fixture
{
    __MEMBERS__
    static void DrawModernTextStack(string key) => GUILayout.AddHeight(GUILayout.DescriptionHeight);
    static void RowGap() { }
    static object _unused;
    static void InvokeOptional(string method) => typeof(Fixture).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)?.Invoke(null, null);
    static bool _escapeHeld;
    static void FinishEscape(bool consumed) { __ESCAPE__ }
    static void Escape() { _escapeHeld = false; FinishEscape(false); }
    static bool closed, _open, _closing, _visible, _presented, _movingWindow;
    static void EndWindowGesture() => _movingWindow = false;
    static void SetOpen(bool value) { closed = !value; if (!value) __CLOSE__ }
    static void FinishClose() __FINISH_CLOSE__
    static void ReleaseGlass() { }
    static void FlushConfig(bool onlyPending) => CommitText();
    static TextField Field(string key) => GetField(key);
    static string Fmt(float value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    static bool MenuPages()
    {
        string[] expected = { "page.record", "page.playback", "page.render", "page.effects", "page.keysound", "page.about", "page.appearance" };
        if (!TabKeys.SequenceEqual(expected)) return false;
        for (int i = 0; i < expected.Length; i++)
        {
            CurrentTab = i;
            Pages.Pages.Drawn = null;
            DrawPage();
            if (Pages.Pages.Drawn != expected[i]) return false;
            if (i >= 4 && !IsModernSectionVisible(i == 6 ? "appearance.layout" : expected[i])) return false;
        }
        SetSubTab(1);
        return IsModernSectionVisible("appearance.palette") && !IsModernSectionVisible("appearance.layout")
            && !IsModernSectionVisible("appearance.language");
    }
    static bool DropdownAnchor()
    {
        Gui.ModernMode = true;
        Gui.IsDim = false;
        Gui.ModernDropdownListW = 220;
        string[] options = { "纯净相机（不含界面）", "游戏画面（含界面）" };
        foreach (float height in new[] { 24f, 81f, 135f })
        {
            int selected = 1, changes = 0;
            void Draw(params bool[] clicks)
            {
                _openSeq = 0;
                GUILayout.DescriptionHeight = height;
                GUILayout.Hits = new Queue<bool>(clicks);
                RowDropdown("render.surface", options, selected, i => { selected = i; changes++; });
            }
            _openRow = -1;
            Draw(true);
            if (_openRow != 0 || changes != 0) return false;
            Draw(false, true, false);
            float gap = Gui.MenuTop - Gui.ButtonBottom;
            if (gap < 0 || gap > 6 || Gui.MenuWidth != Gui.ButtonWidth || Gui.MenuWidth <= 0
                || GUILayout.RowHeight < Math.Max(height, Gui.MenuTop + 2 * 28)
                || selected != 0 || changes != 1 || _openRow != -1) return false;
        }
        return true;
    }
    public static bool[] Run()
    {
        PatchShared.SpectrePatchHub.ApplyFailureCount = 1; PatchFailures = 1;
        PatchShared.SpectrePatchHub.ApplyFailureCount = 4;
        bool live = PatchFailuresPublic == 4;
        PatchShared.SpectrePatchHub.ApplyFailureCount = 0; PatchFailures = 99; live &= PatchFailuresPublic == 0;
        bool restore = true;
        foreach (bool editing in new[] { false, true })
        {
            _outDir.Text = editing ? "A-edited" : "A"; _outDir.Editing = editing; _outDirLoaded = true;
            typeof(Fixture).GetField("_outDirBaseline", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, "A");
            float restoredNumber = 10; RowSlider("restore-number", restoredNumber, 1, 100, Fmt, v => restoredNumber = v);
            Field("restore-number").Text = "99"; Field("restore-number").Editing = true;
            restoredNumber = 20;
            _capturing = 7; _openRow = 2; Pages.Pages._remapRow = 1; _pickOutDirPending = true;
            Settings.RenderOutputDir = "B";
            InvokeOptional("RefreshAfterConfigRestore"); CommitText();
            restore &= restoredNumber == 20 && _outDir.Text == "B" && Settings.RenderOutputDir == "B" && !_outDir.Editing && _capturing == 0 && _openRow == -1 && Pages.Pages._remapRow == -1 && !_pickOutDirPending;
        }
        bool navigation = true;
        _capturing = 7; _openRow = 2; Pages.Pages._remapRow = 1; CurrentTab = 1;
        navigation &= _capturing == 0 && _openRow == -1 && Pages.Pages._remapRow == -1;
        _capturing = 8; _openRow = 3; Pages.Pages._remapRow = 2; SetSubTab(1);
        navigation &= _capturing == 0 && _openRow == -1 && Pages.Pages._remapRow == -1;
        closed = false; _open = true; _capturing = 9; Escape(); navigation &= _capturing == 0 && !closed;
        Escape(); navigation &= closed;
        _open = true; closed = false; _escapeHeld = false;
        FinishEscape(true); FinishEscape(false); navigation &= !closed;
        Escape(); navigation &= closed;
        bool sliders = true, trackWins = true;
        foreach (bool modern in new[] { false, true })
        {
            Gui.ModernMode = modern; Gui.IsDim = false; TextField.Commit = false;
            float setting = 10; int calls = 0; string key = modern ? "modern" : "classic";
            Action<float> change = v => { setting = v; calls++; };
            RowSlider(key, setting, 1, 100, Fmt, change); Field(key).Text = "999"; Field(key).Editing = true;
            SetOpen(false); sliders &= setting == 10 && calls == 0;
            FinishClose(); sliders &= setting == 100 && calls == 1;
            _open = true; _closing = false;
            RowSlider(key, setting, 1, 100, Fmt, change); Field(key).Text = "NaN"; Field(key).Editing = true;
            CommitText(); sliders &= setting == 100 && calls == 1;
            Field(key).Text = "1"; Field(key).Editing = true; closed = false; Escape(); CommitText();
            sliders &= setting == 100 && calls == 1 && !Field(key).Editing;
            // Draw提交后不能在关窗时再调一次旧回调；拖动后旧value也不能被当作真值。
            TextField.Commit = true; Field(key).Text = "50"; Field(key).Editing = true;
            RowSlider(key, setting, 1, 100, Fmt, change); CommitText();
            sliders &= setting == 50 && calls == 2;
            TextField.Commit = false;
            RowSlider(key, setting, 1, 100, Fmt, change); Field(key).Text = "－5"; Field(key).Editing = true;
            SetOpen(false); FinishClose(); sliders &= setting == 1 && calls == 3;
            int oldCalls = calls;
            Gui.NextSlider = 20; RowSlider(key, setting, 1, 100, Fmt, change);
            Field(key).Text = "20"; Field(key).Editing = true; CommitText();
            sliders &= setting == 20 && calls == oldCalls + 1;
            Field(key).Text = "40"; Field(key).Editing = true; TextField.Commit = true;
            Gui.NextSlider = 80; RowSlider(key, setting, 1, 100, Fmt, change);
            trackWins &= setting == 80 && calls == oldCalls + 2 && !Field(key).Editing;
            Field(key).Text = "40"; Field(key).Editing = true;
            Gui.NextSlider = 80; RowSlider(key, setting, 1, 100, Fmt, change);
            trackWins &= setting == 80 && calls == oldCalls + 2 && Field(key).Text == "80" && !Field(key).Editing;
        }
        bool dim = true;
        foreach (bool modern in new[] { false, true })
        {
            Gui.ModernMode = modern; Gui.IsDim = true; GUILayout.Click = true; TextField.Commit = true;
            _openSeq = 0; _openRow = 0; int calls = 0;
            GUILayout.Hits = new Queue<bool>(new[] { false, true, true });
            RowDropdown("dd", new[] { "A", "B" }, 0, _ => calls++);
            GUILayout.Hits.Clear();
            int queued = MainThread.Queued; Settings.RenderOutputDir = "B"; _outDir.Text = "A"; _outDir.Editing = true;
            RowInput("out"); CommitText();
            dim &= calls == 0 && _openRow == -1 && MainThread.Queued == queued && Settings.RenderOutputDir == "B";
        }
        Gui.ModernMode = true; Gui.IsDim = false; TextField.Commit = false; GUILayout.Click = true;
        Settings.RenderOn = true; RowInput("out");
        Settings.RenderOutputDir = "B"; InvokeOptional("RefreshAfterConfigRestore");
        int picks = FolderPicker.Calls; MainThread.RunPending();
        restore &= FolderPicker.Calls == picks && Settings.RenderOutputDir == "B";
        Settings.RenderOn = true; RowInput("out"); Settings.RenderOn = false;
        MainThread.RunPending(); dim &= FolderPicker.Calls == picks;
        _visible = true; GUILayout.Click = false;
        OnUmmOpen(); MainThread.RunPending();
        bool launcher = ModernSettingsWindow.Opens == 0;
        GUILayout.Click = true; OnUmmOpen(); GUILayout.Click = false;
        MainThread.RunPending(); launcher &= ModernSettingsWindow.Opens == 1;
        OnUmmOpen(); OnUmmOpen(); MainThread.RunPending();
        Settings.RenderOutputDir = "saved";
        OnShow();
        _outDir.Text = "draft"; _outDir.Editing = true;
        ModernSettingsWindow.IsClosing = true;
        OnShow();
        FinishClose();
        bool preservesDraft = Settings.RenderOutputDir == "draft";
        return new[] { live, restore, navigation, sliders, dim, launcher && ModernSettingsWindow.Opens == 1, preservesDraft, trackWins, DropdownAnchor(), MenuPages() };
    }
}
static class Settings { public static string RenderOutputDir = "", SavePath = ""; public static bool RenderOn = true; public static void CommitSafe() { } }
static class Loc { public static string T(string key) => key; public static void RefreshLanguage() { } }
static class MainThread { public static int Queued; static List<Action> Pending = new(); public static void Defer(Action action) { Queued++; Pending.Add(action); } public static void RunPending() { var actions=Pending.ToArray(); Pending.Clear(); foreach(var action in actions) action(); } }
static class FolderPicker { public static int Calls; public static string PickFolder(string start, string title) { Calls++; return "A-choice"; } }
static class Debug { public static void LogWarning(string text) { } }
static class Input { public static bool GetKeyDown(KeyCode code) => true; }
static class UiInputBlock { public static void Clear() { } }
static class ModernSettingsWindow { public static int Opens; public static bool IsOpen, IsClosing; public static void OpenFromHost() => Opens++; }
enum KeyCode { Escape }
static class Mathf { public static bool Approximately(float a, float b) => Math.Abs(a-b) < 0.00001; public static float Clamp(float v, float a, float b) => Math.Clamp(v,a,b); public static int Clamp(int v, int a, int b) => Math.Clamp(v,a,b); public static float Round(float v) => (float)Math.Round(v); }
class GUIStyle { }
struct Rect { public float x,y,width,height; public float xMax => x+width; public Rect(float x,float y,float w,float h) { this.x=x;this.y=y;width=w;height=h; } }
static class Gui
{
    public static bool ModernMode, IsDim;
    public static void ShadowLabel(object rect,string text,object style) { }
    public static void ShadowLayoutLabel(string text,object style,params object[] options) { }
    public static GUIStyle LabelStyle = new(), ButtonStyle = new(), ModernDescStyle = new(), AccentButtonStyle = new();
    public const float LabelW=200; public static float ModernLabelW, ModernValueW, ModernDropdownW, ModernDropdownListW, CtrlW, SliderUnitW;
    public static void Dim(bool dim, Action draw) { bool old=IsDim; IsDim |= dim; try { draw(); } finally { IsDim=old; } }
    public static float? NextSlider;
    public static float Slider(Rect r,float value,float min,float max,out bool sliderInput) { sliderInput = NextSlider.HasValue; float result = NextSlider ?? value; NextSlider = null; return result; }
    public static void Text(Rect r,string s,object color,object style) { }
    public static object DimCol, SmallStyle;
    public static void Tip(Rect r,string s) { }
    public static void BeginModernRow() => GUILayout.BeginRow();
    public static bool FitsInlineOptions(string[] options) => false;
    public static float StepDropdownAnim(string key, bool open) => open ? 1f : 0f;
    public static float DropdownWidth(string[] options) => ModernDropdownListW;
    public static float ButtonWidth, ButtonBottom, MenuWidth, MenuTop;
    public static bool DropdownTrigger(string text, float width, float anim)
    {
        ButtonWidth = width;
        ButtonBottom = GUILayout.Top + 32;
        GUILayout.AddHeight(32);
        return GUILayout.NextHit();
    }
    public static void BeginDropdownMenu(float width, float anim)
    {
        MenuWidth = width;
        MenuTop = GUILayout.Top;
    }
    public static bool DropdownOption(string text, bool selected, float anim)
    {
        GUILayout.AddHeight(28);
        return GUILayout.NextHit();
    }
    public static void EndDropdownMenu() { }
    public static void EndModernRow() => GUILayout.EndRow();
    public static float ButtonW(string text,GUIStyle style,float w) => w;
}
static class GUILayout
{
    public static bool Click;
    public static Queue<bool> Hits = new(); public static bool NextHit() => Hits.Count > 0 ? Hits.Dequeue() : Click;
    public static object Width(float f)=>null; public static object Height(float f)=>null; public static object ExpandWidth(bool b)=>null;
    // IMGUI 同行取最高子列，纵向按内容累加。只在测量下拉行时收集布局。
    static readonly Stack<(bool Horizontal, float Start, float Height)> Groups = new();
    public static float DescriptionHeight, RowHeight;
    public static float Top => Groups.Count == 0 ? 0 : Groups.Peek().Start + (Groups.Peek().Horizontal ? 0 : Groups.Peek().Height);
    public static void BeginRow()
    {
        if (DescriptionHeight > 0) BeginVertical();
    }
    public static void EndRow()
    {
        if (Groups.Count == 0) return;
        RowHeight = Groups.Pop().Height;
        if (Groups.Count != 0) throw new InvalidOperationException("Unbalanced dropdown layout");
    }
    public static void AddHeight(float h)
    {
        if (Groups.Count == 0) return;
        var group = Groups.Pop();
        group.Height = group.Horizontal ? Math.Max(group.Height, h) : group.Height + h;
        Groups.Push(group);
    }
    public static void BeginHorizontal() => Groups.Push((true, Top, 0));
    public static void BeginVertical(params object[] args) => Groups.Push((false, Top, 0));
    public static void EndHorizontal() => AddHeight(Groups.Pop().Height);
    public static void EndVertical() => AddHeight(Groups.Pop().Height);
    public static void Label(string s,GUIStyle style,params object[] args) { }
    public static bool Button(string s,GUIStyle style,params object[] args) => NextHit();
    public static void Space(float f) { if (Groups.Count > 0 && !Groups.Peek().Horizontal) AddHeight(f); }
    public static void FlexibleSpace() { }
}
static class GUILayoutUtility { public static Rect GetRect(float a,float b,params object[] args) => new(0,0,a,b); }
static class GUI { public static bool Button(Rect r,string s,GUIStyle style) => GUILayout.NextHit(); }
class TextField
{
    public string Text=""; public bool Editing; public static bool Commit;
    public bool Draw(Rect r,GUIStyle style,string placeholder,out bool canceled) { canceled=false; if (Gui.IsDim) { Editing=false; return false; } if (Commit) Editing=false; return Commit; }
}
namespace PatchShared { static class SpectrePatchHub { public static int ApplyFailureCount; } }
namespace SpectreReplay.PatchShared { static class SpectrePatchHub { public static int ApplyFailureCount { get => global::PatchShared.SpectrePatchHub.ApplyFailureCount; set => global::PatchShared.SpectrePatchHub.ApplyFailureCount=value; } } }
namespace Pages
{
    static class Pages
    {
        public static string Drawn;
        public static void DrawRecord() => Drawn = "page.record";
        public static void DrawPlayback() => Drawn = "page.playback";
        public static void DrawRender() => Drawn = "page.render";
        public static void DrawEffects() => Drawn = "page.effects";
        public static void DrawKeySounds() => Drawn = "page.keysound";
        public static void DrawAbout() => Drawn = "page.about";
        public static void DrawAppearance() => Drawn = "page.appearance";
        static void CancelKeySoundActions() { }
        static void SaveSoundChanges(bool restored) { }
        internal static int _remapRow = -1;
        static bool _remapFrom, _pickSaveDirPending, _pendingCommit; static int _saveDirPickVersion;
        static TextField _presetName = new();
        __PAGE_METHODS__
    }
}
""";

    private const string LayoutFixture = """
using System;
public class Fixture
{
    const float Gap=8, SubRow=40, MenuSlide=8;
    object Accent, Panel; Style _subtab = new(), _selected = new(), _caption = new();
    Style _subtabHover = new() { Bold = true };
    float _pageT=1f, DetailReveal, rowsOffset, rowsOpacity, rowsGuiAlpha;
    float _subRailX=-1f, _subRailW=-1f, _subRailY=-1f;
    int _subRailTab=-1;
    bool throwInPage;
    void ResetPage() { }
    void DrawPageContents(Rect body, float offset)
    {
        rowsOffset = offset;
        rowsOpacity = Gui.WindowOpacity;
        rowsGuiAlpha = GUI.color.a;
        if (throwInPage) throw new InvalidOperationException();
    }
    bool KeySoundFooter()
    {
        foreach (bool grouped in new[] { false, true })
        {
            AppearanceSettings.SidebarGroups = grouped;
            foreach (string key in new[] { "page.keysound", "page.about", "page.appearance", "page.render" })
            {
                OnGui.CurrentTabKey = key;
                Pages.Pages.Footer = null;
                DrawBody(new Rect(80,60,210,400));
                string expected = key is "page.keysound" or "page.render" ? key : null;
                if (Pages.Pages.Footer != expected) return false;
            }
        }
        return true;
    }
    bool DetailsPaintTogether()
    {
        var area = new Rect(80,60,210,400);
        AppearanceSettings.SidebarGroups = true;
        Gui.WindowOpacity = 0.75f;
        GUI.color = Gui.Tint;
        foreach (float phase in new[] {0f,0.25f,0.75f,1f})
        {
            DetailReveal = phase;
            DrawBody(area);
            float alpha = 0.75f * phase;
            if (GUI.TitleAlpha != alpha || rowsGuiAlpha != alpha || rowsOpacity != alpha
                || rowsOffset != (1f-phase)*MenuSlide || GUI.TitleY != area.y+rowsOffset
                || Gui.WindowOpacity != 0.75f || GUI.color.a != 0.75f || !GUI.enabled) return false;
        }
        throwInPage = true;
        DetailReveal = 0f;
        try { DrawBody(area); }
        catch (InvalidOperationException) { return GUI.enabled && GUI.color.a == 0.75f && Gui.WindowOpacity == 0.75f; }
        return false;
    }
    __METHOD__
    public static bool[] Run()
    {
        bool ok=true; var f=new Fixture();
        foreach(int failures in new[] {0,3})
        {
            OnGui.PatchFailuresPublic=failures; GUI.Buttons.Clear();
            float top=f.DrawSubTabs(new Rect(80,60,210,400));
            float y=60+(failures>0?32:0);
            ok &= GUI.Buttons.Count==3 && GUI.Buttons[0].y==y && GUI.Buttons[1].y==y && GUI.Buttons[2].y==y+40
                && GUI.Buttons[2].x==80 && GUI.Buttons[2].xMax<=290 && top==y+88;
        }
        OnGui.PatchFailuresPublic = 0;
        var area = new Rect(80, 60, 210, 400);
        bool underlineOnly = true;
        bool textHover = true;
        var labels = OnGui.SubTabLabelsFor(0);
        foreach (int index in new[] {0, 1, 2, 0})
        {
            GUI.Buttons.Clear();
            GUI.ClickIndex = index;
            f.DrawSubTabs(area);
            underlineOnly &= OnGui.CurrentSubTab == index;
            var layout = GUI.Buttons.ToArray();
            var tab = GUI.Buttons[index];
            var other = GUI.Buttons[(index + 1) % GUI.Buttons.Count];
            foreach (var pointer in new[] {(0f, 0f), (tab.x + 1f, tab.y + 1f), (other.x + 1f, other.y + 1f), (0f, 0f)})
            {
                Event.current.mousePosition = pointer;
                Gui.Fills.Clear();
                GUI.Buttons.Clear();
                f.DrawSubTabs(area);
                underlineOnly &= Gui.Fills.Count == 1 && Gui.Fills[0].height == 2f
                    && Gui.Fills[0].x >= tab.x && Gui.Fills[0].xMax <= tab.xMax
                    && Gui.Fills[0].yMax <= tab.yMax && Gui.Fills[0].y >= tab.yMax - 3f;
                textHover &= OnGui.CurrentSubTab == index;
                for (int i = 0; i < labels.Length; i++)
                {
                    textHover &= layout[i].Equals(GUI.Buttons[i])
                        && GUI.TextStyles[labels[i]].Bold == layout[i].Contains(pointer);
                }
            }
        }
        return new[] {ok, underlineOnly, textHover, f.DetailsPaintTogether(), new Fixture { DetailReveal = 1f }.KeySoundFooter()};
    }
}
struct Rect { public float x,y,width,height; public float xMax=>x+width; public float yMax=>y+height; public Rect(float x,float y,float w,float h) { this.x=x;this.y=y;width=w;height=h; } public bool Contains((float x,float y) p)=>p.x>=x && p.x<xMax && p.y>=y && p.y<yMax; }
enum EventType { Layout, Repaint }
class Event { public static Event current=new(); public EventType type=EventType.Repaint; public (float x,float y) mousePosition; public bool isMouse; public void Use(){} }
static class Time { public static int frameCount; public static float unscaledDeltaTime=2f; }
struct Color { public float a; }
class GUIContent { public string text; public GUIContent(string s){text=s;} }
class Style { public bool Bold; public (float x,float y) CalcSize(GUIContent c)=>(c.text.Length*(Bold ? 11 : 10),20); }
static class Mathf { public static float Min(float a,float b)=>Math.Min(a,b); public static float Exp(float v)=>(float)Math.Exp(v); public static float Lerp(float a,float b,float t)=>a+(b-a)*Math.Clamp(t,0f,1f); }
static class Loc { public static string T(string s)=>s; public static string F(string key,string value)=>value; }
static class Settings { public static int WindowButton; }
namespace Pages { static class Pages {
    public static string Footer;
    public static void DrawRenderFooter(Rect bar) => Footer = "page.render";
    public static void DrawKeySoundFooter(Rect bar) => Footer = "page.keysound";
} }
static class AppearanceSettings { public static bool SidebarGroups; }
static class OnGui { public static string CurrentTabKey; public static string CurrentHotkey(int value)=>value.ToString(); public static int CurrentTab,CurrentSubTab,PatchFailuresPublic; public static string CurrentSubTabLabel=>"short"; public static string[] SubTabLabelsFor(int page)=>new[]{"short","medium","long translation"}; public static void SetSubTab(int sub) { CurrentSubTab=sub; } }
static class Gui
{
    public static object BadCol, BoldStyle, SelectionFace;
    public static void ShadowLabel(Rect rect,string text,Style style) => GUI.Label(rect,text,style);
    public static void ShadowLayoutLabel(string text,object style,params object[] options) { }
    public const float PanelRadius=18f;
    public static float WindowOpacity=1f;
    public static Color Tint => new Color { a=WindowOpacity };
    public static System.Collections.Generic.List<Rect> Fills = new();
    public static bool Hover(Rect r) => r.Contains(Event.current.mousePosition);
    public static void Text(Rect r, string s, object c, object st) { }
    public static void Fill(Rect r, object c) { Fills.Add(r); }
    public static void FillRounded(Rect r, object c, float radius) { Fills.Add(r); }
}
static class GUI
{
    public static System.Collections.Generic.List<Rect> Buttons = new();
    public static System.Collections.Generic.Dictionary<string, Style> TextStyles = new();
    public static bool enabled = true;
    public static int ClickIndex = -1;
    public static bool Button(Rect r, string s, Style st)
    {
        Buttons.Add(r);
        TextStyles[s] = st;
        if (Buttons.Count - 1 != ClickIndex) return false;
        ClickIndex = -1;
        return true;
    }
    public static Color color;
    public static float TitleY, TitleAlpha;
    public static void Label(Rect r, string s, Style st) { TitleY = r.y; TitleAlpha = color.a; }
}
""";

    private const string TreeFixture = """
using System;
using System.Collections.Generic;
using System.Linq;
public class Fixture
{
    __MOTION__

    float[] Frame(SettingsMenuNode root)
    {
        var rows = new List<SettingsMenuNode.Row>();
        root.CollectAnimated(rows, MenuProgress, 0);
        var frame = new float[root.Children.Length + 1];
        frame[0] = MenuProgress(root);
        foreach (var row in rows.Where(r => r.Depth == 1)) frame[row.FirstLeaf + 1] = row.Reveal;
        return frame;
    }

    bool Reverse(SettingsMenuNode root, float phase)
    {
        _expanded.Add(root);
        AdvanceMenu(root, phase);
        var opening = Frame(root);
        _expanded.Remove(root);
        if (!Frame(root).SequenceEqual(opening)) return false;
        AdvanceMenu(root, 0.0625f);
        var closing = Frame(root);
        if (!(closing[0] < opening[0] && closing[1] < opening[1])) return false;
        _expanded.Add(root);
        if (!Frame(root).SequenceEqual(closing)) return false;
        AdvanceMenu(root, 0.0625f);
        return Frame(root).SequenceEqual(opening);
    }

    bool DetailTiming()
    {
        var nested = new SettingsMenuNode("branch", "middle", "last");
        var root = new SettingsMenuNode("page", "first", nested);
        var header = new SettingsMenuNode.Row(root, 1, 0, 0);
        var rows = new List<SettingsMenuNode.Row>();
        _lastSubTabs[1] = 2;
        OnGui.CurrentTab = OnGui.CurrentSubTab = 0;
        SelectMenuRow(header);
        if (OnGui.CurrentTab != 1 || OnGui.CurrentSubTab != 2) return false;

        float Tick(bool selectionChanged, float step)
        {
            AdvanceMenu(root, step);
            AdvanceDetails(step * MenuDuration);
            rows.Clear();
            root.CollectAnimated(rows, MenuProgress, 1);
            float visible = rows.Find(r => r.Node.IsLeaf && r.Contains(1, OnGui.CurrentSubTab)).Reveal;
            SyncDetailRow(selectionChanged, visible);
            return visible;
        }

        // 目标是最后一条、且有两层父分组。进度必须包含逐项延迟，不能用父节点进度代替。
        for (int frame = 0; frame <= 8; frame++)
        {
            float visible = Tick(frame == 0, frame == 0 ? 0f : 1f/16f);
            if (DetailReveal != visible) return false;
        }
        float previous = DetailReveal;
        if (!(previous > 0f && previous < 1f)) return false;
        SelectMenuRow(header);
        for (int frame = 0; frame < 16; frame++)
        {
            Tick(false, 1f/16f);
            if (DetailReveal < previous || OnGui.CurrentSubTab != 2) return false;
            previous = DetailReveal;
        }
        if (DetailReveal != 1f) return false;

        SelectMenuRow(header);
        for (int frame = 0; frame < 16; frame++)
        {
            Tick(false, 1f/16f);
            if (DetailReveal != 1f) return false;
        }
        SelectMenuRow(rows.Single(r => r.Node.Key == "first"));
        Tick(true, 0f);
        if (DetailReveal != 0f) return false;
        Tick(false, 0.1f);
        if (!(DetailReveal > 0f && DetailReveal < 1f)) return false;
        Tick(false, 1f);
        return DetailReveal == 1f && OnGui.CurrentSubTab == 0;
    }

    static bool UsesElapsedTime(SettingsMenuNode root)
    {
        float Sample(int fps)
        {
            var f = new Fixture();
            OnGui.Menu = new[] { root };
            f._expanded.Add(root);
            Time.unscaledDeltaTime = 1f / fps;
            for (int i = 0; i < fps / 5; i++) f.AdvanceNavigation();
            float phase = f.MenuProgress(root);
            Time.unscaledDeltaTime = 0.5f;
            f.AdvanceNavigation();
            return f.MenuProgress(root) == 1f ? phase : -1f;
        }
        float slow = Sample(15), fast = Sample(60);
        return slow > 0.75f && slow < 1f && Math.Abs(slow-fast) < 0.0001f;
    }

    static bool ScrollAfterLongFrame(SettingsMenuNode root)
    {
        var fixture = new Fixture();
        OnGui.Menu = new[] { root };
        OnGui.CurrentTab = 0;
        OnGui.CurrentSubTab = root.LeafCount - 1;
        var header = new SettingsMenuNode.Row(root, 0, 0, 0);
        fixture.SelectMenuRow(header);
        Time.unscaledDeltaTime = 0.25f;
        fixture.AdvanceNavigation();
        fixture.RevealSelection(296f, 34f, 304f);
        if (fixture._navScroll.y != 26f || fixture._autoScrollSelection) return false;
        fixture.SelectMenuRow(header);
        fixture.AdvanceNavigation();
        fixture.SelectMenuRow(header);
        fixture._navScroll.y = 90f;
        fixture.AdvanceNavigation();
        fixture.RevealSelection(42f, 34f, 304f);
        return fixture._navScroll.y == 42f && !fixture._autoScrollSelection;
    }

    bool Stagger(SettingsMenuNode root)
    {
        _expanded.Add(root);
        AdvanceMenu(root, 0.5f);
        var half = Frame(root).Skip(1).ToArray();
        bool ordered = half.Zip(half.Skip(1), (earlier, later) => earlier > later).All(b => b);
        AdvanceMenu(root, 1f);
        bool open = Frame(root).All(p => p == 1f);
        _expanded.Remove(root);
        AdvanceMenu(root, 0.0625f);
        var earlyClose = Frame(root);
        AdvanceMenu(root, 1f);
        return ordered && open && earlyClose[1] == 1f && earlyClose.Last() < 1f
            && Frame(root).All(p => p == 0f);
    }

    public static bool[] Run()
    {
        var inner = new SettingsMenuNode("inner", "first", "wanted");
        var branch = new SettingsMenuNode("branch", "before", inner);
        var root = new SettingsMenuNode("page", branch, "after");
        var open = new HashSet<SettingsMenuNode>();
        var rows = new List<SettingsMenuNode.Row>();
        root.ExpandPath(2, open);
        float SettledProgress(SettingsMenuNode node) => open.Contains(node) ? 1f : 0f;
        root.CollectAnimated(rows, SettledProgress, 4);
        var target = rows.Single(r => r.Node.Key == "wanted");
        bool ok = target.Depth == 3 && target.FirstLeaf == 2 && target.Contains(4, 2) && !target.Contains(3, 2)
            && root.LeafKeys().SequenceEqual(new[]{"before", "first", "wanted", "after"});
        open.Remove(branch);
        rows.Clear();
        root.CollectAnimated(rows, SettledProgress, 4);
        var menu = new SettingsMenuNode("page", "a", "b", "c", "d", "e", "f", "g", "h");
        return new[] {
            ok && rows.Count == 3 && rows[1].Contains(4, 2) && rows[2].FirstLeaf == 3,
            new[] {0.25f, 0.5f, 0.625f}.All(phase => new Fixture().Reverse(menu, phase)),
            new Fixture().Stagger(menu),
            new Fixture().DetailTiming(),
            UsesElapsedTime(menu),
            ScrollAfterLongFrame(menu)
        };
    }
}

struct Vector2 { public float y; public static Vector2 zero => default; }
static class OnGui { public static SettingsMenuNode[] Menu; public static int CurrentTab, CurrentSubTab; public static void SetSubTab(int index) => CurrentSubTab=index; }
static class Time { public static int frameCount; public static float unscaledDeltaTime; }
static class Mathf
{
    public static float SmoothStep(float start,float end,float t) => start + (end-start)*t*t*(3f-2f*t);
    public static float MoveTowards(float current, float target, float step) =>
        Math.Abs(target-current) <= step ? target : current + Math.Sign(target-current) * step;
}
""";

    private const string ScrollFixture = """
using System;
using System.Collections.Generic;
using System.Linq;
public class Fixture
{
    static GUISkin _skin, _scrollSkin;
    static GUIStyle _bar=new(), _barThumb=new(), _barH=new(), _barHThumb=new(), _barBtn=new();
    static Dictionary<string,Vector2> _scrollPos=new();
    static void Ensure() { }
    __MEMBERS__

    public static bool[] Run()
    {
        _skin = GUI.skin = new GUISkin();
        bool ok = true;
        void Content() { ok &= GUI.skin == _skin; }
        for (int i=0;i<10;i++)
        {
            ModernScrollView(default(Rect), default, default, Content);
            ModernScrollView(default(Vector2), () => ScrollArea("list", null, Content));
        }
        try { ModernScrollView(default(Vector2), () => throw new FormatException()); }
        catch (FormatException) { }
        GUI.FailBegin = true;
        try { ScrollArea("list", null, Content); }
        catch (FormatException) { }
        GUI.FailBegin = false;
        var cached = _scrollSkin;
        ok &= GUI.skin == _skin && _skin.verticalScrollbar == null && _skin.horizontalScrollbar == null
            && cached != _skin && cached.verticalScrollbarThumb == _barThumb && cached.horizontalScrollbarThumb == _barHThumb
            && GUI.Skins.Count == 32 && GUI.Skins.All(s => s == cached) && GUI.Ends == 31;
        ReleaseScrollSkin();
        ModernScrollView(default(Vector2), Content);
        return new[] {ok && UnityEngine.Object.Destroyed == cached && _scrollSkin != cached && GUI.skin == _skin};
    }
}
enum HideFlags { HideAndDontSave }
class GUISkin { public HideFlags hideFlags; public GUIStyle verticalScrollbar,verticalScrollbarThumb,verticalScrollbarUpButton,verticalScrollbarDownButton,horizontalScrollbar,horizontalScrollbarThumb,horizontalScrollbarLeftButton,horizontalScrollbarRightButton; }
namespace UnityEngine { static class Object { public static GUISkin Destroyed; public static GUISkin Instantiate(GUISkin source)=>new(); public static void Destroy(GUISkin skin)=>Destroyed=skin; } }
class GUIStyle { public static GUIStyle none=new(); }
class GUILayoutOption {}
struct Rect {}
struct Vector2 { public static Vector2 zero=>default; }
static class GUI
{
    public static GUISkin skin; public static List<GUISkin> Skins=new(); public static int Ends; public static bool FailBegin;
    public static Vector2 Begin(Vector2 p) { Skins.Add(skin); if(FailBegin)throw new FormatException(); return p; }
    public static Vector2 BeginScrollView(Rect r,Vector2 p,Rect c,params object[] options)=>Begin(p);
    public static void EndScrollView()=>Ends++;
}
static class GUILayout
{
    public static Vector2 BeginScrollView(Vector2 p,params object[] options)=>GUI.Begin(p);
    public static void EndScrollView()=>GUI.EndScrollView();
}
""";

    private const string PlaybackFixture = """
using System;
using System.IO;
using CloudReplay = Features.Cloud.CloudReplay;
public static class Fixture
{
    static string _pendingDelete, _pendingCloudDelete, _loadedPath, _loadedCloudName; static bool PlayMode=true,is_playing;
    static ReplayData data=new ReplayData();
    __METHODS__
    static void ApplyLoadedReplay(ReplayData data) { }
    static string CloudErrorText(string error) => error;
    public static bool[] Run()
    {
        bool ok=true; Settings.ReplayOn=false;
        LoadReplayFile("local.psprp"); ok &= Status.Keys.Contains("status.loaded_disabled") && !Status.Keys.Contains("status.pending_replay") && !Settings.ReplayOn;
        foreach(bool lost in new[]{false,true}) { Status.Keys=""; CloudReplay.Lost=lost; LoadReplayFromCloud("cloud.psprp"); ok &= Status.Keys.Contains("status.loaded_disabled") && !Status.Keys.Contains("status.pending_replay") && !Settings.ReplayOn; }
        Settings.ReplayOn=true; Status.Keys=""; LoadReplayFile("on.psprp"); ok &= Status.Keys.Contains("status.pending_replay");
        MainThread.ThrowOnStart = true;
        Status.Keys = "";
        DownloadCloudReplay("download.psprp");
        bool released = _activeFileOperation == null && _activeDownload == null
            && CloudReplay.Disposed && Status.Keys == "playback.cloud.failed;";
        MainThread.ThrowOnStart = false;
        Status.Keys = "";
        DeleteCloudReplay("delete.psprp");
        released &= _activeFileOperation == null && Status.Keys == "playback.cloud.deleted;";
        return new[]{ok, released};
    }
}
static class Settings { public static bool ReplayOn; }
class ReplayData { public int RecordingGeneration; }
namespace Features.Replay {
    class ReplayReadOperation { public ReplayData Data=new ReplayData(); public string Error; public static System.Threading.Tasks.Task<ReplayReadOperation> Start(string path)=>System.Threading.Tasks.Task.FromResult(new ReplayReadOperation()); }
    static class ReplayManager { public static bool LoadReplayAuto(out ReplayData data,string path, ReplayData decoded=null) { data=decoded??new(); return true; } }
}
static class MainThread {
    public static bool ThrowOnStart;
    public static object StartCoroutine(System.Collections.IEnumerator routine) {
        if (ThrowOnStart) throw new InvalidOperationException();
        while(routine.MoveNext()) { }
        return null; // completed without a yield
    }
}
namespace Features.Cloud {
static class CloudReplay {
    public static bool Disposed;
    public sealed class DownloadOperation : IDisposable {
        public System.Threading.Tasks.Task Validation;
        public void Dispose() => Disposed = true;
    }
    public sealed class DeleteOperation { public System.Threading.Tasks.Task Validation; }
    public static bool BeginDownloadOne(string name, out DownloadOperation operation, out string error, out bool exists)
    { operation = new(); error = null; exists = false; return true; }
    public static bool CompleteDownloadOne(DownloadOperation operation, out string error, out bool exists) => throw new InvalidOperationException();
    public static bool BeginDeleteOne(string name, out DeleteOperation operation, out string error)
    { operation = new(); error = null; return true; }
    public static bool CompleteDeleteOne(DeleteOperation operation, out string error, out bool wavDeleted)
    { error = null; wavDeleted = false; return true; }
    public static bool Lost;
    public static System.Threading.Tasks.Task<Features.Replay.ReplayReadOperation> BeginRead(string path,out string error) { error=null; return Features.Replay.ReplayReadOperation.Start(path); }
    public static bool LoadFromCloud(out ReplayData data,string path,out string error,out bool lost,ReplayData decoded=null) { data=decoded??new();error="";lost=Lost;return true; }
}
}
static class Status { public static string Keys=""; public static void Say(string key,string detail=null) { Keys+=key+";"; } public static void Warn(string key,string detail=null) { Keys+=key+";"; } }
static class Debug { public static void Log(string text) { } public static void LogWarning(string text) { } public static void LogError(string text) {} }
""";

    private const string CloudFixture = """
using System;
public static class Fixture
{
    __METHOD__
    static string CloudErrorText(string error) => "error:"+error;
    public static bool[] Run()
    {
        bool ok=true;
        foreach(bool restore in new[]{false,true})
        {
            Status.Detail=""; Status.Warning=false; QueueCloudAction(restore);
            ok &= Status.Warning && Status.Detail.Contains("2") && Status.Detail.Contains("3") && Status.Detail.Contains("error:offline");
        }
        bool once=true;
        CloudReplay.Empty = true;
        foreach (bool restore in new[] { false, true })
        foreach (bool available in new[] { true, false })
        {
            MainThread.Available = available;
            Status.Calls = 0;
            QueueCloudAction(restore);
            string expected = available ? (restore ? "playback.cloud.none" : "playback.cloud.uptodate") : "playback.cloud.failed";
            once &= Status.Calls == 1 && Status.Key == expected && Status.Warning == !available;
        }
        return new[]{ok, once};
    }
}
static class CloudReplay {
    public static bool Empty;
    public static int UploadGeneration;
    public struct RestoreResult { public int Restored,Failed; public string LastError; }
    public struct UploadResult { public int Uploaded,Skipped,Failed; public string LastError; }
    public static System.Collections.IEnumerator UploadAllLocalRoutine(Action<UploadResult> completed) {
        if (Empty) { completed(default); yield break; }
        yield return null;
        completed(new UploadResult{Uploaded=2,Failed=3,LastError="offline"});
    }
    public static System.Collections.IEnumerator RestoreMissingRoutine(Action<RestoreResult> completed) {
        if (Empty) { completed(default); yield break; }
        yield return null;
        completed(new RestoreResult{Restored=2,Failed=3,LastError="offline"});
    }
}
static class MainThread {
    public static bool Available = true;
    public static void Defer(Action action)=>action();
    public static object StartCoroutine(System.Collections.IEnumerator routine) {
        if (!Available || !routine.MoveNext()) return null;
        while(routine.MoveNext()) { }
        return new object();
    }
}
static class Loc { public static string F(string key,params object[] args) => string.Join("/",args); }
static class Status {
    public static string Key, Detail;
    public static int Calls;
    public static bool Warning;
    public static void Say(string key,string detail=null) { Calls++; Key=key; Detail=detail??""; Warning=false; }
    public static void Warn(string key,string detail=null) { Say(key, detail); Warning=true; }
}
static class Debug { public static void LogWarning(string text) { } public static void LogError(string text) { } }
""";
}
