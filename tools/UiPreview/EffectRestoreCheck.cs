using System;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

// Run the production restore/remove entry points. Only Unity/game objects and JSON are fake.
internal static class EffectRestoreCheck
{
    internal static int Run()
    {
        string product = SrcUtil.Source(Driver.ProjectDir, "Features/EffectRemover/EffectRemover.cs");
        var syntax = CSharpSyntaxTree.ParseText(product).GetRoot();
        var settings = syntax.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
            .Where(member => member.Expression.ToString() == "Settings")
            .Select(member => member.Name.Identifier.ValueText).Distinct();
        string settingsBoundary = "namespace SpectreReplay { public static class Settings {\n"
            + string.Join("\n", settings.Select(name => name == "EffectRemoverCameraZoomScale"
                ? "public static float " + name + " = 100f;" : "public static bool " + name + ";")) + "\n} }";
        var eventTypes = syntax.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
            .Where(member => member.Expression.ToString() == "LevelEventType")
            .Select(member => member.Name.Identifier.ValueText).Concat(new[] { "None", "SetSpeed", "SongSettings", "TrackSettings" }).Distinct();
        string enumBoundary = "namespace ADOFAI { public enum LevelEventType { " + string.Join(",", eventTypes) + " } }";
        return RenderRepairCheck.RunFixture("EffectRestore", product, settingsBoundary, enumBoundary,
            SrcUtil.Source(Driver.ProjectDir, "Features/EffectRemover/EffectEditorRestoreState.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/EffectRemover/EffectDataSafety.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/EffectRemover/LevelFileIdentity.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/EffectRemover/SnapshotRestoreGuard.cs"), Boundary, Fixture);
    }

