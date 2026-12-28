using System;
using UnityEngine;

namespace SpectreReplay.Ui;

// 设置窗和通知谁先绘制，谁在自身控件上屏之前抓取合成画面。后画的一方复用同一帧。
internal static class LiveBackdrop
{
    private static int capturedFrame = -1;
    private static RenderTexture glass;
    private static bool warned;

    internal static RenderTexture Capture()
    {
        if (capturedFrame == Time.frameCount) return glass;
        capturedFrame = Time.frameCount;
        var previous = RenderTexture.active;
        RenderTexture full = null;
        try
        {
            full = RenderTexture.GetTemporary(Screen.width, Screen.height, 0, RenderTextureFormat.ARGB32);
            full.filterMode = FilterMode.Bilinear;
            full.wrapMode = TextureWrapMode.Clamp;
            ScreenCapture.CaptureScreenshotIntoRenderTexture(full);
            BlurInto(full, ref glass, SystemInfo.graphicsUVStartsAtTop);
            warned = false;
        }
        catch (Exception ex)
        {
            Release(ref glass);
            if (!warned) Debug.LogWarning("[SpectreReplay] UI backdrop: " + ex.Message);
            warned = true;
        }
        finally
        {
            RenderTexture.active = previous;
            Release(ref full);
        }
        return glass;
    }

    internal static void ReleaseIfIdle()
    {
        if (ModernSettingsWindow.IsOpen || ModernSettingsWindow.IsClosing || Toast.HasCards) return;
        Release(ref glass);
        capturedFrame = -1;
    }

    internal static void Release(ref RenderTexture texture)
    {
        if (texture != null) RenderTexture.ReleaseTemporary(texture);
        texture = null;
    }

    private static void Resize(ref RenderTexture target, int width, int height, RenderTextureFormat format)
    {
        if (target != null && target.width == width && target.height == height && target.format == format) return;
        Release(ref target);
        target = RenderTexture.GetTemporary(width, height, 0, format);
        target.filterMode = FilterMode.Bilinear;
        target.wrapMode = TextureWrapMode.Clamp;
    }

    internal static void Crop(RenderTexture source, ref RenderTexture target, Rect uv)
    {
        int width = Mathf.Max(1, Mathf.CeilToInt(uv.width * source.width));
        int height = Mathf.Max(1, Mathf.CeilToInt(uv.height * source.height));
        Resize(ref target, width, height, source.format);
        // 窗口静止时可复用纹理，纹理里的画面仍然需要更新。
        var previous = RenderTexture.active;
        try { Graphics.Blit(source, target, uv.size, uv.position); }
        finally { RenderTexture.active = previous; }
    }

    internal static void BlurInto(RenderTexture source, ref RenderTexture target, bool flip)
    {
        if (source == null || source.width <= 0 || source.height <= 0) return;
        float scale = Mathf.Min(1f, 128f / source.height, 384f / source.width);
        int w = Mathf.Max(1, Mathf.RoundToInt(source.width * scale));
        int h = Mathf.Max(1, Mathf.RoundToInt(source.height * scale));
        var fmt = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGB111110Float)
            ? RenderTextureFormat.RGB111110Float : RenderTextureFormat.ARGB32;
        Resize(ref target, w, h, fmt);
        var scratch = RenderTexture.GetTemporary(w, h, 0, target.format);
        scratch.filterMode = FilterMode.Bilinear;
        scratch.wrapMode = TextureWrapMode.Clamp;
        var prev = RenderTexture.active;
        try
        {
            Graphics.Blit(source, target, new Vector2(1f, flip ? -1f : 1f), new Vector2(0f, flip ? 1f : 0f));
            var halfTexel = new Vector2(0.5f / w, 0.5f / h);
            for (int pair = 0; pair < 4; pair++)
            {
                Graphics.Blit(target, scratch, Vector2.one, halfTexel);
                Graphics.Blit(scratch, target, Vector2.one, -halfTexel);
            }
        }
        finally
        {
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(scratch);
        }
    }
}
