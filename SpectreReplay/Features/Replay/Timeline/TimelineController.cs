using System;
using System.Collections.Generic;
using UnityEngine;

namespace SpectreReplay.Features.Replay;

/// <summary>
/// 时间轴的命令入口。UI 只调用这里，不直接改回放游标或渲染协程。
/// 选区 = 循环播放范围：seek 钳制在选区内，游标越过终点自动回到起点。
/// </summary>
internal static class TimelineController
{
    internal static readonly ReplayTimelineState State = new ReplayTimelineState();

    private sealed class SeekRequest
    {
        internal ReplayData Replay;
        internal double SongPosition;
        internal int Floor;
        internal scnEditor Editor;
        internal string RestartLevelPath;
        internal bool Scheduled;
    }

    private static SeekRequest pendingSeek;

    internal static bool InputCaptured { get; private set; }

    /// <summary>选区是否激活（非全范围）。激活时 seek 钳制且循环。</summary>
    internal static bool SelectionActive
    {
        get
        {
            var sel = State.Selection;
            var dur = State.Duration;
            return dur > 0 && (sel.Start > 0.01 || sel.End < dur - 0.01);
        }
    }

    /// <summary>当前游标对应的地板编号（0-based）。关卡未载入返回 -1。</summary>
    internal static int CurrentFloor
    {
        get
        {
            var floors = ADOBase.lm?.listFloors;
            if (floors == null || floors.Count == 0) return -1;
            return State.Index.FindFloorIndexAtOrBefore(State.Cursor);
        }
    }

    /// <summary>选区起点对应的地板编号（0-based）。关卡未载入返回 -1。</summary>
    internal static int SelectionStartFloor
    {
        get
        {
            var floors = ADOBase.lm?.listFloors;
            if (floors == null || floors.Count == 0) return -1;
            return State.Index.FindFloorIndexAtOrBefore(State.Selection.Start);
        }
    }

    /// <summary>选区终点对应的地板编号（0-based）。关卡未载入返回 -1。</summary>
    internal static int SelectionEndFloor
    {
        get
        {
            var floors = ADOBase.lm?.listFloors;
            if (floors == null || floors.Count == 0) return -1;
            return State.Index.FindFloorIndexAtOrBefore(State.Selection.End);
        }
    }

    /// <summary>总地板数。关卡未载入返回 0。</summary>
    internal static int TotalFloors => ADOBase.lm?.listFloors?.Count ?? 0;

    internal static void SetInputCaptured(bool value)
    {
        InputCaptured = value;
    }

    internal static void Load(ReplayData source, IReadOnlyList<double> floorTimes)
    {
        pendingSeek = null;
        if (source == null)
        {
            State.Clear();
            return;
        }
        State.Load(source, floorTimes);
    }

    internal static void Clear()
    {
        pendingSeek = null;
        State.Clear();
    }

    internal static void Tick(double songPosition)
    {
        if (pendingSeek != null) return;
        State.SetCursor(songPosition);
        // 循环：选区激活且游标越过终点 → seek 回起点
        if (SelectionActive && SpectreState.is_playing)
        {
            var sel = State.Selection;
            if (songPosition >= sel.End)
                Seek(sel.Start);
        }
    }

    internal static void RefreshCurrentLevel()
    {
        if (State.Source == null)
            return;
        var floors = ADOBase.lm?.listFloors;
        if (floors == null || floors.Count == 0)
            return;
        var times = new List<double>(floors.Count);
        for (int i = 0; i < floors.Count; i++)
            times.Add(floors[i].entryTime);
        State.UpdateFloorTimes(times);
    }

    /// <summary>拖拽过程中只更新视觉游标，不触发实际 seek。</summary>
    internal static void PreviewSeek(double songPosition)
    {
        if (State.Source == null)
            return;
        double t = State.Index.Clamp(songPosition);
        if (SelectionActive)
            t = ClampToSelection(t);
        State.SetCursor(t);
    }

