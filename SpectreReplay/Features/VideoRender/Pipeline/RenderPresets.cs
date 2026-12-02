using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SpectreReplay.Features.VideoRender;

// A single versioned file: names are data, never filenames. Only this whitelist can touch settings.
internal sealed class RenderPresets
{
    private const int MaxBytes = 1024 * 1024, MaxCount = 64;
    private readonly string path;
    private Dictionary<string, JObject> entries = new Dictionary<string, JObject>(StringComparer.Ordinal);
    private bool loaded;

    private sealed class Field
    {
        internal string Key;
        internal Func<JToken> Read;
        internal Action<JToken> Write;
        internal Func<JToken, bool> Valid;
    }

    private static Field Int(string key, Func<int> read, Action<int> write, int min, int max)
        => new Field { Key = key, Read = () => new JValue(read()), Write = t => write((int)t),
            Valid = t => t.Type == JTokenType.Integer && (double)t >= min && (double)t <= max };
    private static Field Bool(string key, Func<bool> read, Action<bool> write)
        => new Field { Key = key, Read = () => new JValue(read()), Write = t => write((bool)t), Valid = t => t.Type == JTokenType.Boolean };

    private static readonly Field[] Fields = {
        Int("render.surface", () => Settings.RenderCaptureMode, v => Settings.RenderCaptureMode = v, 0, 1),
        Int("render.width", () => Settings.RenderWidth, v => Settings.RenderWidth = v, 320, 7680),
        Int("render.height", () => Settings.RenderHeight, v => Settings.RenderHeight = v, 240, 4320),
        Int("render.fps", () => Settings.RenderFps, v => Settings.RenderFps = v, 15, 480),
        Int("render.simulation.fps", () => Settings.RenderSimulationFps, v => Settings.RenderSimulationFps = v, 0, 480),
        Bool("render.seed.enabled", () => Settings.RenderFixedSeed, v => Settings.RenderFixedSeed = v),
        Int("render.seed.value", () => Settings.RenderSeed, v => Settings.RenderSeed = v, int.MinValue, int.MaxValue),
        Int("render.codec", () => Settings.RenderEncoderMode, v => Settings.RenderEncoderMode = v, 0, 2),
        Int("render.quality", () => Settings.RenderQualityMode, v => Settings.RenderQualityMode = v, 0, 3),
        Int("render.video_codec", () => Settings.RenderVideoCodec, v => Settings.RenderVideoCodec = v, 0, 2),
        Int("render.hardware", () => Settings.RenderHardware, v => Settings.RenderHardware = v, 0, 4),
        Int("render.format", () => Settings.RenderOutputFormat, v => Settings.RenderOutputFormat = v, 0, 3),
        Int("render.rate_control", () => Settings.RenderRateControl, v => Settings.RenderRateControl = v, 0, 3),
        Int("render.crf", () => Settings.RenderCrf, v => Settings.RenderCrf = v, 0, 51),
        Int("render.cqp", () => Settings.RenderCqp, v => Settings.RenderCqp = v, 0, 51),
        Int("render.bitrate", () => Settings.RenderBitrateMbps, v => Settings.RenderBitrateMbps = v, 0, 160),
        Int("render.preset", () => Settings.RenderPreset, v => Settings.RenderPreset = v, 0, 10),
        Bool("render.10bit", () => Settings.Render10Bit, v => Settings.Render10Bit = v),
        Bool("render.hdr10", () => Settings.RenderHdr10, v => Settings.RenderHdr10 = v),
        Bool("render.cursor", () => Settings.RenderCursorOn, v => Settings.RenderCursorOn = v),
        Int("render.output.profile", () => Settings.RenderOutputProfile, v => Settings.RenderOutputProfile = v, 0, 1),
        Bool("render.bga", () => Settings.RenderBga, v => Settings.RenderBga = v),
        Int("render.audio.gain", () => Settings.RenderGainDb, v => Settings.RenderGainDb = v, -60, 12),
        Int("render.audio.offset", () => Settings.RenderAudioOffsetMs, v => Settings.RenderAudioOffsetMs = v, -1, 500),
        new Field { Key = "render.tail", Read = () => new JValue(Settings.RenderTailSeconds), Write = t => Settings.RenderTailSeconds = (float)t,
            Valid = t => (t.Type == JTokenType.Float || t.Type == JTokenType.Integer) && (double)t >= 0 && (double)t <= 15 },
        new Field { Key = "render.overlay_exclude", Read = () => new JArray(Settings.RenderOverlayExcludeTypes ?? new List<string>()),
            Write = t => Settings.RenderOverlayExcludeTypes = t.Values<string>().ToList(),
            Valid = t => t is JArray a && a.Count <= 128 && a.All(x => x.Type == JTokenType.String && ((string)x).Length <= 256 && !((string)x).Any(char.IsControl)) }
    };

