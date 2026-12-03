using System;
using System.Collections.Generic;
using UnityEngine;

namespace SpectreReplay.Features.VideoRender;

internal sealed class RenderRandomScope : IDisposable
{
    internal static RenderRandomScope Active;
    private UnityEngine.Random.State original;
    private int seed;
    private bool enabled;
    private readonly Dictionary<ParticleSystem, (uint seed, bool auto)> particles = new();

    internal void Begin(bool useSeed, int value)
    {
        if (!useSeed) return;
        original = UnityEngine.Random.state;
        seed = value;
        enabled = true;
        Active = this;
        UnityEngine.Random.InitState(value);
    }

    internal void Apply(ParticleSystem particle, int floor, int eventSeed, bool restart)
    {
        if (!enabled || !restart || eventSeed != 0 || particle == null) return;
        if (!particles.ContainsKey(particle)) particles.Add(particle, (particle.randomSeed, particle.useAutoRandomSeed));
        // The sibling path is stable across level reloads; instance IDs are not.
        uint hash = unchecked((uint)seed ^ (uint)floor * 16777619u);
        for (Transform node = particle.transform; node != null; node = node.parent)
            hash = unchecked((hash ^ (uint)node.GetSiblingIndex()) * 16777619u);
        particle.useAutoRandomSeed = false;
        particle.randomSeed = hash == 0 ? 1u : hash;
    }

    internal void ApplyExisting(IEnumerable<scrDecoration> decorations)
    {
        if (!enabled || decorations == null) return;
        foreach (var decoration in decorations)
        {
            // 只处理谱面管理器持有的自动粒子；不碰任意场景粒子、预览与显式 seed。
            if (decoration is not scrParticleDecoration particleDecoration || particleDecoration.isPreview
                || particleDecoration.sourceLevelEvent == null) continue;
            var ev = particleDecoration.sourceLevelEvent;
            ParticleSystem particle = particleDecoration.particleSystem;
            if (ev.GetInt("randomSeed") != 0 || particle == null
                || (!particle.useAutoRandomSeed && !particles.ContainsKey(particle))) continue;
            if (!particles.ContainsKey(particle))
                particles.Add(particle, (particle.randomSeed, particle.useAutoRandomSeed));
            bool playing = particle.isPlaying;
            bool paused = particle.isPaused;
            // 已经发射的粒子仍带着旧随机状态。捕获时钟接管后只清这些自动粒子，
            // 再按原来的 play/pause 状态起跑；不能只改未来发射用的 randomSeed。
            particle.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
            particle.time = 0f;
            Apply(particle, ev.floor, 0, true);
            if (playing || paused)
            {
                particle.Play(false);
                if (paused) particle.Pause(false);
            }
        }
    }

    public void Dispose()
    {
        if (!enabled) return;
        enabled = false;
        if (ReferenceEquals(Active, this)) Active = null;
        try
        {
            foreach (var item in particles)
            {
                try
                {
                    if (item.Key == null) continue;
                    item.Key.randomSeed = item.Value.seed;
                    item.Key.useAutoRandomSeed = item.Value.auto;
                }
                catch (Exception ex) { Debug.LogException(ex); }
            }
        }
        finally
        {
            particles.Clear();
            UnityEngine.Random.state = original;
        }
    }
}
