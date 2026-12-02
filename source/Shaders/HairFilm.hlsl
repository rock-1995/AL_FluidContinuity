float4 PrepareFilm(float4 film, float opacity)
{
    // Overlapping drops routinely exceed 1 in the native floating-point map.
    // Compress that range continuously, retaining the profile of a thick drop.
    float thickness = log2(1.0 + max(0.0, film.a));
    float height = thickness / (1.0 + thickness);
    return float4(saturate(film.rgb), height * opacity);
}

float3 FilmUnit(float3 v)
{
    return v * rsqrt(max(dot(v, v), 1.e-16));
}

float4 FilmColor(Texture2D map, SamplerState mapSampler, float2 uv, float3 world, float3 normal,
                 float3 camera, float3 light, float3 lightColor, float4 tint)
{
    float4 film = map.Sample(mapSampler, uv);
    float2 ux = ddx(uv), uy = ddy(uv);
    float3 px = ddx(world), py = ddy(world);
    uint width, height;
    map.GetDimensions(width, height);
    float2 texel = 1.0 / float2(width, height);
    float invOpacity = rcp(max(tint.a, 0.00001));
    float h = saturate(film.a * invOpacity);
    // Measure the meniscus on both sides, at the same filtered mip level.
    float du = map.SampleGrad(mapSampler, uv + float2(texel.x, 0), ux, uy).a
             - map.SampleGrad(mapSampler, uv - float2(texel.x, 0), ux, uy).a;
    float dv = map.SampleGrad(mapSampler, uv + float2(0, texel.y), ux, uy).a
             - map.SampleGrad(mapSampler, uv - float2(0, texel.y), ux, uy).a;
    float2 slope = float2(du, dv) * (0.5 * invOpacity);
    clip(film.a - (1.0 / 2048.0));

    float3 n = FilmUnit(normal);
    float handedness = sign(ux.x * uy.y - ux.y * uy.x);
    float3 tu = (px * uy.y - py * ux.y) * handedness;
    float3 tv = (py * ux.x - px * uy.x) * handedness;
    float3 tangent = FilmUnit(tu - n * dot(n, tu));
    float3 bitangent = FilmUnit(tv - n * dot(n, tv));
    float3 wetNormal = FilmUnit(n - 6.0 * (slope.x * tangent + slope.y * bitangent));
    float3 view = FilmUnit(camera - world);
    float3 l = FilmUnit(light);
    float nl = saturate(dot(wetNormal, l));
    float nh = saturate(dot(wetNormal, FilmUnit(view + l)));
    float edge = saturate(length(slope) * 5.0);
    float fresnel = pow(1.0 - saturate(dot(wetNormal, view)), 5.0);
    float litSlope = max(0.0, nl - saturate(dot(n, l)));
    float reflection = (0.12 + 1.10 * edge) * pow(nh, 40.0) + 0.06 * pow(nh, 10.0)
                     + 1.65 * litSlope + 0.32 * fresnel * nl;
    float3 body = film.rgb * tint.rgb * (0.012 + 0.09 * h * h) * (0.45 + 0.55 * nl);
    float3 radiance = body + min(max(lightColor, 0.0), 2.0) * reflection;
    float coverage = saturate(h * (2.0 - h) + 0.24 * edge * saturate(reflection));
    return float4(radiance, tint.a * coverage);
}
