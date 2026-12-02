using SpectreReplay.Features.VideoRender;
using SpectreReplay.Ui;
using UnityEngine;

namespace SpectreReplay.Pages;

internal static partial class Pages
{
    private static bool _showRenderControlToken;

    private static void DrawRenderControl()
    {
        Gui.Section("render.control.title", Gui.Accent, () => {
            OnGui.Note("render.control.note");
            OnGui.Row("render.control.enabled", RenderControl.Enabled, value => {
                if (RenderControl.SetEnabled(value))
                {
                    Settings.RenderControlEnabled = value;
                    _showRenderControlToken = false;
                    Commit();
                }
            });
            if (RenderControl.Error != null) OnGui.Note(RenderControl.Error);
            if (!RenderControl.Enabled) return;
            GUILayout.Label(Loc.F("render.control.port", RenderControl.Port), Gui.NoteStyle);
            OnGui.Row("render.control.reveal", _showRenderControlToken, value => _showRenderControlToken = value);
            if (_showRenderControlToken)
            {
                GUILayout.Label(RenderControl.Token, Gui.NoteStyle);
                OnGui.Button("render.control.copy", () => GUIUtility.systemCopyBuffer = RenderControl.Token, false);
            }
        });
    }
}
