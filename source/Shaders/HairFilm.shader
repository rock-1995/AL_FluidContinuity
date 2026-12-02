Shader "AL Fluid Continuity/Hair Film"
{
    Properties
    {
        _BaseMap ("Liquid", 2D) = "black" {}
        _BaseColor ("Film", Color) = (1,1,1,0.2)
        _DepthTest ("Depth test", Float) = 4
        _DepthBias ("Depth bias", Float) = -1
        _ColorMask ("Color channels", Float) = 15
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent" "RenderType"="Transparent" }
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
        #include "HairFilm.hlsl"
        TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST;
            float4 _BaseColor;
        CBUFFER_END
        struct Input { float4 positionOS : POSITION; float3 normalOS : NORMAL; float2 uv : TEXCOORD0; };
        struct Varyings { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; float3 world : TEXCOORD1; float3 normal : TEXCOORD2; };
        Varyings vert(Input i)
        {
            Varyings o;
            o.positionCS = TransformObjectToHClip(i.positionOS.xyz);
            o.world = TransformObjectToWorld(i.positionOS.xyz);
            o.normal = TransformObjectToWorldNormal(i.normalOS);
            o.uv = TRANSFORM_TEX(i.uv, _BaseMap);
            return o;
        }
        ENDHLSL
        Pass
        {
            Name "Film"
            Tags { "LightMode"="UniversalForward" }
            Cull Back ZWrite On ZTest [_DepthTest] Offset -1, [_DepthBias]
            ColorMask [_ColorMask]
            Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            float4 frag(Varyings i) : SV_Target
            {
                Light light = GetMainLight();
                return FilmColor(_BaseMap, sampler_BaseMap, i.uv, i.world, i.normal, GetCameraPositionWS(),
                                 light.direction, light.color, _BaseColor);
            }
            ENDHLSL
        }
        Pass
        {
            Name "Prepare"
            Tags { "LightMode"="PrepareHairFilm" }
            Cull Off ZWrite Off ZTest Always Blend Off ColorMask RGBA
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment prepare
            #pragma target 3.5
            float4 prepare(Varyings i) : SV_Target
            {
                return PrepareFilm(SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv), _BaseColor.a);
            }
            ENDHLSL
        }
    }
}
