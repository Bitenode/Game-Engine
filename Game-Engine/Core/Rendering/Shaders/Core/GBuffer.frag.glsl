#version 330 core
#pragma shader_feature MAT_UNTEXTURED MAT_ALBEDO MAT_MAPS
#pragma multi_compile _ MOTION_VECTORS

in vec3 vWorldPos;
in vec3 vWorldNormal;
in vec2 vUV;
in vec4 vShadowCoord;
in vec4 vWorldTangent;

#include "Common/MaterialGlobals.glsl"
#include "Common/ObjectGlobals.glsl"

uniform sampler2D uAlbedoTex;
uniform sampler2D uOpacityTex;
uniform sampler2D uNormalMap;
uniform sampler2D uSpecularTex;
uniform sampler2D uMetallicTex;
uniform sampler2D uRoughnessTex;
uniform sampler2D uAOTex;
uniform sampler2D uEmissiveTex;

// MRT outputs
layout(location = 0) out vec4 gAlbedoMetallic;    // RT0: Albedo.rgb (sRGB-encoded in Linear color space) + Metallic
layout(location = 1) out vec4 gNormalRoughness;   // RT1: octahedral Normal.xy + SpecularMask + Roughness
layout(location = 2) out vec4 gEmissiveAO;        // RT2: Emissive.rgb (RGBA16F when renderable) + AO|ReceiveShadows (see PackAoReceiveShadows)
layout(location = 3) out vec4 gVelocity;          // RT3: screen-space motion (RG16F; absent on GPUs without a renderable float target)

#ifdef MOTION_VECTORS
in vec3 vPrevWorldPos;
#endif

#include "Common/FrameGlobals.glsl"
#include "Common/MotionVectors.glsl"
#include "Common/ColorSpace.glsl"
#include "Common/GBufferNormal.glsl"
#include "Common/NormalMapping.glsl"
#include "Common/Shadows.glsl"

void main()
{
    vec3 N = normalize(vWorldNormal);
    if (uDoubleSided != 0 && !gl_FrontFacing) N = -N;

    vec3 geoN = N;

    // Normal mapping
#if !defined(MAT_UNTEXTURED) && !defined(MAT_ALBEDO)
    if (uHasNormalMap == 1)
    {
        vec3 tnm = texture(uNormalMap, vUV).rgb;
        vec2 nxy = (tnm.xy * 2.0 - 1.0) * uNormalStrength;
        float nz = sqrt(max(0.0, 1.0 - dot(nxy, nxy)));
        vec3 mapN = normalize(vec3(nxy, nz));
        float faceSign = (uDoubleSided != 0 && !gl_FrontFacing) ? -1.0 : 1.0;
        mat3 TBN = TangentFrame(N, vec4(vWorldTangent.xyz, vWorldTangent.w * faceSign), vWorldPos, vUV);
        N = normalize(TBN * mapN);

        // Prevent normal map from flipping surface away from geometric normal
        if (dot(N, geoN) < 0.1)
            N = normalize(mix(N, geoN, 0.5));
    }
#endif

    // Albedo
    vec4 albedo = uBaseColor;
#if defined(MAT_UNTEXTURED)
    float maskA = albedo.a;
#elif defined(MAT_ALBEDO)
    albedo *= texture(uAlbedoTex, vUV);
    float maskA = albedo.a;
#else
    if (uHasAlbedoTex != 0)
        albedo *= texture(uAlbedoTex, vUV);

    float maskA = albedo.a;
    if (uHasOpacityTex != 0)
    {
        // RGB block compression (BC1) has no alpha and reports it as 0. The opacity map is the
        // alpha for that material; a zero albedo alpha must not erase it.
        float albedoA = albedo.a < 0.001 ? 1.0 : albedo.a;
        maskA = albedoA * texture(uOpacityTex, vUV).r;
    }
#endif

    bool linearCs = uLinearColorSpace;
    // uLumaClip is authored against sRGB values.
    vec3 clipRgb = linearCs ? LinearToSrgb(albedo.rgb) : albedo.rgb;
    float luma = dot(clipRgb, vec3(0.299, 0.587, 0.114));
    float mx = max(clipRgb.r, max(clipRgb.g, clipRgb.b));
    bool darkBackdrop = (uLumaClip > 0.0) && (luma < uLumaClip) && (mx < 0.23);

    bool clipAlpha = false;
    if (uTransparent != 0)
        clipAlpha = maskA < uAlphaCutoff;
#if defined(MAT_UNTEXTURED)
#elif defined(MAT_ALBEDO)
    else
    {
        bool byMask = (uAlphaCutoff > 0.0005) && (maskA < uAlphaCutoff);
        clipAlpha = byMask || darkBackdrop;
    }
#else
    else if (uHasAlbedoTex != 0)
    {
        bool byMask = (uAlphaCutoff > 0.0005) && (maskA < uAlphaCutoff);
        clipAlpha = byMask || darkBackdrop;
    }
#endif
    if (clipAlpha)
        discard;

    // PBR parameters (same clamps as Standard.frag)
    float roughness = clamp(uRoughness, 0.04, 1.0);
    float metallic = clamp(uMetallic, 0.0, 1.0);
    float aoFactor = 1.0;
    float specMask = 1.0;
#if !defined(MAT_UNTEXTURED) && !defined(MAT_ALBEDO)
    if (uHasRoughnessTex == 1)
        roughness = clamp(texture(uRoughnessTex, vUV).r, 0.04, 1.0);
    if (uHasMetallicTex == 1)
        metallic = clamp(texture(uMetallicTex, vUV).r, 0.0, 1.0);
    if (uHasAOTex == 1)
        aoFactor = texture(uAOTex, vUV).r;
    if (uHasSpecularTex == 1)
        specMask = clamp(texture(uSpecularTex, vUV).r, 0.0, 1.0);
#endif

    // Emissive
    vec3 emissive = uEmissiveColor * uEmissiveIntensity;
#if !defined(MAT_UNTEXTURED) && !defined(MAT_ALBEDO)
    if (uHasEmissiveTex == 1)
        emissive *= texture(uEmissiveTex, vUV).rgb;
#endif

    // Write to G-buffer MRT
    // Linear albedo is stored sRGB-encoded in the RGBA8 target (same precision as SRGB8_ALPHA8, without
    // relying on GL_FRAMEBUFFER_SRGB, whose write behavior differs between desktop GL and GLES/ANGLE).
    gAlbedoMetallic  = vec4(linearCs ? LinearToSrgb(albedo.rgb) : albedo.rgb, metallic);
    gNormalRoughness = vec4(EncodeGBufferNormal(N), specMask, roughness);
    gEmissiveAO      = vec4(max(emissive, vec3(0.0)), PackAoReceiveShadows(aoFactor, uNoReceiveShadows == 0));
#ifdef MOTION_VECTORS
    gVelocity        = EncodeVelocity(ComputeVelocity(vWorldPos, vPrevWorldPos));
#else
    gVelocity        = EncodeVelocity(ComputeCameraVelocity(vWorldPos));
#endif
}
