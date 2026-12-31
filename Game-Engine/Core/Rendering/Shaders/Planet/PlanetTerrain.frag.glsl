#version 330 core
#pragma multi_compile SHADOW_HARD SHADOW_PCF SHADOW_SOFT
#ifdef GL_ES
precision highp sampler2DArray;
#endif

in vec3 vWorldPos;
in vec3 vWorldNormal;
in vec2 vUV;
in vec4 vShadowCoord;
flat in ivec4 vBlendIdx;
in vec4 vBlendWt;

// Global UBOs + 4-cascade CSM shadows (units 7..10)
#include "Common/FrameGlobals.glsl"
#include "Common/LightingGlobals.glsl"
#include "Common/LegacyGammaShading.glsl"
#ifndef GBUFFER_PASS
#define SHADOW_CASCADES
#endif
#include "Common/Shadows.glsl"
#include "Common/PBR.glsl"
#include "Common/GBufferNormal.glsl"
#ifndef GBUFFER_PASS
#include "Common/ClusteredLights.glsl"
#include "Common/LocalLights.glsl"
#define MAX_PLANET_FWD_LIGHTS 8
uniform int  uPlanetClusteredLights;
uniform int  uPlanetFwdLightCount;
uniform vec4 uPlanetFwdPosRange[MAX_PLANET_FWD_LIGHTS];
uniform vec4 uPlanetFwdColor[MAX_PLANET_FWD_LIGHTS];
uniform vec4 uPlanetFwdDirType[MAX_PLANET_FWD_LIGHTS];
uniform vec4 uPlanetFwdCone[MAX_PLANET_FWD_LIGHTS];
uniform int  uHasLightProbeSample;
uniform vec4 uLightProbeSample;
#endif

uniform vec3 uPlanetCenter;
uniform int uAtmoEnabled;
uniform vec3 uAtmoSunDir;
uniform float uAtmoSunIntensity;
uniform float uAtmoBlend;
uniform float uAtmoRayleigh;
uniform float uAtmoMie;
uniform float uAtmoDensityFalloff;
uniform float uAtmoHorizonBlend;
uniform float uAtmoSunsetBoost;
uniform float uAtmoHeight;
#ifndef TARGET_XBOX
uniform int uAtmoSampleCount;
#endif
uniform vec3 uAtmoZenithTint;
uniform vec3 uAtmoHorizonTint;
uniform vec3 uAtmoSkyTint;

// Texture-unit layout (9 total units: 0, 1, 2, 3, 4, 7, 8, 9, 10):
//   unit 0     : uBiomeTexArray  (sampler2DArray, 8 top biome layers)
//   unit 1     : uUnderTexArray  (sampler2DArray, 4 under/cliff layers)
//   unit 2     : uPlanetSplat0   (sampler2D, 3x2 cubemap atlas layers 0-3)
//   unit 3     : uPlanetSplat1   (sampler2D, 3x2 cubemap atlas layers 4-7)
//   unit 4     : uPlanetDigAtlas (sampler2D, 3x2 dig height delta atlas, non-Xbox)
//   unit 7..10 : uShadowMap, uShadowMapC1..C3 (sampler2D, 4-cascade CSM)
// GBUFFER_PASS variant: units 0..4 only; writes the GBuffer.frag MRT layout and is lit by DeferredLighting.
uniform sampler2DArray uBiomeTexArray;
uniform sampler2DArray uUnderTexArray;
uniform float uBiomeHasUnder[8];

uniform sampler2D uPlanetSplat0;
uniform sampler2D uPlanetSplat1;
uniform int uUsePlanetSplat;

#ifndef TARGET_XBOX
// Dig depth atlas (same 3x2 layout as splat). R = height delta (negative when dug). Unit 4.
uniform sampler2D uPlanetDigAtlas;
uniform int uUsePlanetDig;
#endif

uniform float uBiomeTiling[8];
uniform float uBiomeUnderTiling[8];
uniform vec3  uBiomeBaseColor[8];
uniform vec3  uBiomeUnderColor[8];

uniform float uPlanetRadius;
uniform float uPlanetGroundQuality; // 0=Low, 1=Medium, 2=High, 3=Ultra
uniform float uWetness;
uniform float uSnowCoverage;
uniform float uWeatherEnabled;
uniform float uCloudiness;
uniform int   uHdrOutput;

#ifdef GBUFFER_PASS
layout(location = 0) out vec4 gAlbedoMetallic;
layout(location = 1) out vec4 gNormalRoughness;
layout(location = 2) out vec4 gEmissiveAO;
layout(location = 3) out vec4 gVelocity;
#include "Common/MotionVectors.glsl"
#else
out vec4 FragColor;
#endif

// Cube-sphere dir -> face index + UV (matches CubeSphereMath.SphereToCube).
void sphereToCube(vec3 dir, out int face, out vec2 uv)
{
    vec3 a = abs(dir);
    float ax = a.x, ay = a.y, az = a.z;
    float aa, bb;
    if (ax >= ay && ax >= az)
    {
        float inv = 1.0 / max(ax, 1e-8);
        if (dir.x > 0.0) { face = 0; aa = -dir.z * inv; bb = dir.y * inv; }
        else { face = 1; aa = dir.z * inv; bb = dir.y * inv; }
    }
    else if (ay >= ax && ay >= az)
    {
        float inv = 1.0 / max(ay, 1e-8);
        if (dir.y > 0.0) { face = 2; aa = dir.x * inv; bb = -dir.z * inv; }
        else { face = 3; aa = dir.x * inv; bb = dir.z * inv; }
    }
    else
    {
        float inv = 1.0 / max(az, 1e-8);
        if (dir.z > 0.0) { face = 4; aa = dir.x * inv; bb = dir.y * inv; }
        else { face = 5; aa = -dir.x * inv; bb = dir.y * inv; }
    }
    uv = vec2((aa + 1.0) * 0.5, (bb + 1.0) * 0.5);
}

vec2 faceUvToAtlas(int face, vec2 uv)
{
    int col = face % 3;
    int row = face / 3;
    vec2 atlasPixels = vec2(textureSize(uPlanetSplat0, 0));
    vec2 facePixels = max(atlasPixels / vec2(3.0, 2.0), vec2(1.0));
    // Stay half a texel inside each tile; linear filtering must not blend a
    // cubemap edge with the unrelated neighboring tile in the packed atlas.
    vec2 inset = 0.5 / facePixels;
    vec2 safeUv = clamp(uv, inset, vec2(1.0) - inset);
    return vec2((float(col) + safeUv.x) / 3.0,
                (float(row) + safeUv.y) / 2.0);
}

float atmoPow(float x, float e)
{
    // D3D pow(0, non-integer) is NaN. ANGLE on Xbox then blends that NaN over the sky.
    return x <= 0.0001 ? 0.0 : exp2(e * log2(x));
}

