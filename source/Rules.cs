namespace AL_FluidContinuity;

// Pure scheduling/event rules shared with the executable regression tests.
internal static class Rules
{
    internal static double NextDelay(double min, double max, double sample) => Math.Min(min, max) + Math.Abs(max - min) * sample;
    internal static bool ShouldDrip(float chance, float scale, double sample) => sample < (double)chance * scale;
    internal static bool IsInsideEvent(int target, int kind) => (target & 1) != 0 && (kind & 512) != 0;
    internal static bool IsAnal(int kind, bool nativeAnal) => (kind & 8) != 0 || nativeAnal;
    internal static float Retain(float oldValue, float newValue) => Math.Max(oldValue, newValue);
    internal static bool TimeAdvanced(int oldZone, int newZone, int steps) => steps > 0 || oldZone != newZone;
}
