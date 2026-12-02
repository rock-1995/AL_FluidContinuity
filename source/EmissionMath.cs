using System.Numerics;

namespace AL_FluidContinuity;

internal static class EmissionMath
{
    // Uniform solid-angle sampling avoids clustering at the edge of the cone.
    internal static Vector3 Vary(Vector3 velocity, float degrees, float percent, float cone, float azimuth, float speed)
    {
        if (degrees == 0 && percent == 0) return velocity;
        float factor = 1 + (2 * speed - 1) * percent * .01f;
        if (degrees == 0) return velocity * factor;
        float length = velocity.Length();
        if (length == 0) return velocity;
        var direction = velocity / length;
        if (degrees > 0)
        {
            float cos = 1 - cone * (1 - MathF.Cos(degrees * MathF.PI / 180));
            float sin = MathF.Sqrt(MathF.Max(0, 1 - cos * cos));
            float phi = azimuth * (2 * MathF.PI);
            var tangent = Vector3.Normalize(Vector3.Cross(
                MathF.Abs(direction.Z) < .9f ? Vector3.UnitZ : Vector3.UnitY, direction));
            var bitangent = Vector3.Cross(direction, tangent);
            direction = direction * cos + (tangent * MathF.Cos(phi) + bitangent * MathF.Sin(phi)) * sin;
        }
        return direction * (length * factor);
    }
}
