Shader "Offroad/SkidMark (URP)"
{
    Properties
    {
        // Overall tint, multiplied by the vertex color of the strip.
        _BaseColor("Tint", Color) = (1, 1, 1, 1)
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "Queue" = "Transparent"
            "RenderPipeline" = "UniversalPipeline"
            "IgnoreProjector" = "True"
        }
        LOD 100

        Pass
        {
            Name "SkidMark"
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            ZTest LEqual
            Cull Off
            // Decal bias: the strip lies in the ground plane without z-fighting.
            Offset -1, -1

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float4 colorOS    : COLOR;   // color/alpha from LineRenderer
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float4 color      : COLOR;
            };

            // SRP Batcher: all material constants in UnityPerMaterial.
            CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
            CBUFFER_END

            Varyings Vert(Attributes IN)
            {
                Varyings OUT;
                OUT.positionCS = TransformObjectToHClip(IN.positionOS.xyz);
                OUT.color = IN.colorOS;
                return OUT;
            }

            half4 Frag(Varyings IN) : SV_Target
            {
                return half4(IN.color) * half4(_BaseColor);
            }
            ENDHLSL
        }
    }

    Fallback Off
}
