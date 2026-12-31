using System;
using System.Collections.Generic;
using System.Reflection;
using SpectreReplay.Features.VideoRender;
using UnityEngine;
using UnityEngine.TextCore.Text;

namespace SpectreReplay.Ui
{
    /// <summary>游戏内设置，支持全屏与浮动窗口。业务页、文本草稿与 UMM 入口共用状态。</summary>
    internal sealed class ModernSettingsWindow : MonoBehaviour
    {
        private static ModernSettingsWindow _instance;
        private static bool _open, _closing;
        internal static bool IsOpen => _open;
        internal static bool IsClosing => _closing;
        private static Color Ink => Gui.Theme(AppearanceColor.Text);
        private static Color Quiet => Gui.Theme(AppearanceColor.Description);
        private static Color Accent => Gui.SettingsAccent;
        private static readonly Color HoverFill = new Color(1f, 1f, 1f, 0.08f);
        private static Color Scrim => Gui.Theme(AppearanceColor.Backdrop);
        // 正文容器只做一层轻薄的玻璃分隔。直接使用配色里的 Panel alpha
        // 会在模糊背景上压出一整块接近纯黑的矩形，反而盖掉窗口的层次。
        private static Color Panel
        {
            get
            {
                Color color = Gui.Theme(AppearanceColor.Panel);
                color.a *= 0.55f;
                return color;
            }
        }
        private const float Gap = 8f;
        private const float SubRow = 40f;
        private const float MenuSlide = 8f;
        private const float MenuDuration = 0.22f;
        private float _show, _pageT, _detailFrom;
        private bool _followDetailRow;

        private float DetailReveal => Mathf.SmoothStep(_detailFrom, 1f, _pageT);
        private Vector2 _bodyScroll;
        private bool _presented;
        private double _lastFadeTime;
        private bool _returnToHost;
        private bool _closeForRender;
        private bool _escapeHeld;
        private RenderTexture _glass;
        private RenderTexture _windowGlass;
        private GUISkin _textSkin, _hostSkin;
        private Font _textFont;
        private SystemLanguage? _textLanguage;
        private bool _warmGlyphs;
        private Rect _windowRect;
        private Rect _panelRect;
        private const float DefaultWindowWidth = 960f, DefaultWindowHeight = 590f;
        private const float MinimumWindowWidth = 680f, MinimumWindowHeight = 480f;
        private const float WindowMargin = 8f, TitleHeight = 40f, ResizeSize = 28f;
        private bool _windowed, _resizeWindow;
        private int _windowGestureControl;
        private int _windowGestureDiagnosticCount;
        private float _scale;
        private int _layoutScreenWidth, _layoutScreenHeight;
        private Vector2 _gestureMouse;
        private Vector2 _resizeStart;
        private GUIStyle _heading, _nav, _selected, _caption, _subtab, _subtabHover;
        private GUIStyle _windowShadowStyle;
        private GUIStyle _treeLabel;
        private float _navRailY = -1f;
        private float _treeRootRailY = -1f, _treeLeafRailY = -1f, _treeLeafRailX = -1f;
        private float _subRailX = -1f, _subRailW = -1f, _subRailY = -1f;
        private int _subRailTab = -1;
        private readonly Dictionary<string, Texture2D> _menuIcons = new Dictionary<string, Texture2D>();
        private const float DisclosureSize = 12f;
        private const int DisclosureSteps = 24;
        private const int WindowGestureDiagnosticLimit = 24;
        private readonly Texture2D[] _disclosureFrames = new Texture2D[DisclosureSteps + 1];
        private readonly Dictionary<int, int> _lastSubTabs = new Dictionary<int, int>();
        private readonly HashSet<SettingsMenuNode> _expanded = new HashSet<SettingsMenuNode>();
        private readonly Dictionary<SettingsMenuNode, float> _expandProgress = new Dictionary<SettingsMenuNode, float>();
        private readonly List<SettingsMenuNode.Row> _menuRows = new List<SettingsMenuNode.Row>();
        private readonly List<float> _rowHeights = new List<float>();
        private Vector2 _navScroll;
        private bool _autoScrollSelection;
        private int _navPage = -1, _navLeaf = -1;

        internal static void Ensure()
        {
            if (_instance != null) return;
            var go = new GameObject("SpectreReplay.ModernSettings");
            try
            {
                DontDestroyOnLoad(go);
                _instance = go.AddComponent<ModernSettingsWindow>();
            }
            catch { Destroy(go); throw; }
        }

        internal static void Toggle() => _instance?.SetOpen(!_open || _closing);
        internal static void Close() => _instance?.SetOpen(false);
        internal static void CloseForRender()
        {
            // Same-frame Repaint must skip the window before a whole-screen frame can sample it.
            if (_instance != null && (_open || _closing)) _instance._closeForRender = true;
        }

        internal static void OpenFromHost()
        {
            var host = Main.Loader;
            if (_instance == null || host == null || !host.HasNativeSettingsWindow
                || !host.NativeSettingsWindowOpen) return;
            _instance.SetOpen(true);
        }

        internal static void Destroy()
        {
            if (_instance == null) return;
            var go = _instance.gameObject;
            go.SetActive(false);
            Destroy(go);
            ResetWindowState();
        }

        private void OnDisable()
        {
            UiStartupTiming.Reset();
            EndWindowGesture();
            foreach (var icon in _menuIcons.Values)
                if (icon != null) Destroy(icon);
            _menuIcons.Clear();
            for (int i = 0; i < _disclosureFrames.Length; i++)
            {
                if (_disclosureFrames[i] != null) Destroy(_disclosureFrames[i]);
                _disclosureFrames[i] = null;
            }
            Gui.ReleaseScrollSkin();
            if (_textSkin != null) Destroy(_textSkin);
            _textSkin = _hostSkin = null;
            _textFont = null;
            _textLanguage = null;
            _prepared = false;
        }

        private static void ResetWindowState()
        {
            _instance = null;
            _open = _closing = false;
            OnGui.CancelPendingInteraction();
            Gui.ViewportOverride = null;
            UiInputBlock.Clear();
            UiInputBlock.Destroy();
        }

        private void OnDestroy()
        {
            if (_instance == this) ResetWindowState();
            ReleaseGlass();
        }

        private void SetOpen(bool open)
        {
            if (open)
            {
                if (_open || VideoRender.CapturesWholeScreen) return;
                UiStartupTiming.Begin(Time.frameCount);
                long openStarted = UiStartupTiming.Start();
                var host = Main.Loader;
                if (host != null && host.HasNativeSettingsWindow && host.NativeSettingsWindowOpen)
                {
                    host.SetNativeSettingsWindowOpen(false);
                    _returnToHost = true;
                }
                _open = true;
                _escapeHeld = false;
                if (!_closing) OnGui.RefreshForModernWindow();
                _closing = false;
                if (!_followDetailRow) _pageT = 1f;
                _windowed = AppearanceSettings.Windowed;
                PrepareWindowLayout();
                LogWindowOpened();
                long inputStarted = UiStartupTiming.Start();
                BlockScreen();
                UiStartupTiming.End(UiStartupTiming.Phase.InputBlock, inputStarted);
                UiStartupTiming.End(UiStartupTiming.Phase.Open, openStarted);
            }
            else if (_open)
            {
                _open = false;
                _closing = true;
                EndWindowGesture();
                OnGui.CancelPendingInteraction();
                UiInputBlock.Clear();
            }
            else return;
            _lastFadeTime = Time.realtimeSinceStartupAsDouble;
        }