vec3 atmoSun(vec3 dir)
{
    float len = length(dir);
    return len > 0.0001 ? dir / len : vec3(0.0, 1.0, 0.0);
}

vec3 evalAtmosphere(vec3 worldPos, vec3 viewDir, vec3 radialDir)
{
    if (uAtmoEnabled == 0) return vec3(0.0);

    float distFromCenter = length(worldPos - uPlanetCenter);
    // Below the crust: skip sky tint so cave walls are not shaded like outdoor rock.
    if (distFromCenter < uPlanetRadius) return vec3(0.0);

    float altitude = max(distFromCenter - uPlanetRadius, 0.0);
    float atmoDepth = clamp(altitude / max(uAtmoHeight, 1.0), 0.0, 1.0);
    float density = exp(-atmoDepth * max(uAtmoDensityFalloff, 0.1));

    float horizon = atmoPow(clamp(1.0 - abs(dot(viewDir, radialDir)), 0.0, 1.0), 1.8);
    horizon *= max(uAtmoHorizonBlend, 0.0);

    vec3 sun = atmoSun(uAtmoSunDir);
    float sunForward = atmoPow(clamp(dot(viewDir, sun), 0.0, 1.0), 4.0);
    float sunset = atmoPow(1.0 - clamp(dot(radialDir, sun), 0.0, 1.0), 2.0) * max(uAtmoSunsetBoost, 0.0);

    vec3 grad = mix(uAtmoHorizonTint, uAtmoZenithTint, clamp(radialDir.y * 0.5 + 0.5, 0.0, 1.0));
    vec3 rayleigh = grad * (0.3 + horizon * 0.9) * max(uAtmoRayleigh, 0.0);
    vec3 mie = vec3(1.0, 0.96, 0.90) * (sunForward * 0.7 + sunset * 0.35) * max(uAtmoMie, 0.0);
    vec3 color = (rayleigh + mie + uAtmoSkyTint * 0.2) * density * max(uAtmoSunIntensity, 0.01);

    return color * clamp(uAtmoBlend, 0.0, 1.5);
}

#ifdef GBUFFER_PASS
// Biome albedo is blended from sRGB-authored samples, which is already the RT0 encoding in both color spaces.
// The additive atmosphere haze rides in the emissive target; sun, sky fill and lights come from DeferredLighting.
void WritePlanetGBuffer(vec3 albedoSrgb, vec3 N, float roughness, float ao, vec3 V, vec3 radialDir)
{
    vec3 haze = LegacyGammaToLinear(evalAtmosphere(vWorldPos, V, radialDir));
    gAlbedoMetallic  = vec4(clamp(albedoSrgb, 0.0, 1.0), 0.0);
    gNormalRoughness = vec4(EncodeGBufferNormal(N), 1.0, roughness);
    gEmissiveAO      = vec4(haze, PackAoReceiveShadows(ao, true));
    gVelocity        = EncodeVelocity(ComputeCameraVelocity(vWorldPos));
}
#endif

void addPointLightPbr(
    inout vec3 Lo, vec3 albedo, float metallic, float roughness, vec3 F0,
    vec3 N, vec3 V, vec3 worldPos, vec4 posRange, vec4 col)
{
    vec3 toL = posRange.xyz - worldPos;
    float dist = length(toL);
    float range = max(posRange.w, 0.001);
    if (dist >= range) return;
    vec3 Lp = toL / max(dist, 0.0001);
    float atten = LocalLightAttenuation(dist, range, uLocalLightFalloff);
    // rgb = chromaticity, a = Intensity
    vec3 radiance = col.rgb * max(col.a, 0.0) * atten;
    Lo += EvaluateCookTorrance(N, V, Lp, albedo, metallic, roughness, F0, radiance) * PI;
}

#ifdef TARGET_XBOX

// ANGLE-friendly unrolled biome sampling path for Xbox UWP so HLSL link returns quickly.
vec3 triplanarArray(sampler2DArray texArr, int layer, vec3 worldPos, vec3 surfN, float t)
{
    float meters = max(uPlanetRadius, 1.0) / max(t, 0.25);
    vec3 p = (worldPos - uPlanetCenter) / meters;
    // Branchless power-4 triplanar weights from smooth surface normal eliminate
    // vertical smearing on steep slopes while keeping ANGLE/HLSL compile fast.
    vec3 w = abs(surfN);
    w = w * w;
    w = w * w;
    w /= max(w.x + w.y + w.z, 1e-5);
    float fl = float(layer);
    float maxW = max(w.x, max(w.y, w.z));
    // Gentle ground: one dominant-axis sample. High drops a nearly unused axis.
    float oneAxis = uPlanetGroundQuality < 0.5 ? 0.72 : (uPlanetGroundQuality < 2.5 ? 0.78 : 0.86);
    if (maxW > oneAxis && uPlanetGroundQuality < 2.5)
    {
        if (w.y >= w.x && w.y >= w.z) return texture(texArr, vec3(p.xz, fl)).rgb;
        if (w.x >= w.z) return texture(texArr, vec3(p.yz, fl)).rgb;
        return texture(texArr, vec3(p.xy, fl)).rgb;
    }
    float axisMin = uPlanetGroundQuality < 1.5 ? 0.12 : (uPlanetGroundQuality < 2.5 ? 0.10 : 0.06);
    vec3 sum = vec3(0.0);
    float wSum = 0.0;
    if (w.x > axisMin) { sum += texture(texArr, vec3(p.yz, fl)).rgb * w.x; wSum += w.x; }
    if (w.y > axisMin) { sum += texture(texArr, vec3(p.xz, fl)).rgb * w.y; wSum += w.y; }
    if (w.z > axisMin) { sum += texture(texArr, vec3(p.xy, fl)).rgb * w.z; wSum += w.z; }
    if (wSum < 1e-5)
    {
        if (w.y >= w.x && w.y >= w.z) return texture(texArr, vec3(p.xz, fl)).rgb;
        if (w.x >= w.z) return texture(texArr, vec3(p.yz, fl)).rgb;
        return texture(texArr, vec3(p.xy, fl)).rgb;
    }
    return sum / wSum;
}

vec3 painted(vec3 texCol, vec3 baseCol)
{
    float lum = dot(texCol, vec3(0.299, 0.587, 0.114));
    return lum > 0.98 ? baseCol : texCol;
}

