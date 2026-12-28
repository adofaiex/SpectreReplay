using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace SpectreReplay.Ui
{
    internal static class Gui
    {
        private static readonly Dictionary<GUIStyle, GUIStyle> TextShadowStyles = new();
        // ── 调色板（一处定义，四个页面共用）─────────────────────
        internal static readonly Color WindowBg = new Color(0.063f, 0.066f, 0.078f, 0.97f);
        internal static readonly Color CardBg = new Color(0.086f, 0.090f, 0.105f, 1f);
        internal static readonly Color CardHover = new Color(0.115f, 0.120f, 0.140f, 1f);
        internal static readonly Color HeaderBg = new Color(0.055f, 0.058f, 0.069f, 1f);
        internal static readonly Color TabBg = new Color(0.071f, 0.075f, 0.088f, 1f);
        internal static readonly Color LineCol = new Color(1f, 1f, 1f, 0.07f);
        internal static readonly Color Accent = new Color(0.93f, 0.95f, 0.98f, 1f);
        internal static readonly Color TextCol = new Color(0.95f, 0.96f, 0.98f, 1f);
        internal static Color Theme(AppearanceColor role)
        {
            uint v = AppearanceSettings.Get(role);
            return new Color32((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        }
        internal static Color SettingsAccent => Theme(AppearanceColor.Accent);
        internal static Color SelectionFace => Theme(AppearanceColor.Selection);
        private static Color ControlFace => Theme(AppearanceColor.Button);
        internal static readonly Color DimCol = new Color(0.64f, 0.66f, 0.72f, 1f);
        internal static readonly Color OnAccent = new Color(0.045f, 0.050f, 0.060f, 1f);
        internal static readonly Color OkCol = new Color(0.43f, 0.82f, 0.58f, 1f);
        internal static readonly Color WarnCol = new Color(0.98f, 0.74f, 0.36f, 1f);
        internal static readonly Color BadCol = new Color(0.96f, 0.42f, 0.42f, 1f);
        internal static readonly Color BtnOff = new Color(1f, 1f, 1f, 0.12f);
        internal static readonly Color BtnFace = new Color(0.13f, 0.14f, 0.17f, 1f);
        internal static readonly Color BtnHover = new Color(0.20f, 0.21f, 0.25f, 1f);
        // 分段/页签的"未选中"底色（比按钮面再暗一点，让选中态更跳）。
        // 用**不透明**色而不是半透明白：贴图把颜色烘进去了，半透明会在卡片上
        // 二次混色，同一组页签在深/浅卡片上看起来不一样。
        internal static readonly Color BtnQuiet = new Color(0.095f, 0.102f, 0.120f, 1f);
        internal static readonly Color FieldBg = new Color(0.21f, 0.24f, 0.27f, 1f);
        internal static readonly Color FieldBorder = new Color(1f, 1f, 1f, 0.24f);
        internal static readonly Color FieldFocus = new Color(0.84f, 0.87f, 0.91f, 1f);
        internal static readonly Color FieldSel = new Color(0.70f, 0.78f, 0.88f, 0.34f);
        // 占位文案单独一色：DimCol (0.60,0.66,0.74) 在 (0.21,0.24,0.30) 上偏亮，
        // 会被误当成"已填好的真路径"。压暗到能读但不抢眼。
        internal static readonly Color FieldHint = new Color(0.48f, 0.51f, 0.58f, 1f);
        // 自绘滑条：轨道凹槽 + 滑块。滑块要比轨道亮得多才抓得住眼睛。
        internal static readonly Color SliderTrack = new Color(1f, 1f, 1f, 0.18f);
        internal static readonly Color SliderThumb = new Color(0.93f, 0.95f, 0.98f, 1f);

        internal static readonly Color SliderTrackHover = new Color(1f, 1f, 1f, 0.28f);
        internal static readonly Color SliderThumbHover = new Color(1f, 1f, 1f, 1f);
        internal static readonly Color FieldBgHover = new Color(0.28f, 0.32f, 0.35f, 1f);
        internal static readonly Color FieldBorderHover = new Color(1f, 1f, 1f, 0.40f);

        // ── 悬浮说明（tooltip）调色板 ────────────────────────────
        // **底色必须接近不透明。** 说明框会盖在卡片与文字之上，半透明底会把
        // 下面的行文字透上来，两层字叠在一起比没有说明更难读。
        internal static readonly Color TipBg = new Color(0.035f, 0.038f, 0.047f, 0.98f);
        internal static readonly Color TipBorder = new Color(1f, 1f, 1f, 0.35f);

        /// <summary>
        /// 独立窗口正文模式。只改变布局与分组过滤；设置字段、点击回调和落盘
        /// 仍由 Pages 原实现负责，避免出现两套状态机。
        /// </summary>
        internal static bool ModernMode;
        internal static float SettingsBodyHeight;
        // 仅独立窗口绘制期间有效，普通控件与覆盖 GUI.color 的自绘控件共用。
        internal static float WindowOpacity = 1f;

        /// <summary>现代 IMGUI 行固定列宽（标签 128 + 控件 64）。</summary>
        internal const float ModernLabelW = 128f;
        internal const float ModernValueW = 56f;
        internal const float SwitchWidth = 40f;
        internal const float SwitchHeight = 18f;
        internal const float ModernDropdownW = 170f;
        internal const float ModernDropdownListW = 220f;
        internal const float ModernHotkeyW = 160f;
        internal const float ModernRowPadX = 14f;
        internal const float ModernRowPadY = 6f;
        internal const float SliderUnitW = 40f;
        internal const int PanelRadius = 18, RowRadius = 12, ControlRadius = 9;

        private static int _dimDepth;
        private static readonly Color DimTint = new Color(0.62f, 0.62f, 0.62f, 1f);

        /// <summary>当前是否处在禁用态里（控件据此决定要不要响应鼠标）。</summary>
        internal static bool IsDim { get { return _dimDepth > 0; } }

        /// <summary>
        /// 压暗系数。自绘控件的颜色都要先乘过它——它们各自 `GUI.color = c`
        /// 是**覆盖**而不是相乘，不主动乘的话整个禁用态对它们完全无效。
        /// </summary>
        internal static Color Tint
        {
            get
            {
                Color tint = _dimDepth > 0 ? DimTint : Color.white;
                tint.a = WindowOpacity;
                return tint;
            }
        }

        /// <summary>
        /// 在禁用态里画一段内容：视觉压暗 + 内部控件不响应。
        ///
        /// 压暗用 <c>GUI.color</c>：它会被之后画的每个控件继承（含
        /// GUILayout.Button 那类底色烘在贴图里的内建控件）。自绘控件会覆盖
        /// GUI.color，另由 <see cref="Tint"/> 补偿一次。
        ///
        /// 嵌套不叠加：只在 depth 从 0 变 1 时设色，否则两处各乘一次 0.62
        /// 会黑到看不清。
        /// </summary>
        internal static void Dim(bool when, Action body)
        {
            if (!when)
            {
                body?.Invoke();
                return;
            }
            Color old = GUI.color;
            if (_dimDepth == 0)
            {
                GUI.color = old * DimTint;
            }
            _dimDepth++;
            try
            {
                body?.Invoke();
            }
            finally
            {
                _dimDepth--;
                GUI.color = old;
            }
        }

        /// <summary>标签列的固定宽度。不同语言下标签长短差很多，
        /// 自动排布会让控件列左右跳动，拖滑条时尤其明显。</summary>
        internal const float LabelW = 190f;
        /// <summary>控件列宽度。下拉/滑条/按键框统一用它，列才对得齐。</summary>
        internal const float CtrlW = 240f;

        private static GUISkin _skin;
        private static Font _font;
        private static GUIStyle _label, _labelC, _bold, _boldC, _h1, _h2, _small, _smallC, _note, _pad, _modernSection, _modernRow, _btn, _btnPrimary, _btnQuiet, _btnAccent, _tipStyle;
        private static GUIStyle _boldWrap, _smallWrap;
        private static GUIStyle _modernTitle, _modernDesc, _modernSubtitle, _modernTab, _modernTabOn, _modernSeg, _modernSegOn;
        private static GUIStyle _dropdownMenu;
        private static Color _SavedDropdownColor;
        private static readonly Dictionary<string, float> _switchAnim = new Dictionary<string, float>();
        private static readonly Dictionary<string, float> _dropdownAnim = new Dictionary<string, float>();
        private static readonly Texture2D[] _dropdownChevrons = new Texture2D[9];
        private static readonly Dictionary<string, Vector2> _segmentAnim = new Dictionary<string, Vector2>();

        // 内层滚动区专用的滚动条样式：竖向 / 横向各一套轨道与滑块，
        // 加共用的零尺寸端点按钮。
        private static GUIStyle _bar, _barThumb, _barH, _barHThumb, _barBtn;
        private static GUISkin _scrollSkin;

        private static void Ensure()
        {
            if (_label != null && _skin == GUI.skin && _font == GUI.skin.font)
            {
                if (_paletteRevision != AppearanceSettings.Revision) ApplyAppearance();
                return;
            }
            TextShadowStyles.Clear();
            _skin = GUI.skin;
            _font = GUI.skin.font;
            // 下面八个样式全部克隆自 skin.label，因此也继承了 UMM 改的 Overflow，
            // 必须逐个显式设回 Clip：Overflow 下超出矩形的文字会**继续画出去**，
            // 而同一行右侧的按钮/开关是后画的，底色正好盖在溢出的字上——
            // 玩家看到的是「文字钻进按钮底下消失了」。受害最长的是回放列表的
            // 文件名：它的矩形右缘就贴着「回放」按钮的左缘。输入框那轮已经在
            // TextField 里用 GUI.BeginClip 自剪过一次（同一个根因），这里是把
            // 同一纪律补齐到其余样式。
            // wordWrap 也必须显式关死：克隆继承的是**运行时**皮肤 label 的
            // 全部属性，wordWrap 是否为 false 取决于环境（UMM 就改过 clipping）。
            // 回放列表的长文件名在 wordWrap=true 的环境里折成两行，把固定 30px
            // 的行撑开、整列按钮错位（2026-11-07 用户截图实测）。单行样式一律
            // 不许依赖皮肤默认值。
            _label = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip, wordWrap = false };
            _labelC = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, clipping = TextClipping.Clip, wordWrap = false };
            _bold = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, fontStyle = FontStyle.Bold, clipping = TextClipping.Clip, wordWrap = false };
            _boldC = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold, clipping = TextClipping.Clip, wordWrap = false };
            _h1 = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, fontStyle = FontStyle.Bold, fontSize = 20, clipping = TextClipping.Clip };
            _h2 = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, fontStyle = FontStyle.Bold, fontSize = 14, clipping = TextClipping.Clip };
            _small = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, fontSize = 11, clipping = TextClipping.Clip };
            _smallC = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 11, fontStyle = FontStyle.Bold, clipping = TextClipping.Clip };
            // 面板内的长文本（歌名、文件信息行）要**换行**：它们在滚动区里，
            // 不换行就按内容宽度把滚动区撑出一条水平滚动条（2026-11-07 实测）。
            // 与 _note 同理显式写 wordWrap=true，不依赖皮肤继承。
            _boldWrap = new GUIStyle(_bold) { wordWrap = true };
            _smallWrap = new GUIStyle(_small) { wordWrap = true };
            // 说明文字要**换行**：UMM 把 GUI.skin.label.clipping 改成了 Overflow
            // （decompiled :3509），照抄 Skin.label 的话长句会一路画出窗口外
            // 而不是折行——玩家看到半句话被硬生生截断。
            _note = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.UpperLeft, wordWrap = true, clipping = TextClipping.Clip };
            // 卡片底 = 浮起面板：上边亮描边、下边暗描边、
            // 顶边内侧 1px 高光、往下 3px 的柔影（pad=6，阴影由 9-slice 的
            // overflow 呈现到卡外）。这是层次感的主体——之前只有一块平涂色，
            // 卡片和页面底之间没有任何"浮起来"的线索。
            _pad = new GUIStyle { padding = new RectOffset(18, 18, 12, 14), margin = new RectOffset(0, 0, 0, 0) };
            _pad.border = new RectOffset(16, 16, 16, 16);
            _pad.overflow = new RectOffset(6, 6, 6, 8);
            _pad.normal.background = RoundedTex.Panel3D(
                new Color(0.086f, 0.090f, 0.105f, 1f),          // CardC
                new Color(0.176f, 0.180f, 0.196f, 1f),          // 0x2D2D32 顶边
                new Color(0.055f, 0.058f, 0.070f, 1f),          // 0x0E0F12 底边
                new Color(1f, 1f, 1f, 0.06f),                   // 顶边内侧高光
                12, 6, 0.65f, 3);
            _modernSection = new GUIStyle { padding = new RectOffset(4, 4, 0, 4) };
            _modernRow = new GUIStyle
            {
                border = new RectOffset(RowRadius + 1, RowRadius + 1, RowRadius + 1, RowRadius + 1),
                padding = new RectOffset((int)ModernRowPadX, (int)ModernRowPadX, (int)ModernRowPadY, (int)ModernRowPadY),
            };
            _dropdownMenu = new GUIStyle
            {
                border = new RectOffset(ControlRadius + 1, ControlRadius + 1, ControlRadius + 1, ControlRadius + 1),
                padding = new RectOffset(4, 4, 4, 4),
                margin = new RectOffset(4, 4, 0, 0),
            };
            _modernTitle = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, fontSize = 17, alignment = TextAnchor.UpperLeft, clipping = TextClipping.Clip, wordWrap = true };
            _modernDesc = new GUIStyle(GUI.skin.label) { fontSize = 14, alignment = TextAnchor.UpperLeft, clipping = TextClipping.Clip, wordWrap = true };
            _modernTitle.normal.textColor = TextCol;
            _modernDesc.normal.textColor = DimCol;
            _modernSubtitle = new GUIStyle(_modernDesc) { fontSize = 13, richText = false };
            _modernTab = new GUIStyle(GUI.skin.label) { fontSize = 13, alignment = TextAnchor.MiddleCenter, clipping = TextClipping.Clip, richText = false };
            _modernTab.normal.textColor = DimCol;
            _modernTab.hover.textColor = DimCol;
            _modernTabOn = new GUIStyle(_modernTab) { fontStyle = FontStyle.Bold };
            _modernTabOn.normal.textColor = TextCol;
            _modernTabOn.hover.textColor = TextCol;
            _modernSeg = new GUIStyle(GUI.skin.label) { fontSize = 12, alignment = TextAnchor.MiddleCenter, clipping = TextClipping.Clip };
            _modernSeg.normal.textColor = DimCol;
            _modernSegOn = new GUIStyle(_modernSeg) { fontStyle = FontStyle.Bold };
            _modernSegOn.normal.textColor = TextCol;
            _btn = MakeButton(GUI.skin.button, BtnFace, BtnHover, TextCol, false);
            _btnPrimary = MakeButton(GUI.skin.button, Accent, Color.white, OnAccent, true);
            _btnQuiet = MakeButton(GUI.skin.button, BtnQuiet, BtnHover, TextCol, false);
            _btnAccent = MakeButton(GUI.skin.button, BtnFace, BtnHover, TextCol, true);
            // 说明框正文。**必须 wordWrap**（长句不折行会一路画出框外），
            // 且字号与正文一致——说明文字比正文小一档时，在 1080p 下
            // 中文字形会糊成一团。
            _tipStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.UpperLeft,
                wordWrap = true,
                clipping = TextClipping.Clip,
                fontSize = GUI.skin.label.fontSize,
            };
            BuildScrollbar();
            ApplyAppearance();
        }

        // A live color drag updates the same textures instead of caching a native texture per RGB value.
        private static readonly Texture2D[] PaletteFaces = new Texture2D[14];
        private static readonly Color32[] FaceColors = new Color32[14];
        private static int _paletteRevision = -1;

        private static Texture2D PaletteFace(int index, Color32 color, int radius = ControlRadius)
        {
            if (PaletteFaces[index] == null || !FaceColors[index].Equals(color))
            {
                int size = radius * 2 + 4;
                PaletteFaces[index] = RoundedTex.Build(size, size, radius, color, true, true, true, true, PaletteFaces[index]);
                FaceColors[index] = color;
            }
            return PaletteFaces[index];
        }

        private static void TintButton(GUIStyle style, int slot, Color face, Color ink)
        {
            style.normal.background = PaletteFace(slot, face);
            style.hover.background = PaletteFace(slot + 1, Lighten(face, 0.12f));
            style.active.background = PaletteFace(slot + 2, Darken(face, 0.12f));
            style.focused.background = style.onNormal.background = style.hover.background;
            style.normal.textColor = style.hover.textColor = style.active.textColor = style.focused.textColor = style.onNormal.textColor = ink;
        }

        private static void ApplyAppearance()
        {
            Color ink = Theme(AppearanceColor.Text), note = Theme(AppearanceColor.Description);
            Color row = Theme(AppearanceColor.Row);
            Color rowHover = Lighten(row, 0.08f);
            row.a *= 0.58f;
            rowHover.a *= 0.68f;
            _modernRow.normal.background = PaletteFace(0, row, RowRadius);
            _modernRow.hover.background = PaletteFace(1, rowHover, RowRadius);
            Color menuBg = Darken(Theme(AppearanceColor.Row), 0.03f);
            menuBg.a = 0.88f;
            _dropdownMenu.normal.background = RoundedTex.Get(ControlRadius * 2 + 4, ControlRadius * 2 + 4, ControlRadius, menuBg);
            _label.fontSize = _labelC.fontSize = _bold.fontSize = _boldC.fontSize = _boldWrap.fontSize = _note.fontSize = _tipStyle.fontSize = 14;
            _small.fontSize = _smallC.fontSize = _smallWrap.fontSize = 12;
            var zeroOffset = new RectOffset(0, 0, 0, 0);
            _label.padding = _labelC.padding = _bold.padding = _boldC.padding = _small.padding = _smallC.padding = _smallWrap.padding = _boldWrap.padding = _note.padding = zeroOffset;
            _label.margin = _labelC.margin = _bold.margin = _boldC.margin = _small.margin = _smallC.margin = _smallWrap.margin = _boldWrap.margin = _note.margin = zeroOffset;
            _modernTitle.normal.textColor = _label.normal.textColor = ink;
            _modernDesc.normal.textColor = _modernSubtitle.normal.textColor = note;
            TintButton(_btn, 2, ControlFace, ink);
            TintButton(_btnQuiet, 5, Darken(ControlFace, 0.04f), ink);
            TintButton(_btnPrimary, 8, SettingsAccent, SettingsAccent.grayscale > 0.55f ? OnAccent : Color.white);
            TintButton(_btnAccent, 11, SelectionFace, ink);
            _barThumb.active.background = RoundedTex.Get(16, 16, 3, SettingsAccent);
            _barHThumb.active.background = _barThumb.active.background;
            _paletteRevision = AppearanceSettings.Revision;
        }

        /// <summary>
        /// 内层滚动区的滚动条外观：窄轨道 + 圆角滑块。
        ///
        /// <para><b>只做外观，不接管滚动。</b>滚动、拖拽、滚轮仍然交给
        /// <c>GUILayout.BeginScrollView</c>。这不是偷懒——滑块高度必须等于
        /// 「可视高度 / 内容总高」，而这个比例只有真正排版完内容的那一趟才知道；
        /// 自己算就得先空跑一遍内容拿高度，等于把列表画两次（点击会重复触发）。
        /// 换样式则天然继承：内容越多，滑块越短。</para>
        ///
        /// <para><b>为什么要 9-slice。</b>贴图只有 16×16，滑块会被拉成一两百像素高。
        /// 不设 border 的话圆角纵向被拉平，看起来像一条直线；设了之后只有中间段
        /// 被拉伸，两端的圆角保持原样。</para>
        ///
        /// <para><b>为什么要连按钮一起换。</b>皮肤里的上下箭头按钮若还有底色，
        /// 会在轨道两端留下两块原生灰方块，和自绘轨道明显不是一套。这里换成
        /// 零尺寸空样式，等于把箭头去掉。</para>
        /// </summary>
        private static void BuildScrollbar()
        {
            ReleaseScrollSkin();
            const int BarW = 6;       // 细轨道占 6px，留一点余量给高 DPI。
            const int Pad = 1;
            const int Radius = 3;
            const int Tex = 16;

            // padding / margin 显式清零：皮肤里这两项是给原生控件留空隙用的，
            // 留着会让 12px 的轨道被撑宽，滑块跟着偏。
            _bar = new GUIStyle(GUI.skin.verticalScrollbar)
            {
                fixedWidth = BarW,
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(10, 0, 0, 0),
                border = new RectOffset(Radius + 1, Radius + 1, Radius + 1, Radius + 1),
            };
            _bar.normal.background =
                RoundedTex.Get(Tex, Tex, Radius, new Color(0.045f, 0.048f, 0.058f, 0.45f));

            // 滑块比轨道亮得多，一眼能看出「现在停在哪、还能往下走多少」。
            _barThumb = new GUIStyle(GUI.skin.verticalScrollbarThumb)
            {
                fixedWidth = BarW - Pad * 2,
                border = new RectOffset(Radius, Radius, Radius, Radius),
                margin = new RectOffset(Pad, Pad, 0, 0),
            };
            _barThumb.normal.background =
                RoundedTex.Get(Tex, Tex, Radius, new Color(0.48f, 0.50f, 0.56f, 0.95f));
            _barThumb.hover.background =
                RoundedTex.Get(Tex, Tex, Radius, new Color32(154, 166, 181, 240));
            _barThumb.active.background =
                RoundedTex.Get(Tex, Tex, Radius, SettingsAccent);

            // 零尺寸的空样式：原生箭头按钮在这里既不占位也不画底。
            _barBtn = new GUIStyle(GUIStyle.none) { fixedWidth = 0f, fixedHeight = 0f };

            // 横向轨道与滑块：竖向的镜像——fixedWidth→fixedHeight、左右
            // margin→上下 margin，贴图直接复用竖向那套，两根条天生同款。
            // 列表行比可视区宽时（alwaysShowHorizontal=false 也会自动出条）
            // 若不换装，滚出来的是一条 Unity 默认灰条，插在自绘 UI 里。
            _barH = new GUIStyle(GUI.skin.horizontalScrollbar)
            {
                fixedHeight = BarW,
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(0, 0, 10, 0),
                border = new RectOffset(Radius + 1, Radius + 1, Radius + 1, Radius + 1),
            };
            _barH.normal.background = _bar.normal.background;

            _barHThumb = new GUIStyle(GUI.skin.horizontalScrollbarThumb)
            {
                fixedHeight = BarW - Pad * 2,
                border = new RectOffset(Radius, Radius, Radius, Radius),
                margin = new RectOffset(0, 0, Pad, Pad),
            };
            _barHThumb.normal.background = _barThumb.normal.background;
            _barHThumb.hover.background = _barThumb.hover.background;
            _barHThumb.active.background = _barThumb.active.background;
        }

        internal static void ReleaseScrollSkin()
        {
            if (_scrollSkin != null) UnityEngine.Object.Destroy(_scrollSkin);
            _scrollSkin = null;
        }

        // Unity 的滚动条 setter 每次都会重建整张皮肤的样式表。只配置私有副本一次；
        // BeginScrollView 取完轨道、滑块和箭头后，列表内容继续用宿主的皮肤。
        private static ScrollSkinScope UseScrollSkin()
        {
            Ensure();
            if (_scrollSkin == null)
            {
                var skin = UnityEngine.Object.Instantiate(_skin);
                try
                {
                    skin.hideFlags = HideFlags.HideAndDontSave;
                    skin.verticalScrollbar = _bar;
                    skin.verticalScrollbarThumb = _barThumb;
                    skin.verticalScrollbarUpButton = _barBtn;
                    skin.verticalScrollbarDownButton = _barBtn;
                    skin.horizontalScrollbar = _barH;
                    skin.horizontalScrollbarThumb = _barHThumb;
                    skin.horizontalScrollbarLeftButton = _barBtn;
                    skin.horizontalScrollbarRightButton = _barBtn;
                    _scrollSkin = skin;
                }
                catch
                {
                    UnityEngine.Object.Destroy(skin);
                    throw;
                }
            }
            return new ScrollSkinScope(_scrollSkin);
        }

        private readonly struct ScrollSkinScope : IDisposable
        {
            private readonly GUISkin _previous;

            internal ScrollSkinScope(GUISkin skin)
            {
                _previous = GUI.skin;
                GUI.skin = skin;
            }

            public void Dispose() => GUI.skin = _previous;
        }

        /// <summary>
        /// 独立窗口的滚动区：使用同一套 6px 圆角滚动条，并禁用原生箭头和
        /// 横向滚动条。这个 API 只换外观，滚动位置仍由 GUILayout 维护。
        /// </summary>
        internal static Vector2 ModernScrollView(Vector2 pos, Action body)
        {
            using (UseScrollSkin())
                pos = GUILayout.BeginScrollView(pos, false, false,
                    GUIStyle.none, _bar, GUIStyle.none);
            try { body?.Invoke(); }
            finally { GUILayout.EndScrollView(); }
            return pos;
        }

        internal static Vector2 ModernScrollView(Rect viewport, Vector2 pos, Rect content, Action body)
        {
            using (UseScrollSkin())
                pos = GUI.BeginScrollView(viewport, pos, content, false, false, GUIStyle.none, _bar);
            try { body?.Invoke(); }
            finally { GUI.EndScrollView(); }
            return pos;
        }

        internal static void ScrollEdgeFade(Rect viewport, float height, bool fadeTop, bool fadeBottom)
        {
            if (Event.current == null || Event.current.type != EventType.Repaint || height <= 0f
                || (!fadeTop && !fadeBottom)) return;
            Color shade = Theme(AppearanceColor.Backdrop);
            float width = Mathf.Max(0f, viewport.width - 18f);
            float edgeAlpha = Mathf.Min(0.12f, shade.a * 0.36f);
            int steps = Mathf.CeilToInt(height);
            for (int i = 0; i < steps; i++)
            {
                float t = Mathf.Clamp01(i / height);
                shade.a = edgeAlpha * (1f - Mathf.SmoothStep(0f, 1f, t));
                if (fadeTop) Fill(new Rect(viewport.x, viewport.y + i, width, 1f), shade);
                if (fadeBottom) Fill(new Rect(viewport.x, viewport.yMax - i - 1f, width, 1f), shade);
            }
        }

        /// <summary>
        /// 圆角按钮样式。**这是"看起来还是原生控件"的正解**：
        /// UMM 的 ScaleGUI 只改 button 的 padding / fixedHeight，**从不换贴图**，
        /// 所以原生按钮永远是 Unity 那套方角灰底。圆角只能由贴图本身带
        /// （见 <see cref="RoundedTex"/>）。
        ///
        /// **9-slice 是必须的**：贴图只有 64×64，而按钮宽度可达 220px。
        /// 不设 <c>border</c> 的话 Unity 会整体拉伸，圆角被横向拉成椭圆——
        /// 看着像两头尖的胶囊，比不改还难看。设了 border 之后只拉伸中间段。
        /// border 取 radius+1，让"圆角那几像素"完整落在边角区内。
        /// </summary>
        private static GUIStyle MakeButton(GUIStyle basis, Color face, Color hover, Color text, bool bold)
        {
            const int Size = 32, Radius = ControlRadius;
            var st = new GUIStyle(basis)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = bold ? FontStyle.Bold : FontStyle.Normal,
                fontSize = 13,
                margin = new RectOffset(4, 4, 0, 0),
                // 让文字与圆角之间留出呼吸，否则贴边看起来像被裁掉
                padding = new RectOffset(13, 13, 5, 5),
                // 按钮文字也裁在矩形里：内建 button 皮肤自己没被 UMM 动过
                // clipping，但依赖「默认恰好是 Clip」太悬，写明与 label 一套口径。
                clipping = TextClipping.Clip,
            };
            st.border = new RectOffset(Radius + 1, Radius + 1, Radius + 1, Radius + 1);
            st.normal.background = RoundedTex.Get(Size, Size, Radius, face);
            st.normal.textColor = text;
            st.hover.background = RoundedTex.Get(Size, Size, Radius, hover);
            st.hover.textColor = text;
            st.active.background = RoundedTex.Get(Size, Size, Radius, Darken(face, 0.20f));
            st.active.textColor = text;
            st.focused.background = st.hover.background;
            st.focused.textColor = text;
            // onNormal 是"选中态"（SelectionGrid / Toggle 用）。这里用不到，
            // 但按钮若被当成开关用会读它——统一指到 hover，免得漏出原生灰底。
            st.onNormal.background = st.hover.background;
            st.onNormal.textColor = text;
            return st;
        }

        private static Color Lighten(Color c, float k)
            => new Color(Mathf.Min(1f, c.r + k), Mathf.Min(1f, c.g + k), Mathf.Min(1f, c.b + k), c.a);

        private static Color Darken(Color c, float k)
            => new Color(Mathf.Max(0f, c.r - k), Mathf.Max(0f, c.g - k), Mathf.Max(0f, c.b - k), c.a);

        internal static GUIStyle LabelStyle { get { Ensure(); return _label; } }
        internal static GUIStyle BoldStyle { get { Ensure(); return _bold; } }
        /// <summary>粗体 + 换行：详情面板的歌名行等长文本用，滚动区里不换行
        /// 会按内容宽度撑出水平滚动条。</summary>
        internal static GUIStyle BoldWrapStyle { get { Ensure(); return _boldWrap; } }
        internal static GUIStyle SmallWrapStyle { get { Ensure(); return _smallWrap; } }
        internal static GUIStyle H2Style { get { Ensure(); return _h2; } }
        internal static GUIStyle NoteStyle { get { Ensure(); return _note; } }
        internal static GUIStyle SmallStyle { get { Ensure(); return _small; } }
        internal static GUIStyle ModernTitleStyle { get { Ensure(); return _modernTitle; } }
        internal static GUIStyle ModernDescStyle { get { Ensure(); return _modernDesc; } }
        internal static GUIStyle ModernSubtitleStyle { get { Ensure(); return _modernSubtitle; } }
        internal static GUIStyle ModernTabStyle { get { Ensure(); return _modernTab; } }
        internal static GUIStyle ModernTabOnStyle { get { Ensure(); return _modernTabOn; } }
        internal static GUIStyle ModernSegStyle { get { Ensure(); return _modernSeg; } }
        internal static GUIStyle ModernSegOnStyle { get { Ensure(); return _modernSegOn; } }
        internal static GUIStyle ButtonStyle { get { Ensure(); return _btn; } }
        internal static GUIStyle PrimaryButtonStyle { get { Ensure(); return _btnPrimary; } }
        /// <summary>压暗的按钮（页签未选中 / 下拉列表项）。</summary>
        internal static GUIStyle QuietButtonStyle { get { Ensure(); return _btnQuiet; } }
        /// <summary>强调色按钮（页签选中 / 正在等按键）。</summary>
        internal static GUIStyle AccentButtonStyle { get { Ensure(); return _btnAccent; } }

        // ── 原子绘制 ──────────────────────────────────────────

        internal static bool Hover(Rect r)
            => Event.current != null && r.Contains(Event.current.mousePosition);

        /// <summary>纯色填充。只在 Repaint 趟真的画。</summary>
        internal static void Fill(Rect r, Color c)
        {
            if (Event.current == null || Event.current.type != EventType.Repaint)
            {
                return;
            }
            Color old = GUI.color;
            // **必须显式乘 Tint**：下面这行是"覆盖"GUI.color，Dim() 设进去的
            // 压暗色会被整个盖掉，于是禁用态里自绘控件颜色照旧、只有内建控件
            // 变灰——一半灰一半亮比不置灰更像坏了。
            GUI.color = c * Tint;
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = old;
        }

        internal static void FillRounded(Rect rect, Color color, float radius)
        {
            if (Event.current == null || Event.current.type != EventType.Repaint || rect.width <= 0f || rect.height <= 0f)
                return;
            float corner = Mathf.Min(radius, Mathf.Min(rect.width, rect.height) * 0.5f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0f, color * Tint, 0f, corner);
        }

        /// <summary>四边描框（厚度 1px）。</summary>
        internal static void Frame(Rect r, Color c)
        {
            Fill(new Rect(r.x, r.y, r.width, 1f), c);
            Fill(new Rect(r.x, r.y + r.height - 1f, r.width, 1f), c);
            Fill(new Rect(r.x, r.y, 1f, r.height), c);
            Fill(new Rect(r.x + r.width - 1f, r.y, 1f, r.height), c);
        }

        /// <summary>画文字并临时染色。用 GUI.color 而不是改样式本身：
        /// Label 的最终颜色是 style.normal.textColor 与 GUI.color 的乘积，
        /// 所以同一个样式可以画不同颜色，不必为每种颜色建一个 GUIStyle。</summary>
        internal static void Text(Rect r, string s, Color c, GUIStyle st)
        {
            Color old = GUI.color;
            GUI.color = c * Tint;
            ShadowLabel(r, s, st);
            GUI.color = old;
        }

        internal static void ShadowLabel(Rect rect, string text, GUIStyle style)
        {
            GUIStyle shadow = ShadowStyle(style);
            if (shadow != null)
            {
                rect.x += 1f;
                rect.y += 1f;
                GUI.Label(rect, text, shadow);
                rect.x -= 1f;
                rect.y -= 1f;
            }
            GUI.Label(rect, text, style);
        }

        internal static void ShadowLayoutLabel(string text, GUIStyle style, params GUILayoutOption[] options)
        {
            var content = new GUIContent(text ?? string.Empty);
            Rect rect = GUILayoutUtility.GetRect(content, style, options);
            ShadowLabel(rect, text, style);
        }

        private static GUIStyle ShadowStyle(GUIStyle source)
        {
            if (source == null) return null;
            if (!TextShadowStyles.TryGetValue(source, out GUIStyle shadow))
            {
                shadow = new GUIStyle(source);
                TextShadowStyles.Add(source, shadow);
            }
            shadow.font = source.font;
            shadow.fontSize = source.fontSize;
            shadow.fontStyle = source.fontStyle;
            shadow.alignment = source.alignment;
            shadow.wordWrap = source.wordWrap;
            shadow.richText = source.richText;
            shadow.clipping = source.clipping;
            shadow.contentOffset = source.contentOffset;
            var color = new Color(0f, 0f, 0f, 0.48f);
            shadow.normal.textColor = color;
            shadow.hover.textColor = color;
            shadow.active.textColor = color;
            shadow.focused.textColor = color;
            shadow.onNormal.textColor = color;
            shadow.onHover.textColor = color;
            shadow.onActive.textColor = color;
            shadow.onFocused.textColor = color;
            return shadow;
        }

        /// <summary>一条 1px 分隔线，占一整行的布局高度。</summary>
        internal static void Divider()
        {
            if (ModernMode)
            {
                GUILayout.Space(8f);
                return;
            }
            Rect r = GUILayoutUtility.GetRect(1f, 1f, GUILayout.ExpandWidth(true));
            Fill(r, LineCol);
        }

        // ── 分组卡片 ──────────────────────────────────────────

        internal static void Section(string titleKey, Color accent, Action body, bool enabled = true)
        {
            Ensure();
            if (ModernMode && !OnGui.IsModernSectionVisible(titleKey))
                return;
            if (!ModernMode)
            {
                GUILayout.Space(12f);
                Rect head = GUILayoutUtility.GetRect(1f, 24f, GUILayout.ExpandWidth(true));
                Fill(new Rect(head.x + 14f, head.y + 11f, 3f, 3f), accent);
                Text(new Rect(head.x + 26f, head.y, head.width - 32f, head.height),
                    Loc.T(titleKey), TextCol, _h2);
            }
            else
            {
                // 二级页签已经是当前分组标题；再画 Section 标题就是玩家看到的重复。
                GUILayout.Space(8f);
            }

            GUILayout.BeginVertical(ModernMode ? _modernSection : _pad);
            try
            {
                // **标题条不压暗、内容压暗。** 标题是分组的名字，玩家要能读清
                // "这一组叫什么"才能理解自己为什么调不了；把标题也灰掉就变成
                // 一整块死掉的区域，看不出层级。
                Dim(!enabled, body);

            }
            finally
            {
                GUILayout.EndVertical();
            }
        }

        /// <summary>
        /// 二级分段页签。返回选中项；只负责交互与视觉，不持有页面状态。
        /// 二级页签是“文本 + 动画下划线”，不是整块按钮。
        /// </summary>
        internal static int SegmentTabs(string[] labels, int current, string key = null)
        {
            Ensure();
            if (labels == null || labels.Length == 0) return 0;
            // 顶栏 HandleDrag 会把标题栏内的 MouseDown 吃掉，但二级页签在
            // 标题栏之外；这里必须先于任何 Use 判断命中，否则点击只画 hover、
            // 状态不切换，看起来像“选择失效”。
            current = Mathf.Clamp(current, 0, labels.Length - 1);
            Rect row = GUILayoutUtility.GetRect(1f, 34f, GUILayout.ExpandWidth(true), GUILayout.Height(34f));
            Event e = Event.current;
            float x = row.x;
            int hit = -1;
            float selX = row.x, selW = 0f;
            Vector2 anim = Vector2.zero;
            bool hasAnim = key != null && _segmentAnim.TryGetValue(key, out anim);
            for (int i = 0; i < labels.Length; i++)
            {
                GUIStyle st = i == current ? _modernTabOn : _modernTab;
                float w = st.CalcSize(new GUIContent(labels[i])).x + 22f;
                Rect tab = new Rect(x, row.y, w, row.height);
                if (i == current) { selX = tab.x + 8f; selW = w - 16f; }
                if (e != null && e.type == EventType.MouseDown && e.button == 0 && tab.Contains(e.mousePosition))
                {
                    hit = i;
                    e.Use();
                }
                bool hov = e != null && e.type != EventType.Used && tab.Contains(e.mousePosition);
                ShadowLabel(tab, labels[i], hov && i != current ? _modernTabOn : st);
                x += w + 4f;
            }
            if (e != null && e.type == EventType.Repaint && selW > 0f)
            {
                if (!hasAnim) anim = new Vector2(selX, selW);
                anim.x = Mathf.Lerp(anim.x, selX, 1f - Mathf.Exp(-18f * Time.unscaledDeltaTime));
                anim.y = Mathf.Lerp(anim.y, selW, 1f - Mathf.Exp(-18f * Time.unscaledDeltaTime));
                if (key != null) _segmentAnim[key] = anim;
                Fill(new Rect(anim.x, row.yMax - 2f, anim.y, 2f), Accent);
            }
            return hit >= 0 ? hit : current;
        }

        /// <summary>二级页签条高度（独立窗口把这条从动画区搬出去时要留位）。</summary>
        internal const float SegmentTabsH = 34f;

        internal static void BeginModernRow()
        {
            Ensure();
            GUILayout.BeginVertical(_modernRow);
        }

        internal static bool FitsInlineOptions(string[] options)
        {
            if (options.Length < 2 || options.Length > 3) return false;
            float width = 0f;
            foreach (string option in options) width += ButtonW(option, ButtonStyle, 44f) + 4f;
            return width <= ModernDropdownW + 8f;
        }

        internal static float DropdownWidth(string[] options)
        {
            Ensure();
            float width = ModernDropdownListW;
            if (options != null)
            {
                for (int i = 0; i < options.Length; i++)
                {
                    if (!string.IsNullOrEmpty(options[i]))
                        width = Mathf.Max(width, _bold.CalcSize(new GUIContent(options[i])).x + 38f);
                }
            }
            return Mathf.Min(320f, Mathf.Ceil(width));
        }

        internal static float StepDropdownAnim(string key, bool open)
        {
            if (string.IsNullOrEmpty(key)) return open ? 1f : 0f;
            _dropdownAnim.TryGetValue(key, out float current);
            float target = open ? 1f : 0f;
            if (Event.current != null && Event.current.type == EventType.Layout)
            {
                float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0f, 0.05f);
                current = Mathf.MoveTowards(current, target, dt / 0.16f);
                if (open && current <= 0f) current = 0.04f;
                _dropdownAnim[key] = current;
            }
            else if (open && current <= 0f)
            {
                current = 0.04f;
                _dropdownAnim[key] = current;
            }
            return Mathf.SmoothStep(0f, 1f, current);
        }

        internal static bool DropdownTrigger(string text, float width, float anim)
        {
            Ensure();
            Rect r = GUILayoutUtility.GetRect(width, 32f, _btn, GUILayout.Width(width), GUILayout.Height(32f));
            bool hot = !IsDim && Hover(r);
            if (Event.current != null && Event.current.type == EventType.Repaint)
            {
                Color face = Color.Lerp(ControlFace, SelectionFace, anim * 0.85f);
                if (hot) face = Lighten(face, 0.10f);
                FillRounded(r, face, ControlRadius);
                Rect labelRect = new Rect(r.x + 12f, r.y, Mathf.Max(1f, r.width - 34f), r.height);
                Text(labelRect, text ?? "", Theme(AppearanceColor.Text), _label);
                Color chevronColor = Color.Lerp(Theme(AppearanceColor.Description), SettingsAccent,
                    Mathf.Max(anim, hot ? 0.65f : 0f));
                DrawDropdownChevron(r.xMax - 15f, r.center.y, anim, chevronColor);
            }
            return !IsDim && GUI.Button(r, GUIContent.none, GUIStyle.none);
        }

        private static void DrawDropdownChevron(float centerX, float centerY, float anim, Color color)
        {
            int index = Mathf.Clamp(Mathf.RoundToInt(anim * (_dropdownChevrons.Length - 1)), 0, _dropdownChevrons.Length - 1);
            var tex = _dropdownChevrons[index];
            if (tex == null)
            {
                const int size = 24, density = 2;
                float flip = 1f - 2f * (index / (float)(_dropdownChevrons.Length - 1));
                var pixels = new Color32[size * size];
                var tip = new Vector2(0f, -2f * flip);
                var leg = new Vector2(4f, 4f * flip);
                float lenSq = Mathf.Max(0.001f, leg.sqrMagnitude);
                for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = Mathf.Abs((x + 0.5f - size * 0.5f) / density);
                    float dy = (y + 0.5f - size * 0.5f) / density;
                    var pt = new Vector2(dx, dy);
                    float along = Mathf.Clamp01(Vector2.Dot(pt - tip, leg) / lenSq);
                    float dist = (pt - (tip + leg * along)).magnitude;
                    byte a = (byte)Mathf.RoundToInt(255f * Mathf.Clamp01((0.75f - dist) * density + 0.5f));
                    pixels[y * size + x] = new Color32(255, 255, 255, a);
                }
                tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
                {
                    hideFlags = HideFlags.HideAndDontSave,
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear,
                };
                tex.SetPixels32(pixels);
                tex.Apply(false, false);
                _dropdownChevrons[index] = tex;
            }
            Color prev = GUI.color;
            GUI.color = color * Tint;
            GUI.DrawTexture(new Rect(centerX - 6f, centerY - 6f, 12f, 12f), tex);
            GUI.color = prev;
        }

        internal static void BeginDropdownMenu(float width, float anim)
        {
            Ensure();
            _SavedDropdownColor = GUI.color;
            GUI.color = new Color(_SavedDropdownColor.r, _SavedDropdownColor.g, _SavedDropdownColor.b,
                _SavedDropdownColor.a * anim);
            GUILayout.BeginVertical(_dropdownMenu, GUILayout.Width(width));
        }

        internal static bool DropdownOption(string text, bool selected, float anim)
        {
            Ensure();
            float h = Mathf.Max(2f, Mathf.Round(28f * anim));
            Rect r = GUILayoutUtility.GetRect(1f, h, GUILayout.ExpandWidth(true), GUILayout.Height(h));
            bool hot = !IsDim && anim > 0.7f && Hover(r);
            if (Event.current != null && Event.current.type == EventType.Repaint)
            {
                Rect pill = new Rect(r.x + 2f, r.y + 1f, Mathf.Max(1f, r.width - 4f), Mathf.Max(1f, r.height - 2f));
                if (selected)
                {
                    Color sel = SelectionFace;
                    sel.a *= 0.85f * anim;
                    if (hot) sel = Lighten(sel, 0.08f);
                    FillRounded(pill, sel, ControlRadius - 2);
                    float barH = Mathf.Max(2f, 14f * anim);
                    Color barCol = SettingsAccent;
                    barCol.a *= anim;
                    Fill(new Rect(r.x + 6f, r.center.y - barH * 0.5f, 2f, barH), barCol);
                }
                else if (hot)
                {
                    FillRounded(pill, new Color(1f, 1f, 1f, 0.08f * anim), ControlRadius - 2);
                }
                Color ink = selected || hot ? Theme(AppearanceColor.Text) : Theme(AppearanceColor.Description);
                ink.a *= anim;
                Text(new Rect(r.x + 14f, r.y, Mathf.Max(1f, r.width - 20f), r.height),
                    text ?? "", ink, selected ? _bold : _label);
            }
            return !IsDim && GUI.Button(r, GUIContent.none, GUIStyle.none);
        }

        internal static void EndDropdownMenu()
        {
            GUILayout.EndVertical();
            GUI.color = _SavedDropdownColor;
        }

        internal static void EndModernRow()
        {
            GUILayout.EndVertical();
            GUILayout.Space(4f);
        }

        internal static Rect Snap(Rect r)
        {
            return new Rect(Mathf.Round(r.x), Mathf.Round(r.y),
                Mathf.Round(r.width), Mathf.Round(r.height));
        }

        /// <summary>在点击区域中央画平面开关，左右位置在单色配色下也能表达状态。</summary>
        internal static void SwitchAt(string key, Rect hitArea, bool on)
        {
            Ensure();
            if (Event.current == null || Event.current.type != EventType.Repaint) return;
            bool hot = GUI.enabled && !IsDim && Hover(hitArea);
            float target = on ? 1f : 0f;
            float t;
            if (!_switchAnim.TryGetValue(key, out t)) t = target;
            t = Mathf.MoveTowards(t, target, Time.unscaledDeltaTime * 8f);
            _switchAnim[key] = t;
            float k = Mathf.SmoothStep(0f, 1f, t);
            Rect track = Snap(new Rect(hitArea.center.x - SwitchWidth / 2f,
                hitArea.center.y - SwitchHeight / 2f, SwitchWidth, SwitchHeight));
            Color face = Color.Lerp(ControlFace, SelectionFace, k);
            FillRounded(track, hot ? Lighten(face, 0.12f) : face, track.height * 0.5f);

            const float inset = 3f;
            float diameter = track.height - 2f * inset;
            float x = Mathf.Lerp(track.x + inset, track.xMax - inset - diameter, k);
            Rect thumb = Snap(new Rect(x, track.y + inset, diameter, diameter));
            FillRounded(thumb, Color.Lerp(Theme(AppearanceColor.Description), SettingsAccent, k), diameter * 0.5f);
        }

        // ── 内嵌滚动区 ────────────────────────────────────────

        // 每个滚动区自己的位置，按 key 存。面板关掉再打开时停在原处，
        // 比每次弹回顶部更符合直觉。
        private static readonly Dictionary<string, Vector2> _scrollPos = new Dictionary<string, Vector2>();

        /// <summary>
        /// 固定高度的内层滚动区：内容超过 <paramref name="height"/> 之后在区内滚动，
        /// 不再把整页往下顶。
        ///
        /// <para><b>为什么需要。</b>UMM 窗口自带的滚动条管的是「整页」这一层；
        /// 某一张卡片自己长到一两千像素时，它只会让整页变得更长。回放列表就是
        /// 这种情况：几十行逐行铺开，列表下面的 Steam 云区块永远在屏幕之外。</para>
        ///
        /// <para><b>为什么位置要按 key 存。</b>滚动位置是逐帧状态，不保存就会在
        /// 每次重绘时弹回顶部。调用点都是静态方法，没有稳定对象可挂，所以用
        /// 字符串作身份。</para>
        ///
        /// <para>只有内容溢出的轴才显示滚动条，两根条都使用同一套缓存样式。</para>
        /// </summary>
        internal static void ScrollArea(string key, GUILayoutOption height, Action body)
        {
            Vector2 pos = _scrollPos.TryGetValue(key, out Vector2 saved) ? saved : Vector2.zero;
            using (UseScrollSkin())
                pos = GUILayout.BeginScrollView(pos, false, false, height);
            try
            {
                _scrollPos[key] = pos;
                body();
            }
            finally { GUILayout.EndScrollView(); }
        }

        /// <summary>一行"标签 + 说明"，用于把关键信息摆成表格状。</summary>
        internal static void KeyValue(string labelKey, string value, Color valueColor)
        {
            Ensure();
            if (ModernMode)
            {
                GUILayout.BeginVertical();
                ShadowLayoutLabel(Loc.T(labelKey), _modernDesc,
                    GUILayout.ExpandWidth(true));
                Color old = GUI.color;
                GUI.color = valueColor * Tint;
                ShadowLayoutLabel(value ?? "", _modernSubtitle,
                    GUILayout.ExpandWidth(true));
                GUI.color = old;
                GUILayout.EndVertical();
                GUILayout.Space(2f);
                return;
            }
            GUILayout.BeginHorizontal();
            ShadowLayoutLabel(Loc.T(labelKey), _label, GUILayout.Width(LabelW));
            Text(GUILayoutUtility.GetRect(1f, 20f, GUILayout.ExpandWidth(true)), value, valueColor, _label);
            GUILayout.EndHorizontal();
        }

        /// <summary>
        /// 一行可以点的文字（回放列表里的文件名）。
        ///
        /// <para><b>为什么不用 <c>GUILayout.Button</c>。</b>这颗按钮的语义是
        /// 「展开详情」，给它一块按钮底色会让它和同一行的「回放」「删除」抢
        /// 视觉权重——那两颗才是行动。所以外观保持纯文字，只补两件事：
        /// ① 悬停时变强调色（全页一致性：凡可点必须有 hover 反馈）；
        /// ② 悬停说明（这一页每颗控件都要能自我解释）。</para>
        ///
        /// <para><b>为什么用 <c>GUI.Button</c> 而不是自己判 <c>Event.current</c>。</b>
        /// 点击的判定要处理 Layout/Repaint 两趟、焦点、以及 UMM 那层 ScrollView
        /// 的事件拦截。自己判等于重写一遍 IMGUI 的点击语义，且必然在某一趟里
        /// 重复触发（一个点击删两份回放那种）。这里让 GUI.Button 负责命中，
        /// 只是把它的外观换成文字。</para>
        /// </summary>
        private static UnityEngine.TextCore.Text.FontAsset _dynamicAtlas;
        private static Font _dynamicAtlasFont;
        private static readonly HashSet<uint> _warmedGlyphs = new HashSet<uint>();
        private static readonly List<uint> _pendingGlyphs = new List<uint>();

        private static void WarmTextGlyphs(string text)
        {
            if (string.IsNullOrEmpty(text) || _font == null) return;
            if (_dynamicAtlasFont != _font)
            {
                _dynamicAtlasFont = _font;
                _dynamicAtlas = null;
                _warmedGlyphs.Clear();
                try
                {
                    foreach (var atlas in Resources.FindObjectsOfTypeAll<UnityEngine.TextCore.Text.FontAsset>())
                    {
                        if (atlas.atlasPopulationMode == UnityEngine.TextCore.Text.AtlasPopulationMode.Dynamic
                            && atlas.sourceFontFile == _font)
                        {
                            _dynamicAtlas = atlas;
                            break;
                        }
                    }
                }
                catch { }
            }
            if (_dynamicAtlas == null) return;
            _pendingGlyphs.Clear();
            for (int i = 0; i < text.Length; i++)
            {
                char hi = text[i];
                uint code;
                if (char.IsHighSurrogate(hi) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    code = (uint)char.ConvertToUtf32(hi, text[++i]);
                else if (!char.IsSurrogate(hi))
                    code = hi;
                else
                    continue;
                if (_warmedGlyphs.Add(code)) _pendingGlyphs.Add(code);
            }
            if (_pendingGlyphs.Count > 0)
            {
                try { _dynamicAtlas.TryAddCharacters(_pendingGlyphs.ToArray()); }
                catch { }
            }
        }

        internal static void ClickableLabel(string text, bool active, string tipKey, Action onClick,
            float height = 20f)
        {
            Ensure();
            Rect r = GUILayoutUtility.GetRect(1f, height, GUILayout.ExpandWidth(true),
                GUILayout.Height(height));
            Event e = Event.current;
            string scrollKey = OnGui.CurrentTab == 1 && OnGui.CurrentSubTab == 2
                ? "cloudReplayFiles" : "playback.files";
            if (e != null && e.type == EventType.Repaint && SettingsBodyHeight > 0f
                && _scrollPos.TryGetValue(scrollKey, out Vector2 scroll)
                && (r.yMax < scroll.y - 60f || r.y > scroll.y + SettingsBodyHeight + 60f))
            {
                GUI.Button(r, GUIContent.none, GUIStyle.none);
                return;
            }
            if (e != null && e.type == EventType.Repaint) WarmTextGlyphs(text);
            bool hot = r.Contains(e != null ? e.mousePosition : new Vector2(-1f, -1f));
            Tip(r, tipKey);
            Color old = GUI.color;
            if (hot) GUI.color = SettingsAccent * Tint;
            // active = 这一条正在展开：用粗体标出，否则展开后看不出是哪一行。
            GUIStyle st = active ? _bold : _label;
            if (GUI.Button(r, text, st))
            {
                GUI.color = old;
                if (onClick != null) onClick();
                return;
            }
            GUI.color = old;
        }

        /// <summary>
        /// 窄标签版「标签 + 值」，给**两列并排**的信息面板用（回放文件详情）。
        ///
        /// <para>为什么需要两个版本：<see cref="LabelW"/>=190 是按设置页那一列
        /// 长标签（「允许覆盖关卡」这类）定的；信息面板里标签都很短（「命中」
        /// 「时长」），用 190 会让一列吃掉三分之一宽度，两列就放不下。</para>
        /// </summary>
        internal const float LabelWNarrow = 104f;
        internal static void KeyValueNarrow(string labelKey, string value, Color valueColor)
        {
            Ensure();
            ShadowLayoutLabel(Loc.T(labelKey), _small, GUILayout.Width(LabelWNarrow), GUILayout.Height(20f));
            Text(GUILayoutUtility.GetRect(1f, 20f, GUILayout.ExpandWidth(true), GUILayout.Height(20f)),
                value ?? "", valueColor, _label);
        }

        /// <summary>
        /// 一枚"判定胶囊"：彩色底 + 白字，模拟游戏结算面板里的判定数字。
        ///
        /// <para>为什么要胶囊而不是纯文本染色：一行十几个判定挤在一起时，
        /// 每个数字自己一个色块远比"每个数字用不同颜色"醒目——游戏结算
        /// 面板就是一整排彩色圆角块（参考 DetailedResults.GenerateResults
        /// 的 Result()/ResultWithAuto() 输出）。圆角底来自 RoundedTex，
        /// 9-slice 不变形。</para>
        ///
        /// <para>背景色按 tone 压暗一档做底，前景白字——直接拿 tone 做文字色
        /// 在深色卡底上太暗（黄/绿都还行，蓝会看不清）。</para>
        /// </summary>
        /// <summary>
        /// 一段判定显示：**数字本身用档位色**（"完美 926"整串绿色），不是
        /// 白字压在彩色胶囊上——游戏结算面板就是数字直接染色（用户截图
        /// "完美 7704 中旋 1230" 那种）。名字+数字一起染，同一档一个颜色。
        /// </summary>
        internal static void JudgmentChip(string text, Color tone)
        {
            Ensure();
            var c = new GUIContent(text);
            Vector2 size = _small.CalcSize(c);
            // **高度必须比 lineHeight 多留几像素。** _small 的 clipping=Clip，
            // 行高只含基线度量、不含字形上下沿；直接用 lineHeight 当控件高度
            // 会把字的下半截裁掉——用户截图里那一排只剩上半个字就是这个。
            // 宽度 +2 同理，避免 CalcSize 的浮点舍入把最后一个字切掉。
            float w = Mathf.Ceil(size.x) + 2f;
            float h = Mathf.Max(18f, _small.lineHeight + 4f);
            Rect r = GUILayoutUtility.GetRect(w, h,
                GUILayout.Width(w), GUILayout.Height(h));
            if (Event.current == null || Event.current.type != EventType.Repaint) return;
            // 竖直居中的专用样式：直接复用 _small（UpperLeft/MiddleLeft）
            // 会在加高后的矩形里贴顶，下半截仍然靠外。
            if (_judge == null)
            {
                _judge = new GUIStyle(_small)
                {
                    alignment = TextAnchor.MiddleLeft,
                    clipping = TextClipping.Overflow,
                };
            }
            Text(r, text, tone, _judge);
        }

        private static GUIStyle _judge;

        /// <summary>一条进度条。total&lt;=0 时直接返回，避免 0/0 得到 NaN 宽度
        /// ——NaN 传给 GUI.DrawTexture 会抛 ArgumentException 打断整个 OnGUI，
        /// 而 UMM 对 OnGUI 异常的处理是"把整个设置面板收掉"。
        /// </summary>
        internal static void ProgressBar(float fill, string caption)
        {
            Ensure();
            Rect r = GUILayoutUtility.GetRect(1f, 18f, GUILayout.ExpandWidth(true));
            FillRounded(r, new Color(1f, 1f, 1f, 0.12f), r.height * 0.5f);
            float w = r.width * Mathf.Clamp01(fill);
            if (w > 0f)
            {
                FillRounded(new Rect(r.x, r.y, w, r.height), SettingsAccent, r.height * 0.5f);
            }
            if (!string.IsNullOrEmpty(caption))
            {
                Text(r, caption, TextCol, _smallC);
            }
        }

        /// <summary>
        /// 自绘圆形滑块。返回新值（与 <c>GUILayout.HorizontalSlider</c> 同语义）。
        ///
        /// **为什么不用原生 HorizontalSlider。** 它的轨道/滑块贴图来自
        /// <c>GUI.skin.horizontalSlider</c>，而 UMM 的 ScaleGUI 只改那个样式的
        /// <c>fixedHeight / border / padding / margin</c>，**从不换贴图**
        /// （UnityModManager.decompiled.cs:3511-3518）——所以它永远是 Unity 默认
        /// 那套圆头灰条，跟本页自绘的卡片/开关/输入框格格不入。这就是
        /// 「看起来还是原生控件」里最扎眼的一处。
        ///
        /// **交互必须自己处理**，不能只画不响应：原生控件那套 hotControl 语义
        /// （按下→抢占、拖动→跟随、松开→释放）要照搬，否则会出现"能看不能拖"
        /// 或"拖到一半跳出别的控件也跟着动"。
        ///
        /// 与原生版的一个行为差异：**点击轨道会直接跳到该位置**（原生也这样），
        /// 而不是只能拖滑块——轨道的命中区比滑块大得多，玩家直觉就是点哪到哪。
        /// </summary>
        private static float _sliderDragStartScreenX, _sliderDragStartK;
        private static readonly Dictionary<int, Vector2> _sliderAnim = new Dictionary<int, Vector2>();

        internal static float Slider(Rect track, float value, float min, float max, out bool sliderInput)
        {
            sliderInput = false;
            Ensure();
            if (Event.current == null || max <= min)
            {
                return value;
            }

            const float Thumb = 14f;
            int id = GUIUtility.GetControlID(FocusType.Passive);
            Event e = Event.current;
            // 轨道压成细条，滑块才是视觉主角；命中区仍用整块 track
            Rect bar = new Rect(track.x, track.center.y - 2f, track.width, 4f);
            float span = Mathf.Max(1f, bar.width - Thumb);
            float k = Mathf.Clamp01((value - min) / (max - min));

            // **禁用态：一个鼠标事件都不吃。**
            // 不能只靠"压暗"——画面上灰了但照着能拖动，玩家会以为"灰只是个
            // 错误提示"。这里连 e.Use() 都不做，让事件落空，滑块纹丝不动。
            // GetControlID 仍在上面取了：本来就没进 switch，不会抢占 hotControl。
            if (!IsDim && GUI.enabled)
            {
                float scaleX = GUI.matrix.m00 > 0.001f ? GUI.matrix.m00 : 1f;
                switch (e.GetTypeForControl(id))
                {
                    case EventType.MouseDown:
                        if (e.button == 0 && track.Contains(e.mousePosition))
                        {
                            GUIUtility.hotControl = id;
                            k = Mathf.Clamp01((e.mousePosition.x - bar.x - Thumb * 0.5f) / span);
                            _sliderDragStartScreenX = Input.mousePosition.x / scaleX;
                            _sliderDragStartK = k;
                            sliderInput = true;
                            e.Use();
                        }
                        break;
                    case EventType.MouseDrag:
                        if (GUIUtility.hotControl == id)
                        {
                            float curScreenX = Input.mousePosition.x / scaleX;
                            k = Mathf.Clamp01(_sliderDragStartK + (curScreenX - _sliderDragStartScreenX) / span);
                            sliderInput = true;
                            e.Use();
                        }
                        break;
                    case EventType.MouseUp:
                        if (GUIUtility.hotControl == id)
                        {
                            GUIUtility.hotControl = 0;
                            e.Use();
                        }
                        break;
                }
            }

            if (e.type == EventType.Repaint)
            {
                // 圆形滑块与胶囊轨道使用设置页自己的强调色，不借用 UMM 皮肤贴图。
                bool hot = !IsDim && (Hover(track) || GUIUtility.hotControl == id);
                bool dragging = !IsDim && GUIUtility.hotControl == id;
                _sliderAnim.TryGetValue(id, out Vector2 anim);
                float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0f, 0.05f);
                anim.x = Mathf.MoveTowards(anim.x, hot ? 1f : 0f, dt / 0.12f);
                anim.y = Mathf.MoveTowards(anim.y, dragging ? 1f : 0f, dt / 0.10f);
                _sliderAnim[id] = anim;
                float hoverEase = Mathf.SmoothStep(0f, 1f, anim.x);
                float dragEase = Mathf.SmoothStep(0f, 1f, anim.y);

                float center = bar.x + Thumb * 0.5f + span * k;
                float centerY = track.center.y;
                float railStart = bar.x + Thumb * 0.5f;
                float railEnd = bar.xMax - Thumb * 0.5f;
                DrawSliderCapsule(railStart, railEnd, centerY, 4f,
                    Color.Lerp(SliderTrack, hot ? SliderTrackHover : SliderTrack, hoverEase));
                DrawSliderCapsule(railStart, center, centerY, 4f, SettingsAccent);
                if (hoverEase > 0.001f)
                {
                    float haloSize = Mathf.Lerp(Thumb, 22f, hoverEase);
                    DrawSliderCircle(center, centerY, haloSize,
                        new Color(SettingsAccent.r, SettingsAccent.g, SettingsAccent.b, 0.20f * hoverEase));
                }
                float thumbSize = Mathf.Lerp(Thumb, 15.5f, hoverEase);
                DrawSliderCircle(center, centerY, thumbSize, SettingsAccent);
                float innerTarget = Mathf.Lerp(Mathf.Lerp(6f, 8f, hoverEase), 4.5f, dragEase);
                Color innerDot = SettingsAccent.grayscale > 0.45f
                    ? OnAccent : (hot ? SliderThumbHover : SliderThumb);
                DrawSliderCircle(center, centerY, innerTarget, innerDot);
            }

            return min + k * (max - min);
        }

        private static void DrawSliderCapsule(float start, float end, float centerY, float height, Color color)
        {
            if (end <= start || height <= 0f) return;
            FillRounded(new Rect(start, centerY - height * 0.5f, end - start, height), color, height * 0.5f);
        }

        private static void DrawSliderCircle(float centerX, float centerY, float size, Color color)
        {
            if (size <= 0f) return;
            Color previous = GUI.color;
            try
            {
                GUI.color = color * Tint;
                GUI.DrawTexture(new Rect(centerX - size * 0.5f, centerY - size * 0.5f, size, size),
                    RoundedTex.Get(32, 32, 16, Color.white), ScaleMode.StretchToFill, true);
            }
            finally { GUI.color = previous; }
        }

        // ── 按键标签组（多选） ─────────────────────────────────

        /// <summary>
        /// 一排可切换的按键标签，用于「特殊按键过滤」这类"从固定集合里多选"的场景。
        ///
        /// **为什么不用 <see cref="Switch"/> 逐行摆**：那组候选有 22 + 40 个，
        /// 逐行摆会占满好几屏，而这只是个很少调的开关集合——玩家要的是
        /// "一眼看完、点谁谁亮"。
        ///
        /// **为什么每行自己 GetRect 而不算格子**：IMGUI 的布局是流式的，
        /// 手动算 x/y 会在窗口缩放时错位。这里每行取一个满宽矩形，再把它
        /// 均分成 n 份，行高固定——缩放时自动跟着走。
        ///
        /// **禁用态**（父分组灰掉时）：整块压暗且点不动。与 Switch 同理，
        /// 自绘 + GUIStyle.none 必须自己拦 <c>GUI.Button</c>。
        /// </summary>
        /// <param name="names">候选键名（同时是显示文本与存储值）。</param>
        /// <param name="chosen">已选集合；本方法就地增删。</param>
        /// <param name="columns">每行几个。</param>
        /// <param name="onChanged">任一标签状态变化后回调（用于落盘）。</param>
        /// <param name="tipKey">可选：悬停说明的**标签键**（该键 + ".tip" 是文案）。
        /// 传空 = 不登记说明——只在"这组标签自解释"时才允许，特殊按键那种
        /// "Print/SysReq 到底是哪个键"的场景必须传。</param>
        /// <param name="enabled">父级是否可用（同 <see cref="Section"/> 的末参：
        /// 为假时整组压暗且点不动）。**必须传**——录制总开关关掉时补丁根本没挂载，
        /// 这时还能勾格子就是"能点但不生效"。</param>
        internal static void KeyChips(string[] names, HashSet<string> chosen, int columns,
            Action onChanged, bool enabled, string tipKey = null)
        {
            Ensure();
            if (names == null || names.Length == 0 || chosen == null) return;
            if (columns < 1) columns = 1;

            const float rowH = 26f;
            const float gap = 4f;

            // 走 Section 同一套压暗机制（Dim）。**不能只用局部 enabled 变量**：
            // 本方法是纯自绘的，Fill/Text 各自把颜色乘 Tint 才有压暗效果；
            // 少了 Dim 就变成"颜色照旧、只是点不动"，玩家会以为界面卡了。
            Dim(!enabled, () =>
            {
                for (int i = 0; i < names.Length; i += columns)
                {
                    int cols = Math.Min(columns, names.Length - i);
                    Rect row = GUILayoutUtility.GetRect(1f, rowH, GUILayout.ExpandWidth(true));
                    float cellW = (row.width - gap * (cols - 1)) / cols;

                    for (int j = 0; j < cols; j++)
                    {
                        string key = names[i + j];
                        Rect cell = new Rect(row.x + j * (cellW + gap), row.y, cellW, rowH);
                        bool on = chosen.Contains(key);

                        // 先画底与框，再叠文字——顺序反了文字会被盖掉。
                        bool hot = !IsDim && Hover(cell);
                        string chipKey = "chip." + key;
                        float target = on ? 1f : 0f;
                        if (!_switchAnim.TryGetValue(chipKey, out float chipT)) chipT = target;
                        if (Event.current != null && Event.current.type == EventType.Repaint)
                        {
                            chipT = Mathf.MoveTowards(chipT, target, Mathf.Clamp(Time.unscaledDeltaTime, 0f, 0.05f) / 0.14f);
                            _switchAnim[chipKey] = chipT;
                        }
                        float ease = Mathf.SmoothStep(0f, 1f, chipT);
                        Color baseFace = Color.Lerp(ControlFace, SettingsAccent, ease);
                        if (hot) baseFace = Lighten(baseFace, 0.10f);
                        FillRounded(cell, baseFace, ControlRadius - 2);
                        Color textCol = Color.Lerp(TextCol, OnAccent, ease);
                        Text(cell, key, textCol, _smallC);

                        // 说明按**格**登记（不是整组一条）：玩家悬停的是具体哪个键，
                        // 一条整组说明回答不了"Print 和 SysReq 有什么区别"。
                        if (!string.IsNullOrEmpty(tipKey))
                            Tip(cell, tipKey);

                        // 透明热区压在最上层接管点击；禁用态直接不建热区。
                        if (!IsDim && GUI.Button(cell, GUIContent.none, GUIStyle.none))
                        {
                            if (!chosen.Remove(key)) chosen.Add(key);
                            onChanged?.Invoke();
                        }
                    }
                    GUILayout.Space(gap);
                }
            });
        }

        // ── 徽章 / 标签 ───────────────────────────────────────

        /// <summary>
        /// 按文案实测宽度占一个徽章矩形。写死 46f 时俄语「Загружено」/西语
        /// 「Cargado」会被裁掉一截——徽章是短控件，但短文案也会随语言变长。
        /// 下限沿用调用处原来的宽度，中/英下视觉不变。
        /// </summary>
        internal static Rect BadgeRect(string s, float minWidth, float height)
        {
            Ensure();
            float w = Mathf.Max(minWidth, _smallC.CalcSize(new GUIContent(s)).x + 14f);
            return GUILayoutUtility.GetRect(w, height, GUILayout.Width(w), GUILayout.Height(height));
        }

        /// <summary>胶囊徽章：半透明底 + 同色描边 + 同色文字。</summary>
        internal static void Badge(Rect r, string s, Color c)
        {
            FillRounded(r, new Color(c.r, c.g, c.b, 0.22f), r.height * 0.5f);
            Text(r, s, c, _smallC);
        }

        /// <summary>品牌头：大标题 + 副标题 + 右侧徽章。</summary>
        internal static void Header(string title, string subtitle, string badge, Color badgeColor)
        {
            Ensure();
            Rect r = GUILayoutUtility.GetRect(1f, 52f, GUILayout.ExpandWidth(true));
            // 头区不铺成整块横幅，只留一条很淡的下边线；视觉重心交给页面本身。
            Fill(new Rect(r.x, r.y + r.height - 1f, r.width, 1f), LineCol);
            Text(new Rect(r.x + 4f, r.y + 5f, r.width - 210f, 28f), title, TextCol, _h1);
            Text(new Rect(r.x + 5f, r.y + 32f, r.width - 210f, 17f), subtitle, DimCol, _small);
            if (!string.IsNullOrEmpty(badge))
            {
                if (badgeColor == Color.clear)
                {
                    badgeColor = OkCol;
                }
                // 徽章宽度按文案实测、右缘对齐向左生长：状态文案是一整句话
                // （最长 22 个字 ≈ 240px），写死 122px 时文字会从胶囊两边溢出。
                // 与 BadgeRect 同一条教训（写死宽度总会在某门语言/某条文案上破）。
                // 上限挡窄窗口：徽章再往左长就会吃掉副标题，超上限时靠 Clip
                // 在胶囊内截断——极端窄窗下宁可截断，不许盖住别的字。
                float bw = Mathf.Max(40f, Mathf.Min(
                    r.width - 185f,
                    Mathf.Max(122f, _smallC.CalcSize(new GUIContent(badge)).x + 14f)));
                Rect b = new Rect(r.x + r.width - bw - 6f, r.y + 16f, bw, 20f);
                Badge(b, badge, badgeColor);
            }
        }

        // ── 控件 ──────────────────────────────────────────────

        /// <summary>
        /// 固定标签列的开关行，与全屏设置共用绘制和配色。
        /// </summary>
        internal static void Switch(string labelKey, bool value, Action<bool> onChange)
        {
            Ensure();
            GUILayout.BeginHorizontal();
            ShadowLayoutLabel(Loc.T(labelKey), _label, GUILayout.Width(LabelW));
            GUILayout.FlexibleSpace();
            Rect hitArea = GUILayoutUtility.GetRect(SwitchWidth + 16f, 32f,
                GUILayout.Width(SwitchWidth + 16f), GUILayout.Height(32f));
            bool clicked = !IsDim && GUI.Button(hitArea, GUIContent.none, GUIStyle.none);
            if (!IsDim)
            {
                Tip(RowHit(hitArea, LabelW), labelKey);
            }
            SwitchAt(labelKey, hitArea, value);
            GUILayout.EndHorizontal();
            if (clicked)
            {
                onChange?.Invoke(!value);
            }
        }

        // ── 悬浮说明（tooltip） ─────────────────────────────────
        //
        // **为什么必须集中到一处画。** IMGUI 只能按调用顺序画，而说明框要盖在
        // 别的控件之上、又不能把布局撑开——所以控件只"登记"自己这一行在哪，
        // 真正的绘制留到整页画完（<see cref="DrawTooltip"/>）再一次性做。
        //
        // **为什么不复用 UMM 的 tooltipBox。** 那是 UnityModManager 的内部字段，
        // 私有且没有公开的绘制入口（本文件开头那条注释记的就是这件事）。
        private static string _tipKey;

        /// <summary>每帧开头清一次：鼠标移开后说明必须消失，不能挂在上一帧的控件上。</summary>
        internal static void ResetTips()
        {
            _tipKey = null;
        }

        private static Rect RowHit(Rect ctrl, float labelW)
            => new Rect(ctrl.x - labelW, ctrl.y, labelW + ctrl.width, ctrl.height);

        // ── 按文案自适应宽度 ───────────────────────────────────
        //
        // **为什么必须有这条。** 按钮宽度原来都是写死的常量（110 / 150 / 70…），
        // 那套数字只在中文文案下刚好够用。换成英文立刻翻车：
        // 「Upload Config to Cloud」比 150px 宽得多，被截成「Jpload … Clouc」
        // （2026-10-27 用户截图）。14 张语言表里还有更长的——西语
        // 「Confirmar eliminación」、俄语「Подтвердить удаление」、
        // 波兰语「Potwierdź usunięcie」——所以��法只能是"按文案实测"，
        // 不能是"把那个数字调大"：调大只对当下这一种语言有效，
        // 下一张语言表照样裁。
        //
        // 下限沿用每个调用处原来写死的值（短文案下按钮不缩水、同一列仍整齐），
        // 上限**故意不设**：裁字比占宽更难用。
        internal static float ButtonW(string label, GUIStyle style, float minWidth)
        {
            Ensure();
            if (style == null || string.IsNullOrEmpty(label))
            {
                return minWidth;
            }
            // +2：CalcSize 给的是内容尺寸，浮点舍入会把最右一像素落到矩形外，
            // 表现为最后一个字母被切掉一条竖边。
            float w = style.CalcSize(new GUIContent(label)).x + 2f;
            return Mathf.Max(minWidth, Mathf.Ceil(w));
        }

        /// <summary>
        /// 同 <see cref="ButtonW"/>，直接占一个布局矩形。
        /// 用法与 <c>GUILayoutUtility.GetRect(w, h, GUILayout.Width(w), …)</c> 一致，
        /// 只是宽度由文案决定——留给需要 <c>Gui.Tip</c> 的按钮（它们必须拿到 Rect）。
        /// </summary>
        internal static Rect ButtonRect(string label, GUIStyle style, float minWidth, float height)
        {
            float w = ButtonW(label, style, minWidth);
            return GUILayoutUtility.GetRect(w, height, style ?? _btn, GUILayout.Width(w), GUILayout.Height(height));
        }

        internal static void Tip(Rect r, string labelKey)
        {
            if (string.IsNullOrEmpty(labelKey) || Event.current == null)
            {
                return;
            }
            if (!r.Contains(Event.current.mousePosition))
            {
                return;
            }
            _tipKey = labelKey;
        }

        /// <summary>
        /// 当前真正可画的矩形（我们所在窗口/滚动视口，而不是整块屏幕）。
        ///
        /// **为什么不能用 <c>Screen.width/height</c>。** UMM 是用 <c>GUI.Window</c>
        /// 把模组 OnGUI 回调起来的（<c>UnityModManager.UI::OnGUI</c> 里
        /// <c>GUILayout.Window(0, mWindowRect, WindowFunction, …)</c>），控件的
        /// 矩形、<c>Event.current.mousePosition</c> 与它交给我们的坐标系**全是
        /// 窗口内的局部坐标**；而 UMM 又把整个模组页包在自己的一层 ScrollView
        /// 里（见 OnGui.cs 类注释第 3 条）。拿屏幕尺寸当边界 ⇒
        /// 「窗口 700 宽、屏幕 1920 宽」时 `x + W > 1920 - 8` 恒不成立，
        /// 越界分支等于不存在，说明框直接画出面板右缘被裁掉。
        ///
        /// <c>GUIClip.visibleRect</c> 是 Unity 自己维护的**当前裁剪矩形**，
        /// 正好就是"这一时刻允许画到哪里"——它随 Window 与 ScrollView 一起变，
        /// 不需要我们去读任何私有字段、也不用假定窗口宽度。UMM 内部画 tooltip
        /// 时比的是 <c>mWindowRect.width</c>（私有字段），我们能拿到的等价信息
        /// 就是它。
        ///
        /// **取不到就退回 Screen。** 反射失败只会让边界重新变成"屏幕"，
        /// 也就是退回本缺陷修复前的行为——难看，但不会把说明框画到窗口外面去，
        /// 更不会让整个面板消失（OnGUI 抛异常 = UMM 收掉面板）。
        /// </summary>
        private static Rect Viewport()
        {
            if (_guiClipProp == null && !_guiClipProbed)
            {
                _guiClipProbed = true;
                try
                {
                    // GUIClip 是 **internal** 类型（UnityEngine.dll 里 IsPublic=False），
                    // 所以只能按名字找类型 + 取非公开静态属性。
                    Type t = Type.GetType("UnityEngine.GUIClip, UnityEngine.IMGUIModule")
                            ?? Type.GetType("UnityEngine.GUIClip, UnityEngine");
                    if (t != null)
                    {
                        _guiClipProp = t.GetProperty("visibleRect",
                            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    }
                }
                catch
                {
                    _guiClipProp = null;
                }
            }
            if (_guiClipProp != null)
            {
                try
                {
                    object v = _guiClipProp.GetValue(null, null);
                    if (v is Rect r && r.width > 0f && r.height > 0f)
                    {
                        return r;
                    }
                }
                catch
                {
                    // 运行时取不到（理论上不会有）：下面的兜底照样能画。
                }
            }
            return new Rect(0f, 0f, Screen.width, Screen.height);
        }

        /// <summary>
        /// 独立浮层把当前 GUI.Window 的客户区覆盖到这里。默认空 = UMM/屏幕
        /// 原有裁剪，不做任何额外假设；浮层退出时清空。
        /// </summary>
        internal static Rect? ViewportOverride;

        internal static Rect CurrentViewport
        {
            get
            {
                Rect clip = Viewport();
                if (ViewportOverride.HasValue
                    && (clip.width <= 0f || clip.width > ViewportOverride.Value.width))
                {
                    return ViewportOverride.Value;
                }
                return clip;
            }
        }

        private static PropertyInfo _guiClipProp;
        private static bool _guiClipProbed;
        private static float _tipAlpha;
        private static string _lastTipKey;

        /// <summary>
        /// 画当前登记的说明框。**必须在整页画完之后调用**（见 <see cref="Tip"/>）。
        ///
        /// 三处容易踩的点：
        /// ① 只在 Repaint 趟画——Layout 趟画的东西会被丢掉，文字测量还会算两遍；
        /// ② 宽度写死、高度按内容算（<c>CalcHeight</c>）。反过来（高度写死）会让
        ///    长句被裁掉半句，而它恰好是本项目最容易被忽略的缺陷形态；
        /// ③ 以鼠标为锚点（右下偏移），贴边时翻到指针左侧/上方。画到窗口外时
        ///    玩家看到的不是"说明没了"，而是"这一行没有说明"——两种现象分不开。
        /// </summary>
        internal static void DrawTooltip()
        {
            if (Event.current == null || Event.current.type != EventType.Repaint)
            {
                return;
            }
            if (_tipKey == null)
            {
                _tipAlpha = 0f;
                _lastTipKey = null;
                return;
            }
            string key = _tipKey + ".tip";
            string text = Loc.T(key);
            // Loc.T 查不到时返回键名本身：那是"没写说明"，不是说明内容
            if (string.IsNullOrEmpty(text) || text == key)
            {
                _tipAlpha = 0f;
                _lastTipKey = null;
                return;
            }
            if (_lastTipKey != _tipKey)
            {
                _lastTipKey = _tipKey;
                _tipAlpha = Mathf.Min(_tipAlpha, 0.35f);
            }
            _tipAlpha = Mathf.MoveTowards(_tipAlpha, 1f, Mathf.Clamp(Time.unscaledDeltaTime, 0f, 0.05f) / 0.12f);
            float ease = Mathf.SmoothStep(0f, 1f, _tipAlpha);

            Ensure();
            Rect view = CurrentViewport;
            // **宽度仍由常量给上限**（跟着内容走会让长说明撑满整行），
            // 只是再夹到可视区内：窗口窄于 320+边距时，写死的宽度会顶出
            // 右缘——与"位置越界"是同一个坏结果，只是原因在宽度。
            const float W = 320f;
            float w = Mathf.Min(W, view.width - 16f);
            if (w < 80f)
            {
                return;   // 窄到放不下一句说明：宁可不弹，也不画一条挤烂的字
            }
            const float PadX = 10f;
            const float PadY = 8f;
            float inner = w - PadX * 2f;
            var content = new GUIContent(text);
            float h = _tipStyle.CalcHeight(content, inner) + PadY * 2f;

            Vector2 mouse = Event.current.mousePosition;
            float x = mouse.x + 20f;      // 右下偏移：别让框压在指针底下
            float y = mouse.y + 20f;
            if (x + w > view.xMax - 8f)
            {
                x = mouse.x - w - 8f;     // 右边放不下：翻到指针左侧
            }
            if (y + h > view.yMax - 8f)
            {
                y = mouse.y - h - 8f;     // 下边放不下：翻到指针上方
            }
            // 四边都夹进可视区：上面两次翻折只管"优先方向"，窗口窄/矮到
            // 两边都放不下时仍可能越界。这里宁可盖住指针，也不画出窗口。
            x = Mathf.Clamp(x, view.xMin + 8f,
                Mathf.Max(view.xMin + 8f, view.xMax - w - 8f));
            y = Mathf.Clamp(y, view.yMin + 8f,
                Mathf.Max(view.yMin + 8f, view.yMax - h - 8f));

            Rect box = new Rect(x, y + (1f - ease) * 4f, w, h);
            // 底色近乎不透明：说明框盖在别的行文字上，半透明会让两层字叠起来
            Color borderCol = TipBorder;
            borderCol.a *= ease;
            Color bgCol = TipBg;
            bgCol.a *= ease;
            Color textCol = TextCol;
            textCol.a *= ease;
            FillRounded(box, borderCol, ControlRadius);
            FillRounded(new Rect(box.x + 1f, box.y + 1f, box.width - 2f, box.height - 2f), bgCol, ControlRadius - 1f);
            Text(new Rect(box.x + PadX, box.y + PadY, inner, h - PadY * 2f),
                text, textCol, _tipStyle);
        }
    }
}
