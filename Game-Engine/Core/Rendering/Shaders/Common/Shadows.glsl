#pragma once

// G-buffer RT2.a (RGBA8) carries AO in 7 bits plus the per-draw MeshRenderer.ReceiveShadows flag
// in the top bit: [0,127] = AO without shadows, [128,255] = AO with shadows.
float PackAoReceiveShadows(float ao, bool receiveShadows)
{
    return (clamp(ao, 0.0, 1.0) * 127.0 + (receiveShadows ? 128.0 : 0.0)) / 255.0;
}

bool UnpackReceiveShadows(float packedA)
{
    return packedA * 255.0 >= 127.5;
}

float UnpackAo(float packedA)
{
    float v = packedA * 255.0;
    return clamp((v >= 127.5 ? v - 128.0 : v) / 127.0, 0.0, 1.0);
}

// Minimum shadow visibility. Gamma keeps the legacy 0.10; Linear-color-space shaders set 0 in main().
float g_ShadowMinVisibility = 0.10;

// Shadow maps use hardware depth compare (GL_COMPARE_REF_TO_TEXTURE, LEQUAL) with linear filtering,
// so each texture() tap returns a 2x2 bilinear PCF result in [0, 1].
#define SHADOW_FILTER_HARD 0
#define SHADOW_FILTER_PCF  1
#define SHADOW_FILTER_SOFT 2

#if defined(TARGET_ES)
#define SHADOW_SOFT_TAPS 8
#else
#define SHADOW_SOFT_TAPS 16
#endif

// Legacy 3x3 compare: taps snapped to texel centers so the bilinear compare degenerates to the
// old nearest-texel test (Gamma projects keep their exact shadow edges).
float SampleShadowHard(sampler2DShadow shadowMap, vec2 uv, float compareDepth)
{
    vec2 size = vec2(textureSize(shadowMap, 0));
    vec2 texelSize = 1.0 / size;
    vec2 base = (floor(uv * size) + 0.5) * texelSize;
    float result = 0.0;
    for (int x = -1; x <= 1; ++x)
        for (int y = -1; y <= 1; ++y)
            result += texture(shadowMap, vec3(base + vec2(x, y) * texelSize, compareDepth));
    return result / 9.0;
}

// 3x3 bilinear PCF taps: a smooth 4x4-texel tent.
float SampleShadowPCF(sampler2DShadow shadowMap, vec2 uv, float compareDepth)
{
    vec2 texelSize = 1.0 / vec2(textureSize(shadowMap, 0));
    float result = 0.0;
    for (int x = -1; x <= 1; ++x)
        for (int y = -1; y <= 1; ++y)
            result += texture(shadowMap, vec3(uv + vec2(x, y) * texelSize, compareDepth));
    return result / 9.0;
}

float ShadowInterleavedGradientNoise(vec2 p)
{
    return fract(52.9829189 * fract(dot(p, vec2(0.06711056, 0.00583715))));
}

// Vogel-disk PCF rotated per pixel; radiusTexels is the disk radius in shadow-map texels.
float SampleShadowSoft(sampler2DShadow shadowMap, vec2 uv, float compareDepth, float radiusTexels)
{
    vec2 texelSize = 1.0 / vec2(textureSize(shadowMap, 0));
    float phi = ShadowInterleavedGradientNoise(gl_FragCoord.xy) * 6.28318530718;
    vec2 scale = texelSize * max(radiusTexels, 0.5);
    float result = 0.0;
    for (int i = 0; i < SHADOW_SOFT_TAPS; ++i)
    {
        float r = sqrt((float(i) + 0.5) / float(SHADOW_SOFT_TAPS));
        float theta = float(i) * 2.39996323 + phi;
        result += texture(shadowMap, vec3(uv + vec2(cos(theta), sin(theta)) * r * scale, compareDepth));
    }
    return result / float(SHADOW_SOFT_TAPS);
}

float SampleShadowFiltered(sampler2DShadow shadowMap, vec2 uv, float compareDepth, int mode, float radiusTexels)
{
#if defined(SHADOW_SOFT)
    return SampleShadowSoft(shadowMap, uv, compareDepth, radiusTexels);
#elif defined(SHADOW_PCF)
    return SampleShadowPCF(shadowMap, uv, compareDepth);
#elif defined(SHADOW_HARD)
    return SampleShadowHard(shadowMap, uv, compareDepth);
#else
    if (mode == SHADOW_FILTER_SOFT) return SampleShadowSoft(shadowMap, uv, compareDepth, radiusTexels);
    if (mode == SHADOW_FILTER_PCF) return SampleShadowPCF(shadowMap, uv, compareDepth);
    return SampleShadowHard(shadowMap, uv, compareDepth);
#endif
}

// Legacy 3x3 compare on a single shadow map (minimum visibility g_ShadowMinVisibility).
float SampleShadowSingle(sampler2DShadow shadowMap, vec2 uv, float compareDepth)
{
    return max(SampleShadowHard(shadowMap, uv, compareDepth), g_ShadowMinVisibility);
}

