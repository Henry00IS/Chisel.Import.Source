// Source's fog over the frame: linear between two distances and capped at a maximum density
// (CViewRender::EnableWorldFog, viewrender.cpp). Blended in gamma space, as Source does.
//
// The sky is not fogged. Sky pixels are either:
//   - alpha 0, written by Chisel/Source/Sky Face. A sky face writes the depth of its wall, so depth can't be used.
//   - at the far plane: the 2D skybox.
// Every path returns alpha 1, so the sky mark doesn't reach URP's post processing.
Shader "Hidden/Chisel/Source/Fog"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        ZWrite Off Cull Off ZTest Always

        Pass
        {
            Name "SourceFog"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

            // Bound by SourceFogFeature; _CameraDepthTexture is only bound when another pass requested it
            TEXTURE2D_X(_SourceFogDepth);

            float4 _SourceFogColor;             // primary, gamma encoded
            float4 _SourceFogColorSecondary;    // secondary, gamma encoded
            float4 _SourceFogParams;            // start, end, maxdensity, blend
            float4 _SourceFogDirection;         // dirPrimary in world space

            half4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float2 uv = input.texcoord;
                half4 scene = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv);

                // Sky face: only a pixel whose samples are all sky resolves to alpha 0. The threshold is small because
                // alpha to coverage gives antialiased cutout edges a fractional alpha, and those must still be fogged.
                if (scene.a < 0.05)
                    return half4(scene.rgb, 1);

                float rawDepth = LOAD_TEXTURE2D_X(_SourceFogDepth, uint2(input.positionCS.xy)).r;
                // 2D skybox
                #if UNITY_REVERSED_Z
                    if (rawDepth <= 1e-5)
                        return half4(scene.rgb, 1);
                #else
                    if (rawDepth >= 1.0 - 1e-5)
                        return half4(scene.rgb, 1);
                #endif

                // Distance along the view, as Source measures it
                float distance = LinearEyeDepth(rawDepth, _ZBufferParams);

                float start = _SourceFogParams.x;
                float end   = _SourceFogParams.y;
                float density = saturate((distance - start) / max(end - start, 1e-5)) * _SourceFogParams.z;
                if (density <= 0)
                    return half4(scene.rgb, 1);

                float3 fog = _SourceFogColor.rgb;
                if (_SourceFogParams.w > 0.5)
                {
                    // As GetFogColor, on the gamma values
                    float3 forward = -normalize(UNITY_MATRIX_V[2].xyz);
                    float factor = 0.5 * dot(forward, _SourceFogDirection.xyz) + 0.5;
                    fog = lerp(_SourceFogColorSecondary.rgb, _SourceFogColor.rgb, factor);
                }

                // Source mixes in gamma space; the target is linear
                float3 sceneGamma = LinearToSRGB(max(scene.rgb, 0));
                float3 mixed = lerp(sceneGamma, fog, density);
                return half4(SRGBToLinear(mixed), 1);
            }
            ENDHLSL
        }
    }
    FallBack Off
}