        private void BlockScreen()
        {
            UiInputBlock.Place(_windowed
                ? new Rect(_panelRect.x * _scale, _panelRect.y * _scale,
                    _panelRect.width * _scale, _panelRect.height * _scale)
                : new Rect(0f, 0f, Screen.width, Screen.height));
        }

        private static Rect FloatingRect(Rect viewport, float x, float y, float width, float height)
        {
            if (float.IsNaN(width) || float.IsInfinity(width)) width = DefaultWindowWidth;
            if (float.IsNaN(height) || float.IsInfinity(height)) height = DefaultWindowHeight;
            if (float.IsNaN(x) || float.IsInfinity(x)) x = -1f;
            if (float.IsNaN(y) || float.IsInfinity(y)) y = -1f;
            float availableWidth = viewport.width - 2f * WindowMargin;
            float availableHeight = viewport.height - 2f * WindowMargin;
            width = Mathf.Clamp(width > 0f ? width : DefaultWindowWidth, MinimumWindowWidth, availableWidth);
            height = Mathf.Clamp(height > 0f ? height : DefaultWindowHeight, MinimumWindowHeight, availableHeight);
            x = x >= 0f ? x : (viewport.width - width) / 2f;
            y = y >= 0f ? y : (viewport.height - height) / 2f;
            return new Rect(
                Mathf.Clamp(x, WindowMargin, viewport.width - width - WindowMargin),
                Mathf.Clamp(y, WindowMargin, viewport.height - height - WindowMargin),
                width, height);
        }

        private static Rect ResizeGrip(Rect area)
            => new Rect(area.xMax - ResizeSize - 3f, area.yMax - ResizeSize - 3f,
                ResizeSize + 3f, ResizeSize + 3f);

        private void HandleWindowGesture(Rect area)
        {
            int control = GUIUtility.GetControlID(FocusType.Passive);
            if (!_open || !GUI.enabled) return;
            var e = Event.current;
            bool mouseEvent = e.type == EventType.MouseDown || e.type == EventType.MouseDrag || e.type == EventType.MouseUp;
            if (mouseEvent)
            {
                LogWindowGestureDiagnostic("window callback event=" + e.type + "/" + e.rawType
                    + " button=" + e.button + " local=" + e.mousePosition + " area=" + area
                    + " control=" + control + " capture=" + _windowGestureControl
                    + " hot=" + GUIUtility.hotControl + " mode=" + (_windowed ? "windowed" : "fullscreen"));
            }
            if (e.button != 0) return;

            // Unity marks a release outside GUI.Window as Ignore while retaining MouseUp.
            if (e.type == EventType.Ignore && e.rawType == EventType.MouseUp
                && _windowGestureControl != 0 && GUIUtility.hotControl == _windowGestureControl)
            {
                MoveWindowGesture(e.mousePosition - _gestureMouse);
                EndWindowGesture();
                e.Use();
                return;
            }

            if (e.type == EventType.MouseDown && _windowGestureControl == 0)
            {
                var title = new Rect(0f, 0f, area.width - TitleHeight - Gap, TitleHeight + Gap * 2f);
                bool resize = ResizeGrip(area).Contains(e.mousePosition);
                bool drag = title.Contains(e.mousePosition);
                if (!resize && !drag) return;
                OnGui.CommitText();
                OnGui.CancelPendingInteraction(keepRecording: true);
                _resizeWindow = resize;
                _gestureMouse = e.mousePosition;
                _resizeStart = area.size;
                _windowGestureControl = control;
                GUIUtility.hotControl = control;
                LogWindowGestureDiagnostic("gesture started kind=" + (resize ? "resize" : "move")
                    + " title=" + drag + " local=" + e.mousePosition
                    + " control=" + control + " hot=" + GUIUtility.hotControl);
            }
            else
            {
                if (_windowGestureControl != control || GUIUtility.hotControl != control) return;
                if (e.type != EventType.MouseDrag && e.type != EventType.MouseUp) return;
                MoveWindowGesture(e.mousePosition - _gestureMouse);
                if (e.type == EventType.MouseUp) EndWindowGesture();
            }
            e.Use();
        }

        private void MoveWindowGesture(Vector2 delta)
        {
            if (_resizeWindow)
            {
                // 左上角固定，局部位移始终相对按下时的尺寸。
                float width = Mathf.Clamp(_resizeStart.x + delta.x, MinimumWindowWidth, _windowRect.width - _panelRect.x - WindowMargin);
                float height = Mathf.Clamp(_resizeStart.y + delta.y, MinimumWindowHeight, _windowRect.height - _panelRect.y - WindowMargin);
                if (width == _panelRect.width && height == _panelRect.height) return;
                Settings.WindowX = _panelRect.x;
                Settings.WindowY = _panelRect.y;
                Settings.WindowWOverride = width;
                Settings.WindowHOverride = height;
            }
            else
            {
                // 窗口移动后，Unity 会更新局部坐标原点。用当前窗口位置加位移，
                // 并在写配置前夹住负坐标，避免把它当成「未设置，居中」。
                float x = Mathf.Clamp(_panelRect.x + delta.x, WindowMargin, _windowRect.width - _panelRect.width - WindowMargin);
                float y = Mathf.Clamp(_panelRect.y + delta.y, WindowMargin, _windowRect.height - _panelRect.height - WindowMargin);
                if (x == _panelRect.x && y == _panelRect.y) return;
                Settings.WindowX = x;
                Settings.WindowY = y;
            }
            Settings.ConfigSavePending = true;
        }

        private void EndWindowGesture()
        {
            if (_windowGestureControl == 0) return;
            LogWindowGestureDiagnostic("gesture ended kind=" + (_resizeWindow ? "resize" : "move")
                + " control=" + _windowGestureControl + " hot=" + GUIUtility.hotControl
                + " pendingSave=" + Settings.ConfigSavePending);
            if (GUIUtility.hotControl == _windowGestureControl) GUIUtility.hotControl = 0;
            _windowGestureControl = 0;
            if (Settings.ConfigSavePending) Settings.CommitSafe();
        }

        private void OnApplicationFocus(bool focused)
        {
            if (!focused) EndWindowGesture();
        }

        private void Update()
        {
            if (_instance != this) return;
            string startup = UiStartupTiming.Collect(Time.frameCount);
            if (startup != null) Debug.Log(startup);
            LogPhysicalPointerOnUpdate();
            if (_closeForRender || ((_open || _closing) && VideoRender.CapturesWholeScreen))
            {
                SetOpen(false);
                _show = 0f;
                _closeForRender = false;
            }
            else if (OnGui.CapturingTarget == 0
                && (!_open || !TextField.IsEditing || Settings.WindowButton == (int)KeyCode.Insert
                    || (Settings.WindowButton >= (int)KeyCode.F1 && Settings.WindowButton <= (int)KeyCode.F15))
                && Input.GetKeyDown((KeyCode)Settings.WindowButton)) Toggle();
            if (Input.GetKeyUp(KeyCode.Escape) || !Application.isFocused) _escapeHeld = false;
            if (!_open && !_closing)
            {
                // The host may close its settings window on Escape. Wait for that key-up before restoring it.
                if (_returnToHost && !VideoRender.Active && !VideoRender.CpuRetryPending
                    && !Input.GetKey(KeyCode.Escape) && !Input.GetKeyUp(KeyCode.Escape))
                {
                    _returnToHost = false;
                    var host = Main.Loader;
                    if (host != null && host.HasNativeSettingsWindow && !host.NativeSettingsWindowOpen)
                        host.SetNativeSettingsWindowOpen(true);
                }
                return;
            }
            AdvanceWindowFade(Time.realtimeSinceStartupAsDouble);
            AdvanceNavigation();
            if (_closing && _show == 0f) FinishClose();
        }