void splatWeights(vec3 radialDir, out float w0, out float w1, out float w2, out float w3, out float w4, out float w5, out float w6, out float w7)
{
    int face;
    vec2 uv;
    sphereToCube(normalize(radialDir), face, uv);
    vec2 atlasUv = faceUvToAtlas(face, uv);
    vec4 s0 = texture(uPlanetSplat0, atlasUv);
    vec4 s1 = texture(uPlanetSplat1, atlasUv);
    float sum = max(s0.r, 0.0) + max(s0.g, 0.0) + max(s0.b, 0.0) + max(s0.a, 0.0)
              + max(s1.r, 0.0) + max(s1.g, 0.0) + max(s1.b, 0.0) + max(s1.a, 0.0);
    if (sum < 1e-4) { w0 = 1.0; w1 = 0.0; w2 = 0.0; w3 = 0.0; w4 = 0.0; w5 = 0.0; w6 = 0.0; w7 = 0.0; return; }
    float invSum = 1.0 / sum;
    w0 = max(s0.r, 0.0) * invSum; w1 = max(s0.g, 0.0) * invSum; w2 = max(s0.b, 0.0) * invSum; w3 = max(s0.a, 0.0) * invSum;
    w4 = max(s1.r, 0.0) * invSum; w5 = max(s1.g, 0.0) * invSum; w6 = max(s1.b, 0.0) * invSum; w7 = max(s1.a, 0.0) * invSum;
}

float addSlot(int slot, int idx, float wt)
{
    // Mountains / Boreal / Ice sit above slot 7 in the graph. The editor clamps
    // them into the last albedo; without that those hills paint empty.
    int c = clamp(idx, 0, 7);
    return c == slot ? max(wt, 0.0) : 0.0;
}

// One cheap hash (no FBM loop) so wet ground gets patchiness without ANGLE link hangs.
float wetHash3(vec3 p)
{
    return fract(sin(dot(p, vec3(127.1, 311.7, 74.7))) * 43758.5453);
}

vec3 underForBiome(int idx, vec3 worldPos, vec3 surfN, vec3 topSample, float nDotRadial)
{
    vec3 underCol = uBiomeUnderColor[clamp(idx, 0, 7)];
    if (idx >= 0 && idx < 4 && uBiomeHasUnder[idx] > 0.5)
    {
        underCol = painted(
            triplanarArray(uUnderTexArray, idx, worldPos, surfN, max(uBiomeUnderTiling[idx], 0.25)),
            underCol);
    }
    else if (idx >= 0 && idx < 4)
    {
        // Match desktop: missing under map reuses the biome top at under tiling.
        underCol = painted(
            triplanarArray(uBiomeTexArray, idx, worldPos, surfN, max(uBiomeUnderTiling[idx], 0.25)),
            underCol);
    }
    underCol = mix(underCol, max(underCol, vec3(0.12)), clamp(nDotRadial, 0.0, 1.0));
    return mix(underCol, topSample * 0.62, 0.22);
}

