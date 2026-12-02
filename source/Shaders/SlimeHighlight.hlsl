// Match the game's URP/Lit fragment layout, including its LightShadows buffer.
// The native parameter blob binds these globals even on transparent surfaces.
Texture2D<float> mainShadowMap : register(t3);
SamplerComparisonState shadowSampler : register(s3);
cbuffer LightShadows : register(b6) {
    column_major float4x4 worldToShadow[5] : packoffset(c0);
    float4 cascadeSpheres[4] : packoffset(c20);
    float4 cascadeRadiiSquared : packoffset(c24);
    float4 shadowParams : packoffset(c27);
};

float MainShadow(float3 position, float3 eye)
{
    if (shadowParams.x <= 0) return 1;
    uint cascade = 0;
    if (cascadeRadiiSquared.x > 0) {
        float4 distanceSquared;
        [unroll] for (uint i = 0; i < 4; i++) {
            float3 offset = position - cascadeSpheres[i].xyz;
            distanceSquared[i] = dot(offset, offset);
        }
        float4 inside = float4(distanceSquared < cascadeRadiiSquared);
        inside.yzw = saturate(inside.yzw - inside.xyz);
        cascade = (uint)(4 - dot(inside, float4(4, 3, 2, 1)));
    }
    float3 coord = mul(worldToShadow[cascade], float4(position, 1)).xyz;
    if (coord.z <= 0 || coord.z >= 1) return 1;
    float visibility;
    if (shadowParams.y > 0) {
        uint width, height; mainShadowMap.GetDimensions(width, height);
        float2 texel = .5 / float2(max(width, 1), max(height, 1));
        visibility = .25 * (
            mainShadowMap.SampleCmpLevelZero(shadowSampler, coord.xy + texel * float2(-1,-1), coord.z) +
            mainShadowMap.SampleCmpLevelZero(shadowSampler, coord.xy + texel * float2(-1, 1), coord.z) +
            mainShadowMap.SampleCmpLevelZero(shadowSampler, coord.xy + texel * float2( 1,-1), coord.z) +
            mainShadowMap.SampleCmpLevelZero(shadowSampler, coord.xy + texel * float2( 1, 1), coord.z));
    } else visibility = mainShadowMap.SampleCmpLevelZero(shadowSampler, coord.xy, coord.z);
    visibility = lerp(1, visibility, shadowParams.x);
    float3 view = position - eye;
    float fade = saturate(dot(view, view) * shadowParams.z + shadowParams.w);
    return lerp(visibility, 1, fade);
}

float4 SlimeHighlight(float3 position, float3 normal, float3 eye, float4 lightPosition, float3 lightColor, float4 tint, float strength, float shadeFloor)
{
    if (dot(normal, normal) < 1.e-8) normal = cross(ddy(position), ddx(position));
    float3 n = normal * rsqrt(max(dot(normal, normal), 1.e-12));
    float3 light = lightPosition.xyz - lightPosition.w * position;
    float3 l = light * rsqrt(max(dot(light, light), 1.e-12));
    float3 view = eye - position;
    float3 v = view * rsqrt(max(dot(view, view), 1.e-12));
    if (dot(n, v) < 0) n = -n;
    float3 halfVector = l + v;
    float3 h = halfVector * rsqrt(max(dot(halfVector, halfVector), 1.e-12));
    float shadow = MainShadow(position, eye);
    float diffuse = saturate(dot(n, l)) * shadow;
    float highlight = strength * .36 * diffuse * pow(saturate(dot(n, h)), 28);
    return float4(tint.rgb * (shadeFloor + (1 - shadeFloor) * diffuse * lightColor) + highlight * lightColor, tint.a);
}
