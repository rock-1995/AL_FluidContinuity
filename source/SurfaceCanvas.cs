using FluidFlow;
using Character;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace AL_FluidContinuity;

internal sealed class SurfaceCanvas : IDisposable
{
    private static Texture2D blank;
    private static readonly int FluidId = Shader.PropertyToID("_FluidTex");
    private static readonly int FluidST = Shader.PropertyToID("_FluidTex_ST");
    private readonly Renderer source;
    private readonly GameObject holder;
    private readonly HairFilm film;
    private readonly List<(int slot, Texture previous, Vector4 transform)> bindings = new();
    private readonly MaterialPropertyBlock block = new();
    internal FFCanvas Canvas;
    internal FFEffects Effect;
    internal FFSimulator Simulator;
    internal RenderTexture Texture;
    private float evaporation;
    private bool nativeEvaporation, nativeTimeout;

    internal static SurfaceCanvas FromBody(SurfaceGeometry geometry, HumanFluidFlow.GroupList.ListGroup body)
    {
        foreach (var effects in body.EffectsList)
        {
            if (effects == null || effects.GravityMap == null || effects.GravityMap.Canvas == null) continue;
            var canvas = effects.GravityMap.Canvas;
            var channel = (TextureChannel)effects.TextureChannelReference;
            if (channel == null || channel.Identifier != "Fluid" || canvas.SurfaceDescriptors.Count == 0) continue;
            for (int i = 0; i < canvas.TextureChannelDescriptors.Count; i++)
            {
                if (((TextureChannel)canvas.TextureChannelDescriptors[i].TextureChannelReference) != channel) continue;
                foreach (var sim in body.SimulatorList)
                    if (sim != null && sim.GravityMap == effects.GravityMap && (TextureChannel)sim.TextureChannelReference == channel)
                        return new SurfaceCanvas(geometry, canvas, effects, sim, channel, i);
            }
        }
        return null;
    }

    private SurfaceCanvas(SurfaceGeometry geometry, FFCanvas nativeCanvas, FFEffects nativeEffects, FFSimulator nativeSim, TextureChannel channel, int fluidChannel)
    {
        source = geometry.Source;
        holder = new GameObject("FluidContinuity surface canvas");
        holder.SetActive(false);
        holder.layer = source.gameObject.layer;
        holder.transform.SetParent(source.transform, false);
        try
        {
            var nativeGravity = nativeEffects.GravityMap;
            geometry.Bake();
            holder.AddComponent<MeshFilter>().sharedMesh = geometry.Painted;
            var renderer = holder.AddComponent<MeshRenderer>();
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            var originals = source.sharedMaterials;
            // FluidFlow projects into this baked pose. The visible film follows
            // the original GPU-skinned hair all the way to camera rendering.
            renderer.sharedMaterials = originals;
            renderer.forceRenderingOff = true;
            var paintSlots = new bool[geometry.Painted.subMeshCount];
            for (int i = 0; i < paintSlots.Length; i++)
            {
                var material = originals[Math.Min(i, originals.Length - 1)];
                if (material != null && material.HasProperty(FluidId))
                {
                    // Indexed blocks take precedence over renderer-wide overrides.
                    source.GetPropertyBlock(block, i);
                    int slot = block.isEmpty ? -1 : i;
                    if (slot < 0) source.GetPropertyBlock(block);
                    if (!bindings.Any(b => b.slot == slot))
                        bindings.Add((slot, block.HasTexture(FluidId) ? block.GetTexture(FluidId) : material.GetTexture(FluidId),
                            block.HasVector(FluidST) ? block.GetVector(FluidST) : material.GetVector(FluidST)));
                }
                else paintSlots[i] = material != null;
            }
            Canvas = holder.AddComponent<FFCanvas>();
            Canvas.AutoInitialize = false;
            Canvas.InitializeAsync = false;
            Canvas.Resolution = nativeCanvas.Resolution;
            var surface = SurfaceDescriptor.Default();
            surface.Renderer = renderer;
            surface.UVSet = UVSet.UV0;
            var submesh = SurfaceDescriptor.SubmeshDescriptor.Default();
            submesh.SubmeshMask = -1;
            surface.SubmeshDescriptors.Clear();
            surface.SubmeshDescriptors.Add(submesh);
            // The interop bridge passes boxed reference-containing structs to
            // generic List<T>.Add as object pointers. Let System.Array unbox the
            // descriptor into a real native value-type array with write barriers.
            Canvas.SurfaceDescriptors = nativeCanvas.SurfaceDescriptors.GetRange(0, 1);
            new Il2CppSystem.Array(Canvas.SurfaceDescriptors._items.Pointer).SetValue(surface, 0);
            Canvas.TextureChannelDescriptors = nativeCanvas.TextureChannelDescriptors.GetRange(fluidChannel, 1);
            var clearChannel = Canvas.TextureChannelDescriptors[0];
            clearChannel.Initialization = TextureChannelDescriptor.InitializationMode.BLACK;
            new Il2CppSystem.Array(Canvas.TextureChannelDescriptors._items.Pointer).SetValue(clearChannel, 0);
            var gravity = holder.AddComponent<FFGravityMap>();
            gravity.Compressed = nativeGravity.Compressed;
            gravity.GravityUpdater = Copy(nativeGravity.GravityUpdater);
            gravity.UseNormalMaps = false;
            gravity.NoiseAmount = nativeGravity.NoiseAmount;
            gravity.NoiseScale = nativeGravity.NoiseScale;
            gravity.NoiseScrollAmount = nativeGravity.NoiseScrollAmount;
            gravity.NoiseScrollSpeed = nativeGravity.NoiseScrollSpeed;
            Effect = holder.AddComponent<FFEffects>();
            Effect.TextureChannelReference = nativeEffects.TextureChannelReference;
            Effect.EffectUpdater = Copy(nativeEffects.EffectUpdater);
            (nativeEvaporation, evaporation, nativeTimeout) = CanvasStore.BaseEvaporation(nativeEffects);
            Effect.UseTimeout = nativeTimeout;
            Effect.Timeout = nativeEffects.Timeout;
            Effect.UseEvaporation = nativeEvaporation;
            Effect.EvaporationAmount = evaporation;
            Effect.EvaporationMode = nativeEffects.EvaporationMode;
            Effect.UseSeamStitching = nativeEffects.UseSeamStitching;
            Effect.UseBlur = nativeEffects.UseBlur;
            Effect.BlurFactor = nativeEffects.BlurFactor;
            Effect.BlurMinimumFluid = nativeEffects.BlurMinimumFluid;
            Simulator = holder.AddComponent<FFSimulator>();
            Simulator.TextureChannelReference = nativeSim.TextureChannelReference;
            Simulator.FluidUpdater = Copy(nativeSim.FluidUpdater);
            Simulator.UseTimeout = nativeSim.UseTimeout;
            Simulator.Timeout = nativeSim.Timeout;
            Simulator.FluidRetainedFlat = nativeSim.FluidRetainedFlat;
            Simulator.FluidRetainedSteep = nativeSim.FluidRetainedSteep;
            Simulator.DoubleSimulationStep = nativeSim.DoubleSimulationStep;
            Simulator.InflowColorInfluence = nativeSim.InflowColorInfluence;
            holder.SetActive(true);
            gravity.Canvas = Canvas;
            Effect.GravityMap = gravity;
            Simulator.GravityMap = gravity;
            Canvas.Initialize();
            gravity.Initialize();
            Effect.Initialize();
            Simulator.Initialize();
            Texture = Canvas.TextureChannels[channel];
            film = new HairFilm(source, holder, paintSlots, Texture);
            Refresh();
        }
        catch { Dispose(); throw; }
    }

