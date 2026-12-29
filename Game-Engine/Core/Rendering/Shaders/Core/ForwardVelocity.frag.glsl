#version 330 core
#pragma shader_feature MAT_UNTEXTURED MAT_ALBEDO MAT_MAPS

// Forward-path velocity pass (TaaMode.MotionVectors + TaaForwardPath). Paired with the MOTION_VECTORS variant of
// Core/Standard.vert.glsl. Moving and skinned opaque renderers are redrawn against the resolved scene depth
// (depth test LEQUAL, no depth writes); every other pixel keeps the "unknown" sentinel and TAA reprojects it
// from depth. Alpha cutout mirrors Core/GBuffer.frag.glsl so clipped texels do not claim motion.

in vec3 vWorldPos;
in vec2 vUV;
in vec3 vPrevWorldPos;

#include "Common/MaterialGlobals.glsl"
#include "Common/ObjectGlobals.glsl"

uniform sampler2D uAlbedoTex;
uniform sampler2D uOpacityTex;

layout(location = 0) out vec4 FragVelocity;

#include "Common/FrameGlobals.glsl"
#include "Common/MotionVectors.glsl"
#include "Common/ColorSpace.glsl"

void main()
{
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
        float albedoA = albedo.a < 0.001 ? 1.0 : albedo.a;
        maskA = albedoA * texture(uOpacityTex, vUV).r;
    }
#endif

    vec3 clipRgb = uLinearColorSpace ? LinearToSrgb(albedo.rgb) : albedo.rgb;
    float luma = dot(clipRgb, vec3(0.299, 0.587, 0.114));
    float mx = max(clipRgb.r, max(clipRgb.g, clipRgb.b));
    bool darkBackdrop = (uLumaClip > 0.0) && (luma < uLumaClip) && (mx < 0.23);

    bool clipAlpha = false;
    if (uTransparent != 0)
        clipAlpha = maskA < uAlphaCutoff;
#if defined(MAT_UNTEXTURED)
#elif defined(MAT_ALBEDO)
    else
        clipAlpha = ((uAlphaCutoff > 0.0005) && (maskA < uAlphaCutoff)) || darkBackdrop;
#else
    else if (uHasAlbedoTex != 0)
        clipAlpha = ((uAlphaCutoff > 0.0005) && (maskA < uAlphaCutoff)) || darkBackdrop;
#endif
    if (clipAlpha)
        discard;

    FragVelocity = EncodeVelocity(ComputeVelocity(vWorldPos, vPrevWorldPos));
}