        private void LogPhysicalPointerOnUpdate()
        {
            if (_open && _windowed && Input.GetMouseButtonDown(0))
                LogWindowGestureDiagnostic("Update saw left-button down input=" + Input.mousePosition
                    + " screen=" + Screen.width + "x" + Screen.height + " scale=" + _scale.ToString("R")
                    + " panel=" + _panelRect + " capture=" + _windowGestureControl
                    + " hot=" + GUIUtility.hotControl);
        }

        private void LogRootPointerEvent()
        {
            if (!_open || !_windowed) return;
            var e = Event.current;
            if (e.type != EventType.MouseDown && e.type != EventType.MouseDrag && e.type != EventType.MouseUp
                && e.rawType != EventType.MouseDown && e.rawType != EventType.MouseDrag && e.rawType != EventType.MouseUp) return;
            LogWindowGestureDiagnostic("root OnGUI event=" + e.type + "/" + e.rawType
                + " mouse=" + e.mousePosition + " screen=" + Screen.width + "x" + Screen.height
                + " panel=" + _panelRect + " scale=" + _scale.ToString("R")
                + " capture=" + _windowGestureControl + " hot=" + GUIUtility.hotControl);
        }

        private void LogWindowGestureDiagnostic(string detail)
        {
            if (_windowGestureDiagnosticCount >= WindowGestureDiagnosticLimit) return;
            _windowGestureDiagnosticCount++;
            Debug.Log("[SpectreReplay] window gesture mvid="
                + GetType().Assembly.ManifestModule.ModuleVersionId + " " + detail);
        }

        private void LogWindowOpened()
        {
            _windowGestureDiagnosticCount = 0;
            LogWindowGestureDiagnostic("settings window opened mode=" + (_windowed ? "windowed" : "fullscreen")
                + " screen=" + Screen.width + "x" + Screen.height + " scale=" + _scale.ToString("R")
                + " panel=" + _panelRect);
        }

        private void FinishClose()
        {
            _closing = false;
            _presented = false;
            ReleaseGlass();
            OnGui.FlushConfig(onlyPending: true);
        }

        private void AdvanceWindowFade(double now)
        {
            if (!_closing && _show >= 1f) return;
            float elapsed = (float)(now - _lastFadeTime);
            _lastFadeTime = now;
            _show = Mathf.MoveTowards(_show, _open ? 1f : 0f, elapsed / (_open ? 0.18f : 0.14f));
        }

        private GUISkin WindowSkin(GUISkin host)
        {
            if (!RDString.initialized) return host;
            var language = RDString.language;
            if (Loc.CurrentLanguage == "zh") language = SystemLanguage.ChineseSimplified;
            else if (Loc.CurrentLanguage == "zh-t") language = SystemLanguage.ChineseTraditional;
            else if (Loc.CurrentLanguage == "ja") language = SystemLanguage.Japanese;
            else if (Loc.CurrentLanguage == "ko") language = SystemLanguage.Korean;
            else if (!RDString.isCJK) language = SystemLanguage.ChineseSimplified;
            if (_textLanguage != language)
            {
                _textLanguage = language;
                // 沿用游戏编辑器的本地化正文字体（见 RDString.LoadLevelEditorFonts），
                // 只取普通字重的源字体，不修改游戏或其他模组的后备字体表。
                string code = language == SystemLanguage.Chinese ? "ChineseSimplified" : language.ToString();
                long fontStarted = UiStartupTiming.Start();
                var asset = Resources.Load<TMPro.TMP_FontAsset>($"SourceHanSans/{code}/{code}-Normal");
                UiStartupTiming.End(UiStartupTiming.Phase.FontAsset, fontStarted);
                _textFont = asset == null ? null : asset.sourceFontFile;
                _warmGlyphs = _textFont != null;
            }
            if (_textFont == null || _textFont == host.font) return host;
            if (_textSkin == null || _hostSkin != host)
            {
                if (_textSkin != null) Destroy(_textSkin);
                _textSkin = Instantiate(host);
                _textSkin.hideFlags = HideFlags.HideAndDontSave;
                _hostSkin = host;
            }
            if (_textSkin.font != _textFont) _textSkin.font = _textFont;
            return _textSkin;
        }

        private bool _prepared;

        // 首次测量文字会创建 TextCore 动态图集。在进入选关界面时准备初始页面，
        // 不执行任何设置控件或按键处理。直接进关、提前打开仍由正常开窗路径加载。
        private void PrepareFirstLayout()
        {
            if (Event.current.type != EventType.Layout || !RDString.initialized || scnLevelSelect.instance == null
                || SpectreState.is_playing || SpectreState.is_recording || VideoRender.Active) return;
            _prepared = true;
            var host = GUI.skin;
            try
            {
                Loc.RefreshLanguage();
                var skin = WindowSkin(host);
                if (_textFont == null)
                {
                    _textLanguage = null;
                    return;
                }
                if (skin != host) GUI.skin = skin;
                Gui.ModernTitleStyle.CalcSize(new GUIContent(Loc.T("ui.settings.title")));
                WarmVisibleGlyphs(InitialGlyphs());
            }
            catch (Exception ex)
            {
                _textLanguage = null;
                Debug.LogWarning("[SpectreReplay] Settings resources: " + ex.Message);
            }
            finally { if (GUI.skin != host) GUI.skin = host; }
        }

        private static HashSet<uint> InitialGlyphs()
        {
            var glyphs = new HashSet<uint>();
            void Collect(string text)
            {
                foreach (char c in text)
                    if (!char.IsControl(c) && !char.IsSurrogate(c)) glyphs.Add(c);
            }
            foreach (var page in OnGui.Menu) Collect(Loc.T(page.Key));
            foreach (var section in OnGui.Menu[0].LeafKeys()) Collect(Loc.T(section));
            Collect(Loc.T("ui.modern.hint"));
            Collect(Loc.T("record.asyncinput.off"));
            Collect(Loc.T("replay.mirror"));
            Collect(Loc.T("replay.mirror.tip"));
            Collect(Loc.Brand + " v0123456789./:×");
            if (LocData.Languages.TryGetValue(Loc.CurrentLanguage, out var language))
                foreach (var pair in language)
                {
                    if (!pair.Key.StartsWith("record.", StringComparison.Ordinal)) continue;
                    int dot = pair.Key.IndexOf('.', "record.".Length);
                    if (dot < 0 || pair.Key.Substring(dot) == ".tip")
                        Collect(pair.Value);
                }
            return glyphs;
        }

