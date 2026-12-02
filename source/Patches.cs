using System.Reflection;
using AL.H;
using AL.User;
using Character;
using FluidFlow;
using HarmonyLib;
using Parts = Character.HumanCloth.Define.TransparencyParts;
using NativeDecal = AL.H.FFDecalProc;

namespace AL_FluidContinuity;

internal static class Patches
{
    internal static void Install(Harmony h)
    {
        void Hook(Type type, string method, string before = null, string after = null, Type[] args = null)
        {
            var original = AccessTools.Method(type, method, args) ?? throw new MissingMethodException(type.FullName, method);
            h.Patch(original, before == null ? null : new HarmonyMethod(typeof(Patches), before), after == null ? null : new HarmonyMethod(typeof(Patches), after));
        }
        // The two H task boundaries are installed by NativeHBoundary. The installed
        // Harmony IL2CPP bridge mis-boxes their 8-byte CancellationToken argument.
        Hook(typeof(AL.H.FluidFlowManager), nameof(AL.H.FluidFlowManager.Initialize), nameof(FluidInitializing));
        Hook(typeof(NativeDecal), nameof(NativeDecal.ClearCanvas), after: nameof(FluidCanvasListReady));
        Hook(typeof(AL.H.UI.Option), nameof(AL.H.UI.Option.Initialize), after: nameof(OptionsReady));
        Hook(typeof(Counter), nameof(Counter.Add), after: nameof(CounterAfter));
        Hook(typeof(Human), nameof(Human.ChangeWet), nameof(Wet));
        Hook(typeof(Human), nameof(Human.ChangeSweat), nameof(Sweat));
        Hook(typeof(Human), nameof(Human.SetSiruFlags), nameof(Stain));
        Hook(typeof(HumanCloth), nameof(HumanCloth.ChangeWet), nameof(ClothWet));
        Hook(typeof(HumanCloth), nameof(HumanCloth.ChangeTransparency), nameof(Transparency));
        Hook(typeof(NativeDecal), nameof(NativeDecal.Clear), nameof(DecalClear));
        Hook(typeof(FFCanvas), nameof(FFCanvas.ReleaseTextures), nameof(CanvasRelease));
        // Uninitialize calls ReleaseTextures before clearing Initialized. Hook only the latter.
        Hook(typeof(FFCanvas), nameof(FFCanvas.InitializeTextureChannels), nameof(CanvasBeforeInitialize), nameof(CanvasInitialize));
        Hook(typeof(FFEffects), nameof(FFEffects.UpdateEffects), nameof(Effect));
        Hook(typeof(AL.PropertyData), nameof(AL.PropertyData.SetFFParamter), nameof(ParametersBefore), nameof(ParametersAfter));
        Hook(typeof(ObiEmitterCtrl), nameof(ObiEmitterCtrl.StopEmitter), nameof(StopEmitter));
        Hook(typeof(ObiEmitterCtrl), nameof(ObiEmitterCtrl.Stop), nameof(GameStop));
        Hook(typeof(ObiEmitterCtrl), nameof(ObiEmitterCtrl.Dispose), nameof(DisposeEmitter));
        Hook(typeof(HActor), nameof(HActor.Dispose), nameof(ActorDisposing), nameof(ActorDisposed));
        Hook(typeof(HScene), nameof(HScene.SetPosAndRot), after: nameof(Placed));
        Hook(typeof(Manager.Game), nameof(Manager.Game.ReturnTitleForget), nameof(Title));
    }
    private static void FluidInitializing() => Runtime.LoadStage("native fluid initialization entered");
    private static void FluidCanvasListReady() => Runtime.LoadStage("native decal instance wait passed");
    private static void OptionsReady() => Runtime.LoadStage("native H options initialized");
    private static void Title() { try { Runtime.Clear("title", false); Runtime.Transition.Reset(); } catch (Exception ex) { Plugin.Error("Title", ex); } }
    private static void CounterAfter(Counter __instance, Counter.Target target, Counter.Kind kind) { try { Runtime.Inside(__instance, target, kind); } catch (Exception ex) { Plugin.Error("Inside event", ex); } }
    private static void Wet(Human __instance, ref float value)
    {
        if (!Plugin.Keep) return;
        var p = Runtime.Register(__instance);
        if (!p.InWater) p.Wet = value = Math.Max(p.Wet, Math.Max(__instance.FileStatus.wetRate, value));
    }
    private static void Sweat(Human __instance, ref float value)
    {
        if (!Plugin.Keep) return;
        var p = Runtime.Register(__instance);
        if (!p.InWater) p.Sweat = value = Math.Max(p.Sweat, Math.Max(__instance.FileStatus.sweatRate, value));
    }
    private static void Stain(Human __instance, Human.Define.SiruParts parts, ref Human.SiruLv siruLv)
    {
        if (!Plugin.Keep) return;
        var p = Runtime.Register(__instance);
        if (p.InWater) return;
        int i = (int)parts;
        p.Stains[i] = (byte)Math.Max(p.Stains[i], Math.Max(__instance.FileStatus.siruLv[i], (byte)siruLv));
        siruLv = (Human.SiruLv)p.Stains[i];
    }
    private static void ClothWet(HumanCloth __instance, Parts parts, ref float value)
    {
        if (!Plugin.Keep) return;
        var human = __instance._human; var p = Runtime.Register(human);
        if (p.InWater) return;
        int i = (int)parts;
        p.ClothWets[i] = value = Math.Max(p.ClothWets[i], Math.Max(human.FileStatus.ClothWets[i], value));
    }
    private static void Transparency(HumanCloth __instance, Parts parts, ref float value)
    {
        if (!Plugin.Keep) return;
        var human = __instance._human; var p = Runtime.Register(human);
        if (p.InWater) return;
        int i = (int)parts;
        p.Transparencies[i] = value = Math.Max(p.Transparencies[i], Math.Max(human.FileStatus.ClothTransparencies[i], value));
    }
    private static bool DecalClear(NativeDecal __instance)
    {
        if (!Plugin.Keep) return true;
        try
        {
            if (Runtime.Ending && Plugin.Debug.Value) Plugin.Trace("H end: native decal clear begin.");
            var list = __instance._canvas;
            if (list == null) return true;
            for (int i = 0; i < list.Count; i++) if (list[i] != null && !CanvasStore.Owns(list[i])) list[i].InitializeTextureChannels();
            if (Runtime.Ending && Plugin.Debug.Value) Plugin.Trace("H end: native decal clear complete; tracked canvases retained.");
            return false;
        }
        catch (Exception ex) { Plugin.Error("Native decal clear", ex); return true; }
    }
    private static void CanvasRelease(FFCanvas __instance) { try { CanvasStore.CaptureBeforeRelease(__instance); } catch (Exception ex) { Plugin.Error("Canvas snapshot", ex); } }
    private static void CanvasInitialize(FFCanvas __instance) { try { CanvasStore.AfterInitialize(__instance); } catch (Exception ex) { Plugin.Error("Canvas restore", ex); } }
    private static void CanvasBeforeInitialize(FFCanvas __instance) { try { CanvasStore.BeforeInitialize(__instance); } catch (Exception ex) { Plugin.Error("Canvas before clear", ex); } }
    private static void Effect(FFEffects __instance) { try { CanvasStore.ApplyEffect(__instance); } catch (Exception ex) { Plugin.Error("Evaporation", ex); } }
    private static void ParametersBefore(Human human) { try { CanvasStore.BeforeNativeParameters(human); } catch (Exception ex) { Plugin.Error("Native parameters before", ex); } }
    private static void ParametersAfter(Human human) { try { CanvasStore.AfterNativeParameters(human); } catch (Exception ex) { Plugin.Error("Native parameters after", ex); } }
    private static bool StopEmitter(ObiEmitterCtrl __instance) { try { return !PhysicsCarry.Stop(__instance); } catch (Exception ex) { Plugin.Error("StopEmitter", ex); return true; } }
    private static void GameStop(ObiEmitterCtrl __instance) { try { PhysicalDrips.GameStopped(__instance); } catch (Exception ex) { Plugin.Error("Game flow stop", ex); } }
    private static bool DisposeEmitter(ObiEmitterCtrl __instance)
    {
        try
        {
            PhysicalDrips.ForgetConfiguration(__instance);
            PhysicalDrips.GameStopped(__instance);
            if (PhysicsCarry.DeferDispose(__instance)) return false;
            // A native pool can rent this emitter to an unmodified game route next.
            ParticleBudget.Unbind(__instance);
            return true;
        }
        catch (Exception ex) { Plugin.Error("DisposeEmitter", ex); return true; }
    }
    private static void ActorDisposing() { if (Runtime.Ending && Plugin.Debug.Value) Plugin.Trace("H end: native actor disposal begin."); }
    private static void ActorDisposed(HActor __instance)
    {
        try
        {
            if (!Runtime.Ending) return;
            if (Plugin.Debug.Value) Plugin.Trace("H end: native actor disposal complete.");
            PhysicsCarry.QueueMove(__instance.Human);
        }
        catch (Exception ex) { Plugin.Error("Actor relocation", ex); }
    }
    private static void Placed() { try { PhysicsCarry.QueueSceneMoves(); } catch (Exception ex) { Plugin.Error("H placement", ex); } }
}
