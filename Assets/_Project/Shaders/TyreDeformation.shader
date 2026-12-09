Shader "Offroad/TyreDeformation (URP)"
{
    Properties
    {
        _BaseColor("Base Color", Color) = (0.1, 0.1, 0.1, 1)
        _BaseMap("Base Map", 2D) = "white" {}
        
        _ContactPoint("Contact Point (World)", Vector) = (0, 0, 0, 0)
        _ContactRadius("Contact Radius", Float) = 0.3
        _DeflectionDepth("Deflection Depth", Float) = 0
        _BulgeScale("Bulge Scale", Float) = 1
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
        }
        LOD 200

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 normalWS : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
                float2 uv : TEXCOORD2;
            };

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
                float4 _BaseMap_ST;
                
                float4 _ContactPoint;
                float _ContactRadius;
                float _DeflectionDepth;
                float _BulgeScale;
            CBUFFER_END

            Varyings Vert(Attributes IN)
            {
                Varyings OUT;
                
                // Позиция в мировых координатах
                float3 posWS = mul(unity_ObjectToWorld, IN.positionOS).xyz;
                float3 centerWS = mul(unity_ObjectToWorld, float4(0, 0, 0, 1)).xyz;
                
                // Вектор от центра колеса к вершине
                float3 offsetWS = posWS - centerWS;
                float radius = length(offsetWS);
                
                // Расстояние от вершины до точки контакта
                float3 toContact = _ContactPoint.xyz - posWS;
                float distToContact = length(toContact);
                
                // Фактор контакта: 1 = в точке контакта, 0 = далеко
                float contactFactor = saturate(1.0 - distToContact / _ContactRadius);
                contactFactor = contactFactor * contactFactor; // квадратичное затухание
                
                // Направление деформации: от центра колеса к точке контакта (вниз)
                float3 deformDir = normalize(_ContactPoint.xyz - centerWS + 0.001);
                
                // 1. Сплющивание в зоне контакта
                float deflection = _DeflectionDepth * contactFactor;
                posWS += deformDir * deflection * radius;
                
                // 2. Боковое вздутие (перпендикулярно направлению деформации)
                float bulgeAmount = (_BulgeScale - 1.0) * contactFactor * deflection * radius * 0.5;
                float3 lateralOffset = offsetWS - dot(offsetWS, deformDir) * deformDir;
                float lateralLength = length(lateralOffset);
                if (lateralLength > 0.001)
                {
                    posWS += normalize(lateralOffset) * bulgeAmount;
                }
                
                // Преобразуем обратно в clip space
                OUT.positionCS = TransformWorldToHClip(posWS);
                OUT.positionWS = posWS;
                OUT.normalWS = TransformObjectToWorldNormal(IN.normalOS);
                OUT.uv = TRANSFORM_TEX(IN.uv, _BaseMap);
                
                return OUT;
            }

            half4 Frag(Varyings IN) : SV_Target
            {
                half4 albedo = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, IN.uv) * _BaseColor;
                
                Light mainLight = GetMainLight();
                float3 lightDir = mainLight.direction;
                float3 normal = normalize(IN.normalWS);
                float ndotl = saturate(dot(normal, lightDir));
                
                half3 ambient = albedo.rgb * 0.3;
                half3 diffuse = albedo.rgb * ndotl * mainLight.color;
                
                return half4(ambient + diffuse, albedo.a);
            }
            ENDHLSL
        }
    }
    
    FallBack "Universal Render Pipeline/Lit"
}