        private void OnGUI()
        {
            if (_closeForRender || VideoRender.CapturesWholeScreen) return;
            if (!_open && !_closing)
            {
                if (!_prepared) PrepareFirstLayout();
                return;
            }
            _prepared = true;
            LogRootPointerEvent();
            bool startupRepaint = Event.current.type == EventType.Repaint;
            var startupPhase = startupRepaint ? UiStartupTiming.Phase.Repaint : UiStartupTiming.Phase.Layout;
            long drawStarted = UiStartupTiming.Start();
            long backdropStarted = startupRepaint ? UiStartupTiming.Start() : 0;
            if (Event.current.type == EventType.Repaint) _glass = LiveBackdrop.Capture();
            UiStartupTiming.End(UiStartupTiming.Phase.Background, backdropStarted);
            if (_open && Event.current.type == EventType.Layout && _windowed != AppearanceSettings.Windowed)
            {
                _windowed = AppearanceSettings.Windowed;
                EndWindowGesture();
            }
            PrepareWindowLayout();
            if (_scale <= 0f) return;
            var matrix = GUI.matrix;
            var color = GUI.color;
            var skin = GUI.skin;
            bool enabled = GUI.enabled;
            float previousOpacity = Gui.WindowOpacity;
            try
            {
                GUI.matrix = Matrix4x4.Scale(new Vector3(_scale, _scale, 1f));
                float opacity = Mathf.SmoothStep(0f, 1f, _show);
                Gui.WindowOpacity = opacity;
                GUI.enabled = enabled && (_open || Event.current.type == EventType.Repaint);
                if (!_windowed && Event.current.type == EventType.Repaint)
                {
                    // 只呈现一个时间点。透明度用于面板和控件，背景中的运动物体不会出现两次。
                    GUI.color = Color.white;
                    if (_glass != null) GUI.DrawTexture(_windowRect, _glass, ScaleMode.StretchToFill, false);
                    Gui.Fill(_windowRect, Scrim);
                }
                else if (_windowed && Event.current.type == EventType.Repaint)
                {
                    DrawWindowShadow(opacity);
                }
                GUI.color = Gui.Tint;
                if (!_windowed)
                    GUI.matrix *= Matrix4x4.Translate(new Vector3(0f, (1f - opacity) * 18f, 0f));
                var e = Event.current;
                bool escapeDown = _open && e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape;
                long skinStarted = UiStartupTiming.Start();
                var textSkin = WindowSkin(skin);
                UiStartupTiming.End(UiStartupTiming.Phase.FontSkin, skinStarted);
                if (textSkin != skin) GUI.skin = textSkin;
                GUI.Window(0x53524D, _panelRect, DrawFadingWindow, GUIContent.none, GUIStyle.none);
                if (startupRepaint) UiStartupTiming.Painted();
                if (e.type == EventType.Repaint && !_presented) _presented = true;
                if (escapeDown)
                {
                    FinishEscape(e.type == EventType.Used);
                    if (e.type != EventType.Used) e.Use();
                }
            }
            finally
            {
                UiStartupTiming.End(startupPhase, drawStarted);
                Gui.WindowOpacity = previousOpacity;
                Gui.ViewportOverride = null;
                if (GUI.skin != skin) GUI.skin = skin;
                GUI.enabled = enabled;
                GUI.color = color;
                GUI.matrix = matrix;
            }
        }

        private void PrepareWindowLayout()
        {
            // 保留足够逻辑宽度给旧业务页中的键位表、路径和数值编辑框。
            float minWidth = _windowed ? MinimumWindowWidth + 2f * WindowMargin : 620f;
            float minHeight = _windowed ? MinimumWindowHeight + 2f * WindowMargin : 520f;
            float scale = Mathf.Min(Mathf.Clamp(Screen.height / 900f, 0.75f, 1.8f), Screen.width / minWidth, Screen.height / minHeight);
            if (scale <= 0f) return;
            if (_layoutScreenWidth != Screen.width || _layoutScreenHeight != Screen.height)
                EndWindowGesture();
            _layoutScreenWidth = Screen.width;
            _layoutScreenHeight = Screen.height;
            _scale = scale;
            _windowRect = new Rect(0f, 0f, Screen.width / scale, Screen.height / scale);
            if (_windowed)
            {
                _panelRect = FloatingRect(_windowRect, Settings.WindowX, Settings.WindowY,
                    Settings.WindowWOverride, Settings.WindowHOverride);
            }
            else
            {
                float width = Mathf.Min(_windowRect.width, Mathf.Max(620f, _windowRect.width * AppearanceSettings.WidthPercent / 100f));
                float height = Mathf.Min(_windowRect.height, Mathf.Max(480f, _windowRect.height * AppearanceSettings.HeightPercent / 100f));
                _panelRect = new Rect((_windowRect.width - width) / 2f, (_windowRect.height - height) / 2f, width, height);
            }
        }

        // 文本框和改键控件先处理同一个 IMGUI 事件。Update 另外轮询按下状态
        // 会在控件已撤销编辑之后把同一次按键再次解释为关窗。
        private void FinishEscape(bool consumed)
        {
            if (!_escapeHeld && !consumed && !OnGui.HandleEscape()) SetOpen(false);
            _escapeHeld = true;
        }

        private static GUIStyle TextStyle(int size, Color color, FontStyle weight = FontStyle.Normal)
        {
            var style = new GUIStyle(GUI.skin.label) { fontSize = size, fontStyle = weight,
                alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip, wordWrap = false };
            style.normal.textColor = style.hover.textColor = style.focused.textColor = color;
            return style;
        }

        // Unity 可单独重绘 GUI.Window。进入它的回调后重新设置透明度，
        // 否则退场末帧仍会出现完全不透明的文字和按钮。
        private void DrawFadingWindow(int id)
        {
            if (_closeForRender || VideoRender.CapturesWholeScreen) return;
            if (!_open && Event.current.type != EventType.Layout && Event.current.type != EventType.Repaint) return;
            float previous = Gui.WindowOpacity;
            Color color = GUI.color;
            bool warm = _warmGlyphs && _open && Event.current.type == EventType.Layout && GUI.skin.font == _textFont;
            try
            {
                Gui.WindowOpacity = Mathf.SmoothStep(0f, 1f, _show);
                GUI.color = Gui.Tint;
                if (warm)
                {
                    _warmGlyphs = false;
                    Loc.LayoutGlyphs = new HashSet<uint>();
                }
                long controlsStarted = UiStartupTiming.Start();
                DrawWindow(id);
                UiStartupTiming.End(UiStartupTiming.Phase.Controls, controlsStarted);
                if (warm)
                {
                    long glyphStarted = UiStartupTiming.Start();
                    WarmVisibleGlyphs(Loc.LayoutGlyphs);
                    UiStartupTiming.End(UiStartupTiming.Phase.Glyphs, glyphStarted);
                }
            }
            finally
            {
                if (warm) Loc.LayoutGlyphs = null;
                GUI.color = color;
                Gui.WindowOpacity = previous;
            }
        }

