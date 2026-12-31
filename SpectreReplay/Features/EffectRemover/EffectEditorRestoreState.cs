using System.Collections.Generic;
using System.Reflection;
using ADOFAI;
using UnityEngine.SceneManagement;

namespace SpectreReplay.Features.EffectRemover;

// LevelData.Decode replaces its event collections, while the editor keeps direct references
// in inspectors, selected decorations and scene indicators. Rebuild them as UndoOrRedo does.
internal sealed class EffectEditorRestoreState
{
    private readonly scnEditor editor;
    private readonly List<int> floors;
    private readonly List<(string Identity, int Occurrence)> decorations;
    private readonly List<scnEditor.LevelState> selectionHistory = new();
    private readonly Dictionary<int, (string Identity, int Occurrence)> historyKeys = new();
    private readonly LevelEventType floorEventType;
    private readonly int floorEventIndex;
    private readonly int floorEventFloor;
    private readonly string floorEventIdentity;
    private readonly int floorEventOccurrence;
    private readonly LevelEventType settingsEventType;
    private readonly FieldInfo rememberedEventTypeField;
    private readonly LevelEventType rememberedEventType;
    private readonly FieldInfo rememberedFloorField;
    private readonly int? rememberedFloor;

    private EffectEditorRestoreState(scnEditor editor)
    {
        this.editor = editor;
        floors = editor.selectedFloors.ConvertAll(floor => floor.seqID);
        CaptureSelectionHistory(editor.undoStates);
        CaptureSelectionHistory(editor.redoStates);
        decorations = CaptureDecorations(editor.selectedDecorations);
        // Both inspectors write this cache. It need not be the visible floor tab.
        rememberedEventTypeField = typeof(InspectorPanel).GetField("cacheSelectedEventType",
            BindingFlags.Static | BindingFlags.NonPublic);
        if (rememberedEventTypeField?.FieldType != typeof(LevelEventType)) rememberedEventTypeField = null;
        rememberedEventType = rememberedEventTypeField?.GetValue(null) is LevelEventType rememberedType
            ? rememberedType : editor.levelEventsPanel.selectedEventType;
        floorEventType = editor.levelEventsPanel.selectedEventType;
        floorEventIndex = editor.levelEventsPanel.EventNumOfTab(floorEventType);
        settingsEventType = editor.settingsPanel.selectedEventType;
        // ShowPanel(None) leaves selectedEvent pointing at the previous floor.
        // Only the current floor's actual tab and ordinal identify a selection.
        var selectedEvent = editor.levelEventsPanel.selectedEvent;
        if (floors.Count == 1 && selectedEvent != null && selectedEvent.floor == floors[0]
            && selectedEvent.eventType == floorEventType)
        {
            floorEventFloor = selectedEvent.floor;
            var events = editor.GetFloorEvents(floorEventFloor, floorEventType);
            if (events != null && floorEventIndex >= 0 && floorEventIndex < events.Count
                && ReferenceEquals(events[floorEventIndex], selectedEvent))
                floorEventIdentity = GDMiniJSON.Json.Serialize(selectedEvent.Encode());
            // Identical retained events keep their relative occurrence when ordinary
            // events of the same type are restored ahead of them.
            for (int i = 0; floorEventIdentity != null && i < floorEventIndex; i++)
                if (GDMiniJSON.Json.Serialize(events[i].Encode()) == floorEventIdentity)
                    floorEventOccurrence++;
        }
        // These are private implementation details, so resolve them per instance and
        // tolerate their absence/type changes in other game assemblies.
        rememberedFloorField = OptionalField("lastSelectedFloor", typeof(scrFloor));
        if (rememberedFloorField?.GetValue(editor) is scrFloor lastFloor && lastFloor != null)
            rememberedFloor = lastFloor.seqID;
    }

    internal static EffectEditorRestoreState Capture(LevelData data)
    {
        var editor = scnEditor.instance;
        if (SceneManager.GetActiveScene().name != "scnEditor" || editor == null
            || editor.customLevel == null || !ReferenceEquals(editor.customLevel.levelData, data)
            || editor.levelEventsPanel == null || editor.settingsPanel == null) return null;
        return new EffectEditorRestoreState(editor);
    }

    internal void Rebind()
    {
        // Selection refreshes must not create undo entries or clear redo history.
        using (new SaveStateScope(editor, skipSaving: true))
        {
            editor.DeselectFloors();
            editor.DeselectAllDecorations();
            editor.levelEventsPanel.selectedEvent = null;
            editor.levelEventsPanel.ShowPanel(LevelEventType.None);
            editor.RemakePath();
            editor.UpdateDecorationObjects();
            editor.UpdateBackgroundSprites();
            editor.cacheSelectedEventIndex = 0;
            // Both inspectors write the shared type cache. Restore that cache
            // once all of their controls have been rebound.
            editor.settingsPanel.ShowPanel(settingsEventType);
            if (rememberedFloor is int floorIndex)
                rememberedFloorField.SetValue(editor,
                    floorIndex >= 0 && floorIndex < editor.floors.Count ? editor.floors[floorIndex] : null);
            if (floors.Count == 1)
            {
                editor.SelectFloor(editor.floors[floors[0]], cameraJump: false);
                // A previously empty floor may now have events. Keep the tab that
                // SelectFloor opened instead of hiding it or copying a stale ordinal.
                if (floorEventIdentity != null)
                    editor.levelEventsPanel.ShowPanel(floorEventType, RestoredFloorEventIndex(floorEventIndex));
            }
            else if (floors.Count > 1)
            {
                editor.MultiSelectFloors(editor.floors[floors[0]], editor.floors[floors[floors.Count - 1]]);
            }

            foreach (LevelEvent decoration in MatchDecorations(decorations))
                editor.SelectDecoration(decoration, jumpToDecoration: false, showPanel: false, ignoreDeselection: true);
            if (editor.selectedDecorations.Count > 0)
            {
                var last = editor.selectedDecorations[editor.selectedDecorations.Count - 1];
                editor.levelEventsPanel.ShowInspector(show: true, forceAction: true);
                editor.levelEventsPanel.ShowPanel(last.eventType);
            }
            editor.propertyControlDecorationsList.RefreshItemsList(forceRefreshAll: true);
            // Either inspector may have written this shared cache most recently.
            // Refreshing controls must preserve that order even with no selection.
            rememberedEventTypeField?.SetValue(null, rememberedEventType);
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
        }
    }

