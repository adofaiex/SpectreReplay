using System;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SpectreReplay.Features.Replay;

namespace UiPreview;

internal static class AuditFixCheck
{
    internal static int Run()
    {
        string Method(string path, string name) => CSharpSyntaxTree.ParseText(SrcUtil.Read(Driver.ProjectDir, path))
            .GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == name).ToString();
        string ReplayType(string path, string name) => CSharpSyntaxTree.ParseText(SrcUtil.Read(Driver.ProjectDir, path))
            .GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(type => type.Identifier.ValueText == name).ToString();
        const string lifecycle = "Features/Replay/Patches/Patch_Lifecycle.cs";
        var recordingMetadata = CSharpSyntaxTree.ParseText(Method(lifecycle, "TryStartRecording"))
            .GetRoot().DescendantNodes().OfType<AssignmentExpressionSyntax>()
            .Where(expression => expression.Left.ToString() is "data.PracticeLength" or "data.StartCheckpointsUsed")
            .Select(expression => expression.ToString() + ";");
        string fixture = CoreFixture
            .Replace("__OPEN__", ReplayType("State/SpectreState.cs", "OpenReplayLevel"), StringComparison.Ordinal)
            .Replace("__PROGRESS__", ReplayType(lifecycle, "Patch_ReplayCheckpointProgress"), StringComparison.Ordinal)
            .Replace("__GAME_START__", ReplayType(lifecycle, "Patch_TimelineGameStart"), StringComparison.Ordinal)
            .Replace("__GAME_LOAD__", ReplayType(lifecycle, "Patch_ReplayGameLoad"), StringComparison.Ordinal)
            .Replace("__SAVE__", ReplayType(lifecycle, "Patch_ReplayEditorSave"), StringComparison.Ordinal)
            .Replace("__RECORD_PRACTICE__", string.Join(Environment.NewLine, recordingMetadata), StringComparison.Ordinal)
            .Replace("__TOAST__", Method("Ui/Toast.cs", "Show"), StringComparison.Ordinal)
            .Replace("__SHORT__", Method("Ui/Toast.cs", "ShortOf"), StringComparison.Ordinal);
        int failed = RenderRepairCheck.RunFixture("AuditCore", fixture);
        failed += SilentSave();
        return failed;
    }

    private static int SilentSave()
    {
        string directory = Directory.CreateTempSubdirectory("SpectreReplay-SilentSave-").FullName;
        try
        {
            bool valid = true;
            foreach (var state in new[] { "off", "start-failed", "missing", "next-run" })
            {
                foreach (bool withSound in new[] { false, true })
                {
                    var data = new ReplayData
                    {
                        SongName = "Silent", SceneName = "scnEditor", Bpm = 120, Pitch = 100,
                        KeybdSoundRequested = state is "start-failed" or "next-run",
                        KeybdSoundStartTick = state == "missing" ? 0 : null
                    };
                    if (state == "next-run") data.Reset();
                    var operation = new ReplaySaveOperation(data.SnapshotForSave(), directory,
                        "silent-" + state + "-" + withSound, true, withSound, false, null);
                    data.Reset();
                    operation.Start();
                    if (!SpinWait.SpinUntil(() => operation.IsCompleted, TimeSpan.FromSeconds(30)))
                        throw new TimeoutException("Silent replay save did not complete");
                    valid &= operation.Success && File.Exists(operation.SavedPath)
                        && operation.AudioFailed == (withSound && (state is "start-failed" or "missing"));
                }
            }
            Console.WriteLine("  " + (valid ? "✓ " : "✗ ")
                + "AUDIT-SAVE-SOUND 无录音正常保存，仅实际缺失的已请求音轨报失败");
            return valid ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  ✗ AUDIT-SAVE-SOUND fixture failed: " + ex.Message);
            return 1;
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private const string CoreFixture = """
using System;
using System.Collections;
using System.Collections.Generic;
using OpenReplayLevel = ReplayEntry.OpenReplayLevel;

public static class RenderRepairFixture_AuditCore
{
    public static string[] Run()
    {
        bool customLevel = true;
        foreach (bool controllerPresent in new[] { false, true })
        {
            foreach (string officialName in new[] { "1-X", null })
            {
                scrController.instance = controllerPresent ? new scrController() : null;
                GCS.internalLevelName = officialName;
                GCS.customLevelIndex = 3;
                GCS.customLevelPaths = new[] { "old.adofai", "old2.adofai", "old3.adofai", "old4.adofai" };
                ADOBase.loader.OpenedPath = null;
                GCS.customLevelId = "old workshop ID";
                int transitions = ADOBase.loader.Transitions;
                OpenReplayLevel.Go("new.adofai", false);
                int seqID = StartGame();
                customLevel &= GCS.internalLevelName == null && GCS.customLevelIndex == 0
                    && GCS.customLevelPaths.Length == 1 && GCS.customLevelPaths[0] == "new.adofai"
                    && seqID == 12 && GCS.checkpointNum == 12 && ADOBase.loader.OpenedPath == "new.adofai"
                    && ADOBase.loader.Transitions == transitions + 1 && GCS.customLevelId == null;
            }
        }
        bool duration = true;
        foreach (float seconds in new[] { 1f, 1.5f, 1.9f, 2f, 3f, 10f })
            duration &= AuditToast.ShowAndRead(seconds) == seconds;
        duration &= AuditToast.ShowAndRead(0) == 4f;
        return new[]
        {
            (customLevel ? "✓ " : "✗ ") + "AUDIT-OPEN-CUSTOM 两种游戏入口清除旧官方关名和自制世界索引并保留起点",
            (CheckSpeed() ? "✓ " : "✗ ") + "AUDIT-OPEN-SPEED 跨关后保留倍速、练习起点与长度，普通关清除旧倍率",
            (CheckPractice() ? "✓ " : "✗ ") + "AUDIT-OPEN-PRACTICE 练习起录时保存计划长度，失败砖不变过关门，兼容旧录像",
            (CheckStart() ? "✓ " : "✗ ") + "AUDIT-OPEN-START 直达起点校验实际砖数，检查点和特效起点一致且只应用一次",
            (CheckLoadFailure() ? "✓ " : "✗ ") + "AUDIT-OPEN-RETRY 加载失败或改开别的谱面时释放请求，普通重试不接管",
            (CheckRecovery() ? "✓ " : "✗ ") + "AUDIT-OPEN-RECOVERY 直达读盘或播放异常回到选关，保留异常并避开原生拒绝、取消及普通加载",
            (CheckPlayResult() ? "✓ " : "✗ ") + "AUDIT-OPEN-PLAY-RESULT 单砖谱 Play 拒绝时退出加载，成功启动保留倍率及检查点",
            (CheckQuickPitch() ? "✓ " : "✗ ") + "AUDIT-OPEN-QUICK 试玩中跨场直达飙速关卡时特效与歌曲倍率一致",
            (CheckHiddenPrompt() ? "✓ " : "✗ ") + "AUDIT-OPEN-HIDDEN 隐藏的编辑器不能接收未保存确认，回到编辑后仍可取消或明确放弃",
            (CheckInitialCount() ? "✓ " : "✗ ") + "AUDIT-OPEN-COUNT 游戏缓存起局检查点次数，失败录制不重复计入本次失败",
            (CheckPitch() ? "✓ " : "✗ ") + "AUDIT-OPEN-PITCH 重建后按实际砖数恢复速度，取消及越界回退保持谱面原调",
            (CheckProgress() ? "✓ " : "✗ ") + "AUDIT-OPEN-PROGRESS 官方直达只在本次同关开局忽略已存检查点",
            (CheckPrompt() ? "✓ " : "✗ ") + "AUDIT-OPEN-PROMPT 编辑器取消直达时保持场景与当前会话，失效回调不切关",
            (CheckSave() ? "✓ " : "✗ ") + "AUDIT-OPEN-SAVE 写盘失败保留现场，成功保存和主动放弃均可跳转",
            (CheckOpenError() ? "✓ " : "✗ ") + "AUDIT-OPEN-ERROR 直达异常时明确提示打开失败，下一次正常进关不接管",
            (CheckDisabledSave() ? "✓ " : "✗ ") + "AUDIT-OPEN-DISABLED 关闭回放录制仍能安全直达，保存保护缺失时不丢编辑",
            (CheckEditor() ? "✓ " : "✗ ") + "AUDIT-OPEN-FLOOR 等待新编辑器载入目标谱面后才定位，过期请求不选砖",
            (duration ? "✓ " : "✗ ") + "AUDIT-TOAST-DURATION 1至10秒提示时长生效，默认时长可用"
        };
    }

    static int StartGame(int count = 64, string path = null)
    {
        ADOBase.lm.listFloors = new List<int>(System.Linq.Enumerable.Range(0, count));
        int seqID = 0; // r152 LoadAndPlayLevel 调用 Play()，默认 seqID 与 checkpointNum 独立。
        var game = scnGame.instance = new scnGame { levelPath = path ?? ADOBase.loader.OpenedPath };
        Patch_ReplayGameLoad.Prefix(game, game.levelPath);
        ADOBase.conductor.SetupConductorWithLevelData(game.levelData);
        Patch_ReplayGameLoad.Postfix(game, false, true);
        // ApplyEventsToFloors 按此时的 pitch 初始化，后续在 Play 才改已经太晚。
        ADOBase.conductor.PitchForEvents = ADOBase.conductor.Pitch;
        if (GCS.speedTrialMode && GCS.editorQuickPitchedPlaying)
            ADOBase.conductor.PitchForEvents *= GCS.currentSpeedTrial;
        Patch_TimelineGameStart.Prefix(game, ref seqID);
        // LoadAndPlayLevel 返回读谱结果，即使 Play 拒绝也会返回 true。
        Patch_ReplayGameLoad.PlayPostfix(game, game.Play());
        Patch_ReplayGameLoad.Finalizer(game, true, null);
        return seqID;
    }

    static bool CheckRecovery()
    {
        bool valid = true;
        foreach (string mode in new[] { "read", "after-start", "fallback-error", "native-refusal", "cancel", "other" })
        {
            ReplayEntry.data = new ReplayData { StartTile = 4, SpeedTrailMode = true, SpeedTrail = 0.8, PracticeLength = 3 };
            OpenReplayLevel.Go("new.adofai", false);
            var game = scnGame.instance = new scnGame { levelPath = mode == "other" ? "other.adofai" : "new.adofai" };
            if (mode == "cancel") OpenReplayLevel.CancelPending();
            Patch_ReplayGameLoad.Prefix(game, game.levelPath);
            if (mode == "after-start")
            {
                ADOBase.lm.listFloors = new List<int>(System.Linq.Enumerable.Range(0, 10));
                Patch_ReplayGameLoad.Postfix(game, false, true);
                int start = 0;
                Patch_TimelineGameStart.Prefix(game, ref start);
            }
            // r152 在 LoadLevel 返回 false 时自行切回选关；读盘抛错则绕开这一分支。
            var error = mode == "native-refusal" ? null : new System.IO.IOException(mode);
            int before = SceneManager.Returns;
            ReplayEntry.LastWarning = null;
            if (error == null) SceneManager.LoadScene("scnCLS");
            SceneManager.Fail = mode == "fallback-error";
            var original = Patch_ReplayGameLoad.Finalizer(game, false, error);
            SceneManager.Fail = false;
            bool recover = mode is "read" or "after-start" or "fallback-error";
            valid &= ReferenceEquals(error, original) && SceneManager.Returns == before + (recover || error == null ? 1 : 0)
                && ReplayEntry.LastWarning == (recover ? "playback.openlevel.failed" : null)
                && (mode != "fallback-error" || !game.isLoading)
                && !GCS.practiceMode && GCS.currentSpeedTrial == 1f && GCS.nextSpeedRun == 1f && GCS.checkpointNum == 0;
        }
        return valid;
    }

    static bool CheckPlayResult()
    {
        bool valid = true;
        foreach (var (count, first) in new[] { (1, 0), (1, 12), (32, 0) })
        {
            ReplayEntry.data = new ReplayData { StartTile = first, SpeedTrailMode = true, SpeedTrail = 1.5, StartCheckpointsUsed = 3 };
            OpenReplayLevel.Go("new.adofai", false);
            int before = SceneManager.Returns;
            ReplayEntry.LastWarning = null;
            scrController.checkpointsUsed = 2;
            StartGame(count);
            bool accepted = count > 1;
            valid &= scnGame.instance.WaitStarted == accepted && SceneManager.Returns == before + (accepted ? 0 : 1)
                && ReplayEntry.LastWarning == (accepted ? null : "playback.openlevel.failed")
                && GCS.currentSpeedTrial == (accepted ? 1.5f : 1f) && GCS.speedTrialMode == accepted
                && scrController.checkpointsUsed == (accepted ? 3 : 2);
        }
        return valid;
    }

    static bool CheckQuickPitch()
    {
        var editor = ADOBase.editor = new scnEditor { playMode = true };
        editor.levelEditorCanvas.isActiveAndEnabled = false;
        GCS.editorQuickPitchedPlaying = true;
        ReplayEntry.data = new ReplayData { StartTile = 0, SpeedTrailMode = true, SpeedTrail = 1.5, PracticeLength = 0 };
        int loads = ADOBase.loader.Transitions;
        OpenReplayLevel.GoOfficial();
        ADOBase.editor = null;
        StartGame();
        bool valid = ADOBase.loader.Transitions == loads + 1 && ADOBase.conductor.Pitch == 1.25f * 1.5f
            && ADOBase.conductor.PitchForEvents == ADOBase.conductor.Pitch && !GCS.editorQuickPitchedPlaying;
        GCS.editorQuickPitchedPlaying = false;
        return valid;
    }

    static bool CheckHiddenPrompt()
    {
        bool valid = true;
        foreach (var (playing, visible) in new[] { (true, false), (true, true), (false, false) })
        {
            var editor = ADOBase.editor = new scnEditor { Dirty = true, playMode = playing };
            editor.levelEditorCanvas.isActiveAndEnabled = visible; // 试玩、LateUpdate 前、暂停菜单遮挡
            int loads = ADOBase.loader.Transitions, stops = PlayActions.Stops;
            GCS.editorQuickPitchedPlaying = true;
            ReplayEntry.LastWarning = null;
            OpenReplayLevel.Go("new.adofai", false);
            valid &= editor.Confirm == null && editor.Dirty && GCS.editorQuickPitchedPlaying && editor.playMode == playing
                && ADOBase.loader.Transitions == loads && PlayActions.Stops == stops
                && ReplayEntry.LastWarning == "playback.openlevel.unsaved";
            editor.playMode = false;
            editor.levelEditorCanvas.isActiveAndEnabled = true;
            OpenReplayLevel.Go("new.adofai", false);
            valid &= editor.Confirm != null && ADOBase.loader.Transitions == loads;
            editor.Confirm = null;
            OpenReplayLevel.Go("new.adofai", false);
            editor.Confirm?.Invoke();
            valid &= ADOBase.loader.Transitions == loads + 1;
            ADOBase.editor = null;
        }
        GCS.editorQuickPitchedPlaying = false;
        return valid;
    }

    static bool CheckLoadFailure()
    {
        bool valid = true;
        foreach (bool official in new[] { false, true })
        foreach (string failure in new[] { "decode", "read", "assets", "redirect" })
        {
            ReplayEntry.data = new ReplayData { StartTile = 12, SpeedTrailMode = true, SpeedTrail = 0.9f, PracticeLength = 20 };
            if (official) OpenReplayLevel.GoOfficial(); else OpenReplayLevel.Go("new.adofai", false);
            var game = scnGame.instance = new scnGame { levelPath = ADOBase.loader.OpenedPath };
            if (failure == "redirect") StartGame(path: "other");
            else
            {
                Patch_ReplayGameLoad.Prefix(game, game.levelPath);
                Exception error = failure == "decode" ? null : new System.IO.IOException("controlled");
                if (failure == "assets") Patch_ReplayGameLoad.Postfix(game, false, true);
                valid &= ReferenceEquals(error, Patch_ReplayGameLoad.Finalizer(game, false, error));
            }
            valid &= Patch_ReplayCheckpointProgress.Prefix() && !GCS.practiceMode && !GCS.speedTrialMode
                && GCS.currentSpeedTrial == 1f && GCS.nextSpeedRun == 1f;
            int saved = GCS.checkpointNum = official ? 7 : 0;
            valid &= StartGame() == 0 && GCS.checkpointNum == saved;
        }
        return valid;
    }

    static void RecordPractice(ReplayData data)
    {
        __RECORD_PRACTICE__
    }

    static bool CheckInitialCount()
    {
        bool valid = true;
        foreach (int first in new[] { 0, 12 })
        foreach (int initial in new[] { 0, 1, 4 })
        foreach (bool failure in new[] { false, true })
        {
            var data = ReplayEntry.data = new ReplayData { StartTile = first, SpeedTrailMode = true, SpeedTrail = 0.9f };
            GCS.practiceMode = true;
            GCS.practiceLength = 20;
            scrController.checkpointsUsed = initial;
            RecordPractice(data);
            data.CheckpointsUsed = initial + (failure ? 1 : 0);
            OpenReplayLevel.Go("new.adofai", false);
            scrController.checkpointsUsed = 0; // r152 Start() 在新场景清零
            valid &= data.StartCheckpointsUsed == initial && StartGame() == first && scrController.checkpointsUsed == initial;
            if (failure) scrController.checkpointsUsed++;
            valid &= scrController.checkpointsUsed == data.CheckpointsUsed;
        }
        ReplayEntry.data = new ReplayData { CheckpointsUsed = 3 };
        OpenReplayLevel.GoOfficial();
        valid &= StartGame() == 12 && scrController.checkpointsUsed == 3;
        scrController.checkpointsUsed = 7;
        return valid && StartGame() == 0 && scrController.checkpointsUsed == 7;
    }

    static bool CheckPitch()
    {
        bool valid = true;
        foreach (string mode in new[] { "ok", "short", "cancel", "replace" })
        {
            ReplayEntry.data = new ReplayData { StartTile = 12, SpeedTrailMode = true, SpeedTrail = 0.9f, PracticeLength = 20 };
            OpenReplayLevel.Go("new.adofai", false);
            if (mode == "cancel") OpenReplayLevel.CancelPending();
            if (mode == "replace") ReplayEntry.data = new ReplayData();
            float expected = mode == "ok" ? 0.9f : 1f;
            valid &= StartGame(mode == "short" ? 10 : 64) == (mode == "ok" ? 12 : 0)
                && GCS.practiceMode == (mode == "ok") && !GCS.speedTrialMode
                && GCS.currentSpeedTrial == expected && GCS.nextSpeedRun == expected
                && ADOBase.conductor.PitchForEvents == 1.25f * expected;
        }
        return valid;
    }

    static bool CheckStart()
    {
        bool valid = true;
        foreach (bool official in new[] { false, true })
        {
            ReplayEntry.data = new ReplayData { StartTile = 12 };
            void Click()
            {
                if (official) OpenReplayLevel.GoOfficial(); else OpenReplayLevel.Go("new.adofai", false);
            }
            Click();
            valid &= StartGame() == 12 && GCS.checkpointNum == 12;
            GCS.checkpointNum = 3;
            valid &= StartGame() == 0 && GCS.checkpointNum == 3;
            Click();
            valid &= StartGame(10) == 0 && GCS.checkpointNum == 0;
            Click();
            valid &= StartGame(12) == 0 && GCS.checkpointNum == 0;
            Click();
            valid &= StartGame(13) == 12 && GCS.checkpointNum == 12;
            Click();
            valid &= StartGame(path: "different") == 0 && GCS.checkpointNum == 0;
            Click();
            ReplayEntry.data.RecordingGeneration++;
            valid &= StartGame() == 0 && GCS.checkpointNum == 0;
        }
        return valid;
    }

    static bool CheckPractice()
    {
        bool valid = true;
        foreach (int first in new[] { 0, 12 })
        foreach (bool practice in new[] { true, false })
        {
            GCS.practiceMode = practice;
            GCS.practiceLength = 20;
            var data = ReplayEntry.data = new ReplayData { StartTile = first, SpeedTrailMode = practice,
                SpeedTrail = practice ? 0.9f : 1f };
            RecordPractice(data);
            data.EndTile = first + 3;
            valid &= data.PracticeLength == (practice ? 20 : 0);
            OpenReplayLevel.Go("new.adofai", false);
            valid &= StartGame() == first && GCS.practiceMode == practice && !GCS.speedTrialMode
                && (!practice || GCS.practiceLength == 20);
        }
        ReplayEntry.data = new ReplayData { StartTile = 12, EndTile = 15, SpeedTrailMode = true, SpeedTrail = 0.9f };
        OpenReplayLevel.Go("new.adofai", false);
        valid &= StartGame() == 12 && GCS.practiceMode && GCS.practiceLength == 51;
        ReplayEntry.data.StartTile = 0;
        OpenReplayLevel.Go("new.adofai", false);
        return valid && StartGame() == 0 && GCS.speedTrialMode && !GCS.practiceMode;
    }

    static bool CheckSpeed()
    {
        bool valid = true;
        foreach (bool official in new[] { false, true })
        foreach (var entry in new[] { (scaled: true, first: 0, speed: 1.25f), (true, 12, 0.9f), (false, 0, 1f) })
        {
            var (scaled, first, speed) = entry;
            ReplayEntry.data = new ReplayData { StartTile = first, EndTile = 15, PracticeLength = first > 0 ? 20 : 0,
                SpeedTrailMode = scaled, SpeedTrail = scaled ? speed : 1.5f };
            GCS.nextSpeedRun = GCS.currentSpeedTrial = 1.5f;
            GCS.practiceMode = first == 0;
            GCS.speedTrialMode = true;
            GCS.practiceLength = 75;
            if (official) OpenReplayLevel.GoOfficial(); else OpenReplayLevel.Go("new.adofai", false);
            // r152 控制器的 Awake 清除飙速起点，Start 从 nextSpeedRun 重新赋值。
            if (GCS.speedTrialMode) GCS.checkpointNum = 0;
            if (!GCS.practiceMode) GCS.currentSpeedTrial = GCS.nextSpeedRun;
            valid &= StartGame() == first && GCS.checkpointNum == first && GCS.currentSpeedTrial == speed && GCS.nextSpeedRun == speed
                && GCS.practiceMode == (first > 0) && GCS.speedTrialMode == (scaled && first == 0)
                && (!GCS.practiceMode || GCS.practiceLength == 20);
        }
        return valid;
    }

    static bool CheckProgress()
    {
        ReplayEntry.data = new ReplayData();
        OpenReplayLevel.GoOfficial();
        bool skipped = !Patch_ReplayCheckpointProgress.Prefix() && Patch_ReplayCheckpointProgress.Prefix();
        OpenReplayLevel.GoOfficial();
        GCS.internalLevelName = "other";
        bool other = Patch_ReplayCheckpointProgress.Prefix();
        OpenReplayLevel.GoOfficial();
        StartGame();
        bool expired = Patch_ReplayCheckpointProgress.Prefix();
        OpenReplayLevel.GoOfficial();
        ReplayEntry.data.RecordingGeneration++;
        expired &= Patch_ReplayCheckpointProgress.Prefix();
        OpenReplayLevel.GoOfficial();
        ReplayEntry.data = new ReplayData();
        return skipped && other && expired && Patch_ReplayCheckpointProgress.Prefix();
    }

    static bool CheckPrompt()
    {
        bool valid = true;
        foreach (bool official in new[] { false, true })
        {
            var old = ADOBase.editor = new scnEditor { Dirty = true };
            GCS.sceneToLoad = "scnEditor";
            int stopped = PlayActions.Stops, transitions = ADOBase.loader.Transitions;
            void Click()
            {
                if (official) OpenReplayLevel.GoOfficial(); else OpenReplayLevel.Go("new.adofai", false);
            }
            Click();
            valid &= old.Confirm != null && PlayActions.Stops == stopped && ADOBase.loader.Transitions == transitions
                && GCS.sceneToLoad == "scnEditor";
            old.Confirm = null; // 取消
            Click();
            ReplayEntry.data.RecordingGeneration++;
            old.Confirm?.Invoke();
            valid &= ADOBase.loader.Transitions == transitions && PlayActions.Stops == stopped;
            Click();
            old.Confirm?.Invoke();
            valid &= ADOBase.loader.Transitions == transitions + 1 && PlayActions.Stops == stopped + 2;
            ADOBase.editor = null;
        }
        return valid;
    }

    static bool CheckSave()
    {
        bool valid = true;
        foreach (bool official in new[] { false, true })
        foreach (bool success in new[] { false, true })
        {
            var editor = ADOBase.editor = new scnEditor { Dirty = true };
            int stops = PlayActions.Stops, loads = ADOBase.loader.Transitions;
            ReplayEntry.LastWarning = null;
            if (official) OpenReplayLevel.GoOfficial(); else OpenReplayLevel.Go("new.adofai", false);
            editor.SaveAndQuit(success);
            valid &= ADOBase.loader.Transitions == loads + (success ? 1 : 0)
                && PlayActions.Stops == stops + (success ? 2 : 0) && editor.Dirty == !success
                && ReplayEntry.LastWarning == (success ? null : "playback.openlevel.unsaved")
                && Patch_ReplayEditorSave.Saving == null;
            if (!success)
            {
                OpenReplayLevel.Go("new.adofai", false);
                editor.Confirm?.Invoke(); // 明确放弃
                valid &= ADOBase.loader.Transitions == loads + 1;
            }
            ADOBase.editor = null;
        }
        return valid;
    }

    static bool CheckOpenError()
    {
        int loads = ADOBase.loader.Transitions;
        ReplayEntry.data = new ReplayData { StartTile = 12 };
        ReplayEntry.LastWarning = null;
        ADOBase.loader.FailNext = true;
        OpenReplayLevel.Go("new.adofai", false);
        bool warned = ReplayEntry.LastWarning == "playback.openlevel.failed";
        return warned && ADOBase.loader.Transitions == loads && StartGame(path: "new.adofai") == 0;
    }

    static bool CheckDisabledSave()
    {
        try
        {
            SpectrePatchHub.Enabled = false;
            bool valid = CheckSave() && SpectrePatchHub.IsApplied(typeof(Patch_ReplayEditorSave))
                && SpectrePatchHub.IsApplied(typeof(Patch_ReplayGameLoad))
                && SpectrePatchHub.IsApplied(typeof(Patch_ReplayCheckpointProgress));
            SpectrePatchHub.Missing = true;
            var editor = ADOBase.editor = new scnEditor { Dirty = true };
            int loads = ADOBase.loader.Transitions;
            OpenReplayLevel.Go("new.adofai", false);
            editor.SaveAndQuit(false);
            return valid && ADOBase.loader.Transitions == loads && editor.Dirty;
        }
        finally
        {
            ADOBase.editor = null;
            SpectrePatchHub.Enabled = true;
            SpectrePatchHub.Missing = false;
        }
    }

    static bool CheckEditor()
    {
        var old = ADOBase.editor = new scnEditor();
        old.customLevel.levelPath = "new.adofai";
        OpenReplayLevel.Go("new.adofai", true);
        var pending = MainThread.Pending;
        bool waiting = old.Selected == -1 && pending != null;
        var current = ADOBase.editor = new scnEditor { isLoading = true };
        scnEditor.levelToOpenOnLoad = null;
        current.customLevel.levelPath = "new.adofai";
        waiting &= pending?.MoveNext() == true && current.Selected == -1;
        current.isLoading = false;
        current.customLevel.levelPath = "other.adofai";
        waiting &= pending?.MoveNext() == true && current.Selected == -1;
        current.customLevel.levelPath = "new.adofai";
        bool selected = pending?.MoveNext() == false && current.Selected == 12 && current.Jumped;
        OpenReplayLevel.Go("new.adofai", true);
        var stale = MainThread.Pending;
        OpenReplayLevel.CancelPending();
        var next = ADOBase.editor = new scnEditor();
        next.customLevel.levelPath = "new.adofai";
        scnEditor.levelToOpenOnLoad = null;
        return waiting && selected && stale?.MoveNext() == false && next.Selected == -1;
    }
}

static class ReplayEntry
{
    public static ReplayData data = new ReplayData();
    public static bool PlayMode = true;
    public static string LastWarning;
    enum NotifType { Info, Warning }
    static void TriggerMessage(string message, float extra = 0, NotifType type = NotifType.Info)
    {
        if (type == NotifType.Warning) LastWarning = message;
    }
    __OPEN__
}
__PROGRESS__
__GAME_START__
__GAME_LOAD__
__SAVE__
enum PatchType { Prefix, Postfix, Finalizer }
class SpectrePatchAttribute : Attribute { public SpectrePatchAttribute(Type target, string name, PatchType kind) { } public string Feature {get;set;} }
static class FeatureKeys { public const string Replay = "replay"; }
static class SpectrePatchHub
{
    public static bool Enabled = true, Missing;
    public static bool IsApplied(Type patch)
    {
        if (Missing) return false;
        foreach (var method in patch.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic))
            foreach (SpectrePatchAttribute attribute in method.GetCustomAttributes(typeof(SpectrePatchAttribute), false))
                if (!Enabled && attribute.Feature == FeatureKeys.Replay) return false;
        return true;
    }
}
static class TimelineController { public static void ApplyGameStartFloor(scnGame game, ref int floor) { } }
static class scrMistakesManager { public static void LoadCheckpointProgress() { } }
static class Main { public static bool IsEnabled = true; }
namespace Ui
{
    static class Loc { public static string T(string key) => key; }
    static class ModernSettingsWindow { public static void Close() { } }
}
class ReplayData
{
    public int? StartTile = 12, EndTile, PracticeLength, StartCheckpointsUsed, CheckpointsUsed;
    public bool? SpeedTrailMode = false;
    public double? SpeedTrail = 1;
    public int RecordingGeneration;
    public string InternalLevelName = "1-X";
}
static class ReplayAnalyzer { public static bool PathsEqual(string a, string b) => a == b; }
static class PlayActions { public static int Stops; public static void StopPlaying() => Stops++; public static void StopRecording() => Stops++; }
static class MainThread
{
    public static bool IsMainThread = true;
    public static void Run(Action action) => action();
    public static IEnumerator Pending;
    public static object StartCoroutine(IEnumerator routine) => Pending = routine.MoveNext() ? routine : null;
}
static class GCS
{
    public static string sceneToLoad, previousScene, internalLevelName, customLevelId;
    public static int checkpointNum, customLevelIndex, practiceLength, checkpointBeforePractice;
    public static bool speedTrialMode, practiceMode, loadCustomFromBundle, speedTrialModeBeforePractice, editorQuickPitchedPlaying;
    public static float currentSpeedTrial, nextSpeedRun, speedRunBeforePractice;
    public static string[] customLevelPaths;
}
static class SceneManager
{
    public static int Returns;
    public static bool Fail;
    public static void LoadScene(string name)
    {
        if (name == "scnCLS") Returns++;
        if (Fail) throw new InvalidOperationException("controlled recovery error");
    }
}
class scnGame
{
    public static scnGame instance;
    public string levelPath;
    public float levelData = 1.25f;
    public bool isLoading = true, WaitStarted;
    public bool Play() => WaitStarted = ADOBase.lm.listFloors.Count != 1;
    public void RemakePath() { }
    public void LoadAndPlayLevel() { }
}
static class AccessTools
{
    public static System.Reflection.PropertyInfo Property(Type type, string name) =>
        type.GetProperty(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
}
class Canvas { public bool isActiveAndEnabled = true; }
class scnEditor
{
    public static string levelToOpenOnLoad;
    public bool playMode;
    public Canvas levelEditorCanvas = new Canvas();
    public bool Dirty, isLoading, Jumped;
    private bool unsavedChanges => Dirty;
    public int Selected = -1;
    public Action Confirm;
    public scnGame customLevel = new scnGame();
    public List<int> floors = new List<int>(System.Linq.Enumerable.Range(0, 32));
    public void CheckUnsavedChanges(Action action) { if (Dirty) Confirm = action; else action(); }
    public void SaveAndQuit(bool success)
    {
        if (!SpectrePatchHub.IsApplied(typeof(Patch_ReplayEditorSave))) { Confirm?.Invoke(); return; }
        Patch_ReplayEditorSave.Prefix(this);
        try
        {
            if (success) Dirty = false;
            Confirm?.Invoke(); // r152 已有路径时即使写盘失败也调用回调
        }
        finally { Patch_ReplayEditorSave.Finalizer(null); }
    }
    public void SelectFloor(int tile, bool cameraJump) { Selected = tile; Jumped = cameraJump; }
}
class Maker { public List<int> listFloors; }
class Conductor
{
    public float Pitch, PitchForEvents;
    public void SetupConductorWithLevelData(float originalPitch) => Pitch = originalPitch * GCS.currentSpeedTrial;
}
static class ADOBase
{
    public static bool isScnGame = true;
    public static scnEditor editor;
    public static Loader loader = new Loader();
    public static Maker lm = new Maker();
    public static Conductor conductor = new Conductor();
}
class Loader
{
    public string OpenedPath;
    public int Transitions;
    public bool FailNext;
    public void LoadSceneWithTransition(WipeDirection direction)
    {
        if (FailNext)
        {
            FailNext = false;
            throw new InvalidOperationException("controlled transition failure");
        }
        Transitions++;
        if (GCS.sceneToLoad == "scnGame")
            OpenedPath = GCS.internalLevelName ?? (GCS.customLevelIndex < GCS.customLevelPaths.Length ? GCS.customLevelPaths[GCS.customLevelIndex] : null);
    }
}
enum WipeDirection { StartsFromRight }
static class Debug
{
    public static void Log(string message) { }
    public static void LogWarning(string message) { }
    public static void LogException(Exception error) { }
}
class scrController
{
    public static scrController instance;
    public static int deaths, checkpointsUsed;
    public void LoadCustomLevel(string path)
    {
        GCS.sceneToLoad = "scnGame";
        GCS.customLevelPaths = new[] { path };
        GCS.loadCustomFromBundle = false;
        ADOBase.loader.LoadSceneWithTransition(WipeDirection.StartsFromRight);
    }
}

static class AuditToast
{
    const float Life = 4f;
    internal sealed class Rec
    {
        public string Title, Detail, Short;
        public bool Warning;
        public float Born, Life;
        public int Count = 1;
    }
    static readonly List<Rec> Cards = new List<Rec>();
    static readonly Dictionary<Rec, float> Y = new Dictionary<Rec, float>();
    const int MaxCards = 3;
    static void EnsureHost() { }
    __SHORT__
    __TOAST__
    public static float ShowAndRead(float seconds)
    {
        Cards.Clear();
        Show("Duration", seconds, false);
        return Cards[0].Life;
    }
}
static class Mathf { public static float Max(float first, float second) => Math.Max(first, second); }
static class Time { public static float unscaledTime = 0; }
""";
}