        private void WarmVisibleGlyphs(HashSet<uint> glyphs)
        {
            if (glyphs.Count == 0) return;
            try
            {
                // 此时侧栏已测量过文字，Unity 已为该源字体创建 IMGUI 动态图集。
                // 在正文批量排版前一次加入本页所需字形；不换字形、不碰其他字体。
                foreach (var atlas in Resources.FindObjectsOfTypeAll<FontAsset>())
                {
                    if (atlas.atlasPopulationMode != AtlasPopulationMode.Dynamic || atlas.sourceFontFile != _textFont) continue;
                    var characters = new uint[glyphs.Count];
                    glyphs.CopyTo(characters);
                    atlas.TryAddCharacters(characters);
                    break;
                }
            }
            catch (Exception ex)
            {
                // 预填充失败时仍按引擎正常的逐字回退路径排版。
                Debug.LogWarning("[SpectreReplay] Settings font warm-up: " + ex.Message);
            }
        }

        private void DrawWindow(int id)
        {
            var area = new Rect(0, 0, _panelRect.width, _panelRect.height);
            Gui.ViewportOverride = area;
            if (_open) BlockScreen();
            // 沿用旧窗的回调顺序。此处的鼠标坐标已由 GUI.Window 转为窗口局部坐标，
            // 标题栏和缩放角先捕获，正文控件只处理剩余事件。
            if (_windowed) HandleWindowGesture(area);
            _heading ??= TextStyle(38, Ink, FontStyle.Bold);
            _nav ??= TextStyle(18, Quiet);
            _selected ??= TextStyle(18, Ink, FontStyle.Bold);
            _caption ??= TextStyle(14, Quiet);
            _subtab ??= TextStyle(16, Quiet);
            _subtabHover ??= TextStyle(16, Ink, FontStyle.Bold);
            _heading.normal.textColor = _selected.normal.textColor = Ink;
            _caption.normal.textColor = _nav.normal.textColor = Quiet;
            SetSubTabTextColor(_subtab, Quiet);
            SetSubTabTextColor(_subtabHover, Ink);
            _nav.hover.textColor = _nav.focused.textColor = Ink;
            _subtab.alignment = _subtabHover.alignment = TextAnchor.MiddleCenter;
            float margin = Mathf.Clamp(area.width * 0.06f - 20f, 16f, 96f);
            float left = Mathf.Clamp(area.width * 0.32f - 60f, 128f, 440f);
            float top = Mathf.Clamp(area.height * 0.12f, 64f, 132f);
            if (_windowed) DrawFloatingChrome(area);
            DrawNavigation(new Rect(margin, top, left - margin - Gap * 2, area.height - top));
            var right = new Rect(left, top, area.width - left - margin, area.height - top - Gap * 4);
            DrawBody(right);
        }

        private void DrawFloatingChrome(Rect area)
        {
            DrawWindowGlass(area);
            Gui.FillRounded(area, Scrim, Gui.PanelRadius);
            var caption = new Rect(Gap * 2f, Gap, area.width - TitleHeight - Gap * 4f, TitleHeight);
            var close = new Rect(area.xMax - TitleHeight - Gap, Gap, TitleHeight, TitleHeight);
            Gui.ShadowLabel(caption, BuildCaption(), _caption);
            if (GUI.Button(close, "×", Gui.Hover(close) ? _subtabHover : _subtab)) Close();
            if (Event.current.type != EventType.Repaint) return;

            // 从圆角内侧向左上排六个点，整个缩放热区仍由 ResizeGrip 决定。
            var grip = ResizeGrip(area);
            const float dot = 2.5f, step = 5f;
            float inset = Gui.PanelRadius * 0.5f + dot;
            Color color = Quiet;
            for (int row = 0; row < 3; row++)
            {
                for (int column = 0; column < 3 - row; column++)
                {
                    var mark = new Rect(grip.xMax - inset - column * step, grip.yMax - inset - row * step, dot, dot);
                    Gui.FillRounded(mark, color, dot * 0.5f);
                }
            }
        }

        private static string BuildCaption()
        {
            string version = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return FormatCaption(version);
        }

        private static string FormatCaption(string version)
        {
            return string.IsNullOrWhiteSpace(version) ? Loc.Brand : $"{Loc.Brand} v{version}";
        }

        private void DrawWindowShadow(float opacity)
        {
            if (opacity <= 0f) return;
            var style = WindowShadowStyle();
            Color previous = GUI.color;
            try
            {
                GUI.color = new Color(1f, 1f, 1f, opacity);
                style.Draw(new Rect(_panelRect.x - 34f, _panelRect.y - 22f,
                    _panelRect.width + 68f, _panelRect.height + 70f),
                    false, false, false, false);
            }
            finally { GUI.color = previous; }
        }

        private GUIStyle WindowShadowStyle()
        {
            if (_windowShadowStyle != null) return _windowShadowStyle;
            _windowShadowStyle = new GUIStyle
            {
                border = new RectOffset(48, 48, 48, 48),
                margin = new RectOffset(0, 0, 0, 0),
            };
            _windowShadowStyle.normal.background = RoundedTex.Shadow();
            return _windowShadowStyle;
        }

        private static Rect WindowGlassUv(Rect panel, Rect viewport)
            => new Rect(panel.x / viewport.width, 1f - panel.yMax / viewport.height,
                panel.width / viewport.width, panel.height / viewport.height);

        private void DrawWindowGlass(Rect area)
        {
            if (_glass == null || Event.current.type != EventType.Repaint) return;
            Rect uv = WindowGlassUv(_panelRect, _windowRect);
            LiveBackdrop.Crop(_glass, ref _windowGlass, uv);
            GUI.DrawTexture(area, _windowGlass, ScaleMode.StretchToFill, false, 0f,
                Gui.Tint, 0f, Gui.PanelRadius);
        }

        private void DrawNavigation(Rect rail)
        {
            if (!_windowed && GUI.Button(new Rect(rail.x, rail.y - 56f, rail.width, 44f), "‹  " + Loc.T("ui.settings.back"), _nav)) Close();
            Gui.ShadowLabel(new Rect(rail.x, rail.y, rail.width, 60f), Loc.T("ui.settings.title"), _heading);
            if (!_windowed)
                Gui.ShadowLabel(new Rect(rail.x + 2f, rail.y + 56f, rail.width, 24f), Loc.Brand, _caption);
            _lastSubTabs[OnGui.CurrentTab] = OnGui.CurrentSubTab;
            if (AppearanceSettings.SidebarGroups)
            {
                float start = rail.y + 96f;
                DrawMenuTree(new Rect(rail.x, start, rail.width, rail.yMax - start - Gap * 2));
                return;
            }
            _followDetailRow = false;
            _navPage = -1;
            float y = rail.y + Mathf.Clamp(rail.height * 0.24f, 104f, 172f);
            float step = Mathf.Min(48f, (rail.yMax - y) / OnGui.TabCount);
            float activeY = y + OnGui.CurrentTab * step + (step - 20f) / 2f;
            if (Event.current.type == EventType.Repaint)
            {
                float k = 1f - Mathf.Exp(-18f * Time.unscaledDeltaTime);
                _navRailY = _navRailY < 0f ? activeY : Mathf.Lerp(_navRailY, activeY, k);
            }
            for (int i = 0; i < OnGui.TabCount; i++)
            {
                var tab = new Rect(rail.x, y + i * step, rail.width, step - 4f);
                bool active = i == OnGui.CurrentTab;
                if (tab.Contains(Event.current.mousePosition)) Gui.FillRounded(tab, HoverFill, Gui.RowRadius);
                float size = MenuIconSize(tab.width);
                DrawMenuIcon(OnGui.Menu[i].Key, tab.x + 20f, tab.center.y, size, active);
                float textX = tab.x + 24f + size;
                Gui.ShadowLabel(new Rect(textX, tab.y, tab.xMax - textX, tab.height), OnGui.TabLabel(i), active ? _selected : _nav);
                if (GUI.Button(tab, GUIContent.none, GUIStyle.none) && !active)
                {
                    OnGui.CurrentTab = i;
                    OnGui.SetSubTab(_lastSubTabs.TryGetValue(i, out int lastSubTab) ? lastSubTab : 0);
                    ResetPage();
                }
            }
            Gui.Fill(new Rect(rail.x + 4f, _navRailY < 0f ? activeY : _navRailY, 2f, 16f), Accent);
        }

