using System;

namespace SpectreReplay.Features.VideoRender;

// Integer arithmetic prevents fractional-rate drift. Every simulation step owns a
// half-open interval of output frames; repeated frames share one buffer ownership.
internal static class RenderFrameSchedule
{
    internal static int OutputFrames(long simulationFrames, int simulationFps, int outputFps)
        => checked((int)((simulationFrames * outputFps + simulationFps - 1) / simulationFps));

    internal static int Repeats(int simulationIndex, int simulationFps, int outputFps)
        => OutputFrames((long)simulationIndex + 1, simulationFps, outputFps)
            - OutputFrames(simulationIndex, simulationFps, outputFps);

    internal static int SimulationFps(int configured, int outputFps)
        => configured <= 0 ? outputFps : Math.Max(15, Math.Min(480, configured));
}