    /// <summary>提交跳转。结算后回放已经停止，但编辑器可能仍在试玩。</summary>
    internal static bool Seek(double songPosition)
    {
        pendingSeek = null;
        if (State.Source == null || !ReferenceEquals(State.Source, SpectreState.data))
            return false;

        double target = State.Index.Clamp(songPosition);
        if (SelectionActive)
            target = ClampToSelection(target);
        State.SetCursor(target);

        int floor = ReplayPlayer.FindFloorAtTime(target);
        if (floor < 0) return false;
        bool inEditor = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "scnEditor";
        var editor = inEditor ? ADOBase.editor : null;
        if (inEditor && editor == null) return false;

        var request = new SeekRequest
        {
            Replay = State.Source,
            SongPosition = target,
            Floor = floor,
            Editor = editor
        };
        pendingSeek = request;
        if (!inEditor && !SpectreState.is_playing)
        {
            GCS.checkpointNum = floor;
            return true;
        }

        // 脱离 UI 回调再选砖或重启。编辑模式只选砖，等用户按播放才改倍速和按键。
        bool restart = SpectreState.is_playing || editor != null && editor.playMode;
        MainThread.Defer(() =>
        {
            if (pendingSeek != request || request.Scheduled) return;
            if (!SpectreState.PlayMode || !ReferenceEquals(request.Replay, SpectreState.data)
                || VideoRender.VideoRender.ReplayInputInUse)
            {
                pendingSeek = null;
                return;
            }
            try
            {
                if (inEditor)
                {
                    if (editor == null || editor != ADOBase.editor || editor.floors == null
                        || editor.floors.Count <= 1 || floor >= editor.floors.Count)
                        throw new InvalidOperationException("editor floor unavailable");
                    // Play 按选中砖重写 checkpointNum，提前单写 checkpointNum 无效。
                    // 时间轴选砖不应写入编辑器撤销栈，也不应清空重做记录。
                    using (new SaveStateScope(editor, skipSaving: true))
                        editor.SelectFloor(editor.floors[floor], cameraJump: false);
                    if (restart) editor.Play();
                }
                else
                {
                    request.RestartLevelPath = ADOBase.customLevel?.levelPath;
                    if (scrController.instance == null || ADOBase.editor != null
                        || string.IsNullOrEmpty(request.RestartLevelPath))
                        throw new InvalidOperationException("game level unavailable");
                    ApplyRecordedSpeedForRestart(request.Replay);
                    scrController.instance.Restart();
                }
            }
            catch (Exception ex)
            {
                if (pendingSeek == request) pendingSeek = null;
                Debug.LogWarning("[SpectreReplay] Timeline seek restart failed: " + ex.Message);
            }
        });
        return true;
    }

    private static void ApplyRecordedSpeedForRestart(ReplayData replay)
    {
        if (replay == null || replay.SceneName == "scnEditor") return;

        bool speedTrialMode = replay.SpeedTrailMode == true;
        double speed = speedTrialMode ? replay.SpeedTrail ?? 1.0 : 1.0;
        if (!(speed > 0.0) || double.IsNaN(speed) || double.IsInfinity(speed)
            || speed > float.MaxValue)
            throw new InvalidOperationException("recorded speed trial is invalid");

        float recordedSpeed = (float)speed;
        // 录像共用 SpeedTrailMode 表示练习或飙速，游戏内两种模式互斥。
        GCS.speedTrialMode = speedTrialMode && !GCS.practiceMode;
        GCS.currentSpeedTrial = recordedSpeed;
        GCS.nextSpeedRun = recordedSpeed;
    }

    internal static void ApplyGameStartFloor(scnGame game, ref int seqID)
    {
        var request = pendingSeek;
        if (request?.RestartLevelPath == null) return;

        // scrController.Awake 会清零飙速局的检查点。重载完成后，Play 的 seqID
        // 决定起始砖和特效，WaitForStartCo 则读取 checkpointNum，两者须同时恢复。
        if (game == null || request.RestartLevelPath != game.levelPath || request.Scheduled
            || !SpectreState.PlayMode || !ReferenceEquals(request.Replay, SpectreState.data)
            || VideoRender.VideoRender.ReplayInputInUse || ADOBase.editor != null
            || request.Floor != ReplayPlayer.FindFloorAtTime(request.SongPosition))
        {
            pendingSeek = null;
            Debug.LogWarning("[SpectreReplay] Timeline seek canceled: level changed during restart");
            return;
        }
        request.RestartLevelPath = null;
        seqID = request.Floor;
        GCS.checkpointNum = request.Floor;
    }