        private void DrawMenuTree(Rect view)
        {
            int page = OnGui.CurrentTab, leaf = OnGui.CurrentSubTab;
            bool reveal = page != _navPage || leaf != _navLeaf;
            // 从顶栏布局切回来时，右边已是这一页，只有菜单需要展开。
            bool enteringDetails = reveal && (_navPage >= 0 || !_presented);
            if (reveal)
            {
                if (_navPage != page)
                    foreach (var root in OnGui.Menu) CollapseMenuBranch(root);
                OnGui.Menu[page].ExpandPath(leaf, _expanded);
                _autoScrollSelection = true;
                _navPage = page;
                _navLeaf = leaf;
            }
            _lastSubTabs[page] = leaf;

            _menuRows.Clear();
            for (int i = 0; i < OnGui.Menu.Length; i++)
                OnGui.Menu[i].CollectAnimated(_menuRows, MenuProgress, i);
            _treeLabel ??= new GUIStyle(_nav) { wordWrap = true };
            float width = view.width - 18f;
            float total = 0f;
            float selectedTop = -1f, selectedHeight = 0f, selectedReveal = 0f;
            _rowHeights.Clear();
            foreach (var row in _menuRows)
            {
                _treeLabel.fontSize = TreeFontSize(row.Depth, width);
                float naturalHeight = Mathf.Max(row.Depth == 0 ? 42f : 34f,
                    _treeLabel.CalcHeight(new GUIContent(Loc.T(row.Node.Key)),
                        width - TreeTextInset(width, row.Depth, !row.Node.IsLeaf) - 4f) + 8f);
                float height = naturalHeight * row.Reveal;
                if (row.Node.IsLeaf && row.Contains(page, leaf))
                {
                    selectedTop = total;
                    selectedHeight = height;
                    selectedReveal = row.Reveal;
                }
                _rowHeights.Add(height);
                total += height;
            }
            SyncDetailRow(enteringDetails, selectedReveal);
            RevealSelection(selectedTop, selectedHeight, view.height);
            _navScroll.y = Mathf.Clamp(_navScroll.y, 0f, Mathf.Max(0f, total - view.height));
            _navScroll = Gui.ModernScrollView(view, _navScroll, new Rect(0, 0, width, total), () =>
            {
                DrawMenuRows(page, leaf, width);
            });
            float maxScroll = Mathf.Max(0f, total - view.height);
            Gui.ScrollEdgeFade(view, 28f, _navScroll.y > 0.5f, _navScroll.y < maxScroll - 0.5f);
        }

        private void DrawMenuRows(int page, int leaf, float width)
        {
            float y = 0f;
            float rootTargetX = 0f, rootTargetY = -1f;
            float leafTargetX = 0f, leafTargetY = -1f, leafReveal = 0f;
            for (int i = 0; i < _menuRows.Count; i++)
            {
                var row = _menuRows[i];
                var hit = new Rect(0, y, width, _rowHeights[i]);
                y += hit.height;
                if (hit.height < 1f) continue;
                bool activeRoot = row.Depth == 0 && row.Page == page;
                bool activeLeaf = row.Depth > 0 && row.Node.IsLeaf && row.Contains(page, leaf);
                bool activePath = row.Depth > 0 && !row.Node.IsLeaf && row.Contains(page, leaf);
                bool hot = row.Reveal > 0.8f && hit.Contains(Event.current.mousePosition);
                float inset = TreeIndent(width, row.Depth);
                if (activeRoot)
                {
                    rootTargetX = width < 120f ? 0f : inset;
                    rootTargetY = hit.center.y - 8f;
                }
                if (activeLeaf)
                {
                    leafTargetX = inset + 3f;
                    leafTargetY = hit.center.y - 8f;
                    leafReveal = row.Reveal;
                }
                if (hot)
                {
                    Color hover = HoverFill;
                    hover.a *= row.Reveal;
                    Gui.FillRounded(hit, hover, Gui.RowRadius);
                }
                if (!row.Node.IsLeaf)
                    DrawDisclosure(inset + (width < 120f ? 5f : 10f), hit.center.y, MenuProgress(row.Node), row.Reveal);
                if (row.Depth == 0)
                    DrawMenuIcon(row.Node.Key, inset + (width < 120f ? 14f : 16f), hit.center.y, TreeIconSize(width), activeRoot);
                _treeLabel.fontSize = TreeFontSize(row.Depth, width);
                _treeLabel.fontStyle = activeRoot || activeLeaf || activePath ? FontStyle.Bold : FontStyle.Normal;
                _treeLabel.normal.textColor = activeRoot || activeLeaf || activePath || hot ? Ink : Quiet;
                float textX = TreeTextInset(width, row.Depth, !row.Node.IsLeaf);
                float textY = hit.y + (1f - row.Reveal) * MenuSlide;
                Color previousColor = GUI.color;
                GUI.color = new Color(previousColor.r, previousColor.g, previousColor.b,
                    previousColor.a * row.Reveal);
                Gui.ShadowLabel(new Rect(textX, textY, width - textX - 4f, hit.height), Loc.T(row.Node.Key), _treeLabel);
                GUI.color = previousColor;
                bool previousEnabled = GUI.enabled;
                GUI.enabled = previousEnabled && row.Reveal > 0.82f;
                bool selected = GUI.Button(hit, GUIContent.none, GUIStyle.none);
                GUI.enabled = previousEnabled;
                if (selected) SelectMenuRow(row);
            }
            float k = Event.current.type == EventType.Repaint
                ? 1f - Mathf.Exp(-18f * Time.unscaledDeltaTime) : 0f;
            if (rootTargetY >= 0f)
            {
                if (_treeRootRailY < 0f) _treeRootRailY = rootTargetY;
                else if (k > 0f) _treeRootRailY = Mathf.Lerp(_treeRootRailY, rootTargetY, k);
                Gui.Fill(new Rect(rootTargetX, _treeRootRailY, 2f, 16f), Accent);
            }
            if (leafTargetY >= 0f)
            {
                if (_treeLeafRailY < 0f) { _treeLeafRailY = leafTargetY; _treeLeafRailX = leafTargetX; }
                else if (k > 0f)
                {
                    _treeLeafRailY = Mathf.Lerp(_treeLeafRailY, leafTargetY, k);
                    _treeLeafRailX = Mathf.Lerp(_treeLeafRailX, leafTargetX, k);
                }
                Color leafMarker = Accent;
                leafMarker.a *= leafReveal;
                Gui.Fill(new Rect(_treeLeafRailX, _treeLeafRailY, 2f, 16f), leafMarker);
            }
            else
            {
                _treeLeafRailY = -1f;
            }
        }

