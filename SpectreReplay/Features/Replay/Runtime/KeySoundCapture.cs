using System;
using System.Collections;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SpectreReplay.Features.Replay;

// 使用独立的短录音。整局录音器可能还在收尾或等用户保存，不借用它的 clip、路径和 LastStop。
internal static class KeySoundCapture
{
    private static AudioClip clip;
    private static string device;
    private static double deadline;
    internal static bool Active => device != null;
    internal static int Remaining => Math.Max(0, (int)Math.Ceiling(deadline - Time.realtimeSinceStartupAsDouble));

    internal static void Begin(Action<bool> finished)
    {
        if (Active || SpectreState.is_recording || SpectreState.is_playing || VideoRender.VideoRender.ReplayInputInUse)
            throw new InvalidOperationException("Playback or recording active");
        string selected = MicrophoneDevicePolicy.Resolve(Settings.MicrophoneDeviceName, Microphone.devices, out _);
        if (string.IsNullOrEmpty(selected) || Microphone.IsRecording(selected) || AudioRecorder.Instance.IsCleanupPending)
            throw new InvalidOperationException("Microphone unavailable");
        KeySoundPlayer.StopPreview();
        try
        {
            device = selected;
            clip = Microphone.Start(selected, false, 8, KeySoundSynth.SampleRate);
            deadline = Time.realtimeSinceStartupAsDouble + 6.0;
            if (clip == null || MainThread.StartCoroutine(Collect(clip, finished)) == null)
                throw new InvalidOperationException("Microphone start failed");
        }
        catch
        {
            Cancel();
            throw;
        }
    }

    private static IEnumerator Collect(AudioClip owner, Action<bool> finished)
    {
        while (ReferenceEquals(owner, clip) && Remaining > 0) yield return null;
        if (!ReferenceEquals(owner, clip)) yield break;
        bool saved = false;
        try
        {
            int rate = owner.frequency, channels = owner.channels;
            int first = rate / 4; // 跳过点击录制按钮的声音。
            int end = Math.Min(Microphone.GetPosition(device), rate * 6);
            if (end <= first || channels < 1 || channels > 2 || rate < 8000 || rate > 192000)
                throw new InvalidOperationException("No usable microphone frames");
            var pcm = new float[(end - first) * channels];
            if (!owner.GetData(pcm, first)) throw new InvalidOperationException("Microphone read failed");
            if (channels == 2)
            {
                for (int i = 0; i < pcm.Length / 2; i++) pcm[i] = (pcm[2 * i] + pcm[2 * i + 1]) * 0.5f;
                Array.Resize(ref pcm, pcm.Length / 2);
            }
            KeySoundBank.SaveRecording(pcm, rate);
            saved = true;
        }
        catch (Exception ex) { Debug.LogWarning("[SpectreReplay] Key sample recording: " + ex.Message); }
        finally { Cancel(); }
        finished(saved);
    }

    internal static void Cancel()
    {
        if (!Active) return;
        string selected = device;
        AudioClip owned = clip;
        device = null;
        clip = null;
        try { Microphone.End(selected); }
        catch (Exception ex) { Debug.LogWarning("[SpectreReplay] Key sample stop: " + ex.Message); }
        if (owned != null) Object.Destroy(owned);
    }
}