void main()
{
    vec3 vertexN = normalize(vWorldNormal);
    vec3 radialDir = normalize(vWorldPos - uPlanetCenter);
    vec3 dpdx = dFdx(vWorldPos);
    vec3 dpdy = dFdy(vWorldPos);
    vec3 geoCross = cross(dpdx, dpdy);
    float geoLen = length(geoCross);
    vec3 N = vertexN;
    if (geoLen > 1e-8)
    {
        vec3 geoN = geoCross / geoLen;
        if (dot(geoN, radialDir) < 0.0) geoN = -geoN;
        // Soft mix: pure derivative normals facet every coarse triangle.
        N = normalize(mix(vertexN, geoN, 0.72));
    }
    float nDotRadial = dot(N, radialDir);
    float slope = abs(nDotRadial);
    float cliffFactor = smoothstep(0.10, 0.35, 1.0 - slope);
    float slopeBlend = 1.0 - cliffFactor;

    float w0, w1, w2, w3, w4, w5, w6, w7;
    if (uUsePlanetSplat != 0)
    {
        splatWeights(radialDir, w0, w1, w2, w3, w4, w5, w6, w7);
    }
    else
    {
        w0 = addSlot(0, vBlendIdx.x, vBlendWt.x) + addSlot(0, vBlendIdx.y, vBlendWt.y) + addSlot(0, vBlendIdx.z, vBlendWt.z) + addSlot(0, vBlendIdx.w, vBlendWt.w);
        w1 = addSlot(1, vBlendIdx.x, vBlendWt.x) + addSlot(1, vBlendIdx.y, vBlendWt.y) + addSlot(1, vBlendIdx.z, vBlendWt.z) + addSlot(1, vBlendIdx.w, vBlendWt.w);
        w2 = addSlot(2, vBlendIdx.x, vBlendWt.x) + addSlot(2, vBlendIdx.y, vBlendWt.y) + addSlot(2, vBlendIdx.z, vBlendWt.z) + addSlot(2, vBlendIdx.w, vBlendWt.w);
        w3 = addSlot(3, vBlendIdx.x, vBlendWt.x) + addSlot(3, vBlendIdx.y, vBlendWt.y) + addSlot(3, vBlendIdx.z, vBlendWt.z) + addSlot(3, vBlendIdx.w, vBlendWt.w);
        w4 = addSlot(4, vBlendIdx.x, vBlendWt.x) + addSlot(4, vBlendIdx.y, vBlendWt.y) + addSlot(4, vBlendIdx.z, vBlendWt.z) + addSlot(4, vBlendIdx.w, vBlendWt.w);
        w5 = addSlot(5, vBlendIdx.x, vBlendWt.x) + addSlot(5, vBlendIdx.y, vBlendWt.y) + addSlot(5, vBlendIdx.z, vBlendWt.z) + addSlot(5, vBlendIdx.w, vBlendWt.w);
        w6 = addSlot(6, vBlendIdx.x, vBlendWt.x) + addSlot(6, vBlendIdx.y, vBlendWt.y) + addSlot(6, vBlendIdx.z, vBlendWt.z) + addSlot(6, vBlendIdx.w, vBlendWt.w);
        w7 = addSlot(7, vBlendIdx.x, vBlendWt.x) + addSlot(7, vBlendIdx.y, vBlendWt.y) + addSlot(7, vBlendIdx.z, vBlendWt.z) + addSlot(7, vBlendIdx.w, vBlendWt.w);
    }

    // Project triplanar from the lit normal so cliffs match desktop orientation.
    vec3 projN = N;
    float skipW = uPlanetGroundQuality < 0.5 ? 0.12 : (uPlanetGroundQuality < 1.5 ? 0.06 : (uPlanetGroundQuality < 2.5 ? 0.05 : 0.035));
    float maxBiomeW = w0;
    int maxBiome = 0;
    if (w1 > maxBiomeW) { maxBiomeW = w1; maxBiome = 1; }
    if (w2 > maxBiomeW) { maxBiomeW = w2; maxBiome = 2; }
    if (w3 > maxBiomeW) { maxBiomeW = w3; maxBiome = 3; }
    if (w4 > maxBiomeW) { maxBiomeW = w4; maxBiome = 4; }
    if (w5 > maxBiomeW) { maxBiomeW = w5; maxBiome = 5; }
    if (w6 > maxBiomeW) { maxBiomeW = w6; maxBiome = 6; }
    if (w7 > maxBiomeW) { maxBiomeW = w7; maxBiome = 7; }

    vec3 t0 = vec3(0.0); vec3 t1 = vec3(0.0); vec3 t2 = vec3(0.0); vec3 t3 = vec3(0.0);
    vec3 t4 = vec3(0.0); vec3 t5 = vec3(0.0); vec3 t6 = vec3(0.0); vec3 t7 = vec3(0.0);
    vec3 topCol;
    float wSum = w0 + w1 + w2 + w3 + w4 + w5 + w6 + w7;
    if (maxBiomeW > 0.92)
    {
        if (maxBiome == 0) t0 = painted(triplanarArray(uBiomeTexArray, 0, vWorldPos, projN, uBiomeTiling[0]), uBiomeBaseColor[0]);
        else if (maxBiome == 1) t1 = painted(triplanarArray(uBiomeTexArray, 1, vWorldPos, projN, uBiomeTiling[1]), uBiomeBaseColor[1]);
        else if (maxBiome == 2) t2 = painted(triplanarArray(uBiomeTexArray, 2, vWorldPos, projN, uBiomeTiling[2]), uBiomeBaseColor[2]);
        else if (maxBiome == 3) t3 = painted(triplanarArray(uBiomeTexArray, 3, vWorldPos, projN, uBiomeTiling[3]), uBiomeBaseColor[3]);
        else if (maxBiome == 4) t4 = painted(triplanarArray(uBiomeTexArray, 4, vWorldPos, projN, uBiomeTiling[4]), uBiomeBaseColor[4]);
        else if (maxBiome == 5) t5 = painted(triplanarArray(uBiomeTexArray, 5, vWorldPos, projN, uBiomeTiling[5]), uBiomeBaseColor[5]);
        else if (maxBiome == 6) t6 = painted(triplanarArray(uBiomeTexArray, 6, vWorldPos, projN, uBiomeTiling[6]), uBiomeBaseColor[6]);
        else t7 = painted(triplanarArray(uBiomeTexArray, 7, vWorldPos, projN, uBiomeTiling[7]), uBiomeBaseColor[7]);
        topCol = t0 + t1 + t2 + t3 + t4 + t5 + t6 + t7;
        w0 = maxBiome == 0 ? 1.0 : 0.0; w1 = maxBiome == 1 ? 1.0 : 0.0;
        w2 = maxBiome == 2 ? 1.0 : 0.0; w3 = maxBiome == 3 ? 1.0 : 0.0;
        w4 = maxBiome == 4 ? 1.0 : 0.0; w5 = maxBiome == 5 ? 1.0 : 0.0;
        w6 = maxBiome == 6 ? 1.0 : 0.0; w7 = maxBiome == 7 ? 1.0 : 0.0;
        wSum = 1.0;
    }
    else
    {
        if (w0 >= skipW) t0 = painted(triplanarArray(uBiomeTexArray, 0, vWorldPos, projN, uBiomeTiling[0]), uBiomeBaseColor[0]); else w0 = 0.0;
        if (w1 >= skipW) t1 = painted(triplanarArray(uBiomeTexArray, 1, vWorldPos, projN, uBiomeTiling[1]), uBiomeBaseColor[1]); else w1 = 0.0;
        if (w2 >= skipW) t2 = painted(triplanarArray(uBiomeTexArray, 2, vWorldPos, projN, uBiomeTiling[2]), uBiomeBaseColor[2]); else w2 = 0.0;
        if (w3 >= skipW) t3 = painted(triplanarArray(uBiomeTexArray, 3, vWorldPos, projN, uBiomeTiling[3]), uBiomeBaseColor[3]); else w3 = 0.0;
        if (w4 >= skipW) t4 = painted(triplanarArray(uBiomeTexArray, 4, vWorldPos, projN, uBiomeTiling[4]), uBiomeBaseColor[4]); else w4 = 0.0;
        if (w5 >= skipW) t5 = painted(triplanarArray(uBiomeTexArray, 5, vWorldPos, projN, uBiomeTiling[5]), uBiomeBaseColor[5]); else w5 = 0.0;
        if (w6 >= skipW) t6 = painted(triplanarArray(uBiomeTexArray, 6, vWorldPos, projN, uBiomeTiling[6]), uBiomeBaseColor[6]); else w6 = 0.0;
        if (w7 >= skipW) t7 = painted(triplanarArray(uBiomeTexArray, 7, vWorldPos, projN, uBiomeTiling[7]), uBiomeBaseColor[7]); else w7 = 0.0;
        topCol = t0 * w0 + t1 * w1 + t2 * w2 + t3 * w3 + t4 * w4 + t5 * w5 + t6 * w6 + t7 * w7;
        wSum = w0 + w1 + w2 + w3 + w4 + w5 + w6 + w7;
        if (wSum > 0.001) topCol /= wSum;
        else topCol = painted(triplanarArray(uBiomeTexArray, 0, vWorldPos, projN, uBiomeTiling[0]), uBiomeBaseColor[0]);
    }

    // Open ground keeps top albedo (desktop topW > 0.92 early-out). Cliffs sample under.
    vec3 finalColor = topCol;
    float underCut = slopeBlend < 0.92 ? (uPlanetGroundQuality < 0.5 ? 0.88 : 0.92) : 1.0;
    if (slopeBlend < underCut)
    {
        vec3 underCol;
        // High and below: one under-layer sample from the winning biome.
        if (uPlanetGroundQuality < 2.5)
        {
            vec3 topSample = maxBiome == 0 ? t0 : maxBiome == 1 ? t1 : maxBiome == 2 ? t2 : maxBiome == 3 ? t3
                : maxBiome == 4 ? t4 : maxBiome == 5 ? t5 : maxBiome == 6 ? t6 : t7;
            underCol = underForBiome(maxBiome, vWorldPos, projN, topSample, nDotRadial);
        }
        else
        {
            underCol = vec3(0.0);
            if (w0 > 0.0) underCol += underForBiome(0, vWorldPos, projN, t0, nDotRadial) * w0;
            if (w1 > 0.0) underCol += underForBiome(1, vWorldPos, projN, t1, nDotRadial) * w1;
            if (w2 > 0.0) underCol += underForBiome(2, vWorldPos, projN, t2, nDotRadial) * w2;
            if (w3 > 0.0) underCol += underForBiome(3, vWorldPos, projN, t3, nDotRadial) * w3;
            if (w4 > 0.0) underCol += underForBiome(4, vWorldPos, projN, t4, nDotRadial) * w4;
            if (w5 > 0.0) underCol += underForBiome(5, vWorldPos, projN, t5, nDotRadial) * w5;
            if (w6 > 0.0) underCol += underForBiome(6, vWorldPos, projN, t6, nDotRadial) * w6;
            if (w7 > 0.0) underCol += underForBiome(7, vWorldPos, projN, t7, nDotRadial) * w7;
            if (wSum > 0.001) underCol /= wSum;
        }
        finalColor = mix(underCol, topCol, slopeBlend);
    }

    float distFromCenter = length(vWorldPos - uPlanetCenter);
    // Only deep interiors/caves kill weather. The old ±2m crust band zeroed snow on
    // almost all temperate hills below the max radius peak.
    float outdoor = smoothstep(uPlanetRadius - 160.0, uPlanetRadius - 48.0, distFromCenter);
    float interior = 1.0 - outdoor;
    float weatherOn = clamp(uWeatherEnabled, 0.0, 1.0) * outdoor;
    float groundFlat = smoothstep(0.28, 0.72, slope);
    float wetAmt = clamp(uWetness, 0.0, 1.0) * weatherOn;
    float snowAmt = clamp(uSnowCoverage, 0.0, 1.0) * weatherOn;
    float wetSheen = wetAmt * groundFlat * (1.0 - snowAmt);
    float nDetail = 0.5;
    float puddle = 0.0;
    if (wetAmt > 0.001 || snowAmt > 0.001)
    {
        vec3 puddleCoord = radialDir * max(uPlanetRadius, 1.0) * 0.045;
        nDetail = wetHash3(floor(puddleCoord * 1.7 + vec3(4.7, 11.2, 2.9)));
        if (wetAmt > 0.001)
        {
            float nLow = wetHash3(floor(puddleCoord));
            float puddleMask = smoothstep(0.48, 0.66, nLow * 0.82 + nDetail * 0.18) * groundFlat;
            puddle = wetSheen * puddleMask;
        }
    }
    finalColor *= mix(vec3(1.0), vec3(0.86, 0.90, 0.93), wetSheen * 0.28);
    finalColor *= mix(vec3(1.0), vec3(0.72, 0.80, 0.85), puddle * 0.30);

    // Snow replaces albedo before lighting so night/fog still reads as white cover.
    float snowMask = snowAmt * mix(0.55, 1.0, groundFlat) * mix(0.75, 1.0, nDetail);
    vec3 snowColor = vec3(0.93, 0.95, 0.98);
    finalColor = mix(finalColor, snowColor, snowMask);

    vec3 V = normalize(uCamPos - vWorldPos);
    float ao = mix(1.0, 0.35, clamp(-nDotRadial, 0.0, 1.0));

    // Dielectric crust: wet/puddles polish roughness; snow mid-rough.
    float metallic = 0.0;
    float roughness = mix(0.88, 0.28, wetSheen * 0.55 + puddle * 0.75);
    roughness = mix(roughness, 0.52, snowMask);
    roughness = clamp(roughness, 0.04, 1.0);

#ifdef GBUFFER_PASS
    WritePlanetGBuffer(finalColor, N, roughness, ao * mix(1.0, 0.75, interior), V, radialDir);
#else
    vec3 L = normalize(-uLightDir);
    float clouds = clamp(uCloudiness, 0.0, 1.0);
    // Overcast / weather fog: lift the CSM floor and add fill so faceted crust
    // self-shadow does not read as black angular blotches.
    float shadow = SampleShadowCascaded(vWorldPos, N, uLightDir, 0.004 + clouds * 0.003, 0.04);
    shadow = mix(shadow, max(shadow, 0.42), clouds * 0.85);
    vec3 F0 = mix(vec3(0.04), finalColor, metallic);

    float sunScale = mix(1.0, 0.72, clouds) * mix(1.0, 0.75, interior);
    vec3 radiance = uLightColor * max(uDiffuseK, 0.0) * sunScale;
    vec3 Lo = EvaluateCookTorrance(N, V, L, finalColor, metallic, roughness, F0, radiance) * shadow * PI;

    if (uPlanetClusteredLights != 0)
    {
        float viewDepth = max(-(uView * vec4(vWorldPos, 1.0)).z, 0.0);
        ivec2 cl = ClusterLookup(gl_FragCoord.xy, viewDepth);
        int maxPer = min(int(uClusterDims.w), 16);
        for (int k = 0; k < 16; k++)
        {
            if (k >= cl.y || k >= maxPer) break;
            vec4 r0, r1, r2, r3;
            ClusterLightData(ClusterLightIndex(cl.x + k), r0, r1, r2, r3);
            vec3 toP = r0.xyz - vWorldPos;
            float pDist = length(toP);
            float pRange = max(r0.w, 0.001);
            if (pDist >= pRange) continue;
            vec3 pL = toP / max(pDist, 0.0001);
            float pAtten = LocalLightAttenuation(pDist, pRange, int(r3.w + 0.5));
            if (r2.w > 0.5)
                pAtten *= smoothstep(r3.y, max(r3.x, r3.y + 0.0001), dot(-pL, normalize(r2.xyz)));
            if (pAtten <= 0.0001) continue;
            Lo += EvaluateCookTorrance(N, V, pL, finalColor, metallic, roughness, F0, r1.rgb * max(r1.a, 0.0) * pAtten) * PI;
        }
    }
    else if (uPlanetFwdLightCount > 0)
    {
        for (int i = 0; i < MAX_PLANET_FWD_LIGHTS; i++)
        {
            if (i >= uPlanetFwdLightCount) break;
            vec4 pr = uPlanetFwdPosRange[i];
            vec3 toP = pr.xyz - vWorldPos;
            float pDist = length(toP);
            float pRange = max(pr.w, 0.001);
            if (pDist >= pRange) continue;
            vec3 pL = toP / max(pDist, 0.0001);
            vec4 dt = uPlanetFwdDirType[i];
            vec4 cn = uPlanetFwdCone[i];
            float pAtten = LocalLightAttenuation(pDist, pRange, int(cn.w + 0.5));
            if (dt.w > 0.5)
                pAtten *= smoothstep(cn.y, max(cn.x, cn.y + 0.0001), dot(-pL, normalize(dt.xyz)));
            if (pAtten <= 0.0001) continue;
            vec4 pc = uPlanetFwdColor[i];
            Lo += EvaluateCookTorrance(N, V, pL, finalColor, metallic, roughness, F0, pc.rgb * max(pc.a, 0.0) * pAtten) * PI;
        }
    }
    else
    {
        if (uPointCount > 0) addPointLightPbr(Lo, finalColor, metallic, roughness, F0, N, V, vWorldPos, uPointPosRange[0], uPointColor[0]);
        if (uPointCount > 1) addPointLightPbr(Lo, finalColor, metallic, roughness, F0, N, V, vWorldPos, uPointPosRange[1], uPointColor[1]);
        if (uPointCount > 2) addPointLightPbr(Lo, finalColor, metallic, roughness, F0, N, V, vWorldPos, uPointPosRange[2], uPointColor[2]);
        if (uPointCount > 3) addPointLightPbr(Lo, finalColor, metallic, roughness, F0, N, V, vWorldPos, uPointPosRange[3], uPointColor[3]);
    }

    float probeSkyVis = uHasLightProbeSample != 0 ? clamp(uLightProbeSample.x, 0.0, 1.0) : 1.0;
    vec3  probeBounce = uHasLightProbeSample != 0 ? uLightProbeSample.yzw : vec3(0.0);
    float ambLevel = max(uAmbient, 0.12) * mix(1.0, 0.75, interior) * mix(1.0, 1.18, clouds);
    float ambShadow = mix(0.55, 1.0, shadow);
    vec3 Fenv = FresnelSchlickRoughness(max(dot(N, V), 0.0), F0, roughness);
    vec3 kD = (vec3(1.0) - Fenv) * (1.0 - metallic);
    float sky = clamp(dot(N, radialDir), 0.0, 1.0);
    vec3 irr = DiffuseIrradianceApprox(radialDir, ambLevel) * (0.90 + 0.55 * sky) * probeSkyVis + probeBounce;
    vec3 ambient = kD * finalColor * irr * ambShadow * ao;

    vec3 R = reflect(-V, N);
    vec3 skyRefCol = mix(uAtmoHorizonTint, uAtmoZenithTint, clamp(R.y * 0.5 + 0.5, 0.0, 1.0));
    vec3 prefiltered = mix(ProceduralSkyIBL(R, roughness, ambLevel), skyRefCol, puddle * 0.55);
    vec3 envSpec = EvaluateSpecularIBL(prefiltered, F0, roughness, max(dot(N, V), 0.0), 0.5) * (ao * probeSkyVis);
    envSpec *= mix(1.0, 1.35, puddle);

    vec3 lit = ambient + Lo + envSpec;
    lit += evalAtmosphere(vWorldPos, V, radialDir);

    // Keep a bright snow sheen even when ambient is night-dark.
    lit = mix(lit, max(lit, snowColor * 0.22), snowMask * 0.85);
    if (uHdrOutput == 0)
        lit = lit / (lit + vec3(1.0));
    FragColor = vec4(LegacyGammaToLinear(lit), 1.0);
#endif
}

