using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SpectreReplay;
using SpectreReplay.Features.VideoRender;

namespace UiPreview;

internal static class RenderOutputCheck
{
    internal static int Run()
    {
        int failures = 0;
        void Check(bool ok, string name) { Console.WriteLine("    " + (ok ? "✓ " : "✗ ") + name); if (!ok) failures++; }
        Settings.RenderOutputProfile = 1; Settings.RenderBga = true; Settings.RenderGainDb = -6;
        Settings.RenderHardware = 1; Settings.RenderOutputFormat = 2; Settings.RenderHdr10 = true;
        Settings.Render10Bit = false; Settings.RenderCursorOn = true;
        var frozen = new RenderEncodingSettings();
        Settings.RenderOutputProfile = 0; Settings.RenderBga = false; Settings.RenderGainDb = 12;
        Check(frozen.Master && frozen.Bga && frozen.GainDb == -6 && frozen.Container == 3
            && frozen.Hardware == VideoEncoder.HardwareBackend.Cpu && !frozen.Hdr10 && !frozen.TenBit
            && frozen.Surface == 0 && !frozen.Cursor,
            "RO01 master/BGA/gain freeze effective parameters without retaining incompatible HDR/hardware/container");
        Settings.RenderGainDb = 0; Settings.RenderHardware = 4; Settings.RenderOutputFormat = 0;
        Settings.RenderHdr10 = false; Settings.RenderCursorOn = false;
        using (var encoder = new VideoEncoder("unused", "unused.mov", "output.mov", 640, 480, 30,
            VideoEncoder.Quality.Balanced, 1, false, master: true))
        {
            string Call(string name) => (string)typeof(VideoEncoder).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(encoder, null);
            Check(Call("EncoderArguments") == "-c:v prores_ks -profile:v 3 -alpha_bits 0"
                && Call("TargetFormat") == "yuv422p10le" && Call("PixelFormat") == "rgba",
                "RO02 real master encoder emits ProRes HQ/422 10bit without inventing source precision");
        }
        var names = new HashSet<string>();
        typeof(EncoderCatalog).GetMethod("ParseEncoders", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { " VFS... prores_ks ProRes\n A....D pcm_s24le PCM\n S..... text subtitles", names });
        Check(names.SetEquals(new[] { "prores_ks", "pcm_s24le" }), "RO03 encoder catalog retains software video and PCM audio capabilities");
        string normal = RenderMuxPolicy.Arguments("video.mp4", "audio.wav", "out.mp4", 0);
        Check(normal == "-y -i \"video.mp4\" -i \"audio.wav\" -map 0:v:0 -map 1:a:0 -c:v copy -c:a aac -b:a 320k -af \"apad\" -ac 2 -shortest \"out.mp4\"",
            "RO04 ordinary zero-gain mux pads short audio before shortest stops at the video end");
        string master = RenderMuxPolicy.Arguments("video.mov", "audio.wav", "out.mov", -0.125, true, -6, false);
        Check(master.StartsWith("-n -itsoffset 0.125 -i \"video.mov\" -i \"audio.wav\"", StringComparison.Ordinal)
            && master.Contains("-c:a pcm_s24le -af \"volume=-6dB,apad\" -ac 2 -shortest", StringComparison.Ordinal),
            "RO05 master mux combines PCM24, a single final gain and audio padding with negative video-side offset");
        Check(RenderMuxPolicy.Arguments("video.mkv", "audio.wav", "out.webm", 0.125, gainDb: 6)
            .Contains("-itsoffset 0.125 -i \"audio.wav\" -map 0:v:0 -map 1:a:0 -c:v copy -c:a libopus -b:a 192k -ar 48000 -af \"volume=6dB,apad\"", StringComparison.Ordinal),
            "RO06 WebM retains Opus and positive audio-side offset alongside final gain and audio padding");
        bool invalid = false;
        try { RenderMuxPolicy.Arguments("v", "a", "out.mov", double.NaN, true); } catch (InvalidDataException) { invalid = true; }
        bool range = false;
        try { RenderMuxPolicy.Arguments("v", "a", "out.mov", 0, true, 13); } catch (InvalidDataException) { range = true; }
        bool container = false;
        try { RenderMuxPolicy.Arguments("v", "a", "out.mp4", 0, true); } catch (InvalidDataException) { container = true; }
        Check(invalid && range && container, "RO07 mux rejects non-finite offset, out-of-range gain and non-MOV master");
        long hd = RenderDiskBudget.MasterVideoBytes(60, 1920, 1080, 60);
        long uhd = RenderDiskBudget.MasterVideoBytes(60, 3840, 2160, 60);
        long tenMinutes = RenderDiskBudget.MasterVideoBytes(600, 1920, 1080, 30);
        Check(uhd > hd * 3 && Math.Abs(RenderDiskBudget.MasterVideoBytes(60, 1920, 1080, 120) - hd * 2) <= 1
            && hd > RenderDiskBudget.VideoBytes(60, 1920, 1080, 60, 160, 0)
            && tenMinutes >= 220L * 125000 * 600 && tenMinutes <= 25L * 1024 * 1024 * 1024,
            "RO08 master disk budget scales with pixels/FPS and budgets 1080p30 ten minutes within 25 GiB, above the HQ target");
        string root = Path.Combine(Path.GetTempPath(), "SR_Output_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string video = Path.Combine(root, "v.mov"), audio = Path.Combine(root, "a.wav"), output = Path.Combine(root, "out.mov");
            File.WriteAllBytes(video, new byte[] { 1 }); File.WriteAllBytes(audio, new byte[] { 1 });
            string marker = Path.Combine(root, RenderRecovery.Marker);
            RenderRecovery.Save(root, video, audio, output, -0.125, master: true, gainDb: -6);
            var record = RenderRecovery.Load(marker);
            Check(record.Version == 2 && record.Master && record.GainDb == -6
                && RenderRecovery.Arguments(record, output) == RenderMuxPolicy.Arguments(video, audio, output, -0.125, true, -6, false),
                "RO09 durable recovery preserves master/gain and uses exactly the normal mux audio policy");
            RenderRecovery.Save(root, video, audio, output, 0, false, true, -6);
            var json = JObject.Parse(File.ReadAllText(marker)); json.Remove("GainDb"); File.WriteAllText(marker, json.ToString());
            bool rejected = false;
            try { RenderRecovery.Load(marker); } catch (InvalidDataException) { rejected = true; }
            Check(rejected && RenderRecovery.RetainWorkspace(root), "RO10 incomplete V2 metadata is rejected but keeps its recovery lease");
            json["Version"] = 1; json["Complete"] = true; json.Remove("Master"); File.WriteAllText(marker, json.ToString());
            record = RenderRecovery.Load(marker);
            Check(!record.Master && record.GainDb == 0 && RenderRecovery.Arguments(record, output).Contains("-c:a aac -b:a 320k", StringComparison.Ordinal),
                "RO11 legacy V1 MOV remains AAC/zero gain rather than silently becoming an editing master");
            failures += RecoveryRecordBoundary(root);
        }
        finally { Directory.Delete(root, true); }
        return failures;
    }

