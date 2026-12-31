using System;
using System.Globalization;
using System.Text;

namespace SpectreReplay.Ui;

// Phase timings overlap. Capture the first two opens and then remain inactive.
internal static class UiStartupTiming
{
    internal enum Phase { Open, InputBlock, FontAsset, FontSkin, Glyphs, Background, Controls, Layout, Repaint }
    private static readonly double[] milliseconds = new double[Enum.GetValues(typeof(Phase)).Length];
    private static int opening, firstFrame;
    private static long started;
    private static bool painted;

    internal static void Begin(int frame)
    {
        if (++opening > 2) return;
        Array.Clear(milliseconds, 0, milliseconds.Length);
        firstFrame = frame;
        painted = false;
        started = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    internal static long Start() => started == 0 ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();

    internal static void End(Phase phase, long phaseStarted)
    {
        if (started == 0 || phaseStarted == 0) return;
        milliseconds[(int)phase] += (System.Diagnostics.Stopwatch.GetTimestamp() - phaseStarted)
            * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }

    internal static void Painted() { if (started != 0) painted = true; }

    internal static string Collect(int frame, bool force = false)
    {
        if (started == 0 || !force && (frame <= firstFrame || !painted && frame - firstFrame < 30)) return null;
        double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - started)
            * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        started = 0;
        var text = new StringBuilder("[SpectreReplay] UI startup opening=").Append(opening)
            .Append(" frames=").Append(frame - firstFrame).Append(" painted=").Append(painted)
            .Append(" wallMs=").Append(elapsed.ToString("F2", CultureInfo.InvariantCulture));
        foreach (Phase phase in Enum.GetValues(typeof(Phase)))
            text.Append(' ').Append(phase).Append("Ms=")
                .Append(milliseconds[(int)phase].ToString("F2", CultureInfo.InvariantCulture));
        return text.ToString();
    }

    internal static void Reset()
    {
        started = 0;
        opening = 0;
        painted = false;
    }
}
