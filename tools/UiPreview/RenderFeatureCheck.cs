using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SpectreReplay;
using SpectreReplay.Features.VideoRender;

namespace UiPreview;

internal static class RenderFeatureCheck
{
    internal static int Run()
    {
        int failures = 0;
        void Check(bool ok, string name) { Console.WriteLine("    " + (ok ? "✓ " : "✗ ") + name); if (!ok) failures++; }
        bool schedule = true;
        foreach (int sim in new[] { 15, 24, 59, 60, 120, 240, 480 })
        foreach (int output in new[] { 15, 24, 59, 60, 120, 240, 480 })
        {
            int frames = 0;
            for (int step = 0; step < sim * 10; step++)
            {
                int repeat = RenderFrameSchedule.Repeats(step, sim, output);
                frames += repeat;
                double audioTime = (step + 1) / (double)sim;
                schedule &= repeat >= 0 && frames / (double)output >= audioTime - 1e-9
                    && frames / (double)output - audioTime < 1.0 / output + 1e-9;
                if (sim == output) schedule &= repeat == 1;
            }
            schedule &= frames == output * 10;
        }
        Check(schedule && RenderFrameSchedule.SimulationFps(0, 59) == 59,
            "OF01 equal/unequal/non-divisible FPS preserve frame count and audio duration without drift");

        Settings.RenderFps = 60; Settings.RenderSimulationFps = 240; Settings.RenderWidth = 1920;
        Settings.RenderFixedSeed = true; Settings.RenderSeed = 123; Settings.RenderOutputDir = "frozen";
        var frozen = new RenderEncodingSettings();
        Settings.RenderFps = 120; Settings.RenderSimulationFps = 0; Settings.RenderWidth = 3840;
        Settings.RenderFixedSeed = false; Settings.RenderSeed = 456; Settings.RenderOutputDir = "changed";
        Check(frozen.Fps == 60 && frozen.SimulationFps == 240 && frozen.Width == 1920
            && frozen.FixedSeed && frozen.Seed == 123 && frozen.OutputDirectory == "frozen"
            && new RenderEncodingSettings().SimulationFps == 120,
            "OF02 actual settings snapshot freezes FPS/seed/size/output and missing simulation setting follows output");
        var recording = new SpectreReplay.Features.Replay.ReplayData();
        int generation = recording.RecordingGeneration;
        recording.Reset();
        bool firstReset = recording.RecordingGeneration != generation;
        generation = recording.RecordingGeneration;
        recording.Reset();
        Check(firstReset && recording.RecordingGeneration != generation,
            "OF19 actual replay Reset advances content generation on every new recording");

        string root = Path.Combine(Path.GetTempPath(), "SpectreRenderFeature_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var shared = RenderDiskBudget.Demand(root, root, 100, 200);
            bool refused = false;
            try { RenderDiskBudget.Check(shared, _ => RenderDiskBudget.Reserve + 299); }
            catch (IOException) { refused = true; }
            Check(shared.Count == 1 && shared[Path.GetPathRoot(root)] == RenderDiskBudget.Reserve + 300 && refused,
                "OF03 shared volume sums intermediate and final files before checking free capacity");
            Check(RenderDiskBudget.Check(shared, _ => throw new IOException("offline")).Contains("offline")
                && RenderDiskBudget.VideoBytes(60, 3840, 2160, 120, 0, 1) >= 1200000000L
                && RenderDiskBudget.VideoBytes(60, 3840, 2160, 60, 0, 0, 3) >= 1800000000L
                && RenderDiskBudget.VideoBytes(60, 1920, 1080, 60, 0, 0, 3) > RenderDiskBudget.VideoBytes(60, 1920, 1080, 60, 0, 0, 0),
                "OF04 unknown capacity is visible and quality modes receive conservative disk estimates");
            string video = Path.Combine(root, "video.mkv"), audio = Path.Combine(root, "audio.wav");
            string output = Path.Combine(root, "output.webm"), marker = Path.Combine(root, RenderRecovery.Marker);
            File.WriteAllText(video, "video"); File.WriteAllText(audio, "audio"); File.WriteAllText(output, "existing");
            RenderRecovery.Save(root, video, audio, output, -0.25, false);
            bool incomplete = false;
            try { RenderRecovery.Load(marker); } catch (InvalidDataException) { incomplete = true; }
            RenderRecovery.MarkComplete(root);
            bool promoted = false;
            try { promoted = RenderRecovery.Load(marker).AudioOffset == -0.25; } catch (InvalidDataException) { }
            Check(incomplete && !File.ReadAllText(marker).Contains("\"Complete\":true")
                && promoted,
                "OF10 reserved completion byte promotes finished tracks without rewriting manifest on a full disk");
            RenderRecovery.Save(root, video, audio, output, -0.25);
            bool failed = false;
            try { RenderRecovery.Recover(marker, (_, staging) => { File.WriteAllText(staging, "partial"); throw new IOException("mux"); }); }
            catch (IOException) { failed = true; }
            Check(failed && File.Exists(marker) && File.ReadAllText(output) == "existing"
                && File.Exists(video) && File.Exists(audio) && Directory.GetFiles(root, ".recover_*").Length == 0,
                "OF05 failed recovery removes only its partial output and retains manifest/original tracks/existing result");
            RenderRecovery.Save(root, video, audio, output, -0.25);
            string args = "";
            string restored = RenderRecovery.Recover(marker, (arguments, staging) => {
                args = arguments; File.WriteAllText(staging, "recovered");
            });
            string mp4Arguments = RenderRecovery.Arguments(new RenderRecoveryRecord {
                Video = video, Audio = audio, Output = Path.Combine(root, "output.mp4"), AudioOffset = 0.125
            }, Path.Combine(root, "staging.mp4"));
            Check(restored != output && File.ReadAllText(output) == "existing" && File.ReadAllText(restored) == "recovered"
                && !File.Exists(marker) && File.Exists(video) && File.Exists(audio)
                && args.Contains("-n -itsoffset 0.25 -i") && args.Contains("-c:a libopus") && args.Contains("-shortest")
                && mp4Arguments.Contains("-itsoffset 0.125 -i") && mp4Arguments.Contains("-c:a aac -b:a 320k"),
                "OF06 recovery after manifest reload uses offset/container mapping and commits without overwriting");
            string cpuEncoder = Environment.GetEnvironmentVariable("SRM_RENDER_CPU_CHECK");
            if (!string.IsNullOrEmpty(cpuEncoder))
            {
                try
                {
                    void Run(string arguments) => CancellableProcessRunner.RunAndWait(cpuEncoder, "-v error " + arguments);
                    Run("-f lavfi -i color=c=black:s=32x32:r=24:d=1 -an -c:v libx264 -preset ultrafast -y \"" + video + "\"");
                    Run("-f lavfi -i sine=frequency=440:sample_rate=48000:duration=1 -c:a pcm_f32le -y \"" + audio + "\"");
                    string mp4 = Path.Combine(root, "real-output.mp4");
                    File.WriteAllText(mp4, "existing");
                    RenderRecovery.Save(root, video, audio, mp4, 0.125, false);
                    RenderRecovery.MarkComplete(root);
                    string recovered = RenderRecovery.Recover(marker, (arguments, _) => Run(arguments));
                    Run("-i \"" + recovered + "\" -map 0:v:0 -map 0:a:0 -f null -");
                    Check(recovered != mp4 && File.ReadAllText(mp4) == "existing" && new FileInfo(recovered).Length > 1000,
                        "OF14 real software H264/WAV recovery mux and A/V decode succeed without overwriting existing output");
                }
                catch (Exception ex) { Check(false, "OF14 CPU recovery smoke: " + ex.Message); }
            }
        }
        finally { Directory.Delete(root, true); }
        failures += RenderRepairCheck.RunFixture("FeatureQueue", Real("VideoRenderQueue.cs"), QueueBoundary);
        failures += RenderRepairCheck.RunFixture("FeatureRandom", Real("RenderRandomScope.cs"), RandomBoundary);
        // These fixtures execute the production method bodies with only Unity/game seams stubbed.
        // Keep each one tied to a focused mutant below; source-shape checks alone are not enough.
        failures += RenderRepairCheck.RunFixture("ParticleWiring", Real("RenderRandomScope.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/VideoRender/Patches/Patch_RenderParticleSeed.cs"),
            ParticleCaptureSource(), ParticleWiringBoundary);
        failures += RenderRepairCheck.RunFixture("OverlaySnapshot", OverlayMethodsSource(), OverlaySnapshotBoundary,
            Real("RenderPipelineBudget.cs"), Real("FrameBufferOwnership.cs"),
            Real("VideoRenderQueue.cs"), Real("RenderEncodingSettings.cs"), Real("RenderFrameSchedule.cs"),
            Real("RenderOutputPolicy.cs"));
        failures += RenderRepairCheck.RunFixture("CpuNestedRestart", CpuRestartMethodsSource(), CpuRestartBoundary);
        failures += RenderRepairCheck.RunFixture("RangeBudget", RangeBudgetMethodsSource(), RangeBudgetBoundary,
            Real("RenderDiskBudget.cs").Replace("internal static class RenderDiskBudget", "internal static class ActualDiskBudget"));
        string rangeJob = Real("VideoRenderJob.cs");
        Check(rangeJob.Contains("bool rangeCaptureStarted = !range.Enabled;", StringComparison.Ordinal)
            && rangeJob.Contains("RangeStartReached(range.Enabled, frameSongPosition, range.StartSongPosition)", StringComparison.Ordinal)
            && rangeJob.Contains("rangeTrimSeconds = RenderMuxPolicy.RangeAudioTrim(mixdown.Seconds, ref muxAudioOffsetSec);", StringComparison.Ordinal)
            && rangeJob.Contains("TrimWavPrefix(wavPath, rangeTrimSeconds, mixdown.SampleRate, mixdown.Channels);", StringComparison.Ordinal)
            && rangeJob.Contains("RenderFrameSchedule.Repeats(outputFrameIndex, fps, outputFps)", StringComparison.Ordinal)
            && rangeJob.Contains("Math.Max(audioAnchor, range.StartSongPosition)", StringComparison.Ordinal)
            && rangeJob.Contains("if (range.Enabled && !rangeCaptureStarted)", StringComparison.Ordinal),
            "OF20 timeline ranges warm up to the exact song start, emit only post-start video frames, and trim the matching audio prefix");
        failures += RenderRepairCheck.RunFixture("RangeStart", "using System; internal static class ActualRangeStart { "
            + MethodSource(Path.Combine(Driver.ProjectDir,
                "Features/VideoRender/Pipeline/VideoRenderJob.cs"), "RangeStartReached").Replace("private static bool", "public static bool") + " }",
            RangeStartBoundary);
        string trimMethod = MethodSource(Path.Combine(Driver.ProjectDir,
            "Features/VideoRender/Pipeline/VideoRenderJob.cs"), "TrimWavPrefix")
            .Replace("private static void", "public static void", StringComparison.Ordinal);
        failures += RenderRepairCheck.RunFixture("RangeWavTrim", Real("RenderMuxPolicy.cs"),
            "using System; using System.IO; internal static class ActualWavTrim { " + trimMethod + " }",
            RangeWavTrimBoundary);
        string prune = CSharpSyntaxTree.ParseText(Real("VideoRenderJob.cs")).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "PruneStaleRenderTemps").ToFullString();
        failures += RenderRepairCheck.RunFixture("FeatureCleanup", Real("RenderRecovery.cs"), Real("RenderOutputCommit.cs"), Real("RenderMuxPolicy.cs"), Real("RenderDiskBudget.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Loader/LegacyDataPaths.cs"),
            SrcUtil.Source(Driver.ProjectDir, "State/AtomicFile.cs"), CleanupBoundary.Replace("__PRUNE__", prune));
        failures += RunLifecycleFixes();
        failures += RunBgaOffline();
        return failures;
    }

    // Source-only fixtures: no WarmUp/DescribeEncoder, ffmpeg, Unity runtime, or hardware probes.
    internal static int RunBgaOffline()
    {
        string gameplay = MethodSource(Path.Combine(Driver.ProjectDir, "Features/VideoRender/Pipeline/RenderBgaScope.cs"), "GameplayRenderers");
        int failures = RenderRepairCheck.RunFixture("BgaGameplayRenderers",
            "using System.Collections.Generic; using UnityEngine; using Object = UnityEngine.Object; "
            + "internal static class ActualBgaSelection { " + gameplay + " }", BgaGameplayFixture);

        var encoder = CSharpSyntaxTree.ParseText(Real("VideoEncoder.cs")).GetRoot();
        var warmUp = encoder.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "WarmUp");
        // Keep only real main-thread configuration locals before the cache key; reject shape drift.
        // Nothing after that point (including background work, IO and probes) is compiled here.
        var locals = warmUp.Body.Statements.Skip(1).TakeWhile(s => !(s is LocalDeclarationStatementSyntax local
            && local.Declaration.Variables.Any(v => v.Identifier.ValueText == "key"))).ToArray();
        string[] allowedCalls = { "Mathf.Clamp", "RenderOutputPolicy.Hdr10Enabled" };
        if (!(warmUp.Body.Statements[0] is IfStatementSyntax) || locals.Length == 0
            || locals.Any(s => !(s is LocalDeclarationStatementSyntax))
            || locals.SelectMany(s => s.DescendantNodes().OfType<InvocationExpressionSyntax>())
                .Any(call => !allowedCalls.Contains(call.Expression.ToString())))
            throw new InvalidOperationException("BGA warm-up extraction must remain pure configuration locals");
        var earlyRoute = encoder.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "ResolveCodec" && m.ParameterList.Parameters.Count == 6)
            .Body.Statements.Take(2).ToArray();
        if (earlyRoute.Length != 2 || earlyRoute.Any(s => !(s is IfStatementSyntax))
            || earlyRoute.SelectMany(s => s.DescendantNodes().OfType<InvocationExpressionSyntax>()).Any())
            throw new InvalidOperationException("BGA codec route extraction must stop before any encoder IO or probes");
        string enums = string.Join("\n", encoder.DescendantNodes().OfType<EnumDeclarationSyntax>()
            .Where(e => new[] { "HardwareBackend", "VideoCodec", "OutContainer", "Codec" }.Contains(e.Identifier.ValueText)));
        string probe = "using System; using UnityEngine; namespace SpectreReplay.Features.VideoRender { internal static class VideoEncoder { "
            + enums + " internal static ProbeInput ReadWarmUpInputs(bool forConversion = false, bool? masterOverride = null) { "
            + string.Join("\n", locals.Select(s => s.ToFullString()))
            + " return new ProbeInput { Master = master, Surface = surface, Container = (int)container, Codec = (int)codec, "
            + "Hardware = (int)hardware, TenBit = tenBit, Hdr = hdr }; } "
            + "private static Codec EarlyRoute(OutContainer container, bool hdr10) { "
            + string.Join("\n", earlyRoute.Select(s => s.ToFullString()))
            + " throw new InvalidOperationException(\"Not a pure early codec route\"); } "
            + "internal static string ReadEarlyRoute(ProbeInput input) => EarlyRoute((OutContainer)input.Container, input.Hdr).ToString(); } }";
        var page = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir, "Pages/RenderPage.cs")).GetRoot();
        string cursor = page.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "OnGui.Row" && call.ArgumentList.Arguments.Count > 0
                && call.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax label
                && label.Token.ValueText == "render.cursor")
            .Ancestors().OfType<ExpressionStatementSyntax>().First().ToFullString();
        string screenNote = page.DescendantNodes().OfType<IfStatementSyntax>()
            .Single(statement => statement.Condition.ToString().Contains("RenderCaptureMode")
                && statement.Condition.ToString().Contains("Render10Bit")).ToFullString();
        failures += RenderRepairCheck.RunFixture("BgaEffectiveSettings", probe, Real("RenderEncodingSettings.cs"),
            Real("RenderOutputPolicy.cs"), Real("RenderFrameSchedule.cs"),
            "using static SpectreReplay.Settings; internal static class ActualBgaUi { "
                + "internal static int Commits; static void Commit() { Commits++; } "
                + "internal static void Draw() { " + cursor + screenNote + " } }", BgaEffectiveSettingsFixture);
        return failures;
    }

    private const string BgaGameplayFixture = """
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
namespace UnityEngine
{
    public enum FindObjectsInactive { Exclude, Include }
    public enum FindObjectsSortMode { None }
    public class Object
    {
        internal static readonly List<Object> Scene = new List<Object>();
        public bool Active = true;
        public Object() { Scene.Add(this); }
        public static T[] FindObjectsByType<T>(FindObjectsInactive inactive, FindObjectsSortMode sort) where T : Object
            => Scene.OfType<T>().Where(o => inactive == FindObjectsInactive.Include || o.Active).ToArray();
    }
    public class Component : Object
    {
        public Component[] Descendants = Array.Empty<Component>();
        public T[] GetComponentsInChildren<T>(bool includeInactive) where T : Component
            => Descendants.OfType<T>().Where(o => includeInactive || o.Active).ToArray();
    }
    public class Renderer : Component { }
    public class Transform : Component { }
}
internal sealed class FloorMeshRenderer { internal Renderer renderer; }
internal sealed class SpriteBoundary { internal Renderer meshRenderer; }
internal sealed class TransformBoundary { internal Transform transform; }
internal sealed class scrFloor : Component
{
    internal bool isFake;
    internal FloorMeshRenderer floorRenderer;
    internal Renderer legacyFloorSpriteRenderer, iconsprite, outlineSprite, topGlow, bottomGlow, multiplanetLine;
    internal Component holdRenderer, editorNumText;
}
internal sealed class scrObjectDecoration : Component { internal scrFloor floor; }
internal sealed class PlanetRenderer : Component
{
    internal scrObjectDecoration objectDecoration;
    internal SpriteBoundary sprite;
    internal Renderer ring, glow, faceSprite, faceDetails, samuraiSprite;
    internal Component coreParticles, tailParticles, sparks, deathExplosion, tailParticlesCoop;
    internal TransformBoundary planetGold, planetOverseer;
}
internal sealed class scrMissIndicator : Component { internal Renderer sprite; }
public static class RenderRepairFixture_BgaGameplayRenderers
{
    public static string[] Run()
    {
        var results = new List<string>();
        void Check(bool ok, string name) => results.Add((ok ? "✓ " : "✗ ") + name);
        Renderer R(List<Renderer> group, bool active = true)
        { var renderer = new Renderer { Active = active }; group.Add(renderer); return renderer; }
        Component Children(List<Renderer> group) => new Component { Descendants = new Component[] { R(group, false) } };
        scrFloor Floor(List<Renderer> group) => new scrFloor {
            floorRenderer = new FloorMeshRenderer { renderer = R(group) }, legacyFloorSpriteRenderer = R(group),
            iconsprite = R(group), outlineSprite = R(group), topGlow = R(group), bottomGlow = R(group),
            multiplanetLine = R(group), holdRenderer = Children(group), editorNumText = Children(group)
        };
        PlanetRenderer Planet(List<Renderer> group) => new PlanetRenderer {
            sprite = new SpriteBoundary { meshRenderer = R(group) }, ring = R(group), glow = R(group),
            faceSprite = R(group), faceDetails = R(group), samuraiSprite = R(group),
            coreParticles = Children(group), tailParticles = Children(group), sparks = Children(group),
            deathExplosion = Children(group), tailParticlesCoop = Children(group),
            planetGold = new TransformBoundary { transform = new Transform { Descendants = new Component[] { R(group, false) } } },
            planetOverseer = new TransformBoundary { transform = new Transform { Descendants = new Component[] { R(group) } } }
        };
        var floorRenderers = new List<Renderer>();
        Floor(floorRenderers);
        var fakeFloorRenderers = new List<Renderer>();
        var fakeFloor = Floor(fakeFloorRenderers); fakeFloor.isFake = true; fakeFloor.Active = false;
        var decorationRenderers = new List<Renderer>();
        var decorationFloor = Floor(decorationRenderers); decorationFloor.Active = false;
        var decoration = new scrObjectDecoration { floor = decorationFloor, Active = false };
        var activeDecoration = new scrObjectDecoration { floor = Floor(decorationRenderers) };
        new scrObjectDecoration(); // Null floor references are harmless.
        var planetRenderers = new List<Renderer>();
        var planet = Planet(planetRenderers); planet.Active = false;
        Planet(planetRenderers);
        var decorationPlanetRenderers = new List<Renderer>();
        var decorationPlanet = Planet(decorationPlanetRenderers);
        decorationPlanet.objectDecoration = decoration; decorationPlanet.Active = false;
        Planet(decorationPlanetRenderers).objectDecoration = activeDecoration;
        var indicators = new List<Renderer>();
        new scrMissIndicator { sprite = R(indicators, false), Active = false };
        new scrFloor(); new PlanetRenderer(); new scrMissIndicator();
        var unrelated = new Renderer();
        HashSet<Renderer> actual = ActualBgaSelection.GameplayRenderers();
        Check(floorRenderers.All(actual.Contains), "OF20 actual BGA selection keeps ordinary floor mesh/sprites/hold/editor renderers");
        Check(fakeFloorRenderers.All(actual.Contains), "OF21 actual BGA selection keeps inactive ordinary fake floors and inactive hold descendants");
        Check(decorationRenderers.All(r => !actual.Contains(r)), "OF22 actual BGA selection excludes floor decoration ownership, including inactive owners/floors");
        Check(planetRenderers.All(actual.Contains), "OF23 actual BGA selection keeps inactive ordinary planets, particles and nested variants");
        Check(decorationPlanetRenderers.All(r => !actual.Contains(r)), "OF24 actual BGA selection excludes planet decoration renderers");
        var expected = new HashSet<Renderer>(floorRenderers.Concat(fakeFloorRenderers).Concat(planetRenderers).Concat(indicators));
        Check(actual.SetEquals(expected) && !actual.Contains(unrelated), "OF25 actual BGA selection preserves inactive miss indicators and ignores unrelated renderers/null fields");
        return results.ToArray();
    }
}
""";

    private const string BgaEffectiveSettingsFixture = """
using System;
using System.Collections.Generic;
using SpectreReplay;
using SpectreReplay.Features.VideoRender;
namespace SpectreReplay.Features.Replay { internal static class KeySoundPlayer { internal sealed class ExportSettings { } } }
namespace UnityEngine
{
    public static class Mathf { public static int Clamp(int value, int min, int max) => Math.Max(min, Math.Min(max, value)); }
}
namespace SpectreReplay
{
    internal static class Settings
    {
        internal static bool RenderOn = true, RenderBga, RenderFixedSeed, RenderHdr10, Render10Bit, RenderCursorOn, RenderStopOn;
        internal static int RenderOutputProfile, RenderGainDb, RenderCaptureMode, RenderWidth, RenderHeight,
            RenderFps = 60, RenderSimulationFps, RenderSeed, RenderEncoderMode, RenderQualityMode,
            RenderVideoCodec, RenderOutputFormat, RenderRateControl, RenderCrf, RenderCqp, RenderBitrateMbps,
            RenderPreset, RenderHardware, RenderAudioOffsetMs;
        internal static string RenderOutputDir, SavePath = ".";
        internal static float RenderTailSeconds;
        internal static List<string> RenderOverlayExcludeTypes = new List<string>();
    }
}
namespace SpectreReplay.Features.VideoRender
{
    internal sealed class ProbeInput
    {
        internal bool Master, TenBit, Hdr;
        internal int Surface, Container, Codec, Hardware;
    }
}
internal static class Gui { internal static void Dim(bool dim, Action draw) => draw(); }
internal static class OnGui
{
    internal static bool Cursor, Enabled;
    internal static Action<bool> Setter;
    internal static int Notes;
    internal static void Row(string label, bool value, Action<bool> setter, bool enabled)
    { Cursor = value; Enabled = enabled; Setter = setter; }
    internal static void Note(string label) { Notes++; }
}
public static class RenderRepairFixture_BgaEffectiveSettings
{
    public static string[] Run()
    {
        var results = new List<string>();
        void Check(bool ok, string name) => results.Add((ok ? "✓ " : "✗ ") + name);
        Settings.RenderBga = true; Settings.RenderCaptureMode = 1; Settings.RenderCursorOn = true;
        Settings.RenderVideoCodec = 1; Settings.RenderOutputFormat = 0; Settings.RenderHdr10 = true;
        Settings.Render10Bit = false; Settings.RenderHardware = 1;
        var actual = new RenderEncodingSettings();
        var probe = VideoEncoder.ReadWarmUpInputs();
        Check(actual.Surface == 0 && actual.Hdr10 && actual.TenBit && !actual.Cursor
            && probe.Surface == actual.Surface && probe.Hdr == actual.Hdr10 && (probe.TenBit || probe.Hdr) == actual.TenBit
            && VideoEncoder.ReadEarlyRoute(probe) == "X265",
            "OF26 real warm-up configuration matches actual BGA clean-surface HEVC/HDR10/10-bit settings and software codec route with stored WholeScreen");
        bool matrix = true, conversion = true, off = true;
        foreach (bool bga in new[] { false, true })
        foreach (int surface in new[] { 0, 1 })
        foreach (int codec in new[] { 0, 1, 2 })
        foreach (int container in new[] { 0, 1, 2, 3 })
        foreach (bool hdr in new[] { false, true })
        foreach (bool tenBit in new[] { false, true })
        {
            Settings.RenderBga = bga; Settings.RenderCaptureMode = surface; Settings.RenderVideoCodec = codec;
            Settings.RenderOutputFormat = container; Settings.RenderHdr10 = hdr; Settings.Render10Bit = tenBit;
            var snapshot = new RenderEncodingSettings();
            var inputs = VideoEncoder.ReadWarmUpInputs();
            matrix &= inputs.Surface == snapshot.Surface && inputs.Hdr == snapshot.Hdr10
                && (inputs.TenBit || inputs.Hdr) == snapshot.TenBit && inputs.Codec == snapshot.Codec
                && (!inputs.Hdr || VideoEncoder.ReadEarlyRoute(inputs) == "X265")
                && inputs.Container == snapshot.Container && inputs.Hardware == (int)snapshot.Hardware && !inputs.Master;
            var converted = VideoEncoder.ReadWarmUpInputs(forConversion: true, masterOverride: true);
            conversion &= converted.Surface == surface && !converted.Master
                && converted.Hdr == RenderOutputPolicy.Hdr10Enabled(hdr, surface, codec, container)
                && converted.TenBit == tenBit;
            if (!bga) off &= inputs.Surface == surface && snapshot.Surface == surface && snapshot.Cursor
                && Settings.RenderCaptureMode == surface && Settings.RenderCursorOn;
        }
        Check(matrix, "OF27 extracted real warm-up inputs agree with real encoding snapshot across BGA/surface/codec/container/HDR/bit-depth matrix");
        Check(conversion, "OF28 conversion ignores BGA surface override and master override without running encoder probes");
        Check(off, "OF29 disabling BGA restores stored capture/cursor semantics");
        bool ui = true;
        foreach (bool bga in new[] { false, true })
        foreach (bool storedCursor in new[] { false, true })
        foreach (int surface in new[] { 0, 1 })
        {
            Settings.RenderBga = bga; Settings.RenderCursorOn = storedCursor; Settings.RenderCaptureMode = surface;
            Settings.Render10Bit = true; OnGui.Notes = 0; ActualBgaUi.Commits = 0;
            ActualBgaUi.Draw();
            ui &= OnGui.Cursor == (!bga && storedCursor) && OnGui.Enabled == !bga
                && Settings.RenderCursorOn == storedCursor && Settings.RenderCaptureMode == surface && ActualBgaUi.Commits == 0
                && OnGui.Notes == (!bga && surface == 1 ? 1 : 0);
            if (!bga)
            {
                OnGui.Setter(!storedCursor);
                ui &= Settings.RenderCursorOn == !storedCursor && ActualBgaUi.Commits == 1;
            }
        }
        Check(ui, "OF30 actual cursor UI shows effective value without changing stored cursor/surface, and screen-only warning follows effective surface");
        Settings.RenderBga = true; Settings.RenderCaptureMode = 1; Settings.RenderHdr10 = true;
        Settings.RenderOutputProfile = 1;
        var master = new RenderEncodingSettings();
        var masterInputs = VideoEncoder.ReadWarmUpInputs();
        Check(master.Master && !master.Hdr10 && master.Container == 3 && master.Hardware == VideoEncoder.HardwareBackend.Cpu
            && masterInputs.Master && !VideoEncoder.ReadWarmUpInputs(masterOverride: false).Master
            && !VideoEncoder.ReadWarmUpInputs(forConversion: true).Master,
            "OF31 actual master settings and warm-up branch selection retain existing master/conversion override semantics");
        return results.ToArray();
    }
}
""";

    private static string Real(string file) => SrcUtil.Source(Driver.ProjectDir, "Features/VideoRender/Pipeline/" + file);

    private static string MethodSource(string path, string name)
    {
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
        return root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.Text == name).ToFullString();
    }

    private static string StatementsBetween(string file, string method, string first, string last)
    {
        var statements = CSharpSyntaxTree.ParseText(Real(file)).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == method).Body.Statements;
        int start = Enumerable.Range(0, statements.Count).Single(i => statements[i].ToString().StartsWith(first, StringComparison.Ordinal));
        int end = Enumerable.Range(start, statements.Count - start).Single(i => statements[i].ToString().StartsWith(last, StringComparison.Ordinal));
        return string.Join("\n", statements.Skip(start).Take(end - start + 1).Select(s => s.ToFullString()));
    }

    // Execute the real clock-start slice and the complete frame source at Unity boundaries.
    internal static int RunLifecycleFixes()
    {
        string overlayPath = Path.Combine(Driver.ProjectDir, "Features/VideoRender/Pipeline/RenderOverlayCapture.cs");
        var overlay = CSharpSyntaxTree.ParseText(File.ReadAllText(overlayPath)).GetRoot();
        string[] clockFields = { "clockTarget", "clockStopwatchField", "anchorJrpTicks", "lastJrpTicks", "anchorVirtualSeconds", "anchorTaken" };
        string fields = string.Join("\n", overlay.DescendantNodes().OfType<FieldDeclarationSyntax>()
            .Where(field => field.Declaration.Variables.Any(variable => clockFields.Contains(variable.Identifier.ValueText)))
            .Select(field => field.ToFullString()));
        string methods = string.Join("\n", new[] { "PrimeAnchor", "TryVirtualTicks", "RainClockTicks", "ReadJrpClockTicks" }
            .Select(name => MethodSource(overlayPath, name)));
        string clockSource = """
using System;
using System.Diagnostics;
using System.Reflection;
using UnityEngine;
using Debug = UnityEngine.Debug;
namespace UnityEngine
{
    public static class Time { public static int captureFramerate; }
    public static class Debug { public static void Log(object value) { } }
}
public static class JrpClock { public static Stopwatch Stopwatch = new(); }
namespace SpectreReplay.Features.VideoRender
{
    internal static class VideoRender { internal static bool Active = true; }
    internal static class UnscaledDeltaPin
    {
        internal static bool Installed;
        internal static double CurrentUnscaledD = 100;
        internal static void Install(int fps) { Installed = true; }
        internal static void InstallDsp() { }
    }
    internal static class RenderOverlayCapture
    {
""" + fields + "\n" + methods + """
        internal static void Configure()
        {
            anchorTaken = false;
            clockTarget = typeof(RenderOverlayCapture).GetMethod(nameof(RainClockTicks), BindingFlags.Static | BindingFlags.NonPublic);
            clockStopwatchField = typeof(JrpClock).GetField(nameof(JrpClock.Stopwatch));
        }
    }
    internal sealed class CaptureStart
    {
        private int fps = 60;
        internal void Begin()
        {
""" + StatementsBetween("VideoRenderJob.cs", "Phases", "if (!UnscaledDeltaPin.Installed)", "UnscaledDeltaPin.InstallDsp()")
            + "\n        }\n    }\n}\n";
        int failures = RenderRepairCheck.RunFixture("JrpStartupAnchor", clockSource, JrpStartupAnchorFixture);
        failures += RenderRepairCheck.RunFixture("CameraTargetRestore",
            Real("RenderPipelineBudget.cs"), Real("RenderStageTiming.cs"), Real("FrameBufferOwnership.cs"),
            Real("VideoFrameSource.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/Replay/Data/CursorSample.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/Replay/Runtime/CursorTrackSampler.cs"),
            ReadbackLifetimeCheck.Boundary, CameraTargetRestoreFixture);
        failures += RunCaptureCancellation();
        failures += JrpCompatCheck.Run();
        return failures;
    }

    private static int RunCaptureCancellation()
    {
        string path = Path.Combine(Driver.ProjectDir, "Features/VideoRender/Pipeline/VideoRenderJob.cs");
        var job = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>().Single(type => type.Identifier.ValueText == "VideoRenderJob");
        MethodDeclarationSyntax Method(string name) => job.Members.OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == name);
        var phases = Method("Phases");
        var capture = phases.DescendantNodes().OfType<WhileStatementSyntax>()
            .Single(loop => loop.Condition.ToString().Contains("frameIndex < hardStop", StringComparison.Ordinal));
        var statements = ((BlockSyntax)capture.Statement).Statements;
        int position = statements.Select((statement, index) => (statement, index)).Single(item =>
            item.statement is LocalDeclarationStatementSyntax local && local.Declaration.Variables
                .Any(variable => variable.Identifier.ValueText == "frameSongPosition")).index;
        int firstCapture = statements.Select((statement, index) => (statement, index))
            .Single(item => item.statement.ToString() == "mixdown.CaptureFrame();").index;
        int lastCapture = statements.Select((statement, index) => (statement, index))
            .Single(item => item.statement.ToString() == "frameIndex++;").index;
        var audio = statements.Single(statement => statement.ToString() == "AudioListener.pause = false;");
        var tick = capture.DescendantNodes().OfType<ExpressionStatementSyntax>()
            .First(statement => statement.ToString() == "UnscaledDeltaPin.TickFrame();");
        var flush = statements.OfType<WhileStatementSyntax>().Single(loop => loop.Condition.ToString() == "!Flush()");
        string captureFlow = capture.WithStatement(SyntaxFactory.Block(statements.Take(position)
            .Append(audio).Append(tick).Concat(statements.Skip(firstCapture).Take(lastCapture - firstCapture + 1))
            .Append(flush))).ToFullString();
        string drainFlow = string.Join("\n", phases.Body.Statements.SkipWhile(statement => statement != capture).Skip(1)
            .TakeWhile(statement => !statement.ToString().StartsWith("if (frameIndex >= hardStop)", StringComparison.Ordinal))
            .Select(statement => statement.ToFullString()));
        var release = Method("ReleaseGameControl").Body.Statements;
        string releaseFlow = string.Join("\n", release.Take(2).Concat(release.Where(statement =>
            statement.ToString().Contains("frames?.RestoreTargets()", StringComparison.Ordinal)
            || statement.ToString() == "RestoreGlobalState();")).Select(statement => statement.ToFullString()));
        string driver = string.Join("\n", new[] { "Drive", "RequestCancel", "CancelForSceneExit", "AbortOnPlaybackRestart",
            "WaitForBackpressure", "Flush", "ReleasePendingFrame" }
            .Select(name => Method(name).ToFullString()));
        var facade = CSharpSyntaxTree.ParseText(Real("VideoRender.cs")).GetRoot();
        var patches = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir,
            "Features/VideoRender/Patches/VideoRenderPatches.cs")).GetRoot();
        string Prefix(string name) => patches.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(type => type.Identifier.ValueText == name).Members.OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Prefix").WithAttributeLists(default).ToString();
        string guards = string.Join("\n", facade.DescendantNodes().OfType<PropertyDeclarationSyntax>()
            .Where(property => property.Identifier.ValueText is "Active" or "ControlsGame").Select(property => property.ToString()));
        string restart = facade.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "NotifyPlaybackRestarted").ToString();
        string controlsGame = job.Members.OfType<PropertyDeclarationSyntax>()
            .Single(property => property.Identifier.ValueText == "ControlsGame").ToString();
        string boundary = ReadbackLifetimeCheck.Boundary
            .Replace("public static VideoSurface? CurrentSurface;", "public static VideoSurface? CurrentSurface; "
                + "public static VideoRenderJob Job; public static bool CaptureInProgress; " + guards + "\n" + restart)
            .Replace("public static void Log(object message)", "public static void LogWarning(object message) { } public static void Log(object message)")
            .Replace("public void CaptureFrame() => Captures++;", "public void CaptureFrame() => Captures++; public void Seal() { }")
            .Replace("internal static class UnscaledDeltaPin { public static int Ticks; public static void TickFrame() => Ticks++; }",
                "internal static class UnscaledDeltaPin { public static int Ticks, Waits; public static void TickFrame() => Ticks++; public static void BeginBackpressureWait() => Waits++; public static void EndBackpressureWait() { } }")
            .Replace("{ public static void CaptureScreenshotIntoRenderTexture(UnityEngine.RenderTexture texture) { } }",
                "{ public static int Captures; public static void CaptureScreenshotIntoRenderTexture(UnityEngine.RenderTexture texture) { Captures++; } }");
        string fixture = CaptureCancellationFixture.Replace("__DRIVER__", driver)
            .Replace("__CONTROLS_GAME__", controlsGame).Replace("__ANGLE__", Prefix("Patch_VideoLockAsyncAngle"))
            .Replace("__HIT_TEXT__", Prefix("Patch_VideoHideHitText"))
            .Replace("__RELEASE__", releaseFlow).Replace("__CAPTURE__", captureFlow)
            .Replace("__DRAIN__", drainFlow);
        return RenderRepairCheck.RunFixture("CaptureCancellation",
            Real("RenderPipelineBudget.cs"), Real("RenderStageTiming.cs"), Real("FrameBufferOwnership.cs"),
            Real("RenderFrameSchedule.cs"), Real("VideoFrameSource.cs"), Real("RenderOutputPolicy.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/Replay/Data/CursorSample.cs"),
            SrcUtil.Source(Driver.ProjectDir, "Features/Replay/Runtime/CursorTrackSampler.cs"), boundary, fixture);
    }

    private const string CaptureCancellationFixture = """
using System;
using System.Collections;
using System.Collections.Generic;
using SpectreReplay.Features.VideoRender;
using UnityEngine;
using UnityEngine.Rendering;
namespace UnityEngine { public static class AudioListener { public static bool pause; } }
namespace SpectreReplay.Ui { public static class Loc { public static string T(string key) => key; } }
namespace SpectreReplay.Features.VideoRender
{
    internal static class Angle { __ANGLE__ }
    internal static class HitText { __HIT_TEXT__ }
    internal sealed class VideoEncoder
    {
        internal sealed class PreStartException : Exception { }
        internal static string ClassifyPreStartFailure(Exception failure) => "failure";
        internal static string PreStartFailureLocalizationKey(string failure) => failure;
        internal int Slots = int.MaxValue, Attempts;
        internal readonly List<byte> Pixels = new();
        internal bool TrySubmit(byte[] data, int length, int repeats, Action<byte[]> recycle, Func<bool> canceled)
        {
            Attempts++;
            if (canceled()) throw new OperationCanceledException();
            if (Slots == 0) return false;
            Slots--;
            for (int i = 0; i < repeats; i++) Pixels.Add(data[0]);
            recycle?.Invoke(data);
            return true;
        }
    }
    internal sealed partial class VideoRenderJob
    {
        internal VideoFrameSource frames;
        private bool cancelRequested, sceneExited, controlReleased, finalizingReplay, suppressExitPlaytest;
        internal int hardStop = 1, fps = 60, capturedFrames, delivered, FramesDone;
        internal double EtaSeconds;
        private int frameIndex, outputFrameIndex, outputFps = 60, deliveredOutputFrames, pendingRepeats, failedReadbacks;
        private bool playbackRestarted;
        internal bool endingCapture = true;
        private double replayEndSongPosition = 10;
        private System.Diagnostics.Stopwatch captureClock;
        private readonly byte[] blackout = new byte[8];
        internal byte[] pendingPixels;
        private Action<byte[]> pendingRecycle;
        internal readonly VideoEncoder encoder = new();
        private bool rangeCaptureStarted = true;
        private double? frameSongPosition;
        private readonly Queue<int> captureRepeats = new();
        private readonly RenderBackpressureTiming backpressureTiming = new();
        internal readonly Mixdown mixdown = new();
        internal bool Finalized, Canceled;
        internal string Failure;
        __CONTROLS_GAME__
        __DRIVER__
        internal IEnumerator Run() => Drive();
        internal void Release() => ReleaseGameControl();
        private void NotifyCanceled() { Canceled = true; }
        private void NotifyFailed(string failure) { Failure = failure; }
        private void TearDown() { ReleaseGameControl(); ReleasePendingFrame(); frames.Dispose(); VideoRender.Job = null; }
        private void RestoreGlobalState() { AudioListener.pause = true; UnscaledDeltaPin.EndBackpressureWait(); }
        private void ReleaseGameControl() { __RELEASE__ }
        private IEnumerator Phases()
        {
            __CAPTURE__
            __DRAIN__
            finalizingReplay = true;
            ReleaseGameControl();
            yield return null;
            Finalized = true;
        }
    }
}
public static class RenderRepairFixture_CaptureCancellation
{
    private static RenderTexture Target() => new RenderTexture(2, 1, 24, RenderTextureFormat.ARGB32);
    private static bool Targets(scrCamera cameras, RenderTexture target)
        => cameras.Bgcamstatic.targetTexture == target && cameras.BGcam.targetTexture == target
            && cameras.camobj.targetTexture == target;
    private static VideoRenderJob Job(VideoSurface surface)
    {
        AsyncGPUReadback.Reset();
        UnscaledDeltaPin.Ticks = UnscaledDeltaPin.Waits = ScreenCapture.Captures = 0;
        AudioListener.pause = true;
        scrCamera.instance = new scrCamera();
        VideoRender.CaptureInProgress = true;
        VideoRender.PinnedSongPosition = 0;
        return VideoRender.Job = new VideoRenderJob { frames = new VideoFrameSource(surface, 2, 1) };
    }
    // Reach both production Flush sites. The second 120 Hz step has no new 60 fps frame,
    // so TryTake can remove the last request before the encoder rejects its pixels.
    private static bool Suspend(VideoRenderJob job, IEnumerator flow, string wait)
    {
        bool after = wait == "encoder-after";
        int count = after ? 1 : job.frames.MaxInFlight;
        job.hardStop = count + 2;
        if (after) job.fps = 120;
        if (!flow.MoveNext() || flow.Current is not WaitForEndOfFrame) return false;
        if (wait == "eof") return true;
        for (int i = 0; i < count; i++)
            if (!flow.MoveNext() || flow.Current is not WaitForEndOfFrame) return false;
        if (wait == "gpu") return job.frames.InFlight == count;
        for (int i = 0; i < count; i++) AsyncGPUReadback.Complete(i, (byte)(0x40 + i));
        job.encoder.Slots = count - 1;
        return flow.MoveNext() && flow.Current is WaitForEndOfFrame && job.pendingPixels != null
            && job.frames.InFlight == 0 && job.capturedFrames == count && job.delivered == count - 1;
    }
    private static bool Canceled(VideoSurface surface, string wait, int stop)
    {
        var job = Job(surface);
        var cameras = scrCamera.instance;
        var flow = job.Run();
        bool suspended = Suspend(job, flow, wait);
        int ticks = UnscaledDeltaPin.Ticks, waits = UnscaledDeltaPin.Waits;
        int requests = AsyncGPUReadback.Requests.Count, screenshots = ScreenCapture.Captures;
        int attempts = job.encoder.Attempts;
        if (stop == 0) job.CancelForSceneExit();
        if (stop == 1) job.RequestCancel();
        if (stop == 2) job.Release();
        if (stop == 3)
        {
            VideoRender.NotifyPlaybackRestarted();
            job.encoder.Slots = int.MaxValue;
            if (wait == "gpu")
                for (int index = 0; index < requests; index++) AsyncGPUReadback.Complete(index, 0x41);
        }
        RenderTexture gameTarget = stop == 1 || stop == 3 ? null : Target();
        if (stop == 0 || stop == 2)
            cameras.Bgcamstatic.targetTexture = cameras.BGcam.targetTexture = cameras.camobj.targetTexture = gameTarget;
        AudioListener.pause = true;
        bool advanced = flow.MoveNext();
        if (stop == 3 && advanced && flow.Current == null) advanced = flow.MoveNext();
        bool ended = !advanced;
        if (!ended) job.frames.Dispose();
        bool terminal = stop == 3 ? job.Finalized && !job.Canceled && job.delivered == job.capturedFrames
            : job.Canceled && !job.Finalized && job.encoder.Attempts == attempts;
        return suspended && ended && terminal && job.Failure == null && job.pendingPixels == null
            && UnscaledDeltaPin.Ticks == ticks && UnscaledDeltaPin.Waits == waits
            && AsyncGPUReadback.Requests.Count == requests && ScreenCapture.Captures == screenshots
            && AudioListener.pause && Targets(cameras, gameTarget);
    }
    private static bool TailDrain(VideoSurface surface, string wait, bool cancel)
    {
        var job = Job(surface);
        var flow = job.Run();
        if (!Suspend(job, flow, wait)) return false;
        int captured = job.capturedFrames, ticks = UnscaledDeltaPin.Ticks;
        VideoRender.NotifyPlaybackRestarted();
        if (!flow.MoveNext() || flow.Current is not WaitForEndOfFrame || VideoRender.CaptureInProgress) return false;
        int attempts = job.encoder.Attempts;
        if (cancel)
        {
            job.RequestCancel();
            return !flow.MoveNext() && job.Canceled && !job.Finalized && job.Failure == null
                && job.pendingPixels == null && job.encoder.Attempts == attempts;
        }
        job.encoder.Slots = 1;
        if (!flow.MoveNext() || flow.Current != null || flow.MoveNext()) return false;
        if (!job.Finalized || job.Canceled || job.Failure != null || job.delivered != captured
            || job.encoder.Pixels.Count != captured || AsyncGPUReadback.Requests.Count != captured
            || UnscaledDeltaPin.Ticks != ticks || job.mixdown.Captures != ticks) return false;
        for (int i = 0; i < captured; i++) if (job.encoder.Pixels[i] != 0x40 + i) return false;
        return true;
    }
    public static string[] Run()
    {
        var results = new List<string>();
        void Check(bool ok, string label) => results.Add((ok ? "✓ " : "✗ ") + label);
        bool eof = true, pressure = true, tail = true;
        foreach (VideoSurface surface in new[] { VideoSurface.CleanCamera, VideoSurface.WholeScreen })
        {
            for (int stop = 0; stop < 4; stop++) eof &= Canceled(surface, "eof", stop);
            foreach (string wait in new[] { "gpu", "encoder-before", "encoder-after" })
                for (int stop = 0; stop < 4; stop++) pressure &= Canceled(surface, wait, stop);
            foreach (string wait in new[] { "encoder-before", "encoder-after" })
                foreach (bool cancel in new[] { false, true }) tail &= TailDrain(surface, wait, cancel);
        }
        Check(eof, "RFIX08-CANCEL-EOF real cancellation and Drive stop an EOF continuation before clock/audio/camera/readback changes");
        Check(pressure, "RFIX08-CANCEL-BACKPRESSURE real Drive stops GPU and encoder wait continuations without entering another pause or capture");
        Check(tail, "RFIX08-TAIL-DRAIN both encoder waits retry the sole pending pixels in FIFO order after tail exit, and cancellation stops the retry");
        bool closed = true, drains = true, normal = true;
        bool angle = true, hitText = true;
        foreach (VideoSurface surface in new[] { VideoSurface.CleanCamera, VideoSurface.WholeScreen })
        {
            var job = Job(surface);
            var source = job.frames;
            var cameras = scrCamera.instance;
            source.Grab(0, null);
            source.RestoreTargets();
            RenderTexture gameTarget = Target();
            cameras.Bgcamstatic.targetTexture = cameras.BGcam.targetTexture = cameras.camobj.targetTexture = gameTarget;
            int screenshots = ScreenCapture.Captures;
            source.Grab(1, null);
            bool noNewCapture = AsyncGPUReadback.Requests.Count == 1 && ScreenCapture.Captures == screenshots;
            AsyncGPUReadback.Complete(0, 0x72);
            bool taken = source.TryTake(out int index, out byte[] pixels, out bool failed);
            drains &= taken && index == 0 && !failed && pixels != null && pixels[0] == 0x72;
            if (pixels != null) source.RecycleOrHold(pixels);
            source.Dispose(); source.Dispose(); source.Grab(2, null);
            closed &= noNewCapture && AsyncGPUReadback.Requests.Count == 1 && source.InFlight == 0
                && ScreenCapture.Captures == screenshots && Targets(cameras, gameTarget);
            job = Job(surface);
            var flow = job.Run();
            bool waitingFrame = flow.MoveNext() && flow.Current is WaitForEndOfFrame;
            angle &= !Angle.Prefix();
            hitText &= HitText.Prefix() == (surface == VideoSurface.WholeScreen);
            bool waitingReadback = flow.MoveNext() && flow.Current is WaitForEndOfFrame;
            AsyncGPUReadback.Complete(0, 0x44);
            bool waitingFinalize = flow.MoveNext() && flow.Current == null;
            angle &= waitingFinalize && VideoRender.Active && Angle.Prefix();
            hitText &= waitingFinalize && VideoRender.Active && HitText.Prefix();
            bool completed = !flow.MoveNext();
            angle &= !VideoRender.Active && Angle.Prefix();
            hitText &= !VideoRender.Active && HitText.Prefix();
            normal &= waitingFrame && waitingReadback && waitingFinalize && completed && job.Finalized
                && job.delivered == 1 && job.mixdown.Captures == 1 && UnscaledDeltaPin.Ticks == 1
                && AsyncGPUReadback.Requests.Count == 1 && Targets(scrCamera.instance, null);
        }
        Check(closed, "RFIX08-SOURCE-CLOSED restored and disposed complete frame sources reject new grabs and preserve game targets on both surfaces");
        Check(drains, "RFIX08-SOURCE-DRAIN restoring complete frame sources still permits pending callbacks and FIFO delivery");
        Check(normal, "RFIX08-NORMAL-DRAIN real capture and Drive drain pending frames and complete finalization after releasing game control");
        Check(angle, "RFIX08-RELEASE-ANGLE async angle correction resumes while the completed capture is still finalizing");
        Check(hitText, "RFIX08-RELEASE-HITTEXT only clean camera capture suppresses hit text and finalizing restores both surfaces");
        return results.ToArray();
    }
}
""";

    private const string JrpStartupAnchorFixture = """
using System;
using SpectreReplay.Features.VideoRender;
public static class RenderRepairFixture_JrpStartupAnchor
{
    public static string[] Run()
    {
        RenderOverlayCapture.Configure();
        UnscaledDeltaPin.Installed = false;
        RenderOverlayCapture.PrimeAnchor(); // Frame-source construction precedes clock pinning in ordinary levels.
        var start = new CaptureStart();
        start.Begin();
        long first = RenderOverlayCapture.RainClockTicks();
        UnscaledDeltaPin.CurrentUnscaledD += 0.25;
        long second = RenderOverlayCapture.RainClockTicks();
        start.Begin(); // An editor session may already have its anchor before this slice.
        UnscaledDeltaPin.CurrentUnscaledD += 0.25;
        long third = RenderOverlayCapture.RainClockTicks();
        VideoRender.Active = false;
        long inactive = RenderOverlayCapture.RainClockTicks();
        bool ok = UnscaledDeltaPin.Installed && second - first == 2_500_000L
            && third - second == 2_500_000L && inactive == 0;
        VideoRender.Active = true;
        bool precise = true;
        foreach (int fps in new[] { 120, 240, 480 })
        {
            RenderOverlayCapture.Configure();
            UnscaledDeltaPin.CurrentUnscaledD = 65_536;
            start.Begin();
            long anchor = RenderOverlayCapture.RainClockTicks();
            for (int frame = 1; frame <= fps; frame++)
            {
                UnscaledDeltaPin.CurrentUnscaledD = 65_536 + frame / (double)fps;
                long elapsed = RenderOverlayCapture.RainClockTicks() - anchor;
                precise &= Math.Abs(elapsed - frame * TimeSpan.TicksPerSecond / fps) <= 1;
            }
        }
        return new[] {
            (ok ? "✓ " : "✗ ") + "RFIX06-JRP ordinary-level capture primes JRP after installing the clock, preserves an existing anchor and releases inactive reads",
            (precise ? "✓ " : "✗ ") + "RFIX06-JRP-PRECISION at 65536 seconds each 120/240/480 fps sample is within one tick of relative frame time"
        };
    }
}
""";

    private const string CameraTargetRestoreFixture = """
using System.Collections.Generic;
using SpectreReplay.Features.VideoRender;
using UnityEngine;
using UnityEngine.Rendering;
public static class RenderRepairFixture_CameraTargetRestore
{
    private static RenderTexture Target() => new RenderTexture(2, 1, 24, RenderTextureFormat.ARGB32);
    private static bool Targets(scrCamera cameras, RenderTexture a, RenderTexture b, RenderTexture c)
        => cameras.Bgcamstatic.targetTexture == a && cameras.BGcam.targetTexture == b && cameras.camobj.targetTexture == c;
    private static void Bind(scrCamera cameras, RenderTexture a, RenderTexture b, RenderTexture c)
    {
        cameras.Bgcamstatic.targetTexture = a;
        cameras.BGcam.targetTexture = b;
        cameras.camobj.targetTexture = c;
    }
    private static bool CapturesRenderedPixels()
    {
        AsyncGPUReadback.Reset();
        var cameras = scrCamera.instance = new scrCamera();
        Bind(cameras, Target(), Target(), Target());
        var source = new VideoFrameSource(VideoSurface.CleanCamera, 2, 1);
        bool ok = true;
        for (int frame = 0; frame < 6; frame++)
        {
            // Official Update rebinds before Unity invokes pre-cull and renders each camera.
            if (frame > 0) Bind(cameras, Target(), Target(), Target());
            cameras.Bgcamstatic.RenderMarker(0, (byte)(frame + 1));
            cameras.BGcam.RenderMarker(1, (byte)(frame + 33));
            cameras.camobj.RenderMarker(2, (byte)(frame + 65));
            source.Grab(frame, null);
            AsyncGPUReadback.CompleteCapturedPixels(frame);
            bool taken = source.TryTake(out int index, out byte[] pixels, out bool failed);
            ok &= taken && !failed && index == frame && pixels[0] == frame + 1
                && pixels[1] == frame + 33 && pixels[2] == frame + 65;
            source.RecycleOrHold(pixels);
        }
        source.Dispose();
        return ok;
    }
    private static bool ReleasesCameraCallbacks()
    {
        int subscribers = Camera.PreCullSubscribers;
        var cameras = scrCamera.instance = new scrCamera();
        Bind(cameras, Target(), Target(), Target());
        var source = new VideoFrameSource(VideoSurface.CleanCamera, 2, 1);
        bool ok = Camera.PreCullSubscribers == subscribers + 1;
        Camera.CameraCallback pendingCallback = Camera.PreCullSnapshot();
        var next = new scrCamera();
        RenderTexture nextStatic = Target(), nextBackground = Target(), nextMain = Target();
        Bind(next, nextStatic, nextBackground, nextMain);
        scrCamera.instance = next;
        pendingCallback?.Invoke(next.Bgcamstatic);
        pendingCallback?.Invoke(next.BGcam);
        pendingCallback?.Invoke(next.camobj);
        ok &= Targets(next, nextStatic, nextBackground, nextMain);
        source.RestoreTargets();
        ok &= Camera.PreCullSubscribers == subscribers;
        RenderTexture released = Target();
        Bind(cameras, released, released, released);
        // A callback already copied by Unity must also respect restored/disposed ownership.
        pendingCallback?.Invoke(cameras.Bgcamstatic);
        pendingCallback?.Invoke(cameras.BGcam);
        pendingCallback?.Invoke(cameras.camobj);
        source.Dispose();
        pendingCallback?.Invoke(cameras.camobj);
        ok &= Targets(cameras, released, released, released) && Camera.PreCullSubscribers == subscribers;
        var whole = new VideoFrameSource(VideoSurface.WholeScreen, 2, 1);
        ok &= Camera.PreCullSubscribers == subscribers;
        whole.Dispose();
        bool failed = false;
        GameObject.FailAddComponent = true;
        try
        {
            var broken = new VideoFrameSource(VideoSurface.CleanCamera, 2, 1);
            broken.Dispose();
        }
        catch (System.InvalidOperationException) { failed = true; }
        finally { GameObject.FailAddComponent = false; }
        return ok && failed && Camera.PreCullSubscribers == subscribers
            && Targets(next, nextStatic, nextBackground, nextMain);
    }
    public static string[] Run()
    {
        var results = new List<string>();
        AsyncGPUReadback.Reset();
        var cameras = scrCamera.instance = new scrCamera();
        RenderTexture original = Target();
        cameras.Bgcamstatic.targetTexture = cameras.BGcam.targetTexture = cameras.camobj.targetTexture = original;
        var source = new VideoFrameSource(VideoSurface.CleanCamera, 2, 1);
        RenderTexture capture = cameras.camobj.targetTexture;
        RenderTexture latestStatic = null, latestBackground = null, latestMain = null;
        bool reclaimed = capture != original;
        for (int rebuild = 0; rebuild < 3; rebuild++)
        {
            latestStatic = Target();
            latestBackground = rebuild == 2 ? null : Target(); // SetupRTCam(false) may restore the backbuffer.
            latestMain = Target();
            cameras.Bgcamstatic.targetTexture = latestStatic;
            cameras.BGcam.targetTexture = latestBackground;
            cameras.camobj.targetTexture = latestMain;
            source.Grab(rebuild, null);
            reclaimed &= Targets(cameras, capture, capture, capture);
        }
        var replacement = scrCamera.instance = new scrCamera();
        RenderTexture untouched = replacement.camobj.targetTexture = Target();
        source.RestoreTargets();
        source.Dispose();
        bool latestRestored = reclaimed && Targets(cameras, latestStatic, latestBackground, latestMain)
            && replacement.camobj.targetTexture == untouched;
        scrCamera.instance = cameras;
        source = new VideoFrameSource(VideoSurface.CleanCamera, 2, 1);
        source.Grab(0, null); // A session without a game-side rebuild retains its original targets.
        source.RestoreTargets();
        source.Dispose();
        latestRestored &= Targets(cameras, latestStatic, latestBackground, latestMain);
        results.Add((latestRestored ? "✓ " : "✗ ") + "RFIX07-RT-SNAPSHOT CleanCamera reclaims every rebuilt target and restores the latest snapshot on the captured cameras");

        source = new VideoFrameSource(VideoSurface.CleanCamera, 2, 1);
        source.Grab(0, null);
        latestStatic = cameras.Bgcamstatic.targetTexture = Target();
        latestBackground = cameras.BGcam.targetTexture = null;
        latestMain = cameras.camobj.targetTexture = Target();
        source.RestoreTargets();
        source.Dispose();
        bool finalRebindPreserved = Targets(cameras, latestStatic, latestBackground, latestMain);
        results.Add((finalRebindPreserved ? "✓ " : "✗ ") + "RFIX07-RT-OWNERSHIP CleanCamera preserves game-owned targets rebound after the last capture through repeated teardown");
        results.Add((CapturesRenderedPixels() ? "✓ " : "✗ ") + "RFIX07-RT-PIXELS repeated Update rebinds preserve each static/background/main pixel before EOF capture");
        results.Add((ReleasesCameraCallbacks() ? "✓ " : "✗ ") + "RFIX07-RT-CALLBACKS isolates new-scene cameras, releases restored/failed sessions and ignores late callbacks");
        return results.ToArray();
    }
}
""";

    private static string ParticleCaptureSource() => """
using System;
using UnityEngine;
public class scrDecorationManager { public static scrDecorationManager instance = new(); public System.Collections.Generic.List<scrDecoration> allDecorations = new(); }
namespace UnityEngine { public static class Time { public static int captureFramerate; } }
namespace SpectreReplay.Features.VideoRender {
 internal static class UnscaledDeltaPin { internal static bool Installed, Dsp; internal static void Install(int fps) { Installed = true; } internal static void InstallDsp() { Dsp = true; } }
 internal static class RenderOverlayCapture { internal static void PrimeAnchor() { } }
 internal static class Patch_VideoDeferStartMusic { internal static Action Released; internal static void Release() => Released?.Invoke(); }
 internal sealed class VideoRenderJob {
  private RenderRandomScope randomScope; private int fps = 60;
  internal void BeginCapture(RenderRandomScope scope) { randomScope = scope;
""" + StatementsBetween("VideoRenderJob.cs", "Phases", "if (!UnscaledDeltaPin.Installed)", "Patch_VideoDeferStartMusic.Release()")
        + "\n }\n}\n}";

    private static string OverlayMethodsSource()
    {
        string path = Path.Combine(Driver.ProjectDir, "Features/VideoRender/Pipeline/RenderOverlayCapture.cs");
        string frame = Path.Combine(Driver.ProjectDir, "Features/VideoRender/Pipeline/VideoFrameSource.cs");
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(frame)).GetRoot();
        string constructor = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
            .Single(c => c.Identifier.Text == "VideoFrameSource").ToFullString();
        // Native graphics resources are adapters; these production bodies are not rewritten.
        return OverlayAdapterSource + "\nnamespace SpectreReplay.Features.VideoRender {\nusing UnityEngine;\n"
            + "using Object = UnityEngine.Object;\ninternal static class RenderOverlayCapture {\n" + OverlayCaptureFields
            + string.Join("\n", new[] { "InstallClockOverride", "InstallCameraCapture", "ReapplyIfNeeded", "RestoreEntry",
                "IsExcluded", "ExcludedCount", "Restore", "RegisterExternal", "UnregisterExternal" }
                .Select(name => MethodSource(path, name)))
            + "\n}\ninternal sealed class VideoFrameSource {\n" + OverlayFrameFields + constructor
            + string.Join("\n", new[] { "BeforeCaptureCamera", "CaptureTarget", "CleanupOnConstructionFailure", "RestoreTargets", "Dispose" }
                .Select(name => MethodSource(frame, name))) + "\n}\n" + """
 internal partial class VideoRenderJob {
  private RenderEncodingSettings options; private VideoFrameSource frames; private bool tenBit, hdr10;
  internal VideoFrameSource Begin(RenderEncodingSettings saved) { options = saved; tenBit = saved.TenBit; hdr10 = saved.Hdr10;
""" + StatementsBetween("VideoRenderJob.cs", "Phases", "frames = new VideoFrameSource", "frames = new VideoFrameSource")
            + "\nreturn frames;\n}\n}\n}";
    }

    private const string OverlayCaptureFields = """
 private const int OverlayOrder = 30000;
 private sealed class Entry { public UnityEngine.Canvas Canvas; public UnityEngine.RenderMode OldMode; public UnityEngine.Camera OldWorldCamera; public int OldSortingOrder; public bool Switched; }
 private static readonly List<Entry> entries = new();
 private static UnityEngine.Camera captureCamera;
 private static IReadOnlyList<string> sessionExcludeTypes;
 private static bool anchorTaken;
 internal static bool ClockInstalled, QuartzInstalled;
 private static void InstallClockPatch() { ClockInstalled = true; }
 private static void InstallQuartzDriver() { QuartzInstalled = true; }
 private static void UninstallClockPatch() { ClockInstalled = false; }
 private static void UninstallQuartzDriver() { QuartzInstalled = false; }
""";

    private const string OverlayFrameFields = """
 private sealed class Flight { public byte[] Pixels; }
 private readonly VideoSurface surface;
 private readonly RenderTexture texture;
 private readonly Queue<Flight> flights = new();
 private readonly object readbackGate = new();
 private bool disposed, targetsRestored;
  private readonly FrameBufferOwnership buffers;
  internal RenderPipelineBudget Budget { get; private set; }
 private readonly bool hdr10;
 private readonly int bytesPerPixel, frameBytes;
 private int screenW, screenH;
 private Camera camStatic, camBackground, camMain, previewCamera;
 private RenderTexture oldStatic, oldBackground, oldMain;
 private GameObject previewHost;
 internal int Width { get; }
 internal int Height { get; }
 internal static bool FailPreview;
 private void CreatePreviewCamera() { if (FailPreview) throw new InvalidOperationException("preview failed"); }
""";

    private const string OverlayAdapterSource = """
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
namespace UnityEngine {
 public enum RenderMode { ScreenSpaceOverlay, ScreenSpaceCamera, WorldSpace }
 public enum RenderTextureFormat { ARGBHalf, ARGB64, ARGB32 }
 public class Object { public bool Destroyed; public static void Destroy(Object o) { if (o != null) o.Destroyed = true; } }
 public class GameObject : Object { }
 public class Camera : Object {
  public delegate void CameraCallback(Camera camera); public static event CameraCallback onPreCull;
  public RenderTexture targetTexture;
 }
 public class RenderTexture : Object {
  public static bool FailCreate; public static RenderTexture Last; public int Releases;
  public RenderTexture(int w, int h, int d, RenderTextureFormat f) { Last = this; }
  public bool Create() => !FailCreate; public void Release() { Releases++; }
 }
 public static class Screen { public static int width = 640, height = 480; }
 public class Component : Object { }
 public class Canvas : Component {
  public RenderMode renderMode; public Camera worldCamera; public int sortingOrder;
  public Component[] Components = Array.Empty<Component>();
  public T[] GetComponents<T>() where T : Component => Components.OfType<T>().ToArray();
 }
 public static class Debug { public static void LogException(Exception e) { } }
}
public class scrCamera { public static scrCamera instance = new(); public Camera Bgcamstatic = new(), BGcam = new(), camobj = new(); }
public static class ADOBase { public static LevelMaker lm = new(); public static string levelPath = "fixture"; public static bool isLevelEditor; }
public class LevelMaker { public List<int> listFloors = new() { 0, 1 }; }
public static class GCS { public static string internalLevelName = "fixture"; }
public class scnGame { public static scnGame instance = new(); public LevelData levelData = new(); }
public class LevelData { public string Encode() => "fixture"; }
namespace SpectreReplay.Features.Replay { internal static class KeySoundPlayer { internal sealed class ExportSettings { } } }
namespace SpectreReplay {
 public static class Settings {
  public static List<string> RenderOverlayExcludeTypes = new();
  public static int RenderOutputFormat, RenderVideoCodec, RenderHardware, RenderCaptureMode, RenderWidth = 640, RenderHeight = 480, RenderFps = 60, RenderEncoderMode, RenderQualityMode;
  public static int RenderRateControl, RenderCrf, RenderCqp, RenderBitrateMbps, RenderPreset, RenderAudioOffsetMs, RenderSimulationFps, RenderSeed;
  public static bool RenderFixedSeed, Render10Bit, RenderHdr10, RenderCursorOn, RenderBga;
  public static int RenderOutputProfile, RenderGainDb;
  public static string SavePath = "fixture", RenderOutputDir = "fixture"; public static float RenderTailSeconds;
 }
 public static class SpectreState { public static Features.Replay.ReplayData data = new(); }
 public static class MainThread { public static Action Pending; public static void Defer(Action a) { Pending = a; } public static void Tick() { var a = Pending; Pending = null; a?.Invoke(); } }
}
namespace SpectreReplay.API { public class SpectreAPI { public enum RenderEndStatus { Completed, Failed, Canceled } } }
namespace SpectreReplay.Ui { public static class Loc { public static string T(string key) => key; } }
namespace SpectreReplay.Features.Replay {
 public class ReplayData { public int RecordingGeneration; public string SourceFingerprint; }
 public static class StableHash { public static int Of(string s) => s.GetHashCode(); }
}
namespace SpectreReplay.Features.VideoRender {
 internal enum VideoSurface { CleanCamera, WholeScreen }
 internal class ResourceAdapter : IDisposable { public void Dispose() { } }
 internal class VideoEncoder { public enum HardwareBackend { Auto, Nvenc, Qsv, Amf, Cpu } }
 internal partial class VideoRenderJob { public static int ResolveRequestedStartFloor() => 7; public bool IsCpuRetryFor(Replay.ReplayData source) => false; }
 internal static class VideoRender {
  internal struct RenderRange { internal static RenderRange FromTimeline() => new(); }
  internal static bool Active, CpuRetryPending; internal static VideoRenderJob Job;
  internal static VideoSurface? CurrentSurface;
  internal static RenderEncodingSettings Started; internal static VideoFrameSource Frame;
  internal static bool TryStartQueued(RenderRange range, RenderEncodingSettings settings) {
   Started = settings; Job = new VideoRenderJob(); Frame = Job.Begin(settings); Active = true; return true;
  }
 }
}
""";

    private static string CpuRestartMethodsSource()
    {
        string path = Path.Combine(Driver.ProjectDir, "Features/VideoRender/Pipeline/VideoRenderJob.cs");
        string libs = Environment.GetEnvironmentVariable("ADOFAI_LIBS");
        if (string.IsNullOrEmpty(libs)) libs = Path.GetFullPath(Path.Combine(Driver.ProjectDir, "../../adofai-libs"));
        string controller = Path.Combine(libs, "source/Assembly-CSharp/scrController.cs");
        string ui = Path.Combine(libs, "source/Assembly-CSharp/scrUIController.cs");
        string property = CSharpSyntaxTree.ParseText(File.ReadAllText(ui)).GetRoot().DescendantNodes()
            .OfType<PropertyDeclarationSyntax>().Single(p => p.Identifier.Text == "isWipingToBlack").ToFullString();
        // Only the Stopwatch primitive is substituted. Reset/Wipe, the duplicate-Wipe
        // guard, callback, stack stepping, deadline and readiness algorithms stay real.
        return CpuAdapters + "\npublic sealed class scrController {\n" + """
 public static scrController instance; public States state; public bool setupComplete, isCutscene, levelWasSkipped, transitioningLevel;
 public void Restart() { instance = new scrController { setupComplete = true, state = States.Start }; }
""" + MethodSource(controller, "ResetCustomLevel") + "\n}\npublic sealed class scrUIController {\n" + """
 public static scrUIController instance = new(); public Tween wipeToBlack; public Image transitionPanel = new();
 public GameObject achievementBlackPanel = new(), achievementPanel = new(); public int Hidden, FromBlack;
 public void HideEndscreenLanterns() { Hidden++; } public void WipeFromBlack() { FromBlack++; }
 private void DebugPrint(object value) { } private void ShowAchievements(Action complete) => complete();
""" + property + MethodSource(ui, "WipeToBlack") + MethodSource(ui, "WipeToBlackOnComplete")
            + MethodSource(ui, "EnableTransitionPanel") + "\n}\nnamespace SpectreReplay.Features.VideoRender {\n" + """
 internal sealed class VideoRenderJob {
  private readonly Stack<IEnumerator> cpuRetryRestartWaits = new();
  private bool cancelRequested, cpuRetryStartFailed, cpuRetryStartSignalSet; private string cpuRetryStartFailure;
  private scrController cpuRetryPreviousController, cpuRetryStartController; private int requestedStartFloor = 1;
""" + MethodSource(path, "RestartLevelForCpuRetry").Replace("System.Diagnostics.Stopwatch", "FixtureClock")
            + MethodSource(path, "DisposeCpuRetryRestartWaits") + """
  internal IEnumerator Run() => RestartLevelForCpuRetry();
  internal void Cancel() => cancelRequested = true;
  internal void AddWait(IEnumerator wait) => cpuRetryRestartWaits.Push(wait);
  internal int WaitCount => cpuRetryRestartWaits.Count;
  internal bool Failed => cpuRetryStartFailed;
  internal string Failure => cpuRetryStartFailure;
  internal bool Signaled => cpuRetryStartSignalSet;
 }
}
""";
    }

    private const string CpuAdapters = """
using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
public sealed class FixtureClock {
 public static double Now; private double start;
 public static FixtureClock StartNew() => new() { start = Now };
 public TimeSpan Elapsed => TimeSpan.FromSeconds(Now - start);
}
namespace UnityEngine {
 public static class Debug { public static void LogException(Exception e) { } }
 public static class Mathf { public static int Clamp(int v, int min, int max) => Math.Max(min, Math.Min(max, v)); }
 public class GameObject { public bool activeInHierarchy = true; public void SetActive(bool value) { activeInHierarchy = value; } }
 public class Glow { public GameObject gameObject = new(); public static implicit operator bool(Glow value) => value != null; }
 public struct Color { public static Color black; }
 public struct Vector2 { public Vector2(float x, float y) { } }
 public struct Vector3 { public Vector3(float x, float y, float z) { } }
 public class RectTransform { public Vector2 pivot; public Vector3 localScale; }
 public class Image { public Color color; public RectTransform rectTransform = new(); public GameObject gameObject = new(); }
}
public enum Ease { InOutQuint }
public class Tween { public bool active = true, playing = true; public Action CompleteAction, KillAction;
 public bool IsPlaying() => playing;
 public Tween SetUpdate(bool isIndependentUpdate) => this; public Tween SetEase(Ease ease) => this;
 public Tween OnComplete(Action value) { CompleteAction = value; return this; } public Tween OnKill(Action value) { KillAction = value; return this; }
 public void Complete() { playing = false; CompleteAction?.Invoke(); }
}
public static class TweenAdapter {
 public static int Created; public static void Kill(this Tween t) { if (t == null) return; t.active = t.playing = false; t.KillAction?.Invoke(); }
 public static void DOKill(this RectTransform t) { } public static Tween DOScaleX(this RectTransform t, float scale, float duration) { Created++; return new Tween(); }
}
public enum WipeDirection { StartsFromLeft, StartsFromRight }
public enum SfxSound { ScreenWipeOut } public enum MixerGroup { InterfaceParent }
public sealed class scrSfx { public static scrSfx instance = new(); public int Calls; public void PlaySfx(SfxSound sound, MixerGroup group, float volume) { Calls++; } }
public enum States { Start, Loading, Playing }
public class scrFloor { public Glow bottomGlow = new(), topGlow = new(); }
public static class ADOBase { public static bool isScnGame = true; public static CustomLevel customLevel; public static LevelMaker lm = new(); public static PlayerManager playerManager = new(); }
public class LevelMaker { public List<scrFloor> listFloors = new() { new(), new() }; }
public class PlayerManager { public bool Responsive; public void SetAllPlayerResponsive(bool responsive) { Responsive = responsive; } }
public static class GCS { public static bool practiceMode, speedTrialMode; public static float currentSpeedTrial = 1, nextSpeedRun = 1; public static int checkpointNum; public static WipeDirection directionToWipe; }
public class CustomLevel {
 public bool isLoading, ThrowOnReset; public int Resets, Plays;
 public void ResetScene(bool remakeFloors) { Resets++; if (ThrowOnReset) throw new InvalidOperationException("reset failed"); }
 public void Play(int floor, bool remakeFloors) { Plays++; scrController.instance.setupComplete = true; scrController.instance.state = States.Start; }
}
""";

    private static string RangeBudgetMethodsSource()
    {
        string path = Path.Combine(Driver.ProjectDir, "Features/VideoRender/Pipeline/VideoRenderJob.cs");
        // The facade observes arguments and substitutes only free-space I/O. Every
        // budget calculation and Check/Demand branch delegates to the real class.
        return """
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
namespace UnityEngine {
 public static class Mathf { public static int Clamp(int v, int min, int max) => Math.Max(min, Math.Min(max, v)); public static int Max(int a, int b) => Math.Max(a,b); }
 public static class Debug { public static int Warnings; public static void LogWarning(string text) { Warnings++; } }
}
namespace SpectreReplay.Ui { public static class Loc { public static string T(string key) => key; public static string F(string key, params object[] args) => key; } }
namespace SpectreReplay {
 public static class ADOBase { public static LevelMaker lm = new(); public static bool isLevelEditor; public static Editor editor; public static CustomLevel customLevel; }
 public sealed class LevelMaker { public List<Floor> listFloors = new(); public double pitch_forUnityUseOnly = 1; }
 public sealed class Editor { public LevelData levelData; }
 public sealed class CustomLevel { public LevelData levelData; }
 public sealed class LevelData { public double pitch = 100; }
 public static class SpectreState { public static ReplayData data = new(); }
 public sealed class ReplayData { public int? EndTile; public int? StartTile; public double PlaybackSpeed = 1; public bool QuickPitched; public List<KeyEvent> KeyEvents = new(); }
 public sealed class KeyEvent { public double SongPosition; }
 public sealed class Floor { public double entryTime; }
 namespace Features.VideoRender {
 internal static class RenderDiskBudget {
  internal static double Seconds; internal static long Video, AudioAndVideo, Output;
  internal static Dictionary<string,long> LastDemand; internal static Func<string,long> Capacity = _ => long.MaxValue;
  internal static double DurationSeconds(double end, double start, double pitch, double tail) => Seconds = ActualDiskBudget.DurationSeconds(end,start,pitch,tail);
  internal static long VideoBytes(double seconds,int width,int height,int fps,int bitrate,int control,int quality) => Video = ActualDiskBudget.VideoBytes(seconds,width,height,fps,bitrate,control,quality);
  internal static long MasterVideoBytes(double seconds,int width,int height,int fps) => Video = ActualDiskBudget.MasterVideoBytes(seconds,width,height,fps);
  internal static Dictionary<string,long> Demand(string temp,string output,long tempBytes,long outputBytes) {
   AudioAndVideo = tempBytes; Output = outputBytes; return LastDemand = ActualDiskBudget.Demand(temp,output,tempBytes,outputBytes);
  }
  internal static string Check(Dictionary<string,long> demand) => ActualDiskBudget.Check(demand, Capacity);
 }
 public static class VideoRender { public struct RenderRange { public bool Enabled; public double StartSongPosition, EndSongPosition; } }
 public sealed class RenderEncodingSettings { public int Fps = 60, Bitrate, RateControl, QualityTier = 3; public double TailSeconds; public bool Master; }
 public enum NotifType { Warning }
 internal sealed class VideoRenderJob {
  private VideoRender.RenderRange renderRange; private int requestedStartFloor; private RenderEncodingSettings options = new(); private ReplayData sourceReplay = SpectreState.data;
  private string tempDir = Path.Combine(Path.GetTempPath(), "SpectreBudgetFixture"); internal int WarningMessages;
  private void TriggerMessage(string message, NotifType type) { WarningMessages++; }
""" + MethodSource(path, "ReplayEndSongPosition") + MethodSource(path, "ResolveRangeStartFloor")
            + MethodSource(path, "CheckDiskBudget") + MethodSource(path, "RenderRangeTrimTempBytes") + """
  internal void Set(VideoRender.RenderRange range, int floor, RenderEncodingSettings settings, ReplayData replay) { renderRange = range; requestedStartFloor = floor; options = settings; sourceReplay = replay; }
  internal int Resolve(VideoRender.RenderRange range) => ResolveRangeStartFloor(range);
  internal void RunBudget(double? pitch = null) => CheckDiskBudget(Path.Combine(tempDir,"output.mp4"), 1920, 1080, 48000, 2, pitch);
 }
 }
}
""";
    }

    private const string ParticleAdapters = """
using System;
using System.Collections.Generic;
using UnityEngine;
using SpectreReplay.Features.VideoRender;
namespace UnityEngine {
 public static class Random { public struct State { public int Value; } public static State state; public static void InitState(int n) { state = new State { Value = n }; } }
 public static class Debug { public static void LogException(Exception e) { } }
 public class Transform { public int Index = 4; public Transform parent; public int GetSiblingIndex() => Index; }
 public enum ParticleSystemStopBehavior { StopEmittingAndClear }
 public class ParticleSystem {
  public uint randomSeed; public bool useAutoRandomSeed = true, isPlaying, isPaused; public float time; public Transform transform = new(); public int Stops, Plays, Pauses;
  public bool isStopped => !isPlaying && !isPaused;
  public void Stop(bool withChildren, ParticleSystemStopBehavior stopBehavior) { Stops++; isPlaying = isPaused = false; time = 0; }
  public void Simulate(float t, bool withChildren, bool restart, bool fixedTimeStep) { time = t; }
  public void Play(bool withChildren) { Plays++; isPlaying = true; isPaused = false; }
  public void Pause(bool withChildren) { Pauses++; isPlaying = false; isPaused = true; }
 }
}
namespace ADOFAI { public class LevelEvent { public int floor; public int Seed; public int GetInt(string name) => name == "randomSeed" ? Seed : 0; } }
public class scrDecoration { }
public class scrParticleDecoration : scrDecoration { public bool isPreview; public ADOFAI.LevelEvent sourceLevelEvent; public ParticleSystem particleSystem; }
namespace SpectreReplay { public enum PatchType { Postfix } public sealed class SpectrePatchAttribute : Attribute { public SpectrePatchAttribute(Type t, string n, PatchType p) { } } }
""";

    private const string ParticleWiringBoundary = ParticleAdapters + """
public static class RenderRepairFixture_ParticleWiring {
 public static string[] Run() {
  var r = new SpectreReplay.Features.VideoRender.RenderRandomScope();
  UnityEngine.Random.InitState(7); r.Begin(true, 42);
  var p = new ParticleSystem { randomSeed = 99, useAutoRandomSeed = true, isPlaying = true, time = 2.5f };
  var paused = new ParticleSystem { randomSeed = 88, useAutoRandomSeed = true, isPaused = true, time = 1.25f };
  var ev = new ADOFAI.LevelEvent { floor = 4 };
  var explicitParticle = new ParticleSystem { randomSeed = 77, useAutoRandomSeed = true };
  var previewParticle = new ParticleSystem { randomSeed = 76, useAutoRandomSeed = true };
  scrDecorationManager.instance.allDecorations.AddRange(new scrDecoration[] {
   new scrParticleDecoration { sourceLevelEvent = ev, particleSystem = p },
   new scrParticleDecoration { sourceLevelEvent = ev, particleSystem = paused },
   new scrParticleDecoration { sourceLevelEvent = new ADOFAI.LevelEvent { Seed = 8 }, particleSystem = explicitParticle },
   new scrParticleDecoration { sourceLevelEvent = ev, particleSystem = previewParticle, isPreview = true }
  });
  bool first = false;
  Patch_VideoDeferStartMusic.Released = () => first = UnscaledDeltaPin.Installed && UnscaledDeltaPin.Dsp && Time.captureFramerate == 60
   && p.randomSeed != 99 && !p.useAutoRandomSeed && p.Stops == 1 && p.Plays == 1 && p.isPlaying && p.time == 0
   && paused.randomSeed != 88 && paused.isPaused && paused.time == 0
   && explicitParticle.randomSeed == 77 && explicitParticle.useAutoRandomSeed && previewParticle.randomSeed == 76;
  new VideoRenderJob().BeginCapture(r);
  var hooked = new ParticleSystem { randomSeed = 55, useAutoRandomSeed = true };
  Patch_RenderParticleSeed.Postfix(new scrParticleDecoration { particleSystem = hooked }, ev, true);
  bool hookedSeed = hooked.randomSeed != 55 && !hooked.useAutoRandomSeed;
  Patch_RenderParticleSeed.Postfix(new scrParticleDecoration { particleSystem = explicitParticle }, new ADOFAI.LevelEvent { floor = 4, Seed = 8 }, true);
  var preview = new ParticleSystem { randomSeed = 76 };
  r.ApplyExisting(new scrDecoration[] { new scrParticleDecoration { sourceLevelEvent = ev, particleSystem = preview, isPreview = true } });
  var noRestart = new ParticleSystem { randomSeed = 75 };
  Patch_RenderParticleSeed.Postfix(new scrParticleDecoration { particleSystem = noRestart }, ev, false);
  bool explicitSeed = explicitParticle.randomSeed == 77 && explicitParticle.useAutoRandomSeed && preview.randomSeed == 76 && noRestart.randomSeed == 75;
  r.Dispose();
  bool restored = UnityEngine.Random.state.Value == 7 && p.randomSeed == 99 && p.useAutoRandomSeed && paused.randomSeed == 88
   && hooked.randomSeed == 55 && RenderRandomScope.Active == null;
  return new[] {
   (first ? "✓" : "✗") + " PW1 Phases reseeds playing/paused particles after pins and before Release",
   (hookedSeed ? "✓" : "✗") + " PW2 real ResetParticle postfix applies active scope",
   (explicitSeed ? "✓" : "✗") + " PW3 explicit seed, preview and restart=false stay untouched",
   (restored ? "✓" : "✗") + " PW4 Dispose restores particle seeds and Unity random state"
  };
 }
}
""";

    private const string OverlaySnapshotBoundary = """
using System;
using System.Collections.Generic;
using UnityEngine;
using SpectreReplay;
using SpectreReplay.API;
using SpectreReplay.Features.VideoRender;
namespace UnityEngine { public sealed class MarkerA : Component { } public sealed class MarkerB : Component { } }
public static class RenderRepairFixture_OverlaySnapshot {
 private static Canvas Make(Component marker, int order) => new() { Components = new[] { marker }, renderMode = RenderMode.ScreenSpaceOverlay, sortingOrder = order };
 private static void End(SpectreAPI.RenderEndStatus status) {
  VideoRender.Frame.Dispose(); VideoRender.Active = false; VideoRender.Job = null;
  VideoRenderQueue.OnFinished(status, SpectreState.data);
 }
 public static string[] Run() {
  var shared = Settings.RenderOverlayExcludeTypes;
  shared.Clear(); shared.Add("UnityEngine.MarkerA"); VideoRenderQueue.Add();
  shared.Clear(); shared.Add("UnityEngine.MarkerB"); VideoRenderQueue.Add();
  shared.Clear(); shared.Add("unmatched"); VideoRenderQueue.Resume();
  var savedA = VideoRender.Started;
  bool queue = VideoRenderQueue.Count == 1 && savedA.OverlayExcludeTypes.Count == 1
   && savedA.OverlayExcludeTypes[0] == "UnityEngine.MarkerA" && savedA.StartFloor == 7;
  var a = Make(new MarkerA(), 4); var b = Make(new MarkerB(), 9);
  RenderOverlayCapture.RegisterExternal(a); RenderOverlayCapture.RegisterExternal(b);
  RenderOverlayCapture.ReapplyIfNeeded();
  bool captured = a.renderMode == RenderMode.ScreenSpaceOverlay && b.renderMode == RenderMode.ScreenSpaceCamera
   && b.worldCamera == scrCamera.instance.camobj && b.sortingOrder == 30000
   && RenderOverlayCapture.ClockInstalled && RenderOverlayCapture.QuartzInstalled;
  shared.Clear(); shared.Add("UnityEngine.MarkerA");
  bool liveUi = RenderOverlayCapture.ExcludedCount() == 1;
  End(SpectreAPI.RenderEndStatus.Failed); VideoRenderQueue.Resume();
  bool retried = ReferenceEquals(savedA, VideoRender.Started) && a.renderMode == RenderMode.ScreenSpaceOverlay
   && b.renderMode == RenderMode.ScreenSpaceCamera;
  End(SpectreAPI.RenderEndStatus.Completed); MainThread.Tick();
  var savedB = VideoRender.Started;
  queue &= !ReferenceEquals(savedA, savedB) && savedB.OverlayExcludeTypes[0] == "UnityEngine.MarkerB";
  captured &= a.renderMode == RenderMode.ScreenSpaceCamera && b.renderMode == RenderMode.ScreenSpaceOverlay && liveUi;
  End(SpectreAPI.RenderEndStatus.Completed); MainThread.Tick(); VideoRenderQueue.Clear();
  bool disposed = a.renderMode == RenderMode.ScreenSpaceOverlay && a.sortingOrder == 4 && a.worldCamera == null
   && b.renderMode == RenderMode.ScreenSpaceOverlay && b.sortingOrder == 9 && b.worldCamera == null
   && VideoRender.CurrentSurface == null && !RenderOverlayCapture.ClockInstalled && !RenderOverlayCapture.QuartzInstalled;

  var mutable = new List<string> { "UnityEngine.MarkerA" };
  var direct = new VideoFrameSource(VideoSurface.CleanCamera, 640, 480, overlayExcludeTypes: mutable);
  mutable.Clear(); mutable.Add("UnityEngine.MarkerB"); RenderOverlayCapture.ReapplyIfNeeded();
  bool session = a.renderMode == RenderMode.ScreenSpaceOverlay && b.renderMode == RenderMode.ScreenSpaceCamera;
  direct.Dispose();

  var cameras = scrCamera.instance;
  var old0 = cameras.Bgcamstatic.targetTexture; var old1 = cameras.BGcam.targetTexture; var old2 = cameras.camobj.targetTexture;
  bool failed = false; VideoFrameSource.FailPreview = true;
  try { new VideoFrameSource(VideoSurface.CleanCamera, 640, 480, overlayExcludeTypes: savedA.OverlayExcludeTypes); }
  catch (InvalidOperationException e) { failed = e.Message == "preview failed"; }
  finally { VideoFrameSource.FailPreview = false; }
  bool rollback = failed && cameras.Bgcamstatic.targetTexture == old0 && cameras.BGcam.targetTexture == old1 && cameras.camobj.targetTexture == old2
   && !RenderOverlayCapture.ClockInstalled && !RenderOverlayCapture.QuartzInstalled && VideoRender.CurrentSurface == null
   && a.renderMode == RenderMode.ScreenSpaceOverlay && b.renderMode == RenderMode.ScreenSpaceOverlay
   && RenderTexture.Last.Releases == 1 && RenderTexture.Last.Destroyed;

  var whole = new VideoFrameSource(VideoSurface.WholeScreen, 640, 480, overlayExcludeTypes: savedA.OverlayExcludeTypes);
  bool wholeClock = RenderOverlayCapture.ClockInstalled && RenderOverlayCapture.QuartzInstalled
   && a.renderMode == RenderMode.ScreenSpaceOverlay && b.renderMode == RenderMode.ScreenSpaceOverlay;
  whole.Dispose(); wholeClock &= !RenderOverlayCapture.ClockInstalled && !RenderOverlayCapture.QuartzInstalled;
  RenderOverlayCapture.UnregisterExternal(a); RenderOverlayCapture.UnregisterExternal(b);
  return new[] {
   (queue ? "✓" : "✗") + " OS1 actual Queue.Add saves independent A/B options despite in-place global edits",
   (captured ? "✓" : "✗") + " OS2 Phases frame construction/late registration/Reapply use saved options while UI stays live",
   (retried ? "✓" : "✗") + " OS3 actual failed-entry requeue/Resume retains the same frozen options",
   (session ? "✓" : "✗") + " OS4 capture session copies caller exclusion list rather than retaining an alias",
   (disposed && rollback ? "✓" : "✗") + " OS5 real Dispose and late ctor failure restore canvases, cameras and clock ownership",
   (wholeClock ? "✓" : "✗") + " OS6 WholeScreen also installs and restores the frozen clock session"
  };
 }
}
""";

    private const string CpuRestartBoundary = """
using System;
using System.Collections;
using SpectreReplay.Features.VideoRender;
// Probe enumerators exercise the production stack walker in addition to the
// unchanged native ResetCustomLevel. They do not replace ResetCustomLevel.
public sealed class WaitProbe : IEnumerator, IDisposable {
 public object Value; public int Moves, Disposals; public object Current => Value;
 public bool MoveNext() => ++Moves == 1; public void Reset() { } public void Dispose() { Disposals++; }
}
public static class RenderRepairFixture_CpuNestedRestart {
 private static void Setup(bool blocked = false) {
  FixtureClock.Now = 0; TweenAdapter.Created = 0; scrSfx.instance = new(); scrUIController.instance = new();
  ADOBase.customLevel = new(); ADOBase.lm = new(); ADOBase.playerManager = new();
  scrController.instance = new scrController { state = States.Loading };
  if (blocked) scrUIController.instance.WipeToBlack(WipeDirection.StartsFromRight, () => { });
 }
 private static bool Drain(IEnumerator flow) {
  for (int i = 0; i < 24; i++) { if (!flow.MoveNext()) return true; FixtureClock.Now += 1; }
  (flow as IDisposable)?.Dispose(); return false;
 }
 public static string[] Run() {
  Setup(true); var job = new VideoRenderJob(); var flow = job.Run();
  bool blocked = flow.MoveNext() && flow.Current == null && scrSfx.instance.Calls == 2
   && TweenAdapter.Created == 1 && ADOBase.customLevel.Resets == 0;
  FixtureClock.Now = 10; bool timedOut = !flow.MoveNext();
  bool timeout = blocked && timedOut && job.Failed && job.Failure.Contains("within 10s") && !job.Signaled && job.WaitCount == 0;

  Setup(true); job = new VideoRenderJob(); var cancelProbe = new WaitProbe(); job.AddWait(cancelProbe);
  flow = job.Run(); flow.MoveNext(); job.Cancel(); bool canceled = !flow.MoveNext() && !job.Failed && !job.Signaled
   && job.WaitCount == 0 && cancelProbe.Disposals == 1 && ADOBase.customLevel.Resets == 0;

  Setup(); ADOBase.customLevel.ThrowOnReset = true; job = new VideoRenderJob(); var errorProbe = new WaitProbe(); job.AddWait(errorProbe);
  flow = job.Run(); flow.MoveNext(); scrUIController.instance.wipeToBlack.Complete();
  bool exception = Drain(flow) && job.Failed && job.Failure.Contains("reset failed") && !job.Signaled && errorProbe.Disposals == 1 && job.WaitCount == 0;

  Setup(); job = new VideoRenderJob(); var child = new WaitProbe(); var parent = new WaitProbe { Value = child }; job.AddWait(parent);
  flow = job.Run(); bool before = flow.MoveNext() && !job.Signaled && ADOBase.customLevel.Resets == 0;
  scrUIController.instance.wipeToBlack.Complete();
  bool success = Drain(flow) && before && !job.Failed && job.Signaled && child.Moves == 2 && child.Disposals == 1
   && parent.Disposals == 1 && job.WaitCount == 0 && ADOBase.customLevel.Resets == 1 && ADOBase.customLevel.Plays == 1
   && scrUIController.instance.Hidden == 1 && scrUIController.instance.FromBlack == 1 && ADOBase.playerManager.Responsive
   && !ADOBase.lm.listFloors[0].topGlow.gameObject.activeInHierarchy && GCS.checkpointNum == 1;

  Setup(); job = new VideoRenderJob(); var unknownProbe = new WaitProbe { Value = new object() }; job.AddWait(unknownProbe);
  flow = job.Run(); flow.MoveNext(); scrUIController.instance.wipeToBlack.Complete();
  bool unknown = Drain(flow) && job.Failed && job.Failure.Contains("unsupported CPU retry restart wait")
   && !job.Signaled && unknownProbe.Disposals == 1;

  Setup(); ADOBase.customLevel.isLoading = true; job = new VideoRenderJob(); flow = job.Run(); flow.MoveNext();
  FixtureClock.Now = 9; scrUIController.instance.wipeToBlack.Complete(); flow.MoveNext();
  bool waitingReady = flow.MoveNext() && !job.Signaled;
  FixtureClock.Now = 10; bool total = !flow.MoveNext() && waitingReady && job.Failed && job.Failure.Contains("within 10s") && !job.Signaled;
  return new[] {
   (timeout ? "✓" : "✗") + " CT1 actual duplicate Wipe guard leaves Reset pending but job exits at total 10s",
   (canceled ? "✓" : "✗") + " CT2 cancellation interrupts actual Reset/Wipe and disposes queued waits",
   (exception ? "✓" : "✗") + " CT3 actual ResetScene exception fails and disposes all remaining waits",
   (success ? "✓" : "✗") + " CT4 real Wipe callback/Reset and nested IEnumerator complete before checkpoint/start signal",
   (unknown ? "✓" : "✗") + " CT5 unknown non-null native wait fails rather than escaping deadline ownership",
   (total ? "✓" : "✗") + " CT6 Reset and readiness share one total deadline"
  };
 }
}
""";

    private const string RangeBudgetBoundary = """
using System;
using System.IO;
using System.Linq;
using SpectreReplay;
using SpectreReplay.Features.VideoRender;
public static class RenderRepairFixture_RangeBudget {
 private static bool Near(double a, double b) => Math.Abs(a-b) < 1e-9;
 public static string[] Run() {
  ADOBase.lm.listFloors.AddRange(new[] { new Floor { entryTime = 0 }, new Floor { entryTime = 10 }, new Floor { entryTime = 30 } });
  SpectreState.data.EndTile = 2; SpectreState.data.StartTile = 0; SpectreState.data.PlaybackSpeed = 2; SpectreState.data.KeyEvents.Add(new KeyEvent { SongPosition = 35 });
  var settings = new RenderEncodingSettings(); var job = new VideoRenderJob();
  var range = new VideoRender.RenderRange { Enabled = true, StartSongPosition = 10, EndSongPosition = 15 };
  job.Set(range, 1, settings, SpectreState.data); job.RunBudget();
  bool shortBudget = Near(RenderDiskBudget.Seconds,5.5) && RenderDiskBudget.Video > 0;
  job.Set(new VideoRender.RenderRange(), 2, settings, SpectreState.data); job.RunBudget();
  bool start = Near(RenderDiskBudget.Seconds,5.5) && job.Resolve(range) == 1;
  job.Set(new VideoRender.RenderRange(), 0, settings, SpectreState.data); job.RunBudget(); start &= Near(RenderDiskBudget.Seconds,20.5);

  ADOBase.customLevel = new CustomLevel { levelData = new LevelData { pitch = 150 } };
  job.Set(range, 1, settings, SpectreState.data); job.RunBudget(); bool pitch = Near(RenderDiskBudget.Seconds,11.0/3);
  job.RunBudget(4); pitch &= Near(RenderDiskBudget.Seconds,2.75);
  ADOBase.isLevelEditor = true; job.RunBudget(); pitch &= Near(RenderDiskBudget.Seconds,11.0/1.5);
  SpectreState.data.QuickPitched = true; job.RunBudget(); pitch &= Near(RenderDiskBudget.Seconds,11.0/3);
  ADOBase.isLevelEditor = false;

  long audio = checked((long)Math.Ceiling(RenderDiskBudget.Seconds * 48000 * 2 * 4 + 44));
  long expected = 512L*1024*1024 + 2*RenderDiskBudget.Video + 2*audio + audio/4;
  bool reserve = RenderDiskBudget.LastDemand.Count == 1 && RenderDiskBudget.LastDemand.Values.Single() == expected;
  bool rangePeak = RenderDiskBudget.AudioAndVideo == RenderDiskBudget.Video + 2*audio;
  RenderDiskBudget.Capacity = _ => expected - 1;
  bool insufficient = false; try { job.RunBudget(); } catch (IOException) { insufficient = true; }
  RenderDiskBudget.Capacity = _ => expected; job.RunBudget(); reserve &= insufficient;

  RenderDiskBudget.Capacity = _ => throw new IOException("capacity unavailable"); job.RunBudget();
  bool warning = job.WarningMessages == 1 && UnityEngine.Debug.Warnings == 1;
  RenderDiskBudget.Capacity = _ => long.MaxValue;
  return new[] {
   (shortBudget ? "✓" : "✗") + " RB1 unchanged Job CheckDiskBudget caps duration to selected renderRange",
   (start ? "✓" : "✗") + " RB2 real range StartFloor and late full-render start use the effective interval",
   (pitch ? "✓" : "✗") + " RB3 pre-start chart/replay pitch, editor policy and post-start conductor pitch are distinct",
   (reserve ? "✓" : "✗") + " RB4 real range trim demand includes the original and peak temporary WAV copy before checking capacity",
   (rangePeak ? "✓" : "✗") + " OF33 selected render range includes a full estimated WAV copy in temporary-volume peak demand",
   (warning ? "✓" : "✗") + " RB5 capacity read exception reaches real Job warning and user notification"
  };
 }
}
""";

    private const string RangeStartBoundary = """
using System;
public static class RenderRepairFixture_RangeStart {
    public static string[] Run() {
        bool disabled = ActualRangeStart.RangeStartReached(false, null, 10.0);
        bool unavailable = !ActualRangeStart.RangeStartReached(true, null, 10.0);
        bool before = !ActualRangeStart.RangeStartReached(true, 9.999, 10.0);
        bool threshold = ActualRangeStart.RangeStartReached(true, 10.0 - 0.5e-6, 10.0)
            && ActualRangeStart.RangeStartReached(true, 10.0, 10.0)
            && ActualRangeStart.RangeStartReached(true, 10.001, 10.0);
        return new[] {
            (disabled ? "✓" : "✗") + " OF21 full render starts without a timeline position",
            (unavailable && before ? "✓" : "✗") + " OF21 range render waits while the captured frame is before the selected song time",
            (threshold ? "✓" : "✗") + " OF21 range render starts on the first captured frame at its selected time"
        };
    }
}
""";

    private const string RangeWavTrimBoundary = """
using System;
using System.IO;
using SpectreReplay.Features.VideoRender;
public static class RenderRepairFixture_RangeWavTrim {
    private static byte[] CreateWav(byte[] pcm, int sampleRate, int channels) {
        var wav = new byte[44 + pcm.Length];
        wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
        wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';
        wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
        Array.Copy(BitConverter.GetBytes(16), 0, wav, 16, 4);
        Array.Copy(BitConverter.GetBytes((short)3), 0, wav, 20, 2);
        Array.Copy(BitConverter.GetBytes((short)channels), 0, wav, 22, 2);
        Array.Copy(BitConverter.GetBytes(sampleRate), 0, wav, 24, 4);
        Array.Copy(BitConverter.GetBytes(sampleRate * channels * 4), 0, wav, 28, 4);
        Array.Copy(BitConverter.GetBytes((short)(channels * 4)), 0, wav, 32, 2);
        Array.Copy(BitConverter.GetBytes((short)32), 0, wav, 34, 2);
        wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
        Array.Copy(BitConverter.GetBytes(pcm.Length), 0, wav, 40, 4);
        Array.Copy(pcm, 0, wav, 44, pcm.Length);
        return wav;
    }

    public static string[] Run() {
        string root = Path.Combine(Path.GetTempPath(), "SpectreRangeTrim_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            byte[] pcm = new byte[64];
            for (int i = 0; i < pcm.Length; i++) pcm[i] = (byte)(i + 1);
            string validPath = Path.Combine(root, "valid.wav");
            File.WriteAllBytes(validPath, CreateWav(pcm, 1000, 2));
            ActualWavTrim.TrimWavPrefix(validPath, 0.0025, 1000, 2);
            byte[] trimmed = File.ReadAllBytes(validPath);
            bool payload = trimmed.Length == 44 + 48
                && BitConverter.ToUInt32(trimmed, 4) == 36 + 48
                && BitConverter.ToUInt32(trimmed, 40) == 48;
            for (int i = 0; payload && i < 48; i++) payload &= trimmed[44 + i] == pcm[16 + i];

            string badPath = Path.Combine(root, "bad.wav");
            byte[] bad = CreateWav(pcm, 1000, 2);
            bad[8] = (byte)'X';
            File.WriteAllBytes(badPath, bad);
            bool rejected = false;
            try { ActualWavTrim.TrimWavPrefix(badPath, 0.0025, 1000, 2); }
            catch (InvalidDataException) { rejected = true; }
            bool unchanged = rejected && File.ReadAllBytes(badPath).Length == bad.Length;
            byte[] after = File.ReadAllBytes(badPath);
            for (int i = 0; unchanged && i < bad.Length; i++) unchanged &= after[i] == bad[i];
            bool formatRejected = false;
            try { ActualWavTrim.TrimWavPrefix(badPath, 0.0025, 0, 2); }
            catch (InvalidDataException) { formatRejected = true; }
            bool stagingClean = Directory.GetFiles(root).Length == 2;

            // 两个脉冲分别在选区前 50 ms 和选区内 300 ms。整段输出延后 100 ms。
            var markers = new byte[800 * 4];
            BitConverter.GetBytes(0.5f).CopyTo(markers, 250 * 4);
            BitConverter.GetBytes(0.75f).CopyTo(markers, 600 * 4);
            File.WriteAllBytes(validPath, CreateWav(markers, 1000, 1));
            double delay = 0.100;
            // 0.3 - 0.1 在 double 下略小于 0.2，仍必须精确裁掉 200 帧。
            double trim = RenderMuxPolicy.RangeAudioTrim(0.3, ref delay);
            ActualWavTrim.TrimWavPrefix(validPath, trim, 1000, 1);
            byte[] selection = File.ReadAllBytes(validPath);
            bool aligned = delay == 0 && selection.Length == 44 + 600 * 4
                && BitConverter.ToSingle(selection, 44 + 50 * 4) == 0.5f
                && BitConverter.ToSingle(selection, 44 + 400 * 4) == 0.75f;
            double early = -0.1, zero = 0, partial = 0.1;
            bool offsets = RenderMuxPolicy.RangeAudioTrim(2.0, ref early) == 2.0 && early == -0.1
                && RenderMuxPolicy.RangeAudioTrim(2.0, ref zero) == 2.0 && zero == 0
                && RenderMuxPolicy.RangeAudioTrim(0.04, ref partial) == 0 && Math.Abs(partial - 0.06) < 1e-9;
            return new[] {
                (aligned && offsets ? "✓" : "✗") + " RFIX07 选区保留校准后移入的开头脉冲，仅将剩余偏移传给合成",
                (payload ? "✓" : "✗") + " OF32 real TrimWavPrefix removes the exact stereo PCM prefix and rewrites RIFF/data lengths",
                (unchanged && formatRejected && stagingClean ? "✓" : "✗") + " OF32 malformed WAV and invalid channel/rate inputs preserve source bytes and remove staging files"
            };
        }
        finally { Directory.Delete(root, true); }
    }
}
""";

    private const string QueueBoundary = """
using System;
using System.Collections.Generic;
using SpectreReplay;
using SpectreReplay.Features.Replay;
using SpectreReplay.Features.VideoRender;
public static class ADOBase { public static LevelMaker lm = new(); public static string levelPath = "level"; public static bool isLevelEditor; }
public class LevelMaker { public List<int> listFloors = new() { 0, 1 }; }
public static class GCS { public static string internalLevelName = "1-X"; }
public class scnGame { public static scnGame instance = new(); public LevelData levelData = new(); }
public class LevelData { public string Value = "original"; public string Encode() => Value; }
namespace SpectreReplay {
public static class SpectreState { public static ReplayData data = new(); }
public static class MainThread { public static Action Pending; public static void Defer(Action a) { Pending = a; } public static void Tick() { var a = Pending; Pending = null; a?.Invoke(); } }
}
namespace SpectreReplay.API { public class SpectreAPI { public enum RenderEndStatus { Completed, Failed, Canceled } } }
namespace SpectreReplay.Ui { public static class Loc { public static string T(string key) => key; } }
namespace SpectreReplay.Features.Replay { public class ReplayData { public int RecordingGeneration; public string SourceFingerprint; public void Reset() { RecordingGeneration++; SourceFingerprint = null; } } public static class StableHash { public static int Of(string s) => s.GetHashCode(); } }
namespace SpectreReplay.Features.VideoRender {
public class RenderEncodingSettings { public int? StartFloor; }
public class VideoRenderJob { public bool Retry; public bool IsCpuRetryFor(ReplayData source) => Retry; public static int ResolveRequestedStartFloor() => 7; }
public static class VideoRender {
 public struct RenderRange { public static RenderRange FromTimeline() => new(); }
 public static VideoRenderJob Job;
 public static bool Active => Job != null;
 public static bool CpuRetryPending;
 public static int Starts;
 public static bool TryStartQueued(RenderRange r, RenderEncodingSettings s) { Starts++; Job = new(); return true; }
}
}
public static class RenderRepairFixture_FeatureQueue {
public static string[] Run() {
 var r = new List<string>(); void Check(bool ok, string name) => r.Add((ok ? "✓ " : "✗ ") + name);
 var source = SpectreState.data;
 VideoRender.Job = new(); VideoRenderQueue.Add(); bool busyAdd = VideoRenderQueue.Count == 0;
 VideoRender.Job = null;
 VideoRenderQueue.Add(); VideoRenderQueue.Add();
 bool manualPredecessor = VideoRenderQueue.KeepReplay(source);
 VideoRenderQueue.Resume();
 bool keep = VideoRenderQueue.KeepReplay(source);
 VideoRender.Job = null; VideoRender.CpuRetryPending = true;
 VideoRenderQueue.OnFinished(SpectreReplay.API.SpectreAPI.RenderEndStatus.Failed, source);
 bool retry = VideoRenderQueue.Count == 1 && VideoRender.Starts == 1;
 VideoRender.CpuRetryPending = false; VideoRender.Job = new() { Retry = true };
 VideoRenderQueue.OnFinished(SpectreReplay.API.SpectreAPI.RenderEndStatus.Failed, source);
 VideoRender.Job = null;
 VideoRenderQueue.OnFinished(SpectreReplay.API.SpectreAPI.RenderEndStatus.Completed, source); MainThread.Tick();
 Check(manualPredecessor && keep && retry && VideoRender.Starts == 2 && VideoRenderQueue.Count == 0,
  "OF07 queue preserves replay and waits for CPU retry before advancing exactly once");
 VideoRender.Job = null; VideoRenderQueue.OnFinished(SpectreReplay.API.SpectreAPI.RenderEndStatus.Canceled, source); MainThread.Tick();
 bool paused = VideoRenderQueue.Paused && VideoRenderQueue.Count == 1;
 scnGame.instance.levelData.Value = "edited"; VideoRenderQueue.Resume();
 bool changed = VideoRenderQueue.Paused && VideoRender.Starts == 2 && VideoRenderQueue.Count == 1;
 scnGame.instance.levelData.Value = "original"; VideoRenderQueue.Resume(); VideoRender.Job = new();
 VideoRenderQueue.OnFinished(SpectreReplay.API.SpectreAPI.RenderEndStatus.Completed, source); MainThread.Tick();
 Check(busyAdd && paused && changed && VideoRender.Starts == 3 && VideoRenderQueue.Paused,
  "OF08 cancellation retains entry; changed level pauses; public callback job is not stolen");
 VideoRender.Job = null; VideoRenderQueue.Clear();
 VideoRenderQueue.Add(); source.Reset(); VideoRenderQueue.Resume();
 Check(VideoRender.Starts == 3 && VideoRenderQueue.Paused && VideoRenderQueue.Count == 1
  && VideoRenderQueue.Error == "render.queue.changed",
  "OF17 queue refuses same-object replay replaced by a later recording and retains the entry");
 VideoRenderQueue.Clear();
 SpectreState.data = new ReplayData { SourceFingerprint = "same" };
 VideoRenderQueue.Add(); VideoRenderQueue.Add();
 SpectreState.data = new ReplayData { SourceFingerprint = "different" };
 VideoRenderQueue.Resume();
 bool refused = VideoRenderQueue.Paused && VideoRender.Starts == 3 && VideoRenderQueue.Count == 2;
 var reloaded = SpectreState.data = new ReplayData { SourceFingerprint = "same" };
 VideoRenderQueue.Resume();
 bool resumed = VideoRender.Starts == 4 && VideoRenderQueue.KeepReplay(reloaded);
 VideoRender.Job = null;
 VideoRenderQueue.OnFinished(SpectreReplay.API.SpectreAPI.RenderEndStatus.Completed, reloaded); MainThread.Tick();
 Check(refused && resumed && VideoRender.Starts == 5 && VideoRenderQueue.Count == 0,
  "QUEUE-RELOAD same replay reload resumes the batch and callbacks while different content stays paused");
 return r.ToArray();
} }
""";

    private const string CleanupBoundary = """
using System;
using System.IO;
using Newtonsoft.Json.Linq;
using SpectreReplay.Features.VideoRender;
public static class Debug { public static void Log(string text) { } }
namespace SpectreReplay { static class Main { internal static LegacyDataPaths LegacyPaths => null; } }
namespace SpectreReplay.Ui { public static class Loc { public static string F(string key, params object[] args) => key; } }
namespace SpectreReplay.Features.VideoRender {
public static class VideoRender { public static bool Active => false; }
public static class CancellableProcessRunner { public static void RunAndWait(string encoder, string args) { } }
}
public static class RenderRepairFixture_FeatureCleanup {
__PRUNE__
public static string[] Run() {
 string root = Path.Combine(Path.GetTempPath(), "SR_Cleanup_" + Guid.NewGuid().ToString("N"));
 Directory.CreateDirectory(root);
 try {
  string Make(string name) {
   string dir = Path.Combine(root, name); Directory.CreateDirectory(dir);
   string video = Path.Combine(dir, "video.mp4"), audio = Path.Combine(dir, "audio.wav");
   File.WriteAllText(video, "video"); File.WriteAllText(audio, "audio");
   RenderRecovery.Save(dir, video, audio, Path.Combine(root, name + ".mp4"), 0, false);
   return dir;
  }
  string partial = Make("partial"), finished = Make("finished"), broken = Make("broken"), recent = Make("recent");
  string empty = Make("empty"), missingVersion = Make("missingVersion"), missingComplete = Make("missingComplete");
  string jsonFinished = Make("jsonFinished");
  RenderRecovery.MarkComplete(finished);
  File.WriteAllText(Path.Combine(broken, RenderRecovery.Marker), "broken record");
  File.WriteAllText(Path.Combine(empty, RenderRecovery.Marker), "{}");
  void Rewrite(string dir, Action<JObject> change) {
   string marker = Path.Combine(dir, RenderRecovery.Marker);
   var json = JObject.Parse(File.ReadAllText(marker)); change(json); File.WriteAllText(marker, json.ToString());
  }
  Rewrite(missingVersion, json => json.Remove("Version"));
  Rewrite(missingComplete, json => json.Remove("Complete"));
  Rewrite(jsonFinished, json => json["Complete"] = true);
  foreach (string dir in new[] { partial, finished, broken, empty, missingVersion, missingComplete, jsonFinished })
   Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddDays(-2));
  PruneStaleRenderTemps(root);
  bool ok = !Directory.Exists(partial) && Directory.Exists(finished) && Directory.Exists(broken)
   && Directory.Exists(empty) && Directory.Exists(missingVersion) && Directory.Exists(missingComplete)
   && Directory.Exists(jsonFinished)
   && Directory.Exists(recent) && RenderRecovery.Load(Path.Combine(finished, RenderRecovery.Marker)) != null;
  return new[] { (ok ? "✓ " : "✗ ") + "OF18 actual stale cleanup removes interrupted old captures while retaining complete/recent/unknown work" };
 }
 finally { Directory.Delete(root, true); }
}
}
""";

    private const string RandomBoundary = ParticleAdapters + """
public static class RenderRepairFixture_FeatureRandom {
public static string[] Run() {
 UnityEngine.Random.state = new UnityEngine.Random.State { Value = 99 };
 var auto = new UnityEngine.ParticleSystem { randomSeed = 10, useAutoRandomSeed = true };
 var explicitSeed = new UnityEngine.ParticleSystem { randomSeed = 22 };
 var scope = new RenderRandomScope(); scope.Begin(true, 42);
 scope.Apply(auto, 3, 0, true); uint generated = auto.randomSeed;
 scope.Apply(auto, 3, 0, true); scope.Apply(explicitSeed, 3, 22, true);
 bool deterministic = generated != 0 && auto.randomSeed == generated && !auto.useAutoRandomSeed && explicitSeed.randomSeed == 22;
 scope.Dispose(); scope.Dispose();
 bool restored = UnityEngine.Random.state.Value == 99 && auto.randomSeed == 10 && auto.useAutoRandomSeed && RenderRandomScope.Active == null;
 return new[] { (deterministic && restored ? "✓ " : "✗ ") + "OF09 seed scope preserves explicit seeds, repeats automatic seeds and restores RNG/instances on exit" };
} }
""";
}