    private const string Boundary = """
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using ADOFAI;
namespace ADOFAI
{
    public enum LoadResult { Successful, Failed }
    public enum TrackAnimationType { Fade }
    public enum TrackAnimationType2 { Fade }
    public enum TrackStyle { Standard }
    public enum TrackColorType { Single }
    public sealed class LevelEvent
    {
        public static int EncodeCalls;
        public bool active = true;
        public int floor;
        public LevelEventType eventType;
        public bool isFake;
        public List<LevelEvent> realEvents = new();
        private readonly Dictionary<string, object> values = new();
        public LevelEvent(int floor, LevelEventType type, object info = null)
        {
            this.floor = floor;
            eventType = type;
            if (type == LevelEventType.AddParticle) values["particleLifetime"] = new List<object> { 1d, 1d };
        }
        public LevelEvent(Dictionary<string, object> data)
        {
            floor = Convert.ToInt32(data["floor"]);
            eventType = Enum.Parse<LevelEventType>((string)data["eventType"]);
            foreach (var item in data) if (item.Key != "floor" && item.Key != "eventType") values.Add(item.Key, item.Value);
        }
        public LevelEvent(LevelEvent source)
        {
            floor = source.floor;
            eventType = source.eventType;
            foreach (var item in source.values) values.Add(item.Key, item.Value);
        }
        public object this[string key] { get => values[key]; set => values[key] = value; }
        public bool ContainsKey(string key) => values.ContainsKey(key);
        public string GetString(string key) => values.TryGetValue(key, out var value) ? value as string : null;
        public Tuple<float, float> GetFloatPair(string key)
        {
            if (!values.TryGetValue(key, out var value)) return null;
            var pair = (List<object>)value;
            return Tuple.Create(Convert.ToSingle(pair[0]), Convert.ToSingle(pair[1]));
        }
        public void ApplyPropertiesToRealEvents()
        {
            foreach (var target in realEvents)
                foreach (var value in values) target[value.Key] = value.Value;
        }
        public Dictionary<string, object> Encode()
        {
            EncodeCalls++;
            var result = new Dictionary<string, object> { ["floor"] = floor, ["eventType"] = eventType.ToString() };
            foreach (var item in values) result[item.Key] = item.Value;
            return result;
        }
    }
    public sealed class LevelData
    {
        public List<LevelEvent> levelEvents = new(), decorations = new();
        public LevelEvent trackSettings = new(0, LevelEventType.TrackSettings);
        public LevelEvent backgroundSettings = new(0, LevelEventType.BackgroundSettings);
        public LevelEvent cameraSettings = new(0, LevelEventType.CameraSettings);
        public LevelEvent miscSettings = new(0, LevelEventType.SongSettings);
        public LevelEvent decorationSettings = new(0, LevelEventType.DecorationSettings);
        public string Encode() => GDMiniJSON.Json.Serialize(new Dictionary<string, object>
        {
            ["actions"] = levelEvents.Select(item => item.Encode()).ToArray(),
            ["decorations"] = decorations.Select(item => item.Encode()).ToArray(),
            ["track"] = trackSettings.Encode()
        });
        public void Decode(Dictionary<string, object> data, out LoadResult status)
        {
            // The game creates new event collections and new event instances on every Decode.
            levelEvents = ((List<object>)data["actions"]).Select(item => new LevelEvent((Dictionary<string, object>)item)).ToList();
            decorations = ((List<object>)data["decorations"]).Select(item => new LevelEvent((Dictionary<string, object>)item)).ToList();
            trackSettings = new LevelEvent((Dictionary<string, object>)data["track"]);
            status = LoadResult.Successful;
        }
    }
    public sealed class InspectorPanel
    {
        // r150 shares the remembered type across both inspector instances.
        // Hiding a panel clears selectedEventType while leaving this cache intact.
        private static LevelEventType cacheSelectedEventType = LevelEventType.None;
        public LevelEvent selectedEvent, PropertyEvent;
        public LevelEventType selectedEventType;
        public int cacheEventIndex;
        private readonly Dictionary<LevelEventType, int> eventIndices = new();
        public static LevelEventType RememberedEventType => cacheSelectedEventType;
        public int EventNumOfTab(LevelEventType type) => eventIndices.TryGetValue(type, out int index) ? index : 0;
        public void ShowInspector(bool show, bool forceAction = false) { }
        public void HideAllInspectorTabs() => ShowPanel(LevelEventType.None);
        public void ShowTabsForFloor(int floor)
        {
            var types = scnEditor.instance.levelData.levelEvents.Where(item => item.floor == floor)
                .Select(item => item.eventType).Distinct().ToArray();
            var type = types.Contains(cacheSelectedEventType) ? cacheSelectedEventType
                : types.Length == 0 ? LevelEventType.None : types.Min();
            selectedEventType = LevelEventType.None;
            ShowPanel(type);
        }
        public void ShowPanel(LevelEventType type, int index = 0)
        {
            var editor = scnEditor.instance;
            if (editor.cacheSelectedEventIndex > 0) index = editor.cacheSelectedEventIndex;
            else cacheEventIndex = index;
            if (type != LevelEventType.None) cacheSelectedEventType = type;
            if (type == LevelEventType.None)
            {
                selectedEventType = LevelEventType.None;
                return;
            }
            LevelEvent selected;
            if (type == LevelEventType.TrackSettings) selected = editor.levelData.trackSettings;
            else if (editor.selectedDecorations.Count == 1) selected = editor.selectedDecorations[0];
            else if (editor.selectedDecorations.Count > 1)
            {
                if (editor.selectedDecorations.Any(item => item.eventType != type))
                {
                    HideAllInspectorTabs();
                    return;
                }
                selected = new LevelEvent(editor.selectedDecorations[0]) { floor = -1, isFake = true };
                selected.realEvents.AddRange(editor.selectedDecorations);
            }
            else selected = editor.levelData.levelEvents.Where(item => item.eventType == type
                && editor.selectedFloors.Count == 1 && item.floor == editor.selectedFloors[0].seqID).ElementAtOrDefault(index);
            if (selected == null) return;
            selectedEvent = PropertyEvent = selected;
            selectedEventType = selected.eventType;
            eventIndices[type] = index;
        }
    }
}
public static class RDUtils
{
    private static readonly string[] noneTags = { "NONE", "无", "無", "AUCUN", "ŽÁDNÝ", "NICHTS" };
    public static bool IsNoneConditionalTag(this string tag) => noneTags.Contains(tag);
    public static string NullIfEmptyConditionalTag(this string tag)
        => string.IsNullOrEmpty(tag) || tag.IsNoneConditionalTag() ? null : tag;
}
public static class GCS { public static Dictionary<string, object> settingsInfo = new(); }
public sealed class Button { public bool interactable = true; }
public sealed class scrFloor { public int seqID; }
public sealed class DecorationList { public void RefreshItemsList(bool forceRefreshAll = false) { } }
public sealed class GameObject
{
    public bool activeSelf = true;
    public GameObject parent;
    public bool activeInHierarchy => activeSelf && (parent?.activeInHierarchy ?? true);
    public void SetActive(bool value) { activeSelf = value; }
}
public sealed class ParticleEditor
{
    public GameObject gameObject = new();
    public InspectorPanel inspectorPanel = new();
    public LevelEvent SelectedEvent;
    public int SetEventCalls;
    public void SetEvent(LevelEvent item)
    {
        SelectedEvent = inspectorPanel.selectedEvent = item;
        // r150 SetEvent runs ResetParticle, whose FloatPair conversion dereferences
        // missing particleLifetime data when an ordinary decoration reaches it.
        var lifetime = item.GetFloatPair("particleLifetime");
        _ = lifetime.Item1;
        SetEventCalls++;
    }
}
public sealed class scnGame { public const string NoTag = "NO TAG"; public static scnGame instance; public LevelData levelData; public string levelPath; }
public static class ADOBase { public static scnGame customLevel => scnGame.instance; }
public sealed class scrDecoration { public LevelEvent sourceLevelEvent; }
public class scnEditor
{
    public sealed class LevelState
    {
        public LevelData data;
        public int[] selectedDecorationIndices = Array.Empty<int>();
    }
    public List<scrDecoration> allDecorations = new();
    public void UndoOrRedo(bool redo)
    {
        // r152 SaveState 用场景对象序号，UndoOrRedo 则直接索引 LevelData.decorations。
        var stack = redo ? redoStates : undoStates;
        var state = stack.Last();
        stack.RemoveAt(stack.Count - 1);
        if (state.data != null) customLevel.levelData = state.data;
        DeselectAllDecorations();
        foreach (int i in state.selectedDecorationIndices)
            if (i < levelData.decorations.Count) SelectDecoration(levelData.decorations[i], false, false, true);
        if (selectedDecorations.Count > 0) levelEventsPanel.ShowPanel(selectedDecorations.Last().eventType);
    }
    public static scnEditor instance;
    public scnGame customLevel;
    public LevelData levelData => customLevel.levelData;
    public List<LevelState> undoStates = new(), redoStates = new();
    public List<scrFloor> selectedFloors = new(), floors = Enumerable.Range(0, 10).Select(id => new scrFloor { seqID = id }).ToList();
    public List<LevelEvent> selectedDecorations = new();
    public InspectorPanel levelEventsPanel = new(), settingsPanel = new();
    public Button popupUnsavedChangesSave = new(), buttonSave = new();
    public DecorationList propertyControlDecorationsList = new();
    public ParticleEditor particleEditor = new();
    public GameObject particleEditorContainer = new() { activeSelf = false };
    public bool ParticleClosePending;
    public bool playMode, pausedInPlayMode, inStrictlyEditingMode = true;
    public int selectedFloorCached;
    public int changingState, SelectionHistoryWrites, SceneRebuilds, DecorationRebuilds, BackgroundRebuilds, cacheSelectedEventIndex;
    public scnEditor() { particleEditor.gameObject.parent = particleEditorContainer; }
    public List<LevelEvent> GetFloorEvents(int floor, LevelEventType type)
        => levelData.levelEvents.FindAll(item => item.floor == floor && item.eventType == type);
    private readonly List<System.Collections.IEnumerator> coroutines = new();
    public object StartCoroutine(System.Collections.IEnumerator routine)
    {
        if (!routine.MoveNext()) return null;
        coroutines.Add(routine);
        return routine;
    }
    public void TickCoroutines() => coroutines.RemoveAll(routine => !routine.MoveNext());
    public void DeselectFloors()
    {
        if (selectedFloors.Count == 0) return;
        SelectionChange();
        levelEventsPanel.HideAllInspectorTabs();
        selectedFloors.Clear();
    }
    public void DeselectAllDecorations()
    {
        if (selectedDecorations.Count == 0) return;
        SelectionChange();
        selectedDecorations.Clear();
        levelEventsPanel.HideAllInspectorTabs();
    }
    public void RemakePath() { SceneRebuilds++; floors = Enumerable.Range(0, 10).Select(id => new scrFloor { seqID = id }).ToList(); }
    public void UpdateDecorationObjects() { DecorationRebuilds++; }
    public void UpdateBackgroundSprites() { BackgroundRebuilds++; }
    public void SelectFloor(scrFloor item, bool cameraJump = true)
    {
        SelectionChange();
        selectedFloors.Clear();
        selectedFloors.Add(item);
        levelEventsPanel.ShowTabsForFloor(item.seqID);
    }
    public void MultiSelectFloors(scrFloor startFloor, scrFloor endFloor, bool setSelectPoint = false)
    {
        SelectionChange();
        selectedFloors = floors.Where(item => item.seqID >= startFloor.seqID && item.seqID <= endFloor.seqID).ToList();
        levelEventsPanel.HideAllInspectorTabs();
    }
    public void SelectDecoration(LevelEvent item, bool jumpToDecoration = true, bool showPanel = true, bool ignoreDeselection = false)
    {
        SelectionChange();
        selectedDecorations.Add(item);
        if (showPanel) levelEventsPanel.ShowPanel(item.eventType);
    }
    public void ShowParticleEditor(LevelEvent item)
    {
        particleEditor.SetEvent(item);
        particleEditorContainer.SetActive(true);
        ParticleClosePending = false;
    }
    // The close tween keeps the hierarchy active until its completion callback.
    // Both closing and fully hidden windows retain SelectedEvent in r150.
    public void HideParticleEditor() { ParticleClosePending = true; }
    public void CompleteParticleHide() { particleEditorContainer.SetActive(false); ParticleClosePending = false; }
    private void SelectionChange() { if (changingState == 0) SelectionHistoryWrites++; }
}
// r152's selection handoff boundary. Ordinary scnEditor deliberately has none of
// these optional private fields, so ER01/ER02 also exercise missing-field assemblies.
public sealed class PlaytestEditor : scnEditor
{
    private scrFloor lastSelectedFloor;
    private int lastSelectedFloorsCount;
    private bool decorationWasSelected;
    private List<LevelEvent> lastSelectedDecorations;
    public scrFloor RememberedFloor => lastSelectedFloor;
    public int RememberedFloorCount => lastSelectedFloorsCount;
    public void RememberFloor(int index) { lastSelectedFloor = floors[index]; }
    public void Play()
    {
        decorationWasSelected = selectedFloors.Count != 1 && selectedDecorations.Count > 0 && lastSelectedFloor != null;
        selectedFloorCached = selectedFloors.Count == 1 ? selectedFloors[0].seqID : decorationWasSelected ? lastSelectedFloor.seqID : 0;
        if (selectedFloors.Count == 1) cacheSelectedEventIndex = levelEventsPanel.cacheEventIndex;
        if (decorationWasSelected) lastSelectedDecorations = new List<LevelEvent>(selectedDecorations);
        DeselectFloors();
        DeselectAllDecorations();
        lastSelectedFloorsCount = 0;
        playMode = pausedInPlayMode = true;
        inStrictlyEditingMode = false;
    }
    public void SwitchToEditMode(bool holdingShift = false, int currentFloor = 0)
    {
        playMode = pausedInPlayMode = false;
        inStrictlyEditingMode = true;
        if (decorationWasSelected)
        {
            foreach (var decoration in lastSelectedDecorations)
                SelectDecoration(decoration, jumpToDecoration: false, showPanel: true, ignoreDeselection: true);
            levelEventsPanel.ShowPanel(selectedDecorations.Last().eventType);
        }
        else
        {
            SelectFloor(floors[holdingShift ? currentFloor : selectedFloorCached], cameraJump: false);
        }
        cacheSelectedEventIndex = 0;
        TickCoroutines();
    }
}
public sealed class SaveStateScope : IDisposable
{
    private readonly scnEditor editor;
    public SaveStateScope(scnEditor editor, bool skipSaving = false) { this.editor = editor; if (!skipSaving) editor.SelectionHistoryWrites++; editor.changingState++; }
    public void Dispose() { editor.changingState--; }
}
namespace UnityEngine
{
    public static class Debug { public static void LogWarning(object value) { } public static void LogError(object value) { } }
}
namespace UnityEngine.SceneManagement
{
    public struct Scene { public string name; }
    public static class SceneManager { public static string Active = "scnEditor"; public static Scene GetActiveScene() => new Scene { name = Active }; }
}
namespace SpectreReplay.PatchShared { public static class SpectrePatchHub { public static bool IsApplied(Type type) => true; } }
namespace SpectreReplay.Features.EffectRemover
{
    public sealed class Patch_EffectDataSafety { }
    public sealed class Patch_LevelDataCopySafety { }
    public static class DisabledEffectSaveGuard
    {
        public static bool Installed;
        public static void Install() => Installed = true;
        public static void Release() => Installed = false;
    }
}
namespace GDMiniJSON
{
    public static class Json
    {
        public static string Serialize(object value) => JsonSerializer.Serialize(value);
        public static object Deserialize(string value) { using var document = JsonDocument.Parse(value); return Read(document.RootElement); }
        private static object Read(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => value.EnumerateObject().ToDictionary(item => item.Name, item => Read(item.Value)),
            JsonValueKind.Array => value.EnumerateArray().Select(Read).ToList(),
            JsonValueKind.String => value.GetString(), JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.True => true, JsonValueKind.False => false, _ => null
        };
    }
}
""";