    internal static void ApplyEditorSpeedBeforePath(scnEditor editor)
    {
        ReplayData replay = State.Source;
        if (!Settings.ReplayOn || !SpectreState.PlayMode || replay == null || !ReferenceEquals(replay, SpectreState.data)
            || editor == null || editor != ADOBase.editor || VideoRender.VideoRender.ReplayInputInUse)
        {
            pendingSeek = null;
            return;
        }

        var request = pendingSeek;
        if (request != null && (request.Scheduled || request.Editor != editor
            || request.Replay != replay || editor.selectedFloorCached != request.Floor))
            pendingSeek = null;

        // 时间轴请求只用一次。普通播放或重新选砖后，从同一谱面的回放读取倍速，
        // 起点仍由编辑器决定。Ctrl 播放显式指定的倍率交给原来的开局校验。
        bool quickPitched = replay.QuickPitched == true;
        if (pendingSeek == null && (!quickPitched || GCS.editorQuickPitchedPlaying
            || replay.SceneName != "scnEditor" || editor.customLevel == null
            || !ReplayAnalyzer.PathsEqual(replay.LevelPath, editor.customLevel.levelPath)))
            return;

        // Play() 根据当前 Ctrl 状态重写这两个字段。RemakePath 会立即用它们
        // 推导音乐 pitch，必须在重建前恢复，不能等 Play() 返回或歌曲排程后再改。
        double speed = quickPitched ? replay.PlaybackSpeed ?? 1.0 : 1.0;
        if (!(speed > 0.0) || double.IsNaN(speed) || double.IsInfinity(speed)
            || speed > float.MaxValue)
            return;

        GCS.editorQuickPitchedPlaying = quickPitched;
        editor.playbackSpeed = (float)speed;
    }

    internal static void CancelPendingSeek() => pendingSeek = null;

    // StartMusic 的协程会重写 dspTimeSong。每次跳转只能交给一次开局的音乐回调，
    // 即便下一局用同一个回放、同一个检查点，也不能继续使用上一局的目标时间。
    internal static void ScheduleSeek(scrConductor conductor, ref Action onSongScheduled)
    {
        var request = pendingSeek;
        if (request == null) return;
        if (request.Scheduled || !SpectreState.PlayMode || VideoRender.VideoRender.ReplayInputInUse)
        {
            pendingSeek = null;
            return;
        }
        request.Scheduled = true;
        Action original = onSongScheduled;
        onSongScheduled = () =>
        {
            try
            {
                original?.Invoke();
                if (pendingSeek == request) ApplyScheduledSeek(conductor, request);
            }
            finally
            {
                if (pendingSeek == request) pendingSeek = null;
            }
        };
    }

    private static void ApplyScheduledSeek(scrConductor conductor, SeekRequest request)
    {
        if (!SpectreState.is_playing || conductor == null || VideoRender.VideoRender.ReplayInputInUse) return;
        if (!ReferenceEquals(request.Replay, SpectreState.data)) return;
        try
        {
            double target = request.SongPosition;
            int floor = GCS.checkpointNum;
            if (floor != request.Floor || floor != ReplayPlayer.FindFloorAtTime(target))
            {
                Debug.LogWarning("[SpectreReplay] Timeline seek canceled: target floor=" + request.Floor
                    + " checkpoint=" + floor);
                return;
            }
            var floors = ADOBase.lm.listFloors;
            conductor.ScrubMusicToTime(target);
            // ScrubMusicToTime 把 lastHit 设成目标时间，判定和行星的相位仍要从入砖时算起。
            foreach (scrPlayer player in ADOBase.playerManager)
            {
                player.lastHit = floors[floor].entryTime;
                player.planetarySystem.ScrubToFloorNumber(floor);
            }
            if (!ReplayPlayer.SeekToTime(target))
                throw new InvalidOperationException("replay seek cursors unavailable after music scheduling");
            State.SetCursor(target);
            // 游戏原先按检查点预卷时间安排拍打音。精确定位改变了 DSP 起点。
            conductor.PlayHitTimes();
        }
        catch (Exception ex)
        {
            Debug.LogError("[SpectreReplay] Timeline scheduled seek failed: " + ex);
        }
    }

    /// <summary>把时间钳制到选区范围内。</summary>
    private static double ClampToSelection(double time)
    {
        var sel = State.Selection;
        return Math.Max(sel.Start, Math.Min(sel.End, time));
    }
}
