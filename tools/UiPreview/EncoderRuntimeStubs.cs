// 参数测试不创建进程。只补齐真实 VideoEncoder 的定位/预热依赖；测试从不调用 WarmUp/Begin。
namespace UnityEngine
{
    internal static class Mathf
    {
        internal static int Clamp(int value, int min, int max)
            => System.Math.Max(min, System.Math.Min(max, value));
    }
}

namespace SpectreReplay.Features.Replay
{
    internal static class KeySoundPlayer { internal sealed class ExportSettings { } }
}

namespace SpectreReplay.Features.VideoRender
{
    internal static class VideoRender { internal static bool Active; }
}

namespace SpectreReplay
{
    internal static class Main
    {
        internal static LoaderStub Loader = new();
        internal static LegacyDataPaths LegacyPaths;
        internal sealed class LoaderStub { internal string Path = "fixture"; }
    }

    internal static class Settings
    {
        internal static int RenderOutputFormat, RenderVideoCodec, RenderHardware, RenderCaptureMode;
        internal static int RenderWidth, RenderHeight, RenderFps, RenderEncoderMode, RenderQualityMode;
        internal static int RenderRateControl, RenderCrf, RenderCqp, RenderBitrateMbps, RenderPreset;
        internal static int RenderAudioOffsetMs, RenderGainDb, RenderOutputProfile;
        internal static bool RenderBga;
        internal static int RenderSimulationFps, RenderSeed;
        internal static bool RenderFixedSeed;
        internal static System.Collections.Generic.List<string> RenderOverlayExcludeTypes = new();
        internal static string SavePath = "", RenderOutputDir = "";
        internal static bool RenderOn, Render10Bit, RenderHdr10, RenderCursorOn;
        internal static float RenderTailSeconds;
    }
}
