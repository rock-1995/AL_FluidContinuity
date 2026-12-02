// MainShadow and the shadow-map bindings come from SlimeHighlight.hlsl.
Texture2D sceneColor : register(t1);
SamplerState sceneSampler : register(s2);
cbuffer Globals : register(b0) {
    float4 screenSize : packoffset(c3);
    float4 mainLight : packoffset(c5);
    float4 mainColor : packoffset(c6);
    float3 eye : packoffset(c25);
};
cbuffer UnityPerMaterial : register(b5) {
    float4 fluidColor : packoffset(c3);
    float highlightStrength : packoffset(c6.y);
    float reflectionStrength : packoffset(c6.z);
    float refractionLength : packoffset(c6.w);
};

// Keep the full donor vertex output layout, including unused varyings.
// D3D12 validates stage linkage: SV_Position is register 5, not register 3.
struct ParticleInput {
    float2 uv : TEXCOORD0;
    float fog : TEXCOORD5;
    float3 world : TEXCOORD1;
    float3 normal : TEXCOORD2;
    float4 shadow : TEXCOORD6;
    float3 vertexLight : TEXCOORD8;
    float4 pixel : SV_Position;
};

float4 main(ParticleInput input) : SV_Target
{
    float3 world = input.world;
    float3 normal = input.normal;
    float4 pixel = input.pixel;
    float3 n = normal;
    if (dot(n, n) < 1.e-8) n = cross(ddy(world), ddx(world));
    n *= rsqrt(max(dot(n, n), 1.e-12));
    float3 v = eye - world;
    v *= rsqrt(max(dot(v, v), 1.e-12));
    if (dot(n, v) < 0) n = -n;
    float3 l = mainLight.xyz - mainLight.w * world;
    l *= rsqrt(max(dot(l, l), 1.e-12));
    float3 h = l + v;
    h *= rsqrt(max(dot(h, h), 1.e-12));

    float direct = saturate(dot(n, l)) * MainShadow(world, eye);
    // Keep an illuminated white body even in shadow. Only direct light and
    // specular are occluded; an opaque shadow must not erase the ambient body.
    float3 body = fluidColor.rgb * (.60 + .25 * direct * mainColor.rgb);

    if (reflectionStrength > 0) {
        // Use the game's existing opaque scene image. Reflecting/refracting
        // the scene is a separate contribution from the light's highlight.
        float2 sampleUV = saturate(pixel.xy / screenSize.xy +
                                  n.xy * refractionLength * reflectionStrength);
        float3 reflected = max(0, sceneColor.Sample(sceneSampler, sampleUV).rgb);
        float fresnel = pow(1 - saturate(dot(n, v)), 5);
        body = lerp(body, reflected, reflectionStrength * (.18 + .32 * fresnel));
    }
    float nh = saturate(dot(n, h));
    float glint = .36 * highlightStrength * direct *
                  (.65 * pow(nh, 72) + .35 * pow(nh, 20));
    return float4(body + glint * mainColor.rgb, fluidColor.a);
}
