using System;

namespace SpectreReplay.Features.VideoRender;

// Main-thread logical identity, independent of the public event emitted for each physical attempt.
internal static class RenderControlJobs
{
    internal static string Id { get; private set; }
    private static string state = "idle", output;
    private static bool cancelRequested;

    internal static string Begin(bool cpuRetry)
    {
        if (!cpuRetry || state != "retrying") Id = Guid.NewGuid().ToString("N");
        state = "active";
        cancelRequested = false;
        output = null;
        return Id;
    }

    internal static void Finish(string id, string outcome, string completedOutput, bool retry)
    {
        if (id != Id || state == "canceled") return;
        state = retry && !cancelRequested ? "retrying" : outcome;
        output = state == "completed" ? completedOutput : null;
    }

    internal static void CancelRetry(bool attemptActive = false)
    {
        cancelRequested = true;
        if (!attemptActive) state = "canceled";
        output = null;
    }

    internal static void RetryRejected()
    {
        if (state == "retrying") state = "failed";
    }

    internal static RenderControlResult Status(string requestedId, double progress)
        => requestedId != null && requestedId != Id ? RenderControlResult.Failure("stale_job")
            : new RenderControlResult { JobId = Id, State = state, Output = output, Progress = progress };
}
