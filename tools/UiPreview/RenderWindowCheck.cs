using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UiPreview;

// Execute the real button handler; rendering, the main-thread pump and the window
// are boundary doubles. This checks the UI contract, not a Unity render session.
internal static class RenderWindowCheck
{
    internal static int Run()
    {
        Console.WriteLine("  ── Render settings auto-close ──");
        try
        {
            var start = CSharpSyntaxTree.ParseText(SrcUtil.Source(Driver.ProjectDir,
                    "Pages/RenderPage.cs")).GetRoot().DescendantNodes()
                .OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "StartRender");
            return RenderRepairCheck.RunFixture("RenderWindow",
                "using System; using UnityEngine; using SpectreReplay.Ui; "
                + "namespace SpectreReplay.Pages { internal static partial class Pages { "
                + start + " internal static void ClickStart() => StartRender(); } }", Fixture);
        }
        catch (Exception ex)
        {
            Console.WriteLine("    ✗ RWC fixture: " + ex.Message);
            return 1;
        }
    }

    private const string Fixture = """
using System;
using System.Collections.Generic;
using SpectreReplay;
using SpectreReplay.Pages;
using SpectreReplay.Ui;
using SpectreReplay.Features.VideoRender;
using UnityEngine;

public static class RenderRepairFixture_RenderWindow
{
    public static string[] Run()
    {
        Reset();
        Pages.ClickStart();
        MainThread.Drain();
        bool accepted = ModernSettingsWindow.CloseCalls == 1 && VideoRender.StartCalls == 1;

        Reset();
        VideoRender.Accept = false;
        Pages.ClickStart();
        MainThread.Drain();
        bool refused = ModernSettingsWindow.CloseCalls == 0 && MainThread.Pending == 0
            && VideoRender.StartCalls == 1 && Debug.Errors == 0;

        Reset();
        Pages.ClickStart();
        bool deferred = ModernSettingsWindow.CloseCalls == 0 && MainThread.Pending == 1;
        MainThread.Drain();

        Reset();
        VideoRender.Throw = true;
        bool escaped = false;
        try { Pages.ClickStart(); } catch { escaped = true; }
        MainThread.Drain();
        bool error = !escaped && Debug.Errors == 1 && ModernSettingsWindow.CloseCalls == 0
            && MainThread.Pending == 0 && VideoRender.StartCalls == 1;

        Reset();
        Pages.ClickStart();
        MainThread.Drain();
        bool range = VideoRender.TimelineReads == 1 && VideoRender.Received.Token == 73
            && VideoRender.StartCalls == 1;

        return new[] {
            (accepted ? "✓" : "✗") + " RWC01 accepted manual render closes the native settings window once",
            (refused ? "✓" : "✗") + " RWC02 refused manual render keeps settings open",
            (deferred ? "✓" : "✗") + " RWC03 successful render defers closing outside the button callback",
            (error ? "✓" : "✗") + " RWC04 startup exception stays inside the UI handler and is logged without closing",
            (range ? "✓" : "✗") + " RWC05 manual render passes the selected timeline range exactly once"
        };
    }

    private static void Reset()
    {
        MainThread.Queue.Clear();
        ModernSettingsWindow.CloseCalls = 0;
        VideoRender.Accept = true;
        VideoRender.Throw = false;
        VideoRender.StartCalls = VideoRender.TimelineReads = Debug.Errors = 0;
        VideoRender.Received = default;
    }
}

namespace SpectreReplay
{
    internal static class MainThread
    {
        internal static readonly Queue<Action> Queue = new();
        internal static int Pending => Queue.Count;
        internal static void Defer(Action action) => Queue.Enqueue(action);
        internal static void Drain() { while (Queue.Count > 0) Queue.Dequeue()(); }
    }
}
namespace SpectreReplay.Ui
{
    internal static class ModernSettingsWindow
    {
        internal static int CloseCalls;
        internal static void Close() => CloseCalls++;
    }
}
namespace SpectreReplay.Features.VideoRender
{
    internal static class VideoRender
    {
        internal static bool Accept, Throw;
        internal static int StartCalls, TimelineReads;
        internal static RenderRange Received;
        internal struct RenderRange
        {
            internal int Token;
            internal static RenderRange FromTimeline() { TimelineReads++; return new() { Token = 73 }; }
        }
        internal static void StartRender() => TryStartRender(RenderRange.FromTimeline());
        internal static bool TryStartRender(RenderRange range)
        {
            StartCalls++;
            Received = range;
            if (Throw) throw new InvalidOperationException("render start failed");
            return Accept;
        }
    }
}
namespace UnityEngine
{
    internal static class Debug
    {
        internal static int Errors;
        internal static void LogError(object message) => Errors++;
    }
}
""";
}