#else

vec3 triplanarArray(sampler2DArray texArr, int layer, vec3 worldPos, vec3 surfN, float t)
{
    // True 3-axis triplanar projection using the actual surface normal raised to a
    // crisp power-4 weight so steep mountain walls and cliffs never smear vertically.
    // Skip negligible axes to cut terrain texture fetches on gentle ground.
    float meters = max(uPlanetRadius, 1.0) / max(t, 0.25);
    vec3 p = (worldPos - uPlanetCenter) / meters;
    vec3 w = abs(surfN);
    w = w * w;
    w = w * w;
    w /= max(w.x + w.y + w.z, 1e-5);
    float fl = float(layer);
    float maxW = max(w.x, max(w.y, w.z));
    // Low/Medium/High: one sample when a face is clearly axis-aligned. Ultra keeps the blend longer.
    float oneAxis = uPlanetGroundQuality < 0.5 ? 0.72 : (uPlanetGroundQuality < 2.5 ? 0.78 : 0.86);
    if (maxW > oneAxis && uPlanetGroundQuality < 2.5)
    {
        if (w.y >= w.x && w.y >= w.z) return texture(texArr, vec3(p.xz, fl)).rgb;
        if (w.x >= w.z) return texture(texArr, vec3(p.yz, fl)).rgb;
        return texture(texArr, vec3(p.xy, fl)).rgb;
    }
    float axisMin = uPlanetGroundQuality < 1.5 ? 0.12 : (uPlanetGroundQuality < 2.5 ? 0.10 : 0.06);
    vec3 sum = vec3(0.0);
    float wSum = 0.0;
    if (w.x > axisMin) { sum += texture(texArr, vec3(p.yz, fl)).rgb * w.x; wSum += w.x; }
    if (w.y > axisMin) { sum += texture(texArr, vec3(p.xz, fl)).rgb * w.y; wSum += w.y; }
    if (w.z > axisMin) { sum += texture(texArr, vec3(p.xy, fl)).rgb * w.z; wSum += w.z; }
    if (wSum < 1e-5)
    {
        if (w.y >= w.x && w.y >= w.z) return texture(texArr, vec3(p.xz, fl)).rgb;
        if (w.x >= w.z) return texture(texArr, vec3(p.yz, fl)).rgb;
        return texture(texArr, vec3(p.xy, fl)).rgb;
    }
    return sum / wSum;
}