    internal RenderPresets(string path) { this.path = path; }
    internal string[] Names => entries.Keys.OrderBy(n => n, StringComparer.Ordinal).ToArray();
    internal bool Contains(string name) => entries.ContainsKey(name);

    internal void Reload()
    {
        loaded = false;
        var next = new Dictionary<string, JObject>(StringComparer.Ordinal);
        if (File.Exists(path))
        {
            if (new FileInfo(path).Length > MaxBytes) throw new InvalidDataException("Preset library is too large");
            using var reader = new JsonTextReader(new StringReader(File.ReadAllText(path))) { MaxDepth = 8 };
            var root = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (reader.Read() || root["Version"]?.Type != JTokenType.Integer || (int)root["Version"] != 1
                || root["Presets"] is not JArray presets || presets.Count > MaxCount
                || root.Properties().Any(p => p.Name != "Version" && p.Name != "Presets"))
                throw new InvalidDataException("Unknown preset library format");
            foreach (JToken item in presets)
            {
                if (item is not JObject obj || obj.Count != 2 || obj["Name"]?.Type != JTokenType.String || obj["Values"] is not JObject values)
                    throw new InvalidDataException("Invalid preset entry");
                string name = Name((string)obj["Name"]);
                Validate(values);
                if (next.ContainsKey(name)) throw new InvalidDataException("Duplicate preset name");
                next.Add(name, (JObject)values.DeepClone());
            }
        }
        entries = next;
        loaded = true;
    }

    internal static JObject Capture(bool validate = true)
    {
        var result = new JObject();
        foreach (Field field in Fields) result.Add(field.Key, field.Read());
        if (validate) Validate(result);
        return result;
    }

    private static void Validate(JObject values)
    {
        foreach (JProperty p in values.Properties())
        {
            Field field = Array.Find(Fields, f => f.Key == p.Name);
            if (field == null || !field.Valid(p.Value)) throw new InvalidDataException("Invalid render preset field: " + p.Name);
        }
        if (values.TryGetValue("render.simulation.fps", out JToken fps) && (int)fps != 0 && (int)fps < 15)
            throw new InvalidDataException("Invalid simulation FPS");
    }

    internal JObject Get(string name) => (JObject)entries[name].DeepClone();
    internal static string[] Differences(JObject values)
    {
        Validate(values);
        return Fields.Where(f => values.TryGetValue(f.Key, out JToken value) && !JToken.DeepEquals(f.Read(), value)).Select(f => f.Key).ToArray();
    }

    internal static void Apply(JObject values)
    {
        // Validate the whole patch before changing any field. Missing fields retain current defaults.
        var copy = (JObject)values.DeepClone();
        Validate(copy);
        foreach (Field field in Fields)
            if (copy.TryGetValue(field.Key, out JToken value)) field.Write(value);
    }

    internal void Save(string name, JObject values, bool overwrite)
    {
        if (!loaded) Reload(); // Never overwrite a corrupt on-disk library.
        name = Name(name);
        Validate(values);
        if (entries.ContainsKey(name) && !overwrite) throw new IOException("Preset already exists");
        var next = new Dictionary<string, JObject>(entries, StringComparer.Ordinal) { [name] = (JObject)values.DeepClone() };
        Persist(next);
    }

    internal void Delete(string name)
    {
        if (!loaded) Reload();
        var next = new Dictionary<string, JObject>(entries, StringComparer.Ordinal);
        if (!next.Remove(name)) throw new InvalidDataException("Preset not found");
        Persist(next);
    }

    private void Persist(Dictionary<string, JObject> next)
    {
        if (next.Count > MaxCount) throw new InvalidDataException("Too many presets");
        var presets = new JArray(next.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p =>
            new JObject { ["Name"] = p.Key, ["Values"] = p.Value.DeepClone() }));
        string json = new JObject { ["Version"] = 1, ["Presets"] = presets }.ToString();
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes) throw new InvalidDataException("Preset library is too large");
        AtomicFile.WriteAllText(path, json);
        entries = next;
    }

    private static string Name(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64 || name.Any(char.IsControl) || name != name.Trim())
            throw new InvalidDataException("Preset name must contain 1–64 visible characters without outer whitespace");
        return name;
    }
}