    private FieldInfo OptionalField(string name, System.Type fieldType)
    {
        var field = editor.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return field?.FieldType == fieldType ? field : null;
    }

    private int RestoredFloorEventIndex(int fallback)
    {
        int index = 0, occurrence = 0;
        foreach (LevelEvent candidate in editor.levelData.levelEvents)
        {
            if (candidate.floor != floorEventFloor || candidate.eventType != floorEventType) continue;
            if (GDMiniJSON.Json.Serialize(candidate.Encode()) == floorEventIdentity
                && occurrence++ == floorEventOccurrence) return index;
            index++;
        }
        return fallback;
    }

    private void CaptureSelectionHistory(List<scnEditor.LevelState> stack)
    {
        // r152 的纯选择记录不带 LevelData，沿用出栈时的当前谱面。越过首个完整快照后，
        // 更早的索引属于另一份数据，改写它们会破坏原来的撤销或重做结果。
        for (int i = stack.Count - 1; i >= 0; i--)
        {
            var state = stack[i];
            if (state.data != null) break;
            if (state.selectedDecorationIndices?.Length > 0) selectionHistory.Add(state);
        }
    }

    private List<(string Identity, int Occurrence)> CaptureDecorations(List<LevelEvent> selected)
    {
        var result = new List<(string Identity, int Occurrence)>(selected.Count);
        if (selected.Count == 0 && selectionHistory.Count == 0) return result;
        // Occurrence belongs to the complete source collection. Counting only selected
        // items would turn a selection of the second identical decoration into the first.
        var occurrences = new Dictionary<string, int>();
        var selections = new Dictionary<LevelEvent, (string Identity, int Occurrence)>();
        foreach (LevelEvent decoration in editor.levelData.decorations)
        {
            string identity = DecorationIdentity(decoration);
            occurrences.TryGetValue(identity, out int occurrence);
            selections.Add(decoration, (identity, occurrence));
            occurrences[identity] = occurrence + 1;
        }
        // SaveState 记的是场景对象序号。未启用的装饰不会实例化，不能直接把它当数据下标。
        foreach (var state in selectionHistory)
        {
            foreach (int index in state.selectedDecorationIndices)
            {
                if (index < 0 || index >= editor.allDecorations.Count || historyKeys.ContainsKey(index)) continue;
                var source = editor.allDecorations[index]?.sourceLevelEvent;
                if (source != null && selections.TryGetValue(source, out var key)) historyKeys.Add(index, key);
            }
        }
        foreach (LevelEvent decoration in selected)
            if (selections.TryGetValue(decoration, out var selection))
                result.Add(selection);
        return result;
    }

    private List<LevelEvent> MatchDecorations(List<(string Identity, int Occurrence)> identities)
    {
        var result = new List<LevelEvent>(identities.Count);
        if (identities.Count == 0 && selectionHistory.Count == 0) return result;
        // Index restored events once. Repeated selections must not repeatedly serialize
        // the entire level. Preserve each selected occurrence among identical events.
        var byIdentity = new Dictionary<string, List<LevelEvent>>();
        foreach (LevelEvent decoration in editor.levelData.decorations)
        {
            string identity = DecorationIdentity(decoration);
            if (!byIdentity.TryGetValue(identity, out var matches))
                byIdentity.Add(identity, matches = new List<LevelEvent>());
            matches.Add(decoration);
        }
        foreach (var selection in identities)
            if (byIdentity.TryGetValue(selection.Identity, out var matches) && selection.Occurrence < matches.Count)
                result.Add(matches[selection.Occurrence]);
        if (selectionHistory.Count > 0) RebindSelectionHistory(byIdentity);
        return result;
    }

    private void RebindSelectionHistory(Dictionary<string, List<LevelEvent>> byIdentity)
    {
        // UndoOrRedo 直接索引新 decorations。失效项只能丢弃，沿用旧序号会选中刚补回的装饰。
        var restored = editor.levelData.decorations;
        var positions = new Dictionary<LevelEvent, int>(restored.Count);
        for (int i = 0; i < restored.Count; i++) positions.Add(restored[i], i);
        foreach (var state in selectionHistory)
        {
            var indices = new List<int>(state.selectedDecorationIndices.Length);
            foreach (int oldIndex in state.selectedDecorationIndices)
            {
                if (historyKeys.TryGetValue(oldIndex, out var key) && byIdentity.TryGetValue(key.Identity, out var matches)
                    && key.Occurrence < matches.Count) indices.Add(positions[matches[key.Occurrence]]);
            }
            state.selectedDecorationIndices = indices.ToArray();
        }
    }

    private static string DecorationIdentity(LevelEvent decoration)
        => GDMiniJSON.Json.Serialize(decoration.Encode());
}
