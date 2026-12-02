using System.Runtime.InteropServices;
using Character;
using Il2CppInterop.Runtime;

namespace AL_FluidContinuity;

internal static class WaterScope
{
    // The game sets this nullable even when the outfit has no pieces marked to
    // hide. Read the field directly because IL2CPP boxes nullable values as enums.
    [StructLayout(LayoutKind.Explicit, Size = 8)]
    private struct HideCategory
    {
        [FieldOffset(0)] internal byte HasValue;
        [FieldOffset(4)] internal HumanCloth.HideCategory Value;
    }

    private static readonly IntPtr categoryField =
        IL2CPP.GetIl2CppField(Il2CppClassPointerStore<HumanCloth.HideStateSetting>.NativeClassPtr, "_category");

    internal static unsafe void Observe(PersonState person)
    {
        var state = person.Human.Cloth?._hideStateSetting;
        HideCategory category = default;
        if (state != null) IL2CPP.il2cpp_field_get_value(state.Pointer, categoryField, &category);
        bool underwater = category.HasValue != 0 && category.Value == HumanCloth.HideCategory.Underwater;
        if (underwater && !person.InWater) Runtime.WashCharacter(person.Human, "entered water");
        person.InWater = underwater;
    }
}