    private static int RecoveryRecordBoundary(string root)
    {
        int failures = 0;
        void Check(bool ok, string name) { Console.WriteLine("    " + (ok ? "✓ " : "✗ ") + name); if (!ok) failures++; }
        bool Reject(Action action) { try { action(); return false; } catch { return true; } }
        (string directory, string marker, string video, string audio, string output, JObject json) Prepare(int version)
        {
            string directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string video = Path.Combine(directory, "v.mov"), audio = Path.Combine(directory, "a.wav"), output = Path.Combine(directory, "out.mov");
            File.WriteAllBytes(video, new byte[] { 1, 2 }); File.WriteAllBytes(audio, new byte[] { 3, 4 });
            RenderRecovery.Save(directory, video, audio, output, 0, complete: false, master: version == 2, gainDb: version == 2 ? -6 : 0);
            string marker = Path.Combine(directory, RenderRecovery.Marker);
            JObject json = JObject.Parse(File.ReadAllText(marker));
            json["Version"] = version;
            if (version == 1) { json.Remove("Master"); json.Remove("GainDb"); }
            return (directory, marker, video, audio, output, json);
        }
        foreach (int version in new[] { 1, 2 })
        foreach (double offset in new[] { 0, 0.125, -0.125 })
        {
            var fixture = Prepare(version);
            fixture.json["Complete"] = true;
            fixture.json["AudioOffset"] = offset == 0 ? new JValue(0) : new JValue(offset);
            File.WriteAllText(fixture.marker, fixture.json.ToString());
            RenderRecoveryRecord loaded = RenderRecovery.Load(fixture.marker);
            int calls = 0;
            string actualArguments = null, actualStaging = null;
            string recovered = RenderRecovery.Recover(fixture.marker, (arguments, staging) => {
                calls++; actualArguments = arguments; actualStaging = staging;
                File.WriteAllBytes(staging, new byte[] { 5, 6 });
            });
            Check(loaded.Version == version && loaded.AudioOffset == offset
                && loaded.Master == (version == 2) && loaded.GainDb == (version == 2 ? -6 : 0)
                && calls == 1 && recovered == fixture.output && new FileInfo(recovered).Length == 2
                && actualArguments == RenderMuxPolicy.Arguments(fixture.video, fixture.audio, actualStaging, offset,
                    master: version == 2, gainDb: version == 2 ? -6 : 0, overwrite: false)
                && !File.Exists(fixture.marker) && !File.Exists(actualStaging)
                && File.ReadAllBytes(fixture.video).SequenceEqual(new byte[] { 1, 2 })
                && File.ReadAllBytes(fixture.audio).SequenceEqual(new byte[] { 3, 4 }),
                "RO12 V" + version + " offset=" + offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " loads and recovers with exact offset/master/gain policy before success cleanup");
        }
        var invalidOffsets = new (string name, JToken token)[] {
            ("missing", null), ("null", JValue.CreateNull()), ("numeric-string", new JValue("0")),
            ("boolean", new JValue(true)), ("NaN", new JValue(double.NaN)),
            ("positive-infinity", new JValue(double.PositiveInfinity)), ("negative-infinity", new JValue(double.NegativeInfinity))
        };
        foreach (int version in new[] { 1, 2 })
        foreach (var invalid in invalidOffsets)
        {
            var fixture = Prepare(version);
            if (invalid.token == null) fixture.json.Remove("AudioOffset");
            else fixture.json["AudioOffset"] = invalid.token.DeepClone();
            // Symbol spelling deliberately exercises Float tokens, not just the quoted string rejection path.
            string Serialize() => JsonConvert.SerializeObject(fixture.json, new JsonSerializerSettings { FloatFormatHandling = FloatFormatHandling.Symbol });
            File.WriteAllText(fixture.marker, Serialize());
            bool retainIncomplete = RenderRecovery.RetainWorkspace(fixture.directory);
            fixture.json["Complete"] = true;
            string badRecord = Serialize();
            File.WriteAllText(fixture.marker, badRecord);
            int muxCalls = 0;
            bool rejectsLoad = Reject(() => RenderRecovery.Load(fixture.marker));
            bool rejectsRecover = Reject(() => RenderRecovery.Recover(fixture.marker, (arguments, staging) => {
                muxCalls++; File.WriteAllBytes(staging, new byte[] { 5, 6 });
            }));
            Check(retainIncomplete && rejectsLoad && rejectsRecover && muxCalls == 0
                && RenderRecovery.RetainWorkspace(fixture.directory) && File.Exists(fixture.marker)
                && File.ReadAllText(fixture.marker) == badRecord && !File.Exists(fixture.output)
                && File.ReadAllBytes(fixture.video).SequenceEqual(new byte[] { 1, 2 })
                && File.ReadAllBytes(fixture.audio).SequenceEqual(new byte[] { 3, 4 })
                && File.ReadAllBytes(Path.Combine(fixture.directory, RenderRecovery.Completion))[0] == 0,
                "RO13 V" + version + " rejects " + invalid.name + " offset and retains marker/tracks without mux or success cleanup");
        }
        return failures;
    }
}
