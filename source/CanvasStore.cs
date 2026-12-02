using Character;
using FluidFlow;
using UnityEngine;

namespace AL_FluidContinuity;

internal static class CanvasStore
{
    private sealed class SavedTexture
    {
        internal RenderTexture Texture;
        internal IntPtr AppliedTo;
        internal SavedTexture(RenderTexture source)
        {
            try { Refresh(source); }
            catch { Dispose(); throw; }
        }
        internal void Refresh(RenderTexture source)
        {
            // A repeated save can reuse the backup instead of allocating another GPU texture.
            if (Texture == null || !Texture.IsCreated() || !Texture.descriptor.Equals(source.descriptor))
            {
                Dispose();
                Texture = new RenderTexture(source.descriptor) { name = "FluidContinuity snapshot", hideFlags = HideFlags.DontUnloadUnusedAsset };
                if (!Texture.Create()) throw new InvalidOperationException("Could not allocate fluid texture backup.");
            }
            TextureCopy.Copy(source, Texture);
            AppliedTo = source.Pointer;
        }
        internal void Dispose() { if (Texture != null) { TextureCopy.Unbind(Texture); Texture.Release(); UnityEngine.Object.Destroy(Texture); } }
    }
    private sealed class CanvasState
    {
        internal PersonState Person = null!;
        internal FFCanvas Canvas = null!;
        internal HumanFluidFlow.GroupList.Group Group;
        internal string Key = "";
        internal bool ExitPending;
        internal AL.PropertyData.FFMaterialParameter? ExitMaterial;
        internal readonly Dictionary<string, SavedTexture> Saved = new();
        internal readonly Dictionary<string, IntPtr> LiveTextures = new();
    }
    private sealed class EffectState
    {
        internal FFEffects Effect = null!;
        internal PersonState Person = null!;
        internal bool Evaporate, Timeout;
        internal float Amount;
    }
    private static readonly Dictionary<IntPtr, CanvasState> ByCanvas = new();
    private static readonly Dictionary<string, CanvasState> ByKey = new();
    private static readonly Dictionary<IntPtr, EffectState> Effects = new();
    internal static void Discover(PersonState person) => Scan(person, person.Human, false, true);

    internal static void CaptureHExit(PersonState person, Human human)
    {
        try { Scan(person, human, true, false); }
        finally { WearSurfaces.CaptureHExit(person, human); }
    }

