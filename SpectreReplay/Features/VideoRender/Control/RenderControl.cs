using System;
using UnityEngine;
using SpectreReplay.API;

namespace SpectreReplay.Features.VideoRender;

internal static class RenderControl
{
    private static RenderControlHost host;
    private static bool installed;
    internal static bool Enabled => host != null;
    internal static int Port => host?.Port ?? 0;
    internal static string Token => host?.Token ?? "";
    internal static string Error { get; private set; }

    internal static void Install()
    {
        installed = true;
        if (Settings.RenderControlEnabled) SetEnabled(true);
    }

    internal static bool SetEnabled(bool enabled)
    {
        if (!enabled) { host?.Dispose(); host = null; Error = null; return true; }
        if (host != null) return true;
        if (!installed) { Error = "render.control.unavailable"; return false; }
        try
        {
            host = new RenderControlHost(MainThread.Run, Handle);
            Error = null;
            return true;
        }
        catch (Exception ex)
        {
            Error = "render.control.unavailable";
            Debug.LogWarning("[SpectreReplay] Render control could not start: " + ex.GetType().Name);
            return false;
        }
    }

    internal static void Uninstall()
    {
        installed = false;
        SetEnabled(false);
    }

    private static RenderControlResult Handle(RenderControlRequest request)
    {
        if (request.Command == "start")
        {
            if (VideoRender.Active || VideoRender.CpuRetryPending || RenderRecovery.Busy) return RenderControlResult.Failure("busy");
            if (!Settings.RenderOn) return RenderControlResult.Failure("render_disabled");
            if (!SpectreAPI.HasLoadedReplay) return RenderControlResult.Failure("no_replay");
            bool level = ADOBase.lm != null && ADOBase.lm.listFloors != null && ADOBase.lm.listFloors.Count > 1;
            bool editor = ADOBase.editor != null && ADOBase.editor.floors != null && ADOBase.editor.floors.Count > 1;
            if (!level && !editor) return RenderControlResult.Failure("no_level");
            if (!SpectreAPI.TryStartRender()) return RenderControlResult.Failure("not_ready");
        }
        else if (request.Command == "cancel")
        {
            if (request.JobId != RenderControlJobs.Id) return RenderControlResult.Failure("stale_job");
            if (!VideoRender.Active && !VideoRender.CpuRetryPending) return RenderControlResult.Failure("not_active");
            SpectreAPI.CancelRender();
        }
        SpectreAPI.RenderStatus status = SpectreAPI.GetRenderStatus();
        return RenderControlJobs.Status(request.JobId, status.Progress01);
    }
}
