using System.Reflection;
using System.Runtime.InteropServices;
using AL.H;
using AL.H.List;
using BepInEx.Unity.IL2CPP.Hook;
using Character;
using UnityEngine;

namespace AL_FluidContinuity;

internal static class GameEmission
{
    // Windows x64 passes Nullable<float> as eight bytes in one register. Preserve
    // both the HasValue flag and the original actor-height bits across the hook.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PlayCall(IntPtr ctrl, ulong height, IntPtr method);
    private static readonly PlayCall Entry = Play;
    private static PlayCall original;
    private static INativeDetour hook;

    internal static void Install()
    {
        var field = typeof(ObiEmitterCtrl).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(f => f.Name.StartsWith("NativeMethodInfoPtr_Play_", StringComparison.Ordinal));
        hook = INativeDetour.CreateAndApply(Marshal.ReadIntPtr((IntPtr)field.GetValue(null)), Entry, out original);
    }

    private static void Play(IntPtr pointer, ulong height, IntPtr method)
    {
        try
        {
            if (Plugin.ParticlesActive)
            {
                var source = new ObiEmitterCtrl(pointer);
                if (NativeSlime.Contains(source)) WearSurfaces.Watch(source);
                if (Plugin.IncludeGameFlows.Value && source._scene != null && NativeSlime.Contains(source) && Find(source, out var owner, out var route, out var recipe))
                {
                    if (Plugin.GameAmount.Value == 0) return;
                    PhysicalDrips.PlayGame(Runtime.Register(owner), route, source, recipe,
                        ctrl => original(ctrl.Pointer, height, method));
                    return;
                }
            }
        }
        catch (Exception ex) { Plugin.Error("Game physical flow", ex); }
        original(pointer, height, method);
    }

    private static bool Find(ObiEmitterCtrl source, out Human owner, out int route, out SiruObiInfo recipe)
    {
        owner = null; route = 0; recipe = null;
        var groups = ObiFluid.Instance?._objFluidCtrls;
        if (groups == null) return false;
        foreach (var pair in groups)
        {
            var group = pair.Value;
            var ctrls = group?.Ctrls;
            if (ctrls == null || group.Infos == null) continue;
            for (int slot = 0; slot < Math.Min(2, ctrls.Length); slot++)
            {
                if (ctrls[slot]?.Pointer != source.Pointer || !group.Infos.TryGetValue(slot, out recipe) || recipe?.Info == null) continue;
                if (recipe.ShootInfos != null && recipe.ShootInfos.Any(s => s.Inside))
                {
                    owner = pair.Key; route = slot; return true;
                }
                // Both native male outside patterns use slot zero; the separate
                // recipient mouth-return effect is slot two.
                if (slot == 0 && recipe.Info.Param.EmitterPtn.Asset?.Contains("_soto_") == true)
                {
                    owner = Receiver(source, pair.Key);
                    return true;
                }
            }
        }
        return false;
    }

    private static Human Receiver(ObiEmitterCtrl source, Human sender)
    {
        var scene = source._scene;
        var cast = scene.Controller?._actors ?? scene.Actors;
        Human best = sender;
        float distance = float.PositiveInfinity;
        if (cast == null) return best;
        foreach (var actor in cast)
        {
            if (actor == null || actor.ActorType != HScene.ActorType.Receivers || !actor.Active ||
                !Runtime.Alive(actor.Human) || actor.Human.Pointer == sender.Pointer) continue;
            float d = (source._parent.position - actor.Human.Component.transform.position).sqrMagnitude;
            if (d < distance) { best = actor.Human; distance = d; }
        }
        return best;
    }
}