    private static Updater Copy(Updater updater) => new(updater.UpdateMode, updater.FixedUpdateInterval);
    internal void SetQueues(int depth, int color) => film.SetQueues(depth, color);

    internal bool BindLiveTexture()
    {
        if (Canvas == null || Canvas.TextureChannels == null ||
            !Canvas.TextureChannels.TryGetValue((TextureChannel)Effect.TextureChannelReference, out var live) ||
            live == null || !live.IsCreated()) return false;
        Texture = live;
        film.Bind(live);
        return true;
    }

    internal void Show(bool visible)
    {
        if (holder == null || holder.activeSelf == visible) return;
        if (!visible) RestoreBindings();
        holder.SetActive(visible);
    }
    internal void Refresh()
    {
        float multiplier = Plugin.Evaporation.Value;
        Effect.UseEvaporation = nativeEvaporation && multiplier > 0;
        Effect.EvaporationAmount = evaporation * multiplier;
        Effect.UseTimeout = nativeTimeout && multiplier == 1;
        film.Refresh();
        foreach (var b in bindings)
        {
            GetBlock(b.slot);
            if (block.GetTexture(FluidId) == film.Display) continue;
            block.SetTexture(FluidId, film.Display);
            block.SetVector(FluidST, new Vector4(1,1,0,0));
            SetBlock(b.slot);
        }
    }
    private void GetBlock(int slot) { if (slot < 0) source.GetPropertyBlock(block); else source.GetPropertyBlock(block, slot); }
    private void SetBlock(int slot) { if (slot < 0) source.SetPropertyBlock(block); else source.SetPropertyBlock(block, slot); }
    internal static Texture2D Blank()
    {
        if (blank != null) return blank;
        blank = new Texture2D(1, 1, TextureFormat.RGBA32, false) { name = "Empty fluid", hideFlags = HideFlags.DontUnloadUnusedAsset };
        blank.SetPixel(0, 0, Color.clear); blank.Apply(false, true); return blank;
    }
    private void RestoreBindings()
    {
        if (source != null && film?.Display != null)
            foreach (var b in bindings)
            {
                GetBlock(b.slot);
                if (block.GetTexture(FluidId) != film.Display) continue;
                block.SetTexture(FluidId, b.previous != null ? b.previous : Blank());
                block.SetVector(FluidST, b.transform);
                SetBlock(b.slot);
            }
    }
    public void Dispose()
    {
        RestoreBindings();
        bindings.Clear();
        film?.Dispose();
        if (holder != null)
        {
            if (Texture != null) TextureCopy.Unbind(Texture);
            if (Effect?.GravityMap?.flowTexture != null) TextureCopy.Unbind(Effect.GravityMap.flowTexture);
            holder.SetActive(false);
            if (Canvas != null && Canvas.Initialized) Canvas.Uninitialize(false);
            Object.Destroy(holder);
        }
    }
}