    private static void Scan(PersonState person, Human human, bool exiting, bool acceptExit)
    {
        var list = human.FluidFlow?.List;
        if (list == null) return;
        for (int group = 0; group < 3; group++)
        {
            var canvases = list.GetCanvas((HumanFluidFlow.GroupList.Group)group);
            if (canvases == null) continue;
            for (int i = 0; i < canvases.Count; i++)
            {
                var canvas = canvases[i];
                if (canvas == null || !canvas.Initialized) continue;
                string geometry = "";
                if (canvas.Surfaces != null)
                    for (int s = 0; s < canvas.Surfaces.Count; s++)
                    {
                        var surface = canvas.Surfaces[s];
                        var renderer = surface.Renderer;
                        var mesh = surface.Mesh;
                        geometry += "|" + (renderer != null ? renderer.name : "") + ":" + (mesh != null ? mesh.name : "") + ":" + surface.UVSet;
                    }
                string key = person.Key + "/" + group + "/" + i + geometry;
                if (!ByKey.TryGetValue(key, out var entry))
                    ByKey[key] = entry = new() { Person = person, Canvas = canvas, Key = key, Group = (HumanFluidFlow.GroupList.Group)group };
                else if (entry.Canvas?.Pointer != canvas.Pointer)
                {
                    if (entry.Canvas is not null)
                    {
                        if (entry.Canvas != null && Plugin.Keep && !entry.ExitPending) Capture(entry);
                        ByCanvas.Remove(entry.Canvas.Pointer);
                    }
                    entry.Canvas = canvas;
                    entry.LiveTextures.Clear();
                }
                ByCanvas[canvas.Pointer] = entry;
                if (exiting)
                {
                    if (!entry.ExitPending)
                    {
                        Capture(entry);
                        foreach (var saved in entry.Saved.Values) saved.AppliedTo = IntPtr.Zero;
                        entry.ExitPending = entry.Saved.Count != 0;
                        if (entry.ExitPending && human.FileStatus != null)
                            entry.ExitMaterial = ReadMaterial(human, entry.Group);
                    }
                    continue;
                }
                bool ready = Plugin.Keep && !Runtime.Transitioning && !human.IsReloading;
                if (entry.ExitPending)
                {
                    if (!(ready && acceptExit && human.Component.gameObject.activeInHierarchy) || canvas.TextureChannels == null) continue;
                    int allocated = 0;
                    foreach (var pair in canvas.TextureChannels)
                        if (pair.Key != null && pair.Value != null && pair.Value.IsCreated() && entry.Saved.ContainsKey(pair.Key.name)) allocated++;
                    if (allocated != entry.Saved.Count) continue;
                }
                if (ready) Restore(entry);
                if (canvas.TextureChannels != null) foreach (var pair in canvas.TextureChannels)
                    if (pair.Value != null && pair.Key != null)
                    {
                        entry.LiveTextures[pair.Key.name] = pair.Value.Pointer;
                        // Live targets are the authoritative image. Keep GPU backups only while a target is being replaced.
                        if (entry.Saved.TryGetValue(pair.Key.name, out var saved) && saved.AppliedTo == pair.Value.Pointer)
                        { saved.Dispose(); entry.Saved.Remove(pair.Key.name); }
                    }
                if (entry.ExitPending && entry.Saved.Count == 0)
                {
                    RestoreMaterial(human, entry.Group, entry.ExitMaterial);
                    entry.ExitPending = false;
                    entry.ExitMaterial = null;
                }
            }
        }
        var effects = list.GetEffect();
        if (effects == null) return;
        for (int i = 0; i < effects.Count; i++)
        {
            var fx = effects[i];
            if (fx == null || Effects.ContainsKey(fx.Pointer)) continue;
            Effects[fx.Pointer] = new() { Effect = fx, Person = person, Evaporate = fx.UseEvaporation, Amount = fx.EvaporationAmount, Timeout = fx.UseTimeout };
        }
    }
    internal static (bool evaporate, float amount, bool timeout) BaseEvaporation(FFEffects fx) =>
        Effects.TryGetValue(fx.Pointer, out var e) ? (e.Evaporate, e.Amount, e.Timeout) : (fx.UseEvaporation, fx.EvaporationAmount, fx.UseTimeout);
    internal static void ApplyEffect(FFEffects fx)
    {
        if (!Plugin.Active || Runtime.Transitioning || !Effects.TryGetValue(fx.Pointer, out var original)) return;
        float multiplier = Plugin.Evaporation.Value;
        fx.UseEvaporation = original.Evaporate && multiplier > 0;
        fx.EvaporationAmount = original.Amount * multiplier;
        // A longer evaporation time must not be cut short by the original effects timeout.
        fx.UseTimeout = multiplier == 1 && original.Timeout;
    }
    internal static void BeforeNativeParameters(Human human)
    {
        if (!Plugin.Active || human == null) return;
        foreach (var e in Effects.Values)
            if (e.Person.Human.Pointer == human.Pointer && e.Effect != null)
            { e.Effect.UseEvaporation = e.Evaporate; e.Effect.EvaporationAmount = e.Amount; e.Effect.UseTimeout = e.Timeout; }
    }
    internal static void AfterNativeParameters(Human human)
    {
        if (!Plugin.Active || human == null) return;
        var p = Runtime.Register(human);
        if (p.InWater) return;
        Scan(p, human, false, false);
        foreach (var e in Effects.Values)
            if (e.Person == p && e.Effect != null)
            {
                e.Evaporate = e.Effect.UseEvaporation; e.Amount = e.Effect.EvaporationAmount; e.Timeout = e.Effect.UseTimeout;
                if (!Runtime.Transitioning) ApplyEffect(e.Effect);
            }
    }
    internal static void ApplyEffects(PersonState p)
    {
        if (Runtime.Transitioning || p.Human.IsReloading) return;
        foreach (var pair in Effects.ToArray())
        {
            if (pair.Value.Effect == null) { Effects.Remove(pair.Key); continue; }
            if (pair.Value.Person == p) ApplyEffect(pair.Value.Effect);
        }
        // The base game disables this group when leaving H; allow its native updates to continue.
        if (Plugin.Keep) p.Human.FluidFlow?.List?.Enable(true);
    }
    internal static bool Owns(FFCanvas canvas) => ByCanvas.ContainsKey(canvas.Pointer);
    internal static void CaptureBeforeRelease(FFCanvas canvas)
    {
        if (MassageScope.Active) return;
        WearSurfaces.BeforeRelease(canvas);
        if (!ByCanvas.TryGetValue(canvas.Pointer, out var entry)) return;
        try { if (Plugin.Keep && !entry.ExitPending) Capture(entry); }
        finally
        {
            // Restoring the incoming render target is not enough when that target is about to be released.
            if (canvas.TextureChannels != null)
                foreach (var pair in canvas.TextureChannels)
                    if (pair.Value != null) TextureCopy.Unbind(pair.Value);
        }
    }
    internal static void AfterInitialize(FFCanvas canvas)
    {
        if (MassageScope.Active) return;
        WearSurfaces.AfterInitialize(canvas);
        if (Plugin.Keep && !Runtime.Transitioning && ByCanvas.TryGetValue(canvas.Pointer, out var entry) &&
            !entry.ExitPending && !entry.Person.Human.IsReloading) Restore(entry);
    }
    internal static void BeforeInitialize(FFCanvas canvas)
    {
        if (MassageScope.Active) return;
        WearSurfaces.BeforeInitialize(canvas);
        if (!Plugin.Keep || !ByCanvas.TryGetValue(canvas.Pointer, out var entry) || entry.ExitPending || canvas.TextureChannels == null) return;
        // Only snapshot existing rendered textures. Newly allocated blank targets must not overwrite a saved image.
        bool sameTargets = canvas.TextureChannels.Count > 0;
        foreach (var pair in canvas.TextureChannels)
            sameTargets &= pair.Value != null && entry.LiveTextures.TryGetValue(pair.Key.name, out var pointer) && pointer == pair.Value.Pointer;
        if (sameTargets) Capture(entry);
        foreach (var saved in entry.Saved.Values) saved.AppliedTo = IntPtr.Zero;
    }
    private static void Capture(CanvasState entry)
    {
        var canvas = entry.Canvas;
        if (canvas == null || !canvas.Initialized || canvas.TextureChannels == null) return;
        bool diagnostic = Runtime.Ending && Plugin.Debug.Value;
        var timer = diagnostic ? System.Diagnostics.Stopwatch.StartNew() : null;
        if (diagnostic) Plugin.Trace($"H end: canvas snapshot begin, canvas={canvas.Pointer}, channels={canvas.TextureChannels.Count}.");
        foreach (var pair in canvas.TextureChannels)
        {
            if (pair.Value == null || !pair.Value.IsCreated()) continue;
            string channel = pair.Key.name;
            if (diagnostic) Plugin.Trace($"H end: copy channel={channel}, size={pair.Value.width}x{pair.Value.height}.");
            if (entry.Saved.TryGetValue(channel, out var saved)) saved.Refresh(pair.Value);
            else entry.Saved[channel] = new(pair.Value);
        }
        if (diagnostic) Plugin.Trace($"H end: canvas snapshot complete ({timer.ElapsedMilliseconds} ms).");
    }
    private static void Restore(CanvasState entry)
    {
        var canvas = entry.Canvas;
        if (canvas == null || !canvas.Initialized || canvas.TextureChannels == null) return;
        foreach (var pair in canvas.TextureChannels)
        {
            if (pair.Value == null || !pair.Value.IsCreated() || !entry.Saved.TryGetValue(pair.Key.name, out var saved) || saved.AppliedTo == pair.Value.Pointer) continue;
            // A different UV mesh has a different CanvasState.Key and never reaches this copy.
            TextureCopy.Copy(saved.Texture, pair.Value);
            saved.AppliedTo = pair.Value.Pointer;
            canvas.OnTextureChannelUpdated.Invoke(pair.Key);
            if (Plugin.Debug.Value) Plugin.Trace("Restored native texture: " + entry.Key + "/" + pair.Key.name);
        }
    }
    private static AL.PropertyData.FFMaterialParameter ReadMaterial(Human human, HumanFluidFlow.GroupList.Group group)
    {
        var s = group == HumanFluidFlow.GroupList.Group.Cloth ? human.FileStatus.FFCloth : human.FileStatus.FFSkin;
        return new AL.PropertyData.FFMaterialParameter {
            Scale = s.Scale, NormalScale = s.NormalScale, NoiseScale = s.NoiseScale, NoiseAmount = s.NoiseAmount,
            ColorScatter = s.ColorScatter, MinColorScale = s.MinColorScale, ShadowPower = s.ShadowPower,
            ShadowSaturation = s.ShadowSaturation, ShadowSize = s.ShadowSize, HighlightPower = s.HighlightPower,
            HighlightSize = s.HighlightSize, Transmittance = s.Transmittance
        };
    }
    private static void RestoreMaterial(Human human, HumanFluidFlow.GroupList.Group group, AL.PropertyData.FFMaterialParameter? saved)
    {
        if (!saved.HasValue || human.FileStatus == null) return;
        bool cloth = group == HumanFluidFlow.GroupList.Group.Cloth;
        var current = cloth ? human.FileStatus.FFCloth : human.FileStatus.FFSkin;
        var old = saved.Value;
        if (current.Scale == 0 && current.NormalScale == 0 && current.HighlightSize == 0 &&
            (old.Scale != 0 || old.NormalScale != 0 || old.HighlightSize != 0))
            old.Update(cloth ? human.FluidFlow.Clothes : human.FluidFlow.Skin);
    }
    internal static float RetainedVolume(FFSimulator simulator) => Mathf.Max(simulator.FluidRetainedFlat, simulator.FluidRetainedSteep);
    internal static void WetContact(Renderer renderer, Vector3 from, Vector3 center, float radius, bool landed, bool slime)
    {
        if (slime) radius *= Plugin.BodyBrushScale;
        if (radius <= 0) return;
        foreach (var entry in Effects.Values)
        {
            var fx = entry.Effect;
            var canvas = fx != null ? fx.GravityMap?.Canvas : null;
            if (canvas == null || !canvas.Initialized) continue;
            var surfaces = canvas.Surfaces;
            for (int i = 0; i < surfaces.Count; i++)
            {
                if (surfaces[i].Renderer != renderer) continue;
                var channel = fx.targetTextureChannel ?? (TextureChannel)fx.TextureChannelReference;
                if (channel == null || channel.Identifier != "Fluid") break;
                var human = entry.Person.Human;
                if (ByCanvas.TryGetValue(canvas.Pointer, out var state))
                {
                    bool cloth = state.Group == HumanFluidFlow.GroupList.Group.Cloth;
                    var settings = cloth ? human.FileStatus.FFCloth : human.FileStatus.FFSkin;
                    // A world character can receive fluid before any native mode
                    // has initialized its wet material. Use the same game preset.
                    if (settings.Scale == 0 && settings.NormalScale == 0 && settings.HighlightSize == 0)
                    {
                        var preset = AL.PropertyData.Instance._ffMaterial.H[cloth ? 1 : 0];
                        preset.Update(cloth ? human.FluidFlow.Clothes : human.FluidFlow.Skin);
                    }
                }
                var sims = human.FluidFlow?.List?.GetSimulator();
                float retained = 0;
                if (sims != null)
                    for (int j = 0; j < sims.Count; j++)
                    {
                        var sim = sims[j];
                        if (sim == null || sim.GravityMap != fx.GravityMap) continue;
                        if (landed) retained = Math.Max(retained, RetainedVolume(sim));
                        sim.ResetTimeout();
                    }
                // Feed the native gravity map once when a physical drop lands.
                // Sliding paints only the narrow film between measured contacts.
                bool point = from.Equals(center);
                if (!point) BrushExtension.DrawCapsule(canvas, channel, FFBrush.Fluid(Color.white, .16f, 1),
                    from, center, TrailPhysics.StrokeRadius(radius), ComponentMask.All);
                if (point || retained > 0) BrushExtension.DrawSphere(canvas, channel,
                    FFBrush.Fluid(Color.white, retained + (point ? .16f : 0), 1), center, radius, ComponentMask.All);
                fx.ResetTimeout();
                return;
            }
        }
    }
    internal static void RestoreEffects()
    {
        foreach (var e in Effects.Values)
            RestoreEffect(e);
    }
    private static void RestoreEffect(EffectState e)
    {
        if (e.Effect == null) return;
        e.Effect.UseEvaporation = e.Evaporate;
        e.Effect.EvaporationAmount = e.Amount;
        e.Effect.UseTimeout = e.Timeout;
    }
    internal static void ReleasePerson(PersonState p)
    {
        foreach (var item in ByKey.Values.Where(x => x.Person == p).ToArray())
        {
            foreach (var texture in item.Saved.Values) texture.Dispose();
            ByKey.Remove(item.Key);
            foreach (var pointer in ByCanvas.Where(x => ReferenceEquals(x.Value, item)).Select(x => x.Key).ToArray()) ByCanvas.Remove(pointer);
        }
        foreach (var item in Effects.Where(x => x.Value.Person == p).ToArray()) Effects.Remove(item.Key);
    }
    internal static void Wash(PersonState person, List<Human> models)
    {
        var canvases = new Dictionary<IntPtr, FFCanvas>();
        void Add(FFCanvas canvas) { if (canvas != null) canvases[canvas.Pointer] = canvas; }
        foreach (var entry in ByKey.Values)
            if (entry.Person == person) Add(entry.Canvas);
        foreach (var model in models)
        {
            var live = model.FluidFlow?.List?.GetCanvas();
            for (int i = 0; live != null && i < live.Count; i++) Add(live[i]);
        }
        foreach (var effect in Effects.Values)
            if (effect.Person == person) RestoreEffect(effect);
        ReleasePerson(person);

        foreach (var canvas in canvases.Values)
            if (canvas.Initialized) canvas.InitializeTextureChannels();
    }
    internal static void Clear(bool cleanLive)
    {
        foreach (var entry in ByKey.Values)
        {
            foreach (var texture in entry.Saved.Values) texture.Dispose();
            entry.Saved.Clear();
            if (cleanLive && entry.Canvas != null && entry.Canvas.Initialized) entry.Canvas.InitializeTextureChannels();
        }
        RestoreEffects(); ByKey.Clear(); ByCanvas.Clear(); Effects.Clear();
    }
    internal static void ClearHuman(Human human)
    {
        var list = human.FluidFlow?.List;
        if (list == null) return;
        for (int group = 0; group < 3; group++)
        {
            var canvases = list.GetCanvas((HumanFluidFlow.GroupList.Group)group);
            if (canvases == null) continue;
            for (int i = 0; i < canvases.Count; i++)
                if (canvases[i] != null && canvases[i].Initialized) canvases[i].InitializeTextureChannels();
        }
    }
}
