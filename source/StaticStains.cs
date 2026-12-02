using BepInEx.Configuration;
using Character;
using HarmonyLib;
using UnityEngine;
using Liquid = Character.HumanShader.Define.Liquid;

namespace AL_FluidContinuity;

internal static class StaticStains
{
    internal static ConfigEntry<bool> Show;
    private static int[] levelIds;
    internal static bool Hidden => Plugin.Active && !Show.Value;

    internal static void Install(ConfigFile config, Harmony harmony)
    {
        levelIds = Enumerable.Range(0, 5).Select(Liquid.GetID).ToArray();
        StaticStainEvents.Install(harmony);
        foreach (var args in new[] { Type.EmptyTypes, new[] { typeof(int) } })
        {
            harmony.Patch(AccessTools.Method(typeof(HumanFace), nameof(HumanFace.UpdateSiru), args),
                postfix: new HarmonyMethod(typeof(StaticStains), nameof(FaceUpdated)));
            harmony.Patch(AccessTools.Method(typeof(HumanBody), nameof(HumanBody.UpdateSiru), args),
                postfix: new HarmonyMethod(typeof(StaticStains), nameof(BodyUpdated)));
        }
        harmony.Patch(AccessTools.Method(typeof(CmpClothes), nameof(CmpClothes.SetValue),
                new[] { typeof(Renderer), typeof(int), typeof(float) }),
            prefix: new HarmonyMethod(typeof(StaticStains), nameof(ClothingValue)));
        Show.SettingChanged += Refresh;
        Plugin.Enabled.SettingChanged += Refresh;
        Refresh(null, EventArgs.Empty);
    }

    // Keep the real property ID: CmpClothes checks HasProperty before writing.
    // Redirecting to a nonexistent ID skipped the write and left cached stains.
    private static void ClothingValue(int __1, ref float __2)
    {
        if (Hidden && Array.IndexOf(levelIds, __1) >= 0) __2 = 0;
    }

    private static void FaceUpdated(HumanFace __instance)
    { if (Hidden) __instance.customMatFace?.SetFloat(levelIds[0], 0); }

    private static void BodyUpdated(HumanBody __instance)
    { if (Hidden) foreach (int part in Human.Define.BodySiruParts) __instance.SetRenderMaterials(levelIds[part], 0); }

    internal static void ApplyHidden(Human human)
    {
        if (!Hidden || !Runtime.Alive(human) || human.IsReloading) return;
        human.Face?.customMatFace?.SetFloat(levelIds[0], 0);
        foreach (int part in Human.Define.BodySiruParts)
        {
            human.Body?.SetRenderMaterials(levelIds[part], 0);
            human.Cloth?.SetRenderMaterials(levelIds[part], 0);
        }
    }

    private static void Refresh(object sender, EventArgs args)
    {
        var humans = Human._list;
        if (humans == null) return;
        for (int i = 0; i < humans.Count; i++)
        {
            var human = humans[i];
            if (!Runtime.Alive(human) || human.FileStatus == null) continue;
            if (Hidden)
                ApplyHidden(human);
            else
            {
                human.Face?.UpdateSiru();
                human.Body?.UpdateSiru();
                foreach (int part in Human.Define.BodySiruParts) human.Cloth?.UpdateSiru(part);
            }
        }
    }

    internal static void Refresh() => Refresh(null, EventArgs.Empty);
}
