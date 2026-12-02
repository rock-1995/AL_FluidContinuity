using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using UnityEngine;

namespace AL_FluidContinuity;

[BepInPlugin(Id, "AL Fluid Continuity", Version)]
[BepInDependency(PregnancyResidual.PluginId, BepInDependency.DependencyFlags.SoftDependency)]
public sealed class Plugin : BasePlugin
{
    public const string Id = "local.al.fluidcontinuity";
    private const string Version = "0.1.40";
    internal static ManualLogSource Logger = null!;
    internal static ConfigEntry<bool> Enabled = null!, Preserve = null!, Physics = null!, Leak = null!, Arousal = null!, Debug = null!;
    internal static ConfigEntry<float> Evaporation = null!, LeakMin = null!, LeakMax = null!, LeakChance = null!, ClothWet = null!, ClothTransparency = null!, Threshold = null!, ArousalInterval = null!;
    internal static ConfigEntry<int> NativeMaxParticles;
    internal static ConfigEntry<bool> ScaleByPregnancyResidual, ShareLeakageLimit;
    internal static ConfigEntry<bool> IncludeGameFlows, HairFlow;
    internal static ConfigEntry<float> HairOpacity, BodyTrailWidth, HairTrailWidth;
    internal static float BodyBrushScale => BodyTrailWidth.Value * .01f;
    internal static float HairBrushScale => HairTrailWidth.Value * .01f;
    internal static ConfigEntry<int> GameMaxParticles;
    internal static ConfigEntry<float> GameAmount, GameSpeed, GameLifetime, GameOffsetX, GameOffsetY, GameOffsetZ;
    internal static ConfigEntry<float> GroundLifetime, DripLifetime, NativeAmount, NativeSpeed, DripOffsetX, DripOffsetY, DripOffsetZ;
    internal static Vector3 DripOffset => new(DripOffsetX.Value, DripOffsetY.Value, DripOffsetZ.Value);
    internal static Vector3 GameOffset => new(GameOffsetX.Value, GameOffsetY.Value, GameOffsetZ.Value);
    internal static bool Active => Enabled.Value && !Runtime.Clearing && !MassageScope.Active;
    internal static bool ParticlesActive => Active && NativeSlime.Normal;
    internal static bool Keep => Active && Preserve.Value;
    public override void Load()
    {
        Logger = Log;
        Settings.Configure(Config);
        var harmony = new Harmony(Id);
        StaticStains.Install(Config, harmony);
        SlimeMaterial.Configure(Config);
        harmony.Patch(AccessTools.Method(typeof(Obi.ObiFluidRenderingPass), "UpdateFluidMaterial"),
            postfix: new HarmonyMethod(typeof(SlimeMaterial), nameof(SlimeMaterial.MaterialRebuilt)));
        CameraPour.Install(harmony);
        TrailPhysics.Install(Config, harmony);
        EmissionVariation.Install(Config, harmony);
        ParticleBudget.Install(harmony);
        MassageScope.Install(harmony);
        NativeHBoundary.Install();
        GameEmission.Install();
        Patches.Install(harmony);
        AddComponent<Runner>();
        Log.LogInfo("AL Fluid Continuity " + Version + " loaded.");
    }
    internal static void Trace(string message) { if (Debug.Value) Logger.LogInfo(message); }
    internal static readonly HashSet<string> Warnings = new();
    internal static void Error(string context, Exception ex) { if (Warnings.Add(context)) Logger.LogError(context + ": " + ex); }
}

public sealed class Runner : MonoBehaviour
{
    public Runner(IntPtr ptr) : base(ptr) { }
    private readonly UnityEngine.Events.UnityAction drawLiquid = (Action)(() => {
        try { AdhesionSolver.Draw(); } catch (Exception e) { Plugin.Error("Adhesion display", e); }
    });
    private void Awake() { Runtime.Root = transform; Application.add_onBeforeRender(drawLiquid); }
    private void LateUpdate() { try { Runtime.Tick(); } catch (Exception ex) { Plugin.Error("Runtime", ex); } }
    private void OnDestroy() { Application.remove_onBeforeRender(drawLiquid); Runtime.Clear("plugin shutdown"); }
}