vec3 sampleBiome(int idx, vec3 wp, vec3 ba, float t)
{
    return triplanarArray(uBiomeTexArray, clamp(idx, 0, 7), wp, ba, t);
}

vec3 sampleBiomeUnder(int idx, vec3 wp, vec3 ba, float t)
{
    if (idx >= 0 && idx < 4)
        return triplanarArray(uUnderTexArray, idx, wp, ba, t);
    return uBiomeUnderColor[clamp(idx, 0, 7)];
}

float sampleDigDepthMeters(vec3 radialDir)
{
    if (uUsePlanetDig == 0) return 0.0;
    int face;
    vec2 uv;
    sphereToCube(normalize(radialDir), face, uv);
    vec2 atlasUv = faceUvToAtlas(face, uv);
    // R stores dig delta; digging subtracts height so delta is negative.
    float dig = -texture(uPlanetDigAtlas, atlasUv).r;
    return max(dig, 0.0);
}

void samplePlanetSplat(vec3 radialDir, out float w[8])
{
    int face;
    vec2 uv;
    sphereToCube(normalize(radialDir), face, uv);
    vec2 atlasUv = faceUvToAtlas(face, uv);
    vec4 s0 = texture(uPlanetSplat0, atlasUv);
    vec4 s1 = texture(uPlanetSplat1, atlasUv);
    w[0] = s0.r; w[1] = s0.g; w[2] = s0.b; w[3] = s0.a;
    w[4] = s1.r; w[5] = s1.g; w[6] = s1.b; w[7] = s1.a;
    float sum = 0.0;
    for (int i = 0; i < 8; i++) sum += max(w[i], 0.0);
    if (sum < 1e-4)
    {
        w[0] = 1.0;
        for (int i = 1; i < 8; i++) w[i] = 0.0;
        return;
    }
    float inv = 1.0 / sum;
    for (int i = 0; i < 8; i++) w[i] = max(w[i], 0.0) * inv;
}