    private const string Fixture = """
using System;
using System.Collections.Generic;
using System.Linq;
using ADOFAI;
using SpectreReplay;
using SpectreReplay.Features.EffectRemover;
public static class RenderRepairFixture_EffectRestore
{
    public static string[] Run()
    {
        var results = new List<string>();
        Check("ER01 还原后SetSpeed检查器绑定当前事件，后续编辑进入实际谱面", () =>
        {
            var data = NewLevel();
            data.levelEvents.Add(Event(LevelEventType.SetSpeed, "beatsPerMinute", 100d));
            data.levelEvents.Add(Event(LevelEventType.SetSpeed, "beatsPerMinute", 200d));
            var editor = OpenStripped(data);
            editor.selectedFloors.Add(editor.floors[2]);
            editor.levelEventsPanel.ShowPanel(LevelEventType.SetSpeed, 1);
            var previous = editor.levelEventsPanel.selectedEvent;
            editor.cacheSelectedEventIndex = 7;
            EffectRemover.RestoreOriginalLevelData();
            var restored = data.levelEvents.Where(item => item.eventType == LevelEventType.SetSpeed).ElementAt(1);
            editor.levelEventsPanel.PropertyEvent["beatsPerMinute"] = 333d;
            Expect(ReferenceEquals(editor.levelEventsPanel.selectedEvent, restored)
                && !ReferenceEquals(previous, restored) && Convert.ToDouble(restored["beatsPerMinute"]) == 333d
                && Convert.ToDouble(previous["beatsPerMinute"]) == 200d
                && editor.selectedFloors.Single() == editor.floors[2]
                && editor.SceneRebuilds == 1 && editor.DecorationRebuilds == 1 && editor.BackgroundRebuilds == 1
                && editor.SelectionHistoryWrites == 0 && editor.changingState == 0
                && !EffectRemover.Safety.IsStripped(data) && editor.buttonSave.interactable,
                "EffectRemover restore left stale SetSpeed/property/scene bindings or changed undo history");
        });
        Check("ER02 还原时按内容找回被删项之后的重复装饰选择并重绑多选检查器与设置", () =>
        {
            var data = NewLevel();
            Settings.EffectRemoverDecorations = true;
            var conditional = Event(LevelEventType.SetConditionalEvents, "perfectTag", "keep");
            data.levelEvents.Add(conditional);
            data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "keep", "tag", "retained"));
            data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", "removed"));
            data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", "retained"));
            data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", "retained"));
            var editor = OpenStripped(data);
            editor.selectedDecorations.AddRange(data.decorations);
            editor.levelEventsPanel.ShowPanel(LevelEventType.AddDecoration);
            editor.settingsPanel.ShowPanel(LevelEventType.TrackSettings);
            EffectRemover.RestoreOriginalLevelData();
            Expect(editor.selectedDecorations.Count == 2 && ReferenceEquals(editor.selectedDecorations[0], data.decorations[1])
                && ReferenceEquals(editor.selectedDecorations[1], data.decorations[2])
                && editor.levelEventsPanel.PropertyEvent.isFake
                && editor.levelEventsPanel.PropertyEvent.realEvents.SequenceEqual(data.decorations.Skip(1))
                && ReferenceEquals(editor.settingsPanel.PropertyEvent, data.trackSettings)
                && editor.SelectionHistoryWrites == 0, "EffectRemover restore rebound retained decoration/settings by stale index or reference");
        });
        Check("ER03 唯一onCheckpointTag保留其条件装饰事件与目标装饰，普通装饰仍被移除", () =>
        {
            var data = NewLevel();
            Settings.EffectRemoverDecorations = true;
            var conditional = Event(LevelEventType.SetConditionalEvents, "onCheckpointTag", "only-checkpoint");
            var move = Event(LevelEventType.MoveDecorations, "eventTag", "only-checkpoint", "tag", "checkpoint-art");
            var text = Event(LevelEventType.SetText, "eventTag", "only-checkpoint", "tag", "checkpoint-text");
            var art = Event(LevelEventType.AddDecoration, "tag", "checkpoint-art");
            var caption = Event(LevelEventType.AddText, "tag", "checkpoint-text");
            data.levelEvents.AddRange(new[] { conditional, move, text, Event(LevelEventType.MoveDecorations, "tag", "ordinary") });
            data.decorations.AddRange(new[] { art, caption, Event(LevelEventType.AddDecoration, "tag", "ordinary") });
            EffectRemover.Remove(data);
            Expect(data.levelEvents.SequenceEqual(new[] { conditional, move, text })
                && data.decorations.SequenceEqual(new[] { art, caption }),
                "EffectRemover onCheckpointTag-only branch lost a conditional event or decoration");
        });
        Check("ER04 暂停试玩关闭去特效，返回编辑器后装饰选择、上次砖块与事件序号引用当前谱面", () =>
        {
            var data = NewLevel();
            Settings.EffectRemoverDecorations = true;
            data.levelEvents.Add(Event(LevelEventType.SetConditionalEvents, "perfectTag", "keep"));
            data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "keep", "tag", "retained"));
            data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", "removed"));
            data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", "retained"));
            data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", "retained"));
            var editor = new PlaytestEditor();
            OpenStripped(data, editor);
            editor.RememberFloor(3);
            editor.selectedDecorations.AddRange(data.decorations);
            var detached = data.decorations.ToArray();
            editor.Play();
            editor.SelectionHistoryWrites = 0;
            DisableEffects();
            bool deferred = editor.playMode && editor.pausedInPlayMode && editor.selectedDecorations.Count == 0
                && editor.SelectionHistoryWrites == 0 && EffectRemover.Safety.IsStripped(data);
            editor.SwitchToEditMode();
            Expect(deferred && !EffectRemover.Safety.IsStripped(data) && editor.selectedDecorations.Count == 2
                && ReferenceEquals(editor.RememberedFloor, editor.floors[3]) && editor.RememberedFloorCount == 0
                && ReferenceEquals(editor.selectedDecorations[0], data.decorations[1])
                && ReferenceEquals(editor.selectedDecorations[1], data.decorations[2])
                && !editor.selectedDecorations.Any(detached.Contains)
                && editor.levelEventsPanel.PropertyEvent.isFake
                && editor.levelEventsPanel.PropertyEvent.realEvents.SequenceEqual(data.decorations.Skip(1)),
                "paused playtest returned to detached cached decorations or a stale lastSelectedFloor");

            data = NewLevel();
            data.levelEvents.Add(Event(LevelEventType.SetSpeed, "beatsPerMinute", 100d));
            data.levelEvents.Add(Event(LevelEventType.SetSpeed, "beatsPerMinute", 200d));
            editor = new PlaytestEditor();
            OpenStripped(data, editor);
            editor.RememberFloor(2);
            editor.settingsPanel.ShowPanel(LevelEventType.TrackSettings);
            editor.selectedFloors.Add(editor.floors[2]);
            editor.levelEventsPanel.ShowPanel(LevelEventType.SetSpeed, 1);
            editor.cacheSelectedEventIndex = 1;
            editor.Play();
            bool hiddenInspector = editor.levelEventsPanel.selectedEventType == LevelEventType.None
                && InspectorPanel.RememberedEventType == LevelEventType.SetSpeed;
            DisableEffects();
            bool ordinalRetained = hiddenInspector && editor.cacheSelectedEventIndex == 1 && editor.selectedFloorCached == 2
                && editor.levelEventsPanel.selectedEventType == LevelEventType.None
                && InspectorPanel.RememberedEventType == LevelEventType.SetSpeed
                && ReferenceEquals(editor.settingsPanel.PropertyEvent, data.trackSettings);
            editor.SwitchToEditMode();
            Expect(ordinalRetained && !EffectRemover.Safety.IsStripped(data)
                && ReferenceEquals(editor.settingsPanel.PropertyEvent, data.trackSettings)
                && ReferenceEquals(editor.levelEventsPanel.PropertyEvent,
                data.levelEvents.Where(item => item.eventType == LevelEventType.SetSpeed).ElementAt(1)),
                "playtest restoration lost the cached event ordinal before SwitchToEditMode consumed it");
        });
        Check("ER05 多装饰选择仅序列化一遍候选，无选择时不扫描装饰物", () =>
        {
            var data = NewLevel();
            for (int i = 0; i < 128; i++) data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", "decor-" + i));
            var editor = OpenStripped(data);
            editor.selectedDecorations.AddRange(data.decorations.Skip(64));
            var state = EffectEditorRestoreState.Capture(data);
            LevelEvent.EncodeCalls = 0;
            state.Rebind();
            Expect(editor.selectedDecorations.Count == 64 && LevelEvent.EncodeCalls <= data.decorations.Count,
                "decoration handoff repeatedly serialized the same candidates for each selected decoration");
            editor.selectedDecorations.Clear();
            state = EffectEditorRestoreState.Capture(data);
            LevelEvent.EncodeCalls = 0;
            state.Rebind();
            Expect(LevelEvent.EncodeCalls == 0, "ordinary editor with no decoration selection scanned the entire decoration list");
        });
        Check("ER06 同层同类型普通事件补回后，检查器按内容重定位原选中的条件事件", () =>
        {
            var data = NewLevel();
            Settings.EffectRemoverDecorations = true;
            data.levelEvents.Add(Event(LevelEventType.SetConditionalEvents, "perfectTag", "keep"));
            var otherFloor = Event(LevelEventType.MoveDecorations, "eventTag", "keep", "tag", "retained");
            otherFloor.floor = 1;
            data.levelEvents.Add(otherFloor);
            data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "ordinary", "tag", "ordinary"));
            data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "keep", "tag", "retained"));
            var editor = OpenStripped(data);
            editor.selectedFloors.Add(editor.floors[2]);
            editor.levelEventsPanel.ShowPanel(LevelEventType.MoveDecorations, 0);
            var previous = editor.levelEventsPanel.selectedEvent;
            EffectRemover.RestoreOriginalLevelData();
            var movements = data.levelEvents.Where(item => item.floor == 2 && item.eventType == LevelEventType.MoveDecorations).ToArray();
            editor.levelEventsPanel.PropertyEvent["tag"] = "edited-after-restore";
            Expect(ReferenceEquals(editor.levelEventsPanel.selectedEvent, movements[1])
                && movements[0].GetString("tag") == "ordinary" && movements[1].GetString("tag") == "edited-after-restore"
                && data.levelEvents.Single(item => item.floor == 1).GetString("tag") == "retained"
                && previous.GetString("tag") == "retained" && editor.SelectionHistoryWrites == 0
                && !EffectRemover.Safety.IsStripped(data), "restored floor inspector edited a preceding ordinary event or another floor");
        });
        Check("ER07 相同内容楼层事件保留重复项次序，属性编辑只改原选中项", () =>
        {
            var data = NewLevel();
            Settings.EffectRemoverDecorations = true;
            data.levelEvents.Add(Event(LevelEventType.SetConditionalEvents, "perfectTag", "keep"));
            data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "ordinary", "tag", "ordinary"));
            data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "keep", "tag", "duplicate"));
            data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "keep", "tag", "duplicate"));
            var editor = OpenStripped(data);
            editor.selectedFloors.Add(editor.floors[2]);
            editor.levelEventsPanel.ShowPanel(LevelEventType.MoveDecorations, 1);
            EffectRemover.RestoreOriginalLevelData();
            var movements = data.levelEvents.Where(item => item.eventType == LevelEventType.MoveDecorations).ToArray();
            editor.levelEventsPanel.PropertyEvent["tag"] = "edited-second-duplicate";
            Expect(ReferenceEquals(editor.levelEventsPanel.selectedEvent, movements[2])
                && movements[0].GetString("tag") == "ordinary" && movements[1].GetString("tag") == "duplicate"
                && movements[2].GetString("tag") == "edited-second-duplicate", "floor event identity collapsed distinct duplicate occurrences");
        });
        Check("ER08 暂停试玩不改事件缓存，返回编辑时按恢复内容重定位序号", () =>
        {
            var data = NewLevel();
            Settings.EffectRemoverDecorations = true;
            data.levelEvents.Add(Event(LevelEventType.SetConditionalEvents, "perfectTag", "keep"));
            data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "ordinary", "tag", "ordinary"));
            data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "keep", "tag", "retained"));
            var editor = new PlaytestEditor();
            OpenStripped(data, editor);
            editor.RememberFloor(2);
            editor.settingsPanel.ShowPanel(LevelEventType.TrackSettings);
            editor.selectedFloors.Add(editor.floors[2]);
            editor.levelEventsPanel.ShowPanel(LevelEventType.MoveDecorations, 0);
            editor.Play();
            bool hiddenInspector = editor.levelEventsPanel.selectedEventType == LevelEventType.None
                && InspectorPanel.RememberedEventType == LevelEventType.MoveDecorations;
            DisableEffects();
            bool deferred = hiddenInspector && editor.cacheSelectedEventIndex == 0 && editor.selectedFloors.Count == 0
                && editor.playMode && editor.pausedInPlayMode
                && editor.levelEventsPanel.selectedEventType == LevelEventType.None
                && InspectorPanel.RememberedEventType == LevelEventType.MoveDecorations
                && ReferenceEquals(editor.settingsPanel.PropertyEvent, data.trackSettings);
            editor.SwitchToEditMode();
            var movements = data.levelEvents.Where(item => item.eventType == LevelEventType.MoveDecorations).ToArray();
            editor.levelEventsPanel.PropertyEvent["tag"] = "edited-after-playtest";
            Expect(deferred && movements.Length == 2 && ReferenceEquals(editor.levelEventsPanel.selectedEvent, movements[1])
                && movements[0].GetString("tag") == "ordinary" && movements[1].GetString("tag") == "edited-after-playtest"
                && editor.cacheSelectedEventIndex == 0, "playtest restoration consumed a stale floor event ordinal");
        });
        foreach (bool playing in new[] { false, true })
        {
            Check("ER09 " + (playing ? "暂停试玩返回" : "普通编辑")
                + "仅选第二个同内容装饰物时保持该项并编辑该项", () =>
            {
                var data = NewLevel();
                data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", "duplicate"));
                data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", "duplicate"));
                var editor = new PlaytestEditor();
                OpenStripped(data, editor);
                editor.RememberFloor(2);
                editor.SelectDecoration(data.decorations[1], jumpToDecoration: false);
                var previous = data.decorations[1];
                if (playing) editor.Play();
                DisableEffects();
                if (playing) editor.SwitchToEditMode();
                editor.levelEventsPanel.PropertyEvent["tag"] = "edited-second-duplicate";
                Expect(editor.selectedDecorations.Count == 1
                    && ReferenceEquals(editor.selectedDecorations[0], data.decorations[1])
                    && ReferenceEquals(editor.levelEventsPanel.selectedEvent, data.decorations[1])
                    && data.decorations[0].GetString("tag") == "duplicate"
                    && data.decorations[1].GetString("tag") == "edited-second-duplicate"
                    && previous.GetString("tag") == "duplicate",
                    (playing ? "paused playtest" : "ordinary editor")
                    + " restored or edited the first identical decoration instead of the selected second occurrence");
            });
        }
        foreach (string windowState in new[] { "hidden", "closing", "active-single", "active-multiple", "active-mixed", "active-empty" })
        {
            Check("ER10 粒子窗口生命周期 " + windowState + " 保持类型、当前绑定及保存保护交接", () =>
            {
                var data = NewLevel();
                data.decorations.Add(Event(LevelEventType.AddParticle, "tag", "particle"));
                data.decorations.Add(Event(LevelEventType.AddParticle, "tag", "particle"));
                data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", "image"));
                var editor = OpenStripped(data);
                editor.SelectDecoration(data.decorations[1], jumpToDecoration: false);
                editor.ShowParticleEditor(editor.levelEventsPanel.selectedEvent);
                var detached = data.decorations.ToArray();
                if (windowState == "hidden" || windowState == "closing")
                {
                    editor.HideParticleEditor();
                    if (windowState == "hidden") editor.CompleteParticleHide();
                    Expect(editor.particleEditor.SelectedEvent == detached[1]
                        && editor.particleEditor.gameObject.activeSelf
                        && editor.particleEditor.gameObject.activeInHierarchy == (windowState == "closing"),
                        "r150 close lifecycle cleared the retained particle target or used activeSelf as visibility");
                    editor.DeselectAllDecorations();
                    editor.SelectDecoration(data.decorations[2], jumpToDecoration: false);
                }
                if (windowState == "active-multiple" || windowState == "active-mixed")
                {
                    editor.SelectDecoration(data.decorations[windowState == "active-multiple" ? 0 : 2],
                        jumpToDecoration: false, ignoreDeselection: true);
                }
                if (windowState == "active-empty") editor.DeselectAllDecorations();
                int particleBindings = editor.particleEditor.SetEventCalls;
                EffectRemover.RestoreOriginalLevelData();
                Expect(!EffectRemover.Safety.IsStripped(data) && editor.buttonSave.interactable,
                    "particle lifecycle interrupted Decode handoff or retained protection after a successful restore");
                if (windowState == "active-single" || windowState == "active-multiple")
                {
                    var target = editor.particleEditor.SelectedEvent;
                    Expect(target.eventType == LevelEventType.AddParticle
                        && ReferenceEquals(target, editor.levelEventsPanel.selectedEvent)
                        && ReferenceEquals(target, editor.particleEditor.inspectorPanel.selectedEvent)
                        && editor.particleEditor.SetEventCalls == particleBindings + 1
                        && editor.particleEditor.gameObject.activeInHierarchy && !editor.ParticleClosePending,
                        "active particle inspector was not rebound to its rebuilt AddParticle selection");
                    target["tag"] = "edited-particle";
                    if (target.isFake) target.ApplyPropertiesToRealEvents();
                    Expect(data.decorations[1].GetString("tag") == "edited-particle"
                        && data.decorations[0].GetString("tag") == (windowState == "active-multiple" ? "edited-particle" : "particle")
                        && detached[0].GetString("tag") == "particle" && detached[1].GetString("tag") == "particle",
                        "particle edits reached a stale duplicate or lost the current multi-selection realEvents");
                }
                else
                {
                    Expect(ReferenceEquals(editor.particleEditor.SelectedEvent, detached[1])
                        && editor.particleEditor.SetEventCalls == particleBindings,
                        "inactive or incompatible selection replaced the remembered particle target");
                    if (windowState != "hidden")
                        Expect(editor.ParticleClosePending, "incompatible active particle inspector remained open");
                    editor.CompleteParticleHide();
                    Expect(!editor.particleEditor.gameObject.activeInHierarchy,
                        "particle close completion did not hide its parent container");
                    editor.ShowParticleEditor(data.decorations[0]);
                    Expect(ReferenceEquals(editor.particleEditor.SelectedEvent, data.decorations[0]),
                        "reopening a hidden particle editor reused its detached remembered target");
                }
            });
        }
        Check("ER11 重定位事件后连续三次试玩返回均保留当前条件事件", () =>
        {
            var data = NewLevel();
            Settings.EffectRemoverDecorations = true;
            data.levelEvents.Add(Event(LevelEventType.SetConditionalEvents, "perfectTag", "keep"));
            data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "ordinary", "tag", "ordinary"));
            data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "keep", "tag", "retained"));
            var editor = new PlaytestEditor();
            OpenStripped(data, editor);
            editor.RememberFloor(2);
            editor.settingsPanel.ShowPanel(LevelEventType.TrackSettings);
            editor.selectedFloors.Add(editor.floors[2]);
            editor.levelEventsPanel.ShowPanel(LevelEventType.MoveDecorations, 0);
            editor.Play();
            DisableEffects();
            LevelEvent restored = null;
            for (int cycle = 0; cycle < 3; cycle++)
            {
                editor.SwitchToEditMode();
                restored ??= data.levelEvents.Last(item => item.eventType == LevelEventType.MoveDecorations);
                Expect(ReferenceEquals(editor.levelEventsPanel.selectedEvent, restored)
                    && editor.levelEventsPanel.EventNumOfTab(LevelEventType.MoveDecorations) == 1
                    && editor.cacheSelectedEventIndex == 0,
                    "playtest cycle " + cycle + " selected a preceding ordinary event or retained the next Play's stale ordinal");
                if (cycle < 2) editor.Play();
            }
            editor.levelEventsPanel.PropertyEvent["tag"] = "edited-after-three-returns";
            Expect(restored.GetString("tag") == "edited-after-three-returns"
                && data.levelEvents.First(item => item.eventType == LevelEventType.MoveDecorations).GetString("tag") == "ordinary"
                && editor.levelEventsPanel.cacheEventIndex == 1,
                "repeated playtest return directed property edits into the ordinary event");
        });
        foreach (string selection in new[] { "empty", "multiple", "settings-last" })
        {
            Check("ER12 普通编辑 " + selection + " 保留两检查器共享的上次事件类型", () =>
            {
                var data = NewLevel();
                data.levelEvents.Add(Event(LevelEventType.SetSpeed, "beatsPerMinute", 100d));
                data.levelEvents.Add(Event(LevelEventType.SetSpeed, "beatsPerMinute", 200d));
                var editor = OpenStripped(data);
                editor.settingsPanel.ShowPanel(LevelEventType.TrackSettings);
                editor.SelectFloor(editor.floors[2], cameraJump: false);
                editor.levelEventsPanel.ShowPanel(LevelEventType.SetSpeed, 1);
                if (selection == "empty") editor.DeselectFloors();
                if (selection == "multiple") editor.MultiSelectFloors(editor.floors[1], editor.floors[3]);
                if (selection == "settings-last") editor.settingsPanel.ShowPanel(LevelEventType.TrackSettings);
                var remembered = InspectorPanel.RememberedEventType;
                EffectRemover.RestoreOriginalLevelData();
                Expect(InspectorPanel.RememberedEventType == remembered
                    && ReferenceEquals(editor.settingsPanel.PropertyEvent, data.trackSettings),
                    "refreshing an inspector overwrote the original shared type cache or retained old settings");
                if (selection != "settings-last")
                {
                    Expect(editor.selectedFloors.Count == (selection == "empty" ? 0 : 3),
                        "restoration changed empty or multiple floor selection");
                    editor.SelectFloor(editor.floors[2], cameraJump: false);
                    Expect(editor.levelEventsPanel.selectedEventType == LevelEventType.SetSpeed,
                        "the next floor selection lost its remembered SetSpeed tab");
                }
                else Expect(ReferenceEquals(editor.levelEventsPanel.selectedEvent, data.levelEvents.Last()),
                    "the settings cache overrode the floor inspector's selected SetSpeed event");
            });
        }
        foreach (string selection in new[] { "empty-tile", "deselect", "shift", "settings-last" })
        {
            Check("ER13 试玩返回 " + selection + " 只重定位实际选中砖块的事件并写入正确属性", () =>
            {
                var data = NewLevel();
                Settings.EffectRemoverDecorations = true;
                data.levelEvents.Add(Event(LevelEventType.SetConditionalEvents, "perfectTag", "keep"));
                data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "ordinary", "tag", "first"));
                data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "keep", "tag", "second"));
                data.levelEvents.Add(new LevelEvent(0, LevelEventType.SetSpeed) { ["beatsPerMinute"] = 123d });
                data.levelEvents.Add(new LevelEvent(3, LevelEventType.Bloom) { ["intensity"] = 10d });
                data.levelEvents.Add(new LevelEvent(3, LevelEventType.Bloom) { ["intensity"] = 30d });
                var editor = new PlaytestEditor();
                OpenStripped(data, editor);
                editor.SelectFloor(editor.floors[2]);
                editor.levelEventsPanel.ShowPanel(LevelEventType.MoveDecorations);
                if (selection == "empty-tile") editor.SelectFloor(editor.floors[3]);
                if (selection == "deselect") editor.DeselectFloors();
                if (selection == "settings-last") editor.settingsPanel.ShowPanel(LevelEventType.TrackSettings);
                editor.Play();
                DisableEffects();
                editor.SwitchToEditMode(holdingShift: selection == "shift", currentFloor: 3);
                var panel = editor.levelEventsPanel;
                int floor = selection == "deselect" ? 0 : selection == "settings-last" ? 2 : 3;
                var expected = floor == 0 ? LevelEventType.SetSpeed : floor == 2 ? LevelEventType.MoveDecorations : LevelEventType.Bloom;
                var events = editor.GetFloorEvents(floor, expected);
                int index = floor == 2 ? 1 : 0;
                Expect(editor.selectedFloors.Count == 1 && editor.selectedFloors[0] == editor.floors[floor]
                    && panel.selectedEventType == expected && panel.cacheEventIndex == index
                    && events.Count > index && ReferenceEquals(panel.selectedEvent, events[index])
                    && ReferenceEquals(panel.PropertyEvent, panel.selectedEvent),
                    $"return to floor {floor} expected {expected}[{index}], bound {panel.selectedEventType}[{panel.cacheEventIndex}]");
                if (floor == 3)
                {
                    panel.PropertyEvent["intensity"] = 42d;
                    Expect(events.Count == 2 && Convert.ToDouble(events[0]["intensity"]) == 42d
                        && Convert.ToDouble(events[1]["intensity"]) == 30d, "a previous floor's ordinal redirected the Bloom edit");
                }
            });
        }
        Check("ER14 暂停再继续试玩保留镜头队列，退出试玩只重建一次并解除当前原谱保护", () =>
        {
            var data = NewLevel();
            var camera = Event(LevelEventType.MoveCamera);
            data.levelEvents.Add(camera);
            var editor = new PlaytestEditor();
            OpenStripped(data, editor);
            editor.SelectFloor(editor.floors[2]);
            editor.Play();
            DisableEffects();
            editor.TickCoroutines();
            editor.pausedInPlayMode = false;
            editor.TickCoroutines();
            Expect(editor.SceneRebuilds == 0 && editor.DecorationRebuilds == 0 && editor.BackgroundRebuilds == 0
                && data.levelEvents.Count == 1 && ReferenceEquals(data.levelEvents[0], camera)
                && !EffectRemover.OnSaveLevelPrefix(editor) && !editor.buttonSave.interactable,
                "a live playtest was rebuilt, its events were replaced, or its save protection was dropped");
            editor.SelectionHistoryWrites = 0;
            editor.SwitchToEditMode();
            editor.TickCoroutines();
            Expect(editor.SceneRebuilds == 1 && editor.DecorationRebuilds == 1 && editor.BackgroundRebuilds == 1
                && data.levelEvents.Count == 2 && !data.levelEvents.Contains(camera) && editor.SelectionHistoryWrites == 1
                && editor.changingState == 0 && EffectRemover.OnSaveLevelPrefix(editor) && editor.buttonSave.interactable,
                "return from playtest lost the restore, repeated selection history or left the original save locked");
        });
        foreach (string change in new[] { "scene", "editor", "history-copy", "reload", "enable", "edit" })
        {
            Check("ER15 试玩等待期间 " + change + " 过期回调不得覆盖新谱、当前修改或解除保存保护", () =>
            {
                var data = NewLevel();
                data.levelEvents.Add(Event(LevelEventType.SetSpeed, "beatsPerMinute", 123d));
                var editor = new PlaytestEditor();
                OpenStripped(data, editor);
                editor.Play();
                DisableEffects();
                Expect(EffectRemover.Safety.IsStripped(data) && data.levelEvents.Count == 1,
                    "the restore ran before the pending playtest could change " + change);
                if (change == "scene") UnityEngine.SceneManagement.SceneManager.Active = "scnGame";
                if (change == "editor") scnEditor.instance = new scnEditor { customLevel = editor.customLevel };
                if (change == "history-copy")
                {
                    var copy = new LevelData();
                    copy.levelEvents.Add(new LevelEvent(data.levelEvents[0]));
                    EffectRemover.Safety.Copy(data, copy);
                    editor.customLevel.levelData = copy;
                }
                if (change == "reload")
                {
                    Settings.EffectRemoverOn = true;
                    data.levelEvents.Add(Event(LevelEventType.Bloom, "intensity", 99d));
                    EffectRemover.OnLevelDataDecode(data);
                    EffectRemover.OnLevelLoaded(data, editor.customLevel.levelPath, true);
                    Settings.EffectRemoverOn = false;
                }
                if (change == "enable") Settings.EffectRemoverOn = true;
                if (change == "edit") data.levelEvents[0]["beatsPerMinute"] = 234d;
                var current = editor.levelData;
                string before = current.Encode();
                try
                {
                    editor.playMode = editor.pausedInPlayMode = false;
                    editor.inStrictlyEditingMode = true;
                    editor.TickCoroutines();
                }
                finally
                {
                    UnityEngine.SceneManagement.SceneManager.Active = "scnEditor";
                    scnEditor.instance = editor;
                }
                Expect(current.Encode() == before && editor.SceneRebuilds == 0
                    && EffectRemover.Safety.IsStripped(current) && !EffectRemover.OnSaveLevelPrefix(editor),
                    "a stale restore replaced or unprotected the current data after " + change);
            });
        }
        foreach (bool history in new[] { false, true })
        {
            Check("ER16 禁用模组后仍能完成延迟还原，临时保护只随剩余历史保留 history=" + history, () =>
            {
                var data = NewLevel();
                var editor = new PlaytestEditor();
                OpenStripped(data, editor);
                var copy = new LevelData();
                if (history)
                {
                    EffectRemover.Safety.Copy(data, copy);
                    editor.redoStates.Add(new scnEditor.LevelState { data = copy });
                }
                editor.Play();
                try
                {
                    Expect(EffectRemover.TryPrepareForDisable() && DisabledEffectSaveGuard.Installed
                        && !EffectRemover.OnSaveLevelPrefix(editor), "disabled owner failed to protect a pending restore");
                    editor.SwitchToEditMode();
                    Expect(DisabledEffectSaveGuard.Installed == history && editor.SceneRebuilds == 1
                        && EffectRemover.OnSaveLevelPrefix(editor) && editor.buttonSave.interactable
                        && editor.redoStates.Count == (history ? 1 : 0)
                        && (!history || !EffectRemover.Safety.CanWrite(copy, editor.customLevel.levelPath, false)),
                        "disabled owner or redo protection outlived its source or was released early");
                }
                finally { EffectRemover.ResumeAfterEnable(); }
            });
        }
        Check("ER17 条件按完整 eventTag 和游戏的六个无条件标签匹配，大小写、空格与全角字符原样保留", () =>
        {
            foreach (string tag in new[] { "cp art", "cp  art", "cp\u3000art", " ", "", "None", "없음", "ＮＯＮＥ" })
                CheckTag(Event(LevelEventType.SetConditionalEvents, "onCheckpointTag", tag), tag, true);
            foreach (string marker in new[] { "NONE", "无", "無", "AUCUN", "ŽÁDNÝ", "NICHTS" })
                CheckTag(Event(LevelEventType.SetConditionalEvents, "onCheckpointTag", marker), marker, false);
            foreach (string other in new[] { "cp other", "cp ", " cp", "Cp", "cp\u3000other" })
                CheckTag(Event(LevelEventType.SetConditionalEvents, "onCheckpointTag", "cp"), other, false);
        });
        Check("ER18 条件只匹配同层启用事件，旧 hit/barely/miss 仅补缺少具体标签的一侧", () =>
        {
            var condition = Event(LevelEventType.SetConditionalEvents, "perfectTag", "yes");
            condition.floor = 1;
            CheckTag(condition, "yes", false);
            condition.floor = 2;
            condition.active = false;
            CheckTag(condition, "yes", false);
            condition.active = true;
            CheckTag(condition, "yes", false, active: false);
            CheckTag(condition, "yes", true);
            CheckTag(Event(LevelEventType.SetConditionalEvents, "lossTag", "loss"), "loss", true);
            foreach (var pair in new[] { ("hitTag", "earlyPerfectTag", "latePerfectTag"),
                ("barelyTag", "veryEarlyTag", "veryLateTag"), ("missTag", "tooEarlyTag", "tooLateTag") })
            {
                var branch = Event(LevelEventType.SetConditionalEvents, pair.Item1, "legacy", pair.Item2, "early", pair.Item3, "late");
                CheckTag(branch, "legacy", false);
                CheckTag(branch, "early", true);
                CheckTag(branch, "late", true);
                branch[pair.Item3] = "无";
                CheckTag(branch, "legacy", true);
                branch[pair.Item3] = "late";
                branch[pair.Item2] = "";
                CheckTag(branch, "legacy", true);
            }
        });
        Check("ER19 目标 tag 仅按半角空格拆分，保留重复项、无标签组及同目标的关联动作", () =>
        {
            var data = NewLevel();
            Settings.EffectRemoverDecorations = true;
            var condition = Event(LevelEventType.SetConditionalEvents, "perfectTag", "keep");
            var move = Event(LevelEventType.MoveDecorations, "eventTag", "keep", "tag", "art  art  字\u3000画 \u3000");
            var caption = Event(LevelEventType.SetText, "eventTag", "keep", "tag", "  ");
            var linked = Event(LevelEventType.MoveDecorations, "eventTag", "ordinary", "tag", "art");
            data.levelEvents.AddRange(new[] { condition, move, linked, caption });
            var kept = new[] { "foo art", "foo art", "字\u3000画", "\u3000", "" }
                .Select(tag => Event(LevelEventType.AddDecoration, "tag", tag)).ToArray();
            data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", "字 画"));
            data.decorations.AddRange(kept);
            data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", "foo"));
            EffectRemover.Remove(data);
            Expect(data.decorations.SequenceEqual(kept) && data.levelEvents.SequenceEqual(new[] { condition, move, linked, caption }),
                "target tag matching changed the order, expanded a secondary alias, or lost a retained duplicate/group");
        });
        foreach (bool redo in new[] { false, true })
        {
            Check("ER20 还原仅重映射当前数据的纯选择历史，保留重复装饰、选择顺序及快照边界 redo=" + redo, () =>
            {
                var data = NewLevel();
                Settings.EffectRemoverDecorations = true;
                data.levelEvents.Add(Event(LevelEventType.SetConditionalEvents, "perfectTag", "keep"));
                data.levelEvents.Add(Event(LevelEventType.MoveDecorations, "eventTag", "keep", "tag", "A B hidden"));
                foreach (string tag in new[] { "removed", "hidden", "A", "A", "B" })
                    data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", tag));
                data.decorations[1].active = false; // UpdateDecorationObjects 跳过未启用装饰。
                var editor = OpenStripped(data);
                foreach (var item in data.decorations.Where(item => item.active))
                    editor.allDecorations.Add(new scrDecoration { sourceLevelEvent = item });
                var stack = redo ? editor.redoStates : editor.undoStates;
                var older = new scnEditor.LevelState { selectedDecorationIndices = new[] { 1 } };
                var boundary = new scnEditor.LevelState { data = new LevelData(), selectedDecorationIndices = new[] { 0 } };
                stack.Add(older);
                stack.Add(boundary);
                stack.Add(new scnEditor.LevelState { selectedDecorationIndices = new[] { 2, 0 } });
                stack.Add(new scnEditor.LevelState { selectedDecorationIndices = new[] { 1 } });
                if (!redo) editor.SelectDecoration(data.decorations[3]);
                DisableEffects();
                Expect(stack.Count == 4 && older.selectedDecorationIndices.Single() == 1
                    && boundary.selectedDecorationIndices.Single() == 0 && ReferenceEquals(stack[1], boundary)
                    && !EffectRemover.Safety.IsStripped(data), "history cleared or migrated past a level snapshot");
                editor.UndoOrRedo(redo);
                editor.levelEventsPanel.PropertyEvent["tag"] = "edited";
                Expect(data.decorations[3].GetString("tag") == "edited" && data.decorations[2].GetString("tag") == "A"
                    && data.decorations[0].GetString("tag") == "removed" && EffectRemover.OnSaveLevelPrefix(editor),
                    "undo/redo directed a property edit at the wrong duplicate after restoring a preceding decoration");
                editor.UndoOrRedo(redo);
                Expect(editor.selectedDecorations.SequenceEqual(new[] { data.decorations[4], data.decorations[2] }),
                    "undo/redo lost a multi-selection or reversed its order");
            });
        }
        Check("ER21 去粒子独立移除自动播放装饰及发射/设置事件，还原时保留普通装饰", () =>
        {
            foreach (bool remove in new[] { false, true })
            {
                var data = NewLevel();
                Settings.EffectRemoverParticles = remove;
                data.decorations.Add(Event(LevelEventType.AddParticle, "autoPlay", true));
                data.decorations.Add(Event(LevelEventType.AddDecoration, "tag", "ordinary"));
                data.levelEvents.Add(Event(LevelEventType.SetParticle));
                data.levelEvents.Add(Event(LevelEventType.EmitParticle));
                var editor = OpenStripped(data);
                Expect(data.decorations.Count == (remove ? 1 : 2) && data.decorations.Last().GetString("tag") == "ordinary"
                    && data.levelEvents.Count == (remove ? 0 : 2) && !EffectRemover.OnSaveLevelPrefix(editor),
                    "particle removal ignored decorations, stripped ordinary art or changed the disabled case");
                DisableEffects();
                Expect(data.decorations.Count == 2 && data.decorations[0].eventType == LevelEventType.AddParticle
                    && data.levelEvents.Count == 3 && EffectRemover.OnSaveLevelPrefix(editor), "particle snapshot was not restored");
            }
        });
        return results.ToArray();
        void Check(string label, Action scenario)
        {
            try { scenario(); results.Add("✓ " + label); }
            catch (Exception error) { results.Add("✗ " + label + ": " + error.Message); }
        }
    }
    private static void CheckTag(LevelEvent condition, string tag, bool keep, bool active = true)
    {
        var data = NewLevel();
        Settings.EffectRemoverDecorations = true;
        var move = Event(LevelEventType.MoveDecorations, "eventTag", tag, "tag", "art");
        move.active = active;
        var art = Event(LevelEventType.AddDecoration, "tag", "art");
        data.levelEvents.AddRange(new[] { condition, move });
        data.decorations.Add(art);
        EffectRemover.Remove(data);
        Expect(data.levelEvents.Contains(move) == keep && data.decorations.Contains(art) == keep,
            $"expected retained={keep}, condition={GDMiniJSON.Json.Serialize(condition.Encode())} active={condition.active}, eventTag='{tag}' active={active}");
    }
    private static void DisableEffects()
    {
        Settings.EffectRemoverOn = false;
        EffectRemover.RestoreOriginalLevelData();
    }
    private static LevelData NewLevel()
    {
        foreach (var field in typeof(Settings).GetFields()) if (field.FieldType == typeof(bool)) field.SetValue(null, false);
        Settings.EffectRemoverOn = true; Settings.EffectRemoverFilters = true;
        return new LevelData { levelEvents = new List<LevelEvent> { Event(LevelEventType.Bloom, "intensity", 20d) } };
    }
    private static scnEditor OpenStripped(LevelData data, scnEditor editor = null)
    {
        EffectRemover.OnLevelDataDecode(data);
        var game = scnGame.instance = new scnGame { levelData = data, levelPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SpectreReplay-effect-restore.adofai") };
        editor ??= new scnEditor();
        editor.customLevel = game;
        scnEditor.instance = editor;
        EffectRemover.OnLevelLoaded(data, game.levelPath, true);
        return editor;
    }
    private static LevelEvent Event(LevelEventType type, params object[] properties)
    {
        var result = new LevelEvent(2, type);
        for (int i = 0; i < properties.Length; i += 2) result[(string)properties[i]] = properties[i + 1];
        return result;
    }
    private static void Expect(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
""";
}
