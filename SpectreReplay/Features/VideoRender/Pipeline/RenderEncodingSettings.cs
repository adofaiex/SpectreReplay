using System.Collections.Generic;

namespace SpectreReplay.Features.VideoRender;

// 点击开始时冻结设置。后台预启动、尺寸重建和 CPU 重试必须沿用同一份参数。
internal sealed class RenderEncodingSettings
{
    internal readonly int Surface, Width, Height, Fps, Quality, QualityTier, Codec, Container;
    internal readonly int SimulationFps, Seed;
    internal readonly bool FixedSeed;
    internal readonly string OutputDirectory;
    internal readonly int RateControl, Crf, Cqp, Bitrate, Preset, AudioOffsetMs;
    internal readonly bool Hdr10Requested, Hdr10, TenBit, Cursor;
    internal readonly IReadOnlyList<string> OverlayExcludeTypes;
    internal readonly float TailSeconds;
    internal readonly bool Master, Bga;
    internal readonly int GainDb;
    internal readonly Replay.KeySoundPlayer.ExportSettings KeySounds;
    internal readonly VideoEncoder.HardwareBackend Hardware;
    internal int? StartFloor;

    internal RenderEncodingSettings()
    {
        Master = Settings.RenderOutputProfile == 1;
        Bga = Settings.RenderBga;
        if (!Bga) KeySounds = new Replay.KeySoundPlayer.ExportSettings();
        GainDb = System.Math.Max(-60, System.Math.Min(12, Settings.RenderGainDb));
        Surface = Bga ? 0 : Settings.RenderCaptureMode;
        Width = Settings.RenderWidth;
        Height = Settings.RenderHeight;
        Fps = Settings.RenderFps;
        SimulationFps = RenderFrameSchedule.SimulationFps(Settings.RenderSimulationFps, Fps);
        FixedSeed = Settings.RenderFixedSeed;
        Seed = Settings.RenderSeed;
        OutputDirectory = string.IsNullOrEmpty(Settings.RenderOutputDir)
            ? System.IO.Path.Combine(Settings.SavePath, "RenderVideos") : Settings.RenderOutputDir;
        Quality = Settings.RenderEncoderMode;
        QualityTier = Settings.RenderQualityMode;
        Codec = Settings.RenderVideoCodec;
        Container = Master ? 3 : Settings.RenderOutputFormat;
        RateControl = Settings.RenderRateControl;
        Crf = Settings.RenderCrf;
        Cqp = Settings.RenderCqp;
        Bitrate = Settings.RenderBitrateMbps;
        Preset = Settings.RenderPreset;
        Hardware = Master ? VideoEncoder.HardwareBackend.Cpu : (VideoEncoder.HardwareBackend)Settings.RenderHardware;
        Hdr10Requested = !Master && Settings.RenderHdr10;
        Hdr10 = RenderOutputPolicy.Hdr10Enabled(Hdr10Requested, Surface, Codec, Container);
        TenBit = Settings.Render10Bit || Hdr10;
        Cursor = !Bga && Settings.RenderCursorOn;
        OverlayExcludeTypes = new List<string>(Settings.RenderOverlayExcludeTypes ?? new List<string>()).AsReadOnly();
        TailSeconds = Settings.RenderTailSeconds;
        AudioOffsetMs = Settings.RenderAudioOffsetMs;
    }
}
