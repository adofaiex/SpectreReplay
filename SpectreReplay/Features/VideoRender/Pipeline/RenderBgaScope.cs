using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SpectreReplay.Features.VideoRender;

// Keep renderers alive and visible to Unity's culling/update rules; only capture-camera draw materials change.
internal sealed class RenderBgaScope : IDisposable
{
    private readonly HashSet<Camera> cameras;
    private readonly Material mask;
    private readonly Dictionary<AudioSource, bool> muted = new Dictionary<AudioSource, bool>();
    private readonly List<Pass> passes = new List<Pass>();
    private bool disposed;
    private string failure;

    private sealed class Pass
    {
        internal Camera Camera;
        internal readonly Dictionary<Renderer, Material[]> Originals = new Dictionary<Renderer, Material[]>();
    }

    internal RenderBgaScope(Camera first, Camera second, Camera third)
    {
        if (first == null || second == null || third == null) throw new InvalidOperationException("BGA capture cameras unavailable");
        cameras = new HashSet<Camera> { first, second, third };
        Shader shader = Shader.Find("UI/Default");
        if (shader == null || !shader.isSupported) throw new InvalidOperationException("BGA masking shader unavailable");
        mask = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        // UI/Default has fixed ZWrite Off and a material-controlled ColorMask.
        if (!mask.HasProperty("_ColorMask"))
        {
            Object.Destroy(mask);
            throw new InvalidOperationException("BGA masking shader lacks ColorMask");
        }
        mask.SetInt("_ColorMask", 0);
        Camera.onPreCull += BeforeCamera;
        Camera.onPostRender += AfterCamera;
        try { RefreshAudio(); }
        catch { Dispose(); throw; }
    }

    internal void RefreshAudio()
    {
        if (disposed) return;
        scrConductor conductor = ADOBase.conductor;
        var music = new HashSet<AudioSource>();
        if (conductor != null) { music.Add(conductor.song); music.Add(conductor.song2); music.Add(conductor.song3); }
        foreach (AudioSource source in Object.FindObjectsByType<AudioSource>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (source == null || !source.gameObject.scene.IsValid()) continue;
            if (music.Contains(source))
            {
                if (muted.TryGetValue(source, out bool original)) { source.mute = original; muted.Remove(source); }
                continue;
            }
            if (!muted.ContainsKey(source)) muted.Add(source, source.mute);
            source.mute = true;
        }
    }

    internal static HashSet<Renderer> GameplayRenderers()
    {
        var result = new HashSet<Renderer>();
        void Add(Renderer renderer) { if (renderer != null) result.Add(renderer); }
        void Children(Component component)
        {
            if (component == null) return;
            foreach (Renderer renderer in component.GetComponentsInChildren<Renderer>(true)) Add(renderer);
        }
        var decorationFloors = new HashSet<scrFloor>();
        foreach (scrObjectDecoration decoration in Object.FindObjectsByType<scrObjectDecoration>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (decoration.floor != null) decorationFloors.Add(decoration.floor);
        foreach (scrFloor floor in Object.FindObjectsByType<scrFloor>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (decorationFloors.Contains(floor)) continue;
            Add(floor.floorRenderer?.renderer);
            Add(floor.legacyFloorSpriteRenderer); Add(floor.iconsprite); Add(floor.outlineSprite);
            Add(floor.topGlow); Add(floor.bottomGlow); Add(floor.multiplanetLine);
            Children(floor.holdRenderer); Children(floor.editorNumText);
        }
        foreach (PlanetRenderer planet in Object.FindObjectsByType<PlanetRenderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (planet.objectDecoration != null) continue;
            Add(planet.sprite?.meshRenderer); Add(planet.ring); Add(planet.glow);
            Children(planet.coreParticles); Children(planet.tailParticles); Children(planet.sparks);
            Children(planet.deathExplosion); Children(planet.tailParticlesCoop);
            Add(planet.faceSprite); Add(planet.faceDetails); Add(planet.samuraiSprite);
            if (planet.planetGold != null) Children(planet.planetGold.transform);
            if (planet.planetOverseer != null) Children(planet.planetOverseer.transform);
        }
        foreach (scrMissIndicator indicator in Object.FindObjectsByType<scrMissIndicator>(FindObjectsInactive.Include, FindObjectsSortMode.None)) Add(indicator.sprite);
        return result;
    }

    private void BeforeCamera(Camera camera)
    {
        if (disposed || !cameras.Contains(camera)) return;
        var pass = new Pass { Camera = camera };
        passes.Add(pass);
        try
        {
            foreach (Renderer renderer in GameplayRenderers())
            {
                Material[] originals = renderer.sharedMaterials;
                pass.Originals.Add(renderer, originals);
                var replacements = new Material[originals.Length];
                for (int i = 0; i < replacements.Length; i++) replacements[i] = mask;
                renderer.sharedMaterials = replacements;
            }
        }
        catch (Exception ex) { failure = ex.GetType().Name; RestoreAll(); }
    }

    private void AfterCamera(Camera camera)
    {
        if (disposed || !cameras.Contains(camera)) return;
        if (passes.Count == 0) return;
        if (passes[passes.Count - 1].Camera != camera) { failure = "Unbalanced camera callbacks"; RestoreAll(); return; }
        Restore(passes[passes.Count - 1]);
        passes.RemoveAt(passes.Count - 1);
    }

    private static void Restore(Pass pass)
    {
        foreach (var item in pass.Originals)
        {
            try { if (item.Key != null) item.Key.sharedMaterials = item.Value; }
            catch (Exception ex) { Debug.LogException(ex); }
        }
    }

    private void RestoreAll()
    {
        for (int i = passes.Count - 1; i >= 0; i--) Restore(passes[i]);
        passes.Clear();
    }

    internal void EndFrame()
    {
        if (passes.Count > 0) { failure = "Missing camera completion"; RestoreAll(); }
        if (failure != null) throw new InvalidOperationException("BGA capture failed: " + failure);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Camera.onPreCull -= BeforeCamera;
        Camera.onPostRender -= AfterCamera;
        RestoreAll();
        foreach (var item in muted)
        {
            try { if (item.Key != null) item.Key.mute = item.Value; }
            catch (Exception ex) { Debug.LogException(ex); }
        }
        muted.Clear();
        Object.Destroy(mask);
    }
}