vec3 evalBiome(int idx, vec3 worldPos, vec3 ba, float slopeBlend, float nDotRadial, float digBlend)
{
    float t = uBiomeTiling[idx];
    vec3 texCol = sampleBiome(idx, worldPos, ba, t);
    vec3 baseCol = uBiomeBaseColor[idx];
    vec3 underCol = uBiomeUnderColor[idx];

    float lum = dot(texCol, vec3(0.299, 0.587, 0.114));
    vec3 topCol = (lum > 0.98) ? baseCol : texCol;

    // Open ground is the top albedo. The second texture is only for cliffs and digs.
    float topW = slopeBlend * (1.0 - digBlend);
    float underCut = uPlanetGroundQuality < 0.5 ? 0.88 : 0.92;
    if (topW > underCut)
        return topCol;

    // High and below keep cliff color from the under tint; Ultra still samples the under map.
    if (uPlanetGroundQuality >= 2.5)
    {
        float ut = max(uBiomeUnderTiling[idx], 0.25);
        vec3 underTex = (uBiomeHasUnder[idx] > 0.5)
            ? sampleBiomeUnder(idx, worldPos, ba, ut)
            : sampleBiome(idx, worldPos, ba, ut);
        float ulum = dot(underTex, vec3(0.299, 0.587, 0.114));
        underCol = (ulum > 0.98) ? underCol : underTex;
    }

    // Grey floor is for outward cliffs only; inward cave rock keeps biome under-color.
    underCol = mix(underCol, max(underCol, vec3(0.12)), clamp(nDotRadial, 0.0, 1.0));
    vec3 cliffCol = mix(underCol, topCol * 0.62, 0.22);

    return mix(cliffCol, topCol, topW);
}

float wetHash3(vec3 p)
{
    return fract(sin(dot(p, vec3(127.1, 311.7, 74.7))) * 43758.5453);
}

float wetValueNoise3(vec3 p)
{
    vec3 i = floor(p);
    vec3 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    float n000 = wetHash3(i + vec3(0.0, 0.0, 0.0));
    float n100 = wetHash3(i + vec3(1.0, 0.0, 0.0));
    float n010 = wetHash3(i + vec3(0.0, 1.0, 0.0));
    float n110 = wetHash3(i + vec3(1.0, 1.0, 0.0));
    float n001 = wetHash3(i + vec3(0.0, 0.0, 1.0));
    float n101 = wetHash3(i + vec3(1.0, 0.0, 1.0));
    float n011 = wetHash3(i + vec3(0.0, 1.0, 1.0));
    float n111 = wetHash3(i + vec3(1.0, 1.0, 1.0));
    float z0 = mix(mix(n000, n100, f.x), mix(n010, n110, f.x), f.y);
    float z1 = mix(mix(n001, n101, f.x), mix(n011, n111, f.x), f.y);
    return mix(z0, z1, f.z);
}

float wetFbm3(vec3 p)
{
    float v = 0.0;
    float a = 0.55;
    for (int i = 0; i < 3; i++)
    {
        v += a * wetValueNoise3(p);
        p = p * 2.03 + vec3(17.3, 9.1, 13.7);
        a *= 0.5;
    }
    return v;
}

