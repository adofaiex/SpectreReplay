using System;
using System.Collections.Generic;
using SpectreReplay.API;
using SpectreReplay.Features.Replay;

namespace SpectreReplay.Features.VideoRender;

// Main-thread only. A failed/canceled entry is put back at the front and waits
// for explicit Resume; callbacks cannot silently switch the batch to a new level.
internal static class VideoRenderQueue
{
    private sealed class Entry
    {
        internal ReplayData Replay;
        internal int RecordingGeneration;
        internal string SourceFingerprint;

        internal bool Matches(ReplayData current)
        {
            if (current == null) return false;
            if (ReferenceEquals(current, Replay)) return current.RecordingGeneration == RecordingGeneration;
            return SourceFingerprint != null && SourceFingerprint == current.SourceFingerprint;
        }
        internal string Level;
        internal RenderEncodingSettings Settings;
        internal VideoRender.RenderRange Range;
    }
    private static readonly LinkedList<Entry> pending = new();
    private static Entry running;
    internal static bool Paused { get; private set; } = true;
    internal static bool AutoStartRequested;
    internal static int Count => pending.Count;
    internal static string Error = "";

    private static string LevelIdentity()
    {
        if (ADOBase.lm == null || ADOBase.lm.listFloors == null || ADOBase.lm.listFloors.Count < 2
            || scnGame.instance?.levelData == null) return null;
        return (ADOBase.isLevelEditor ? "editor:" : "game:") + ADOBase.levelPath + ":" + GCS.internalLevelName
            + ":" + StableHash.Of(scnGame.instance.levelData.Encode());
    }

    internal static void Add()
    {
        try
        {
            string level = LevelIdentity();
            if (VideoRender.Active || SpectreState.data == null || level == null || pending.Count >= 32)
                throw new InvalidOperationException(Ui.Loc.T("render.queue.unavailable"));
            var options = new RenderEncodingSettings { StartFloor = VideoRenderJob.ResolveRequestedStartFloor() };
            pending.AddLast(new Entry { Replay = SpectreState.data,
                SourceFingerprint = SpectreState.data.SourceFingerprint,
                RecordingGeneration = SpectreState.data.RecordingGeneration, Level = level, Settings = options,
                Range = VideoRender.RenderRange.FromTimeline() });
            Error = "";
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    internal static void Resume()
    {
        Paused = false;
        Advance();
    }

    internal static void Pause() { Paused = true; }
    internal static void Clear() { pending.Clear(); Paused = true; Error = ""; }

    internal static bool KeepReplay(ReplayData source)
    {
        foreach (Entry entry in pending)
            if (entry.Matches(source)) return true;
        return false;
    }

    internal static void OnFinished(SpectreAPI.RenderEndStatus result, ReplayData source)
    {
        if (running == null || !ReferenceEquals(running.Replay, source)) return;
        // CPU retry owns this entry until its final outcome. A public callback
        // may already have started it; do not advance a second job here.
        if (VideoRender.CpuRetryPending || VideoRender.Job?.IsCpuRetryFor(source) == true) return;
        if (result != SpectreAPI.RenderEndStatus.Completed)
        {
            pending.AddFirst(running);
            Paused = true;
        }
        running = null;
        if (VideoRender.Active) Paused = true;
        MainThread.Defer(Advance);
    }

    private static void Advance()
    {
        if (Paused || running != null || pending.Count == 0 || VideoRender.Active || VideoRender.CpuRetryPending) return;
        Entry next = pending.First.Value;
        try
        {
            var current = SpectreState.data;
            if (!next.Matches(current) || LevelIdentity() != next.Level)
                throw new InvalidOperationException(Ui.Loc.T("render.queue.changed"));
            AutoStartRequested = true;
            if (!VideoRender.TryStartQueued(next.Range, next.Settings))
                throw new InvalidOperationException(Ui.Loc.T("render.queue.unavailable"));
            pending.RemoveFirst();
            next.Replay = current;
            next.RecordingGeneration = current.RecordingGeneration;
            running = next;
            Error = "";
        }
        catch (Exception ex) { Error = ex.Message; Paused = true; }
        finally { AutoStartRequested = false; }
    }
}