// Smooth fade near shadow map borders
float ShadowEdgeFade(vec2 uv, float fadeMargin)
{
    float fadeX = smoothstep(0.0, fadeMargin, uv.x) * smoothstep(1.0, 1.0 - fadeMargin, uv.x);
    float fadeY = smoothstep(0.0, fadeMargin, uv.y) * smoothstep(1.0, 1.0 - fadeMargin, uv.y);
    return fadeX * fadeY;
}

#ifdef SHADOW_CASCADES
#include "Common/FrameGlobals.glsl"
#include "Common/LightingGlobals.glsl"
#define MAX_CASCADES 4
uniform sampler2DShadow uShadowMap;    // cascade 0 (backward compat)
uniform sampler2DShadow uShadowMapC1;  // cascade 1
uniform sampler2DShadow uShadowMapC2;  // cascade 2
uniform sampler2DShadow uShadowMapC3;  // cascade 3

// Soft radius for a cascade, scaled so the penumbra keeps roughly the same world size as cascade 0.
float ShadowSoftRadius(int cascade)
{
    float s0 = length(vec3(uShadowVPC[0][0][0], uShadowVPC[0][1][0], uShadowVPC[0][2][0]));
    float si = length(vec3(uShadowVPC[cascade][0][0], uShadowVPC[cascade][1][0], uShadowVPC[cascade][2][0]));
    return max(uShadowSoftness * si / max(s0, 1e-6), 0.5);
}

float SampleShadowMap(int cascade, vec2 uv, float compareDepth)
{
    int mode = uShadowFilterMode;
    float radius = mode == SHADOW_FILTER_SOFT ? ShadowSoftRadius(cascade) : 0.0;
    float s;
    if (cascade == 0) s = SampleShadowFiltered(uShadowMap, uv, compareDepth, mode, radius);
    else if (cascade == 1) s = SampleShadowFiltered(uShadowMapC1, uv, compareDepth, mode, radius);
    else if (cascade == 2) s = SampleShadowFiltered(uShadowMapC2, uv, compareDepth, mode, radius);
    else s = SampleShadowFiltered(uShadowMapC3, uv, compareDepth, mode, radius);
    return max(s, g_ShadowMinVisibility);
}

int SelectShadowCascade(float viewDepth)
{
    int count = clamp(uCascadeCount, 1, MAX_CASCADES);
    int cascadeIdx = count - 1;
    for (int i = 0; i < MAX_CASCADES; i++)
    {
        if (i >= count) break;
        if (viewDepth < uCascadeSplits[i])
        {
            cascadeIdx = i;
            break;
        }
    }
    return cascadeIdx;
}

float SampleShadowCascadeLevel(int cascadeIdx, vec3 worldPos, vec3 geoN, vec3 sunDir, float baseBias, float normalOffsetScale)
{
    float cosTheta = max(dot(geoN, -sunDir), 0.0);
    float sinTheta = sqrt(max(0.0, 1.0 - cosTheta * cosTheta));
    float cascadeScale = 1.0 + float(cascadeIdx) * 0.65;
    vec3 offsetPos = worldPos + geoN * (normalOffsetScale * sinTheta * cascadeScale);

    vec4 sc = uShadowVPC[cascadeIdx] * vec4(offsetPos, 1.0);
    vec3 proj = sc.xyz / max(sc.w, 0.0001);
    proj = proj * 0.5 + 0.5;

    if (proj.z > 1.0 || proj.x < 0.0 || proj.x > 1.0 || proj.y < 0.0 || proj.y > 1.0)
        return 1.0;

    float bias = (baseBias + baseBias * 3.0 * (1.0 - cosTheta)) * (1.0 + float(cascadeIdx) * 0.35);
    float s = SampleShadowMap(cascadeIdx, proj.xy, proj.z - bias);
    float fade = ShadowEdgeFade(proj.xy, 0.06);
    return mix(1.0, s, fade);
}

// Unified cascaded shadow evaluation with view-space depth selection and smooth border blend
float SampleShadowCascaded(vec3 worldPos, vec3 geoN, vec3 sunDir, float baseBias, float normalOffsetScale)
{
    if (uHasShadow == 0) return 1.0;

    float viewDepth = max(-(uView * vec4(worldPos, 1.0)).z, 0.0);
    int count = clamp(uCascadeCount, 1, MAX_CASCADES);
    int cascadeIdx = SelectShadowCascade(viewDepth);

    float shadow = SampleShadowCascadeLevel(cascadeIdx, worldPos, geoN, sunDir, baseBias, normalOffsetScale);

    // Smooth cascade-border transition in the last 10% of the cascade slice
    if (cascadeIdx + 1 < count)
    {
        float splitFar = uCascadeSplits[cascadeIdx];
        float splitNear = (cascadeIdx == 0) ? 0.0 : uCascadeSplits[cascadeIdx - 1];
        float blendZone = max((splitFar - splitNear) * 0.10, 0.5);
        float blendStart = splitFar - blendZone;
        if (viewDepth > blendStart)
        {
            float t = clamp((viewDepth - blendStart) / blendZone, 0.0, 1.0);
            float nextShadow = SampleShadowCascadeLevel(cascadeIdx + 1, worldPos, geoN, sunDir, baseBias, normalOffsetScale);
            shadow = mix(shadow, nextShadow, t);
        }
    }

    return shadow;
}
#endif
