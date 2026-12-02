using BepInEx.Configuration;
using Obi;
using UnityEngine;
using UnityEngine.Rendering;

namespace AL_FluidContinuity;

internal static class SlimeMaterial
{
    private static readonly Dictionary<IntPtr, ObiFluidRenderingPass> passes = new();
    private static readonly Dictionary<IntPtr, ShadowCastingMode> shadows = new();
    private static readonly Dictionary<IntPtr, bool> receivers = new();
    private static Material film;
    private static Material particle;
    private static Shader reflectionShader;
    internal static ConfigEntry<float> Transparency, HighlightStrength, MirrorStrength;
    internal static ConfigEntry<bool> Mirror, OriginalAppearance;
    private static readonly string[] depthPasses = { "DepthOnly", "DepthNormalsOnly", "MotionVectors" };

    internal static void Configure(ConfigFile config)
    {
        Transparency.SettingChanged += MaterialSettingChanged;
        HighlightStrength.SettingChanged += MaterialSettingChanged;
        Mirror.SettingChanged += MaterialSettingChanged;
        MirrorStrength.SettingChanged += OrdinaryAppearanceChanged;
        OriginalAppearance.SettingChanged += OrdinaryAppearanceChanged;
    }
    private static void MaterialSettingChanged(object sender, EventArgs args) => SetEnabled(Plugin.Active);

    private static void OrdinaryAppearanceChanged(object sender, EventArgs args)
    {
        foreach (var pass in passes.Values.ToArray())
            if (NativeSlime.FromOrdinaryPool(pass)) Apply(pass, Plugin.Active);
    }

    // Only explicitly registered native sources are eligible. Shared shader
    // or material names do not identify a fluid source.
    internal static bool Matches(ObiFluidRenderingPass pass) =>
        NativeSlime.Contains(pass);

    internal static ObiFluidRenderingPass CopyNativePass(ObiFluidRenderingPass source)
    {
        var copy = UnityEngine.Object.Instantiate(source);
        copy.name = source.name + " (native camera pour)";
        copy.hideFlags = HideFlags.HideAndDontSave;
        // The serialized recipe and custom material are native. Runtime
        // materials and renderer membership belong to each pass separately.
        copy._fluidMaterial_k__BackingField = null;
        copy._underwaterMaterial_k__BackingField = null;
        copy.renderers = new RendererSet<ObiFluidSurfaceMesher>();
        var render = copy.renderParameters;
        if (shadows.TryGetValue(source.Pointer, out var original)) render.shadowCastingMode = original;
        if (receivers.TryGetValue(source.Pointer, out var receive)) render.receiveShadows = receive;
        copy.renderParameters = render;
        return copy;
    }

    internal static void Observe(ObiFluidRenderingPass pass)
    {
        if (MassageScope.Active || !Matches(pass)) return;
        if (passes.TryGetValue(pass.Pointer, out var previous) && previous == null)
        { shadows.Remove(pass.Pointer); receivers.Remove(pass.Pointer); }
        if (!passes.ContainsKey(pass.Pointer))
            foreach (var old in passes.Where(x => x.Value == null).Select(x => x.Key).ToArray()) { passes.Remove(old); shadows.Remove(old); receivers.Remove(old); }
        passes[pass.Pointer] = pass;
        if (!shadows.ContainsKey(pass.Pointer)) shadows[pass.Pointer] = pass.renderParameters.shadowCastingMode;
        if (!receivers.ContainsKey(pass.Pointer)) receivers[pass.Pointer] = pass.renderParameters.receiveShadows;
        Apply(pass, Plugin.Active);
    }

    private static Material Highlight()
    {
        if (film == null) film = new Material(FluidShader.Load("slimehighlight")) { hideFlags = HideFlags.HideAndDontSave };
        return film;
    }

    private static Material Particle()
    {
        if (particle == null) particle = new Material(FluidShader.Load("particlefluid")) { hideFlags = HideFlags.HideAndDontSave };
        return particle;
    }

    private static void Apply(ObiFluidRenderingPass pass, bool enabled)
    {
        enabled &= NativeSlime.Normal;
        var render = pass.renderParameters;
        render.shadowCastingMode = enabled ? ShadowCastingMode.On : shadows.GetValueOrDefault(pass.Pointer);
        render.receiveShadows = enabled || receivers.GetValueOrDefault(pass.Pointer);
        pass.renderParameters = render;
        var material = pass.fluidMaterial;
        var source = pass.customFluidMaterial;
        if (material == null || source == null || material == source) return;
        bool ordinaryPool = NativeSlime.FromOrdinaryPool(pass);
        bool original = enabled && ordinaryPool && OriginalAppearance.Value;
        bool particleStyle = enabled && ordinaryPool && !original;
        bool mirror = enabled && (original || Mirror.Value);
        var target = particleStyle ? Particle() : enabled && !mirror ? Highlight() : source;
        if (mirror && !particleStyle && reflectionShader == null) reflectionShader = FluidShader.Load("slimereflection");
        var shader = mirror && !particleStyle ? reflectionShader : target.shader;
        if (material.shader != shader)
        {
            material.shader = shader;
            material.CopyPropertiesFromMaterial(target);
            material.SetOverrideTag("RenderType", enabled ? "Transparent" : source.GetTag("RenderType", false));
            material.renderQueue = source.renderQueue;
            foreach (var name in depthPasses)
                material.SetShaderPassEnabled(name, !enabled && source.GetShaderPassEnabled(name));
        }
        if (enabled)
        {
            var tint = source.GetColor("_FluidColor");
            tint.a *= 1f - Transparency.Value / 100f;
            if (particleStyle) tint = new Color(1f, 1f, 1f, tint.a);
            material.SetColor("_BaseColor", tint);
            if (particleStyle)
            {
                material.SetFloat("_HighlightStrength", HighlightStrength.Value);
                material.SetFloat("_ParticleReflection", mirror ? MirrorStrength.Value / 100f : 0f);
                material.SetFloat("_ParticleRefraction", source.GetFloat("_RefractLength"));
            }
            else if (mirror)
            {
                material.SetColor("_FluidColor", tint);
                float shine = .36f * HighlightStrength.Value;
                if (original)
                {
                    // The 0.1.35 mirror path at full strength preserves the
                    // native scene sample, distortion and rim lighting.
                    material.SetFloat("_RefractLength", source.GetFloat("_RefractLength"));
                    material.SetFloat("_FluidRimlightPower", source.GetFloat("_FluidRimlightPower"));
                    material.SetFloat("_FluidReflectionFade", 0f);
                }
                material.SetFloat("_FluidHighlightPower", shine);
            }
            else
            {
                material.SetFloat("_HighlightStrength", HighlightStrength.Value);
            }
        }
    }

    internal static void SetEnabled(bool enabled)
    {
        foreach (var pair in passes.ToArray())
            if (pair.Value != null) Apply(pair.Value, enabled);
            else { passes.Remove(pair.Key); shadows.Remove(pair.Key); receivers.Remove(pair.Key); }
    }

    internal static void MaterialRebuilt(ObiFluidRenderingPass __instance) => Observe(__instance);
}