        private static float TreeIndent(float width, int depth)
            => width < 120f ? Mathf.Min(4f + depth * 6f, 16f)
                : Mathf.Min(4f + Mathf.Min(depth, 1) * 12f + Mathf.Max(0, depth - 1) * 8f, width * 0.28f);

        private static int TreeFontSize(int depth, float width)
        {
            if (width < 120f)
            {
                if (depth == 0) return 11;
                return depth == 1 ? 11 : 10;
            }
            if (depth == 0) return 18;
            return depth == 1 ? 15 : 13;
        }

        private static float MenuIconSize(float width) => width < 130f ? 16f : 22f;

        private static float TreeIconSize(float width) => width < 120f ? 12f : MenuIconSize(width);

        private static float TreeTextInset(float width, int depth, bool disclosure)
        {
            float indent = TreeIndent(width, depth);
            if (depth == 0) return indent + (width < 120f ? TreeIconSize(width) + 14f : MenuIconSize(width) + 20f);
            if (width < 120f) return indent + (disclosure ? 12f : 8f);
            return indent + (disclosure ? 20f : 12f);
        }

        private void DrawMenuIcon(string key, float x, float centerY, float size, bool selected)
        {
            if (Event.current.type != EventType.Repaint) return;
            if (!_menuIcons.TryGetValue(key, out var icon))
            {
                try
                {
                    using var stream = typeof(ModernSettingsWindow).Assembly.GetManifestResourceStream("SpectreReplay.MenuIcons." + key + ".png");
                    if (stream == null) throw new System.IO.FileNotFoundException(key);
                    using var reader = new System.IO.BinaryReader(stream);
                    icon = new Texture2D(2, 2, TextureFormat.RGBA32, true)
                    {
                        name = key, hideFlags = HideFlags.HideAndDontSave,
                        wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear
                    };
                    if (!ImageConversion.LoadImage(icon, reader.ReadBytes(checked((int)stream.Length)), true))
                        throw new System.IO.InvalidDataException(key);
                }
                catch (Exception ex)
                {
                    if (icon != null) Destroy(icon);
                    icon = null;
                    Debug.LogWarning("[SpectreReplay] Menu icon " + key + ": " + ex.Message);
                }
                _menuIcons[key] = icon;
            }
            if (icon == null) return;
            Color previous = GUI.color;
            try
            {
                GUI.color = previous * (selected ? Accent : Quiet);
                GUI.DrawTexture(Gui.Snap(new Rect(x, centerY - size / 2f, size, size)), icon, ScaleMode.ScaleToFit);
            }
            finally { GUI.color = previous; }
        }

        private void DrawDisclosure(float x, float y, float progress, float reveal)
        {
            if (Event.current.type != EventType.Repaint) return;
            int frame = Mathf.RoundToInt(Mathf.SmoothStep(0f, DisclosureSteps, progress));
            var texture = _disclosureFrames[frame];
            if (texture == null)
                _disclosureFrames[frame] = texture = BuildDisclosureFrame(frame);
            // 旋转已在贴图内完成，滚动裁剪和窗口缩放只对整枚箭头应用一次。
            var rect = new Rect(x - DisclosureSize / 2f, y - DisclosureSize / 2f, DisclosureSize, DisclosureSize);
            var previous = GUI.color;
            try
            {
                var color = previous * Quiet;
                color.a *= reveal;
                GUI.color = color;
                GUI.DrawTexture(rect, texture);
            }
            finally { GUI.color = previous; }
        }

        private static Texture2D BuildDisclosureFrame(int frame)
        {
            const int density = 2;
            const int size = (int)DisclosureSize * density;
            float angle = frame * (Mathf.PI * 0.5f / DisclosureSteps);
            float cos = Mathf.Cos(angle), sin = Mathf.Sin(angle);
            var pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float dx = (x + 0.5f - size / 2f) / density;
                float dy = (size / 2f - y - 0.5f) / density;
                // 反向旋转到朝右的箭头，再折叠上下两半，只计算到一段线的距离。
                var point = new Vector2(cos * dx + sin * dy, Mathf.Abs(cos * dy - sin * dx));
                var tip = new Vector2(2f, 0f);
                var leg = new Vector2(-4f, 4f);
                float along = Mathf.Clamp01(Vector2.Dot(point - tip, leg) / leg.sqrMagnitude);
                float distance = (point - (tip + leg * along)).magnitude;
                byte alpha = (byte)Mathf.RoundToInt(255f * Mathf.Clamp01((0.75f - distance) * density + 0.5f));
                pixels[y * size + x] = new Color32(255, 255, 255, alpha);
            }
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            return texture;
        }

        private void SelectMenuRow(SettingsMenuNode.Row row)
        {
            if (!row.Node.IsLeaf && _expanded.Contains(row.Node))
            {
                CollapseMenuBranch(row.Node);
                if (row.Contains(OnGui.CurrentTab, OnGui.CurrentSubTab)) _followDetailRow = false;
                return;
            }

            int previousPage = OnGui.CurrentTab, previousLeaf = OnGui.CurrentSubTab;
            int selectedLeaf = row.FirstLeaf;
            if (row.Contains(previousPage, previousLeaf)) selectedLeaf = previousLeaf;
            else if (_lastSubTabs.TryGetValue(row.Page, out int rememberedLeaf)
                && row.Contains(row.Page, rememberedLeaf)) selectedLeaf = rememberedLeaf;
            OnGui.CurrentTab = row.Page;
            OnGui.SetSubTab(selectedLeaf);
            _lastSubTabs[row.Page] = selectedLeaf;
            if (!row.Node.IsLeaf)
            {
                row.Node.ExpandPath(selectedLeaf - row.FirstLeaf, _expanded);
                _autoScrollSelection = true;
            }
            if (previousPage != OnGui.CurrentTab || previousLeaf != OnGui.CurrentSubTab) ResetPage();
        }

        private float MenuProgress(SettingsMenuNode node)
            => _expandProgress.TryGetValue(node, out float phase) ? phase : 0f;

        private void AdvanceNavigation()
        {
            // 开窗抓帧的限步不适用于切页：慢帧也应追上经过的时间。
            float elapsed = Time.unscaledDeltaTime;
            float step = elapsed / MenuDuration;
            foreach (var root in OnGui.Menu) AdvanceMenu(root, step);
            AdvanceDetails(elapsed);
        }

        private void RevealSelection(float top, float height, float viewportHeight)
        {
            if (!_autoScrollSelection) return;
            if (top >= 0f)
            {
                if (top < _navScroll.y) _navScroll.y = top;
                else if (top + height > _navScroll.y + viewportHeight)
                    _navScroll.y = top + height - viewportHeight;
            }
            // 最后一帧的高度也要参与滚动，长帧可能一次走完整段展开动画。
            if (!OnMenuAnimationActive()) _autoScrollSelection = false;
        }

        private void AdvanceMenu(SettingsMenuNode node, float step)
        {
            if (node.IsLeaf) return;
            float target = _expanded.Contains(node) ? 1f : 0f;
            // 中途反向只改变下一帧的推进方向，当前帧的布局和透明度保持不动。
            _expandProgress[node] = Mathf.MoveTowards(MenuProgress(node), target, step);
            foreach (var child in node.Children) AdvanceMenu(child, step);
        }

