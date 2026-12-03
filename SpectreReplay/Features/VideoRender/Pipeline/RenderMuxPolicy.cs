using System;
using System.Globalization;
using System.IO;

namespace SpectreReplay.Features.VideoRender;

internal static class RenderMuxPolicy
{
    internal static string Arguments(string video, string audio, string output, double offset,
        bool master = false, int gainDb = 0, bool overwrite = true)
    {
        Validate(offset, master, gainDb, output);
        offset = Math.Round(offset, 3);
        string number = Math.Abs(offset).ToString("0.###", CultureInfo.InvariantCulture);
        string videoInput = (offset < 0 ? "-itsoffset " + number + " " : "") + "-i " + Quote(video);
        string audioInput = (offset > 0 ? "-itsoffset " + number + " " : "") + "-i " + Quote(audio);
        bool webm = Path.GetExtension(output).Equals(".webm", StringComparison.OrdinalIgnoreCase);
        string codec = master ? "pcm_s24le" : webm ? "libopus -b:a 192k -ar 48000" : "aac -b:a 320k";
        string audioFilter = gainDb == 0 ? "apad" : "volume=" + gainDb.ToString(CultureInfo.InvariantCulture) + "dB,apad";
        return (overwrite ? "-y " : "-n ") + videoInput + " " + audioInput
            + " -map 0:v:0 -map 1:a:0 -c:v copy -c:a " + codec + " -af " + Quote(audioFilter)
            + " -ac 2 -shortest " + Quote(output);
    }

    internal static void Validate(double offset, bool master, int gainDb, string output)
    {
        if (double.IsNaN(offset) || double.IsInfinity(offset) || gainDb < -60 || gainDb > 12)
            throw new InvalidDataException("Invalid render audio parameters");
        if (master && !Path.GetExtension(output).Equals(".mov", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Editing master requires MOV");
    }

    internal static string Quote(string path)
    {
        if (path == null || path.IndexOf('"') >= 0 || path.IndexOf('\r') >= 0 || path.IndexOf('\n') >= 0)
            throw new InvalidDataException("Invalid media path");
        return "\"" + path + "\"";
    }
}