void main()
{
    vec3 N = normalize(vWorldNormal);
    vec3 radialDir = normalize(vWorldPos - uPlanetCenter);
    float nDotRadial = dot(N, radialDir);

    float slope = abs(nDotRadial);
    float cliffFactor = smoothstep(0.10, 0.35, 1.0 - slope);
    float slopeBlend = 1.0 - cliffFactor;
    float digDepth = sampleDigDepthMeters(radialDir);
    float digBlend = smoothstep(0.25, 2.0, digDepth);

    // Always project triplanar weights from the true geometric surface normal so
    // hillsides, cliffs, and dug walls never stretch vertically along a radial axis.
    vec3 projDir = N;

    vec3 finalColor = vec3(0.0);
    float totalWeight = 0.0;

    float skipW = uPlanetGroundQuality < 0.5 ? 0.12 : (uPlanetGroundQuality < 1.5 ? 0.06 : (uPlanetGroundQuality < 2.5 ? 0.05 : 0.035));

    if (uUsePlanetSplat != 0)
    {
        float sw[8];
        samplePlanetSplat(radialDir, sw);
        int best = 0;
        float bestW = sw[0];
        for (int i = 1; i < 8; i++)
        {
            if (sw[i] > bestW) { bestW = sw[i]; best = i; }
        }
        if (bestW > 0.92)
        {
            finalColor = evalBiome(best, vWorldPos, projDir, slopeBlend, nDotRadial, digBlend);
            totalWeight = 1.0;
        }
        else
        {
            for (int i = 0; i < 8; i++)
            {
                float w = sw[i];
                if (w < skipW) continue;
                finalColor += evalBiome(i, vWorldPos, projDir, slopeBlend, nDotRadial, digBlend) * w;
                totalWeight += w;
            }
        }
    }
    else
    {
        float weights[4] = float[4](vBlendWt.x, vBlendWt.y, vBlendWt.z, vBlendWt.w);
        int   indices[4] = int[4](vBlendIdx.x, vBlendIdx.y, vBlendIdx.z, vBlendIdx.w);
        int best = 0;
        float bestW = weights[0];
        for (int i = 1; i < 4; i++)
        {
            if (weights[i] > bestW) { bestW = weights[i]; best = i; }
        }
        if (bestW > 0.92)
        {
            int idx = clamp(indices[best], 0, 7);
            finalColor = evalBiome(idx, vWorldPos, projDir, slopeBlend, nDotRadial, digBlend);
            totalWeight = 1.0;
        }
        else
        {
            for (int i = 0; i < 4; i++)
            {
                float w = weights[i];
                if (w < skipW) continue;
                int idx = clamp(indices[i], 0, 7);
                finalColor += evalBiome(idx, vWorldPos, projDir, slopeBlend, nDotRadial, digBlend) * w;
                totalWeight += w;
            }
        }
    }

    if (totalWeight > 0.0) finalColor /= totalWeight;
    else finalColor = vec3(0.5);

    float distFromCenter = length(vWorldPos - uPlanetCenter);
    // Only deep interiors/caves kill weather. The old ±2m crust band zeroed snow on
    // almost all temperate hills below the max radius peak.
    float outdoor = smoothstep(uPlanetRadius - 160.0, uPlanetRadius - 48.0, distFromCenter);
    float interior = 1.0 - outdoor;
    float weatherOn = clamp(uWeatherEnabled, 0.0, 1.0) * outdoor;

    // Keep puddles off steep faces where LOD-normal changes make highlights shimmer.
    float groundFlat = smoothstep(0.28, 0.72, slope);
    float wetAmt = clamp(uWetness, 0.0, 1.0) * weatherOn;
    float snowAmt = clamp(uSnowCoverage, 0.0, 1.0) * weatherOn;
    float nDetail = 0.5;
    float wetSheen = 0.0;
    float puddle = 0.0;
    // Skip 32 per-pixel 3D weather noise hashes completely on dry/snow-free frames.
    if (wetAmt > 0.001 || snowAmt > 0.001)
    {
        vec3 puddleCoord = radialDir * max(uPlanetRadius, 1.0) * 0.045;
        nDetail = wetValueNoise3(puddleCoord * 1.7 + vec3(4.7, 11.2, 2.9));
        if (wetAmt > 0.001)
        {
            float nLow = uPlanetGroundQuality < 0.5 ? wetValueNoise3(puddleCoord) : wetFbm3(puddleCoord);
            float puddleMask = smoothstep(0.48, 0.66, nLow * 0.82 + nDetail * 0.18) * groundFlat;
            wetSheen = wetAmt * groundFlat * (1.0 - snowAmt);
            puddle = wetSheen * puddleMask;
        }
    }

    finalColor *= mix(vec3(1.0), vec3(0.86, 0.90, 0.93), wetSheen * 0.28);
    finalColor *= mix(vec3(1.0), vec3(0.72, 0.80, 0.85), puddle * 0.30);

    // Snow replaces albedo before lighting so night/fog still reads as white cover.
    float snowMask = snowAmt * mix(0.55, 1.0, groundFlat) * mix(0.75, 1.0, nDetail);
    vec3 snowColor = vec3(0.93, 0.95, 0.98);
    finalColor = mix(finalColor, snowColor, snowMask);

    vec3 V = normalize(uCamPos - vWorldPos);
    float ao = mix(1.0, 0.35, clamp(-nDotRadial, 0.0, 1.0));

    float metallic = 0.0;
    float roughness = mix(0.88, 0.28, wetSheen * 0.55 + puddle * 0.75);
    roughness = mix(roughness, 0.52, snowMask);
    roughness = clamp(roughness, 0.04, 1.0);

#ifdef GBUFFER_PASS
    WritePlanetGBuffer(finalColor, N, roughness, ao * mix(1.0, 0.75, interior), V, radialDir);
#else
    vec3 L = normalize(-uLightDir);
    float clouds = clamp(uCloudiness, 0.0, 1.0);
    // Overcast / weather fog: lift the CSM floor and add fill so faceted crust
    // self-shadow does not read as black angular blotches.
    float shadow = SampleShadowCascaded(vWorldPos, N, uLightDir, 0.004 + clouds * 0.003, 0.04);
    shadow = mix(shadow, max(shadow, 0.42), clouds * 0.85);
    vec3 F0 = mix(vec3(0.04), finalColor, metallic);

    float sunScale = mix(1.0, 0.72, clouds) * mix(1.0, 0.75, interior);
    vec3 radiance = uLightColor * max(uDiffuseK, 0.0) * sunScale;
    vec3 Lo = EvaluateCookTorrance(N, V, L, finalColor, metallic, roughness, F0, radiance) * shadow * PI;

    if (uPlanetClusteredLights != 0)
    {
        float viewDepth = max(-(uView * vec4(vWorldPos, 1.0)).z, 0.0);
        ivec2 cl = ClusterLookup(gl_FragCoord.xy, viewDepth);
        int maxPer = int(uClusterDims.w);
        for (int k = 0; k < cl.y && k < maxPer; k++)
        {
            vec4 r0, r1, r2, r3;
            ClusterLightData(ClusterLightIndex(cl.x + k), r0, r1, r2, r3);
            vec3 toP = r0.xyz - vWorldPos;
            float pDist = length(toP);
            float pRange = max(r0.w, 0.001);
            if (pDist >= pRange) continue;
            vec3 pL = toP / max(pDist, 0.0001);
            float pAtten = LocalLightAttenuation(pDist, pRange, int(r3.w + 0.5));
            if (r2.w > 0.5)
                pAtten *= smoothstep(r3.y, max(r3.x, r3.y + 0.0001), dot(-pL, normalize(r2.xyz)));
            if (pAtten <= 0.0001) continue;
            Lo += EvaluateCookTorrance(N, V, pL, finalColor, metallic, roughness, F0, r1.rgb * max(r1.a, 0.0) * pAtten) * PI;
        }
    }
    else if (uPlanetFwdLightCount > 0)
    {
        for (int i = 0; i < MAX_PLANET_FWD_LIGHTS; i++)
        {
            if (i >= uPlanetFwdLightCount) break;
            vec4 pr = uPlanetFwdPosRange[i];
            vec3 toP = pr.xyz - vWorldPos;
            float pDist = length(toP);
            float pRange = max(pr.w, 0.001);
            if (pDist >= pRange) continue;
            vec3 pL = toP / max(pDist, 0.0001);
            vec4 dt = uPlanetFwdDirType[i];
            vec4 cn = uPlanetFwdCone[i];
            float pAtten = LocalLightAttenuation(pDist, pRange, int(cn.w + 0.5));
            if (dt.w > 0.5)
                pAtten *= smoothstep(cn.y, max(cn.x, cn.y + 0.0001), dot(-pL, normalize(dt.xyz)));
            if (pAtten <= 0.0001) continue;
            vec4 pc = uPlanetFwdColor[i];
            Lo += EvaluateCookTorrance(N, V, pL, finalColor, metallic, roughness, F0, pc.rgb * max(pc.a, 0.0) * pAtten) * PI;
        }
    }
    else
    {
        for (int i = 0; i < 4; i++)
        {
            if (i >= uPointCount) break;
            addPointLightPbr(Lo, finalColor, metallic, roughness, F0, N, V, vWorldPos,
                uPointPosRange[i], uPointColor[i]);
        }
    }

    float probeSkyVis = uHasLightProbeSample != 0 ? clamp(uLightProbeSample.x, 0.0, 1.0) : 1.0;
    vec3  probeBounce = uHasLightProbeSample != 0 ? uLightProbeSample.yzw : vec3(0.0);
    float ambLevel = max(uAmbient, 0.12) * mix(1.0, 0.75, interior) * mix(1.0, 1.18, clouds);
    float ambShadow = mix(0.55, 1.0, shadow);
    vec3 Fenv = FresnelSchlickRoughness(max(dot(N, V), 0.0), F0, roughness);
    vec3 kD = (vec3(1.0) - Fenv) * (1.0 - metallic);
    float sky = clamp(dot(N, radialDir), 0.0, 1.0);
    vec3 irr = DiffuseIrradianceApprox(radialDir, ambLevel) * (0.90 + 0.55 * sky) * probeSkyVis + probeBounce;
    vec3 ambient = kD * finalColor * irr * ambShadow * ao;

    vec3 R = reflect(-V, N);
    vec3 skyRefCol = mix(uAtmoHorizonTint, uAtmoZenithTint, clamp(R.y * 0.5 + 0.5, 0.0, 1.0));
    vec3 prefiltered = mix(ProceduralSkyIBL(R, roughness, ambLevel), skyRefCol, puddle * 0.55);
    vec3 envSpec = EvaluateSpecularIBL(prefiltered, F0, roughness, max(dot(N, V), 0.0), 0.5) * (ao * probeSkyVis);
    envSpec *= mix(1.0, 1.35, puddle);

    vec3 lit = ambient + Lo + envSpec;
    lit += evalAtmosphere(vWorldPos, V, radialDir);
    // Keep a bright snow sheen even when ambient is night-dark.
    lit = mix(lit, max(lit, snowColor * 0.22), snowMask * 0.85);
    if (uHdrOutput == 0)
        lit = lit / (lit + vec3(1.0));

    FragColor = vec4(LegacyGammaToLinear(lit), 1.0);
#endif
}

#endif