        private bool OnMenuAnimationActive()
        {
            foreach (var root in OnGui.Menu)
                if (OnMenuAnimationActive(root)) return true;
            return false;
        }

        private bool OnMenuAnimationActive(SettingsMenuNode node)
        {
            if (node.IsLeaf) return false;
            float target = _expanded.Contains(node) ? 1f : 0f;
            if (MenuProgress(node) != target) return true;
            foreach (var child in node.Children)
                if (OnMenuAnimationActive(child)) return true;
            return false;
        }

        private void CollapseMenuBranch(SettingsMenuNode node)
        {
            _expanded.Remove(node);
            foreach (var child in node.Children) CollapseMenuBranch(child);
        }

        // 展开新路径时直接采样选中叶子的可见度，包含错峰延迟和所有祖先的展开进度。
        // 中途收起同一分组时保留最后的可见度，从那里完成正文入场。
        private void SyncDetailRow(bool enteringDetails, float rowReveal)
        {
            if (enteringDetails) _followDetailRow = rowReveal < 1f;
            if (!_followDetailRow) return;
            _detailFrom = rowReveal;
            _followDetailRow = rowReveal < 1f;
            _pageT = _followDetailRow ? 0f : 1f;
        }

        private void AdvanceDetails(float delta)
        {
            if (!_followDetailRow)
                _pageT = Mathf.MoveTowards(_pageT, 1f, delta / 0.14f);
        }

        private void ResetPage()
        {
            _bodyScroll = Vector2.zero;
            _followDetailRow = false;
            _detailFrom = _pageT = 0f;
        }

        private void DrawBody(Rect area)
        {
            float top = DrawSubTabs(area);
            const float footer = 52f;
            Rect body = new Rect(area.x, top, area.width, area.yMax - top - footer - Gap);
            Gui.FillRounded(body, Panel, Gui.PanelRadius);

            float previousOpacity = Gui.WindowOpacity;
            Color previousColor = GUI.color;
            bool previousEnabled = GUI.enabled;
            try
            {
                float offset = (1f - _pageT) * 6f;
                if (AppearanceSettings.SidebarGroups)
                {
                    float reveal = DetailReveal;
                    offset = (1f - reveal) * MenuSlide;
                    Gui.WindowOpacity *= reveal;
                    GUI.color = Gui.Tint;
                    if (reveal <= 0f)
                    {
                        GUI.enabled = false;
                        var e = Event.current;
                        if (e.isMouse && area.Contains(e.mousePosition)) e.Use();
                    }
                    var heading = new Rect(area.x, top - Gap - SubRow + offset, area.width, SubRow);
                    Gui.ShadowLabel(heading, OnGui.CurrentSubTabLabel, _selected);
                }
                else
                {
                    float flatEase = _pageT * _pageT * (3f - 2f * _pageT);
                    offset = (1f - flatEase) * 6f;
                    Gui.WindowOpacity *= flatEase;
                    GUI.color = Gui.Tint;
                }

                DrawPageContents(body, offset);
                var bar = new Rect(area.x, area.yMax - footer, area.width, footer);
                if (OnGui.CurrentTabKey == "page.render") Pages.Pages.DrawRenderFooter(bar);
                else if (OnGui.CurrentTabKey == "page.keysound") Pages.Pages.DrawKeySoundFooter(bar);
                else if (GUI.Button(bar, Loc.F("ui.modern.hint", OnGui.CurrentHotkey(Settings.WindowButton)), _caption))
                {
                    OnGui.CurrentTab = 0;
                    OnGui.SetSubTab(1);
                    ResetPage();
                }
            }
            finally
            {
                GUI.enabled = previousEnabled;
                GUI.color = previousColor;
                Gui.WindowOpacity = previousOpacity;
            }
        }

        private void DrawPageContents(Rect body, float offset)
        {
            Gui.SettingsBodyHeight = body.height - Gap * 2;
            GUILayout.BeginArea(new Rect(body.x + Gap, body.y + Gap + offset,
                body.width - Gap * 2, body.height - Gap * 2));
            try
            {
                if (OnGui.CurrentTab == 1 && OnGui.CurrentSubTab == 1)
                    DrawSettingsPage();
                else
                    _bodyScroll = Gui.ModernScrollView(_bodyScroll, DrawSettingsPage);
            }
            finally { Gui.SettingsBodyHeight = 0f; GUILayout.EndArea(); }

            static void DrawSettingsPage() => OnGui.DrawPanel(false, fixedSubTabs: true);
        }

        private static void SetSubTabTextColor(GUIStyle style, Color color)
        {
            style.normal.textColor = style.hover.textColor = style.active.textColor = style.focused.textColor = color;
        }

        // 始终按粗体实宽排版，悬停时不会挤动相邻页签或触发换行。
        private float DrawSubTabs(Rect area)
        {
            int failures = OnGui.PatchFailuresPublic;
            float y = area.y;
            if (failures > 0)
            {
                Gui.Text(new Rect(area.x, y, area.width, 32f), Loc.T("ui.patchfailed") + "  (" + failures + ")", Gui.BadCol, Gui.BoldStyle);
                y += 32f;
            }
            // 树形模式只留标题的位置，标题与右侧正文一起绘制。
            if (AppearanceSettings.SidebarGroups) return y + SubRow + Gap;
            float x = area.x;
            float selX = area.x, selW = 0f, selY = y;
            var labels = OnGui.SubTabLabelsFor(OnGui.CurrentTab);
            for (int i = 0; i < labels.Length; i++)
            {
                float w = Mathf.Min(area.width, _subtabHover.CalcSize(new GUIContent(labels[i])).x + 24f);
                if (x > area.x && x + w > area.xMax) { x = area.x; y += SubRow; }
                var tab = new Rect(x, y, w, SubRow);
                bool selected = i == OnGui.CurrentSubTab;
                if (selected)
                {
                    selX = x + Gap;
                    selW = w - 2f * Gap;
                    selY = tab.yMax - 3f;
                }
                var textStyle = GUI.enabled && Gui.Hover(tab) ? _subtabHover : _subtab;
                if (GUI.Button(tab, labels[i], textStyle) && !selected)
                {
                    OnGui.SetSubTab(i);
                    ResetPage();
                }
                x += w;
            }
            if (selW > 0f)
            {
                if (_subRailW <= 0f || _subRailTab != OnGui.CurrentTab)
                {
                    _subRailX = selX;
                    _subRailW = selW;
                    _subRailY = selY;
                    _subRailTab = OnGui.CurrentTab;
                }
                else if (Event.current.type == EventType.Repaint)
                {
                    float k = 1f - Mathf.Exp(-18f * Time.unscaledDeltaTime);
                    _subRailX = Mathf.Lerp(_subRailX, selX, k);
                    _subRailW = Mathf.Lerp(_subRailW, selW, k);
                    _subRailY = Mathf.Lerp(_subRailY, selY, k);
                }
                Gui.Fill(new Rect(_subRailX, _subRailY, _subRailW, 2f), Accent);
            }
            return y + SubRow + Gap;
        }

        private void ReleaseGlass()
        {
            _glass = null;
            LiveBackdrop.Release(ref _windowGlass);
            LiveBackdrop.ReleaseIfIdle();
        }
    }
}
