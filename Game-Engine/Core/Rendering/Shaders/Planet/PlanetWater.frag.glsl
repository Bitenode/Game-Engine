#version 330 core

in vec3 vWorldPos;
in vec3 vWorldNormal;
in vec2 vUV;
in float vWaveCrest;
flat in int vBodyIdx;
flat in int vShoreBiomeIdx;

uniform vec3 uPlanetCenter;
uniform float uSeaLevel;
uniform float uDepthRange;

uniform vec4 uShallowColor;
uniform vec4 uDeepColor;
uniform vec4 uDeepestColor;
uniform vec4 uBodyShallow[8];
uniform vec4 uBodyDeep[8];
uniform vec4 uBodyDeepest[8];
uniform int uWaterBodyCount;
uniform vec3 uBiomeBaseColor[8];
uniform int uBiomeColorCount;
uniform float uShorelineThreshold;
uniform float uShorelineSoftness;
uniform float uShoreBiomeBlend;

uniform float uFresnelPower;
uniform float uReflectivity;
uniform float uTransparency;
uniform float uWaterWaveSpeed;
uniform float uWaterRippleStrength;
uniform float uWaterRippleScale;
uniform float uWaterRoughness;
uniform float uWaterScatterStrength;

#include "Common/FrameGlobals.glsl"
#include "Common/LightingGlobals.glsl"
#include "Common/ColorSpace.glsl"

uniform vec3 uSkyColor;
uniform int uHdrOutput;   // 1 = linear HDR scene target (PostProcess tone-maps)
uniform float uTime;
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
uniform vec3 uAtmoZenithTint;
uniform vec3 uAtmoHorizonTint;
uniform float uPlanetRadius;

uniform sampler2D uWaterNormalMap;
uniform sampler2D uWaterTexture;
uniform int uHasWaterNormalMap;
uniform int uHasWaterTexture;

uniform int uFoamEnabled;
uniform float uFoamThreshold;
uniform float uFoamIntensity;
uniform vec4 uFoamColor;

out vec4 FragColor;

vec3 sampleBiomeColor(int idx)
{
    if (uBiomeColorCount <= 0) return uShallowColor.rgb;
    int clampedIdx = clamp(idx, 0, min(7, uBiomeColorCount - 1));
    if (clampedIdx == 0) return uBiomeBaseColor[0];
    if (clampedIdx == 1) return uBiomeBaseColor[1];
    if (clampedIdx == 2) return uBiomeBaseColor[2];
    if (clampedIdx == 3) return uBiomeBaseColor[3];
    if (clampedIdx == 4) return uBiomeBaseColor[4];
    if (clampedIdx == 5) return uBiomeBaseColor[5];
    if (clampedIdx == 6) return uBiomeBaseColor[6];
    return uBiomeBaseColor[7];
}

float atmoPow(float x, float e)
{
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
    float altitude = max(length(worldPos - uPlanetCenter) - uPlanetRadius, 0.0);
    float atmoDepth = clamp(altitude / max(uAtmoHeight, 1.0), 0.0, 1.0);
    float density = exp(-atmoDepth * max(uAtmoDensityFalloff, 0.1));
    float horizon = atmoPow(clamp(1.0 - abs(dot(viewDir, radialDir)), 0.0, 1.0), 1.8) * max(uAtmoHorizonBlend, 0.0);
    vec3 sun = atmoSun(uAtmoSunDir);
    float sunForward = atmoPow(clamp(dot(viewDir, sun), 0.0, 1.0), 4.0);
    float sunset = atmoPow(1.0 - clamp(dot(radialDir, sun), 0.0, 1.0), 2.0) * max(uAtmoSunsetBoost, 0.0);
    vec3 grad = mix(uAtmoHorizonTint, uAtmoZenithTint, clamp(radialDir.y * 0.5 + 0.5, 0.0, 1.0));
    if (uLinearColorSpace) grad = SrgbToLinearHdr(grad);
    vec3 rayleigh = grad * (0.3 + horizon * 0.9) * max(uAtmoRayleigh, 0.0);
    vec3 mie = vec3(1.0, 0.96, 0.90) * (sunForward * 0.7 + sunset * 0.35) * max(uAtmoMie, 0.0);
    return (rayleigh + mie) * density * max(uAtmoSunIntensity, 0.01) * clamp(uAtmoBlend, 0.0, 1.5);
}

// ── Procedural molten basalt / pahoehoe lava (3D sphere-seamless, precision-safe) ──
vec3 lavaHash3(vec3 p)
{
    p = fract(mod(p, 256.0) * vec3(0.1031, 0.1030, 0.0973));
    p += dot(p, p.yxz + 33.33);
    return fract((p.xxy + p.yxx) * p.zyx);
}

float lavaHash1(vec3 p)
{
    p = fract(mod(p, 256.0) * 0.1031);
    p += dot(p, p.yzx + 33.33);
    return fract((p.x + p.y) * p.z);
}

float lavaNoise3(vec3 p)
{
    vec3 i = floor(p);
    vec3 f = fract(p);
    vec3 u = f * f * (3.0 - 2.0 * f);

    float n000 = lavaHash1(i + vec3(0.0, 0.0, 0.0));
    float n100 = lavaHash1(i + vec3(1.0, 0.0, 0.0));
    float n010 = lavaHash1(i + vec3(0.0, 1.0, 0.0));
    float n110 = lavaHash1(i + vec3(1.0, 1.0, 0.0));
    float n001 = lavaHash1(i + vec3(0.0, 0.0, 1.0));
    float n101 = lavaHash1(i + vec3(1.0, 0.0, 1.0));
    float n011 = lavaHash1(i + vec3(0.0, 1.0, 1.0));
    float n111 = lavaHash1(i + vec3(1.0, 1.0, 1.0));

    float nx00 = mix(n000, n100, u.x);
    float nx10 = mix(n010, n110, u.x);
    float nx01 = mix(n001, n101, u.x);
    float nx11 = mix(n011, n111, u.x);
    float nxy0 = mix(nx00, nx10, u.y);
    float nxy1 = mix(nx01, nx11, u.y);
    return mix(nxy0, nxy1, u.z);
}

// Returns x = F2 - F1 (distance to closest plate fissure), y = per-plate id in [0,1].
vec2 lavaVoronoi3(vec3 p)
{
    vec3 cell = floor(p);
    vec3 local = fract(p);
    float f1 = 8.0;
    float f2 = 8.0;
    float plateId = 0.0;

    for (int dz = -1; dz <= 1; dz++)
    {
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                vec3 offset = vec3(float(dx), float(dy), float(dz));
                vec3 rnd = lavaHash3(cell + offset);
                vec3 diff = offset + (0.15 + 0.70 * rnd) - local;
                float d2 = dot(diff, diff);
                if (d2 < f1)
                {
                    f2 = f1;
                    f1 = d2;
                    plateId = rnd.x;
                }
                else if (d2 < f2)
                {
                    f2 = d2;
                }
            }
        }
    }
    return vec2(sqrt(f2) - sqrt(f1), plateId);
}

// Physical blackbody ramp: dark basalt -> deep cherry -> molten orange -> white-yellow core.
vec3 lavaBlackbody(float heat)
{
    float h = clamp(heat, 0.0, 1.35);
    vec3 cDark   = vec3(0.0);
    vec3 cCherry = vec3(0.46, 0.028, 0.004);
    vec3 cOrange = vec3(1.75, 0.30, 0.015);
    vec3 cGold   = vec3(3.60, 1.38, 0.12);
    vec3 cWhite  = vec3(5.80, 3.85, 1.35);

    vec3 col = mix(cDark, cCherry, smoothstep(0.16, 0.36, h));
    col = mix(col, cOrange, smoothstep(0.34, 0.62, h));
    col = mix(col, cGold,   smoothstep(0.58, 0.88, h));
    col = mix(col, cWhite,  smoothstep(0.86, 1.24, h));
    return col;
}

float evalLavaRelief(vec3 flowP, vec3 lp, vec3 warp, float primaryCrack)
{
    float ropy = lavaNoise3(flowP * 3.8 + vec3(sin(flowP.z * 2.4), 0.0, cos(flowP.x * 2.4)) * 0.22);
    float grit = lavaNoise3(lp * 10.5 + warp * 0.45);
    float plate = 1.0 - primaryCrack;
    return plate * (0.62 + 0.24 * ropy + 0.14 * grit);
}

vec3 evalLifelikeLava(vec3 worldPos, vec3 radialDir, vec3 T, vec3 B, vec3 V, vec3 L, float edgeMask, bool linearCs)
{
    // Planet-local 3D coords so lava has zero UV/pole seams anywhere on the sphere.
    vec3 lp = (worldPos - uPlanetCenter) * 0.22;
    float t = uTime;

    // Two-stage creeping domain warp for thick viscous magma convection.
    vec3 drift1 = vec3(t * 0.085, t * 0.045, -t * 0.070);
    vec3 w1 = vec3(
        lavaNoise3(lp * 0.55 + drift1),
        lavaNoise3(lp * 0.55 + vec3(17.3, 9.1, 23.7) - drift1 * 0.80),
        lavaNoise3(lp * 0.55 + vec3(41.2, 31.8, 11.4) + drift1 * 0.60)
    ) * 2.0 - 1.0;

    vec3 wp = lp + w1 * 0.88;
    vec3 w2 = vec3(
        lavaNoise3(wp * 1.35 - drift1 * 1.35),
        lavaNoise3(wp * 1.35 + vec3(5.7, 19.4, 3.2) + drift1 * 1.05),
        lavaNoise3(wp * 1.35 + vec3(29.1, 7.6, 15.9) - drift1 * 1.15)
    ) * 2.0 - 1.0;
    vec3 flowP = wp + w2 * 0.36;

    // Cooling basalt crust plates separated by jagged glowing fissures.
    vec2 vor = lavaVoronoi3(flowP * 0.76);
    float edgeDist = vor.x;
    float plateAge = vor.y;

    // Slow thermal convection surge across the caldera / river.
    float surge = lavaNoise3(lp * 0.34 - vec3(t * 0.03, t * 0.055, t * 0.075));
    float bankHeat = smoothstep(0.28, 0.84, edgeMask);

    // Hotter zones widen plate fractures into open molten channels.
    float crackWidth = mix(0.16, 0.30, smoothstep(0.32, 0.82, surge) * (0.55 + 0.45 * bankHeat));
    float primaryCrack = 1.0 - smoothstep(0.02, crackWidth, edgeDist);
    float crackCore    = 1.0 - smoothstep(0.00, crackWidth * 0.42, edgeDist);

    // Secondary branching micro-veins tearing through younger crust plates.
    float r1 = 1.0 - abs(lavaNoise3(flowP * 2.15 + drift1 * 0.85) * 2.0 - 1.0);
    float r2 = 1.0 - abs(lavaNoise3(flowP * 4.50 - drift1 * 1.25) * 2.0 - 1.0);
    float veins = pow(r1, 4.5) * 0.72 + pow(r2, 5.5) * 0.38;

    // Ropy pahoehoe folds and fine volcanic basalt grit on cooled crust.
    float ropy = lavaNoise3(flowP * 3.8 + vec3(sin(flowP.z * 2.4), 0.0, cos(flowP.x * 2.4)) * 0.22);
    float grit = lavaNoise3(lp * 10.5 + w1 * 0.45);

    // Combine temperature field: cool thick plates, glowing fractures, hot upwelling cores.
    float plateThinGlow = (1.0 - plateAge) * 0.20 * (0.55 + 0.45 * surge);
    float openPocket = smoothstep(0.62, 0.90, surge) * smoothstep(0.35, 0.90, r1) * 0.55;
    float heat = plateThinGlow
               + primaryCrack * (0.56 + 0.34 * surge)
               + crackCore * (0.34 + 0.26 * r2)
               + veins * mix(0.30, 0.65, plateAge)
               + openPocket;
    heat *= mix(0.68, 1.08, bankHeat);

    // Subtle grazing self-occlusion: raised dark crust partially hides recessed fissures.
    float NdotVBase = max(dot(radialDir, V), 0.0);
    heat *= mix(0.84, 1.0, smoothstep(0.05, 0.45, NdotVBase));

    // Perturbed rocky normal for solid 3D crust plates.
    float eps = 0.08;
    float hC = evalLavaRelief(flowP, lp, w1, primaryCrack);
    float hT = evalLavaRelief(flowP + T * eps, lp + T * eps, w1, primaryCrack);
    float hB = evalLavaRelief(flowP + B * eps, lp + B * eps, w1, primaryCrack);
    vec3 crustN = normalize(radialDir + T * ((hC - hT) * 3.2) + B * ((hC - hB) * 3.2));

    // Lit dark basalt / obsidian crust (charcoal rock + subtle glassy volcanic sheen).
    vec3 basaltDark = vec3(0.032, 0.028, 0.030);
    vec3 basaltAsh  = vec3(0.095, 0.076, 0.068);
    vec3 crustAlbedo = mix(basaltDark, basaltAsh, clamp(ropy * 0.55 + grit * 0.45, 0.0, 1.0));
    if (linearCs) crustAlbedo = SrgbToLinear(crustAlbedo);

    float crustNdotL = max(dot(crustN, L), 0.0);
    vec3 H = normalize(L + V);
    float crustSpec = pow(max(dot(crustN, H), 0.0), 44.0) * (0.14 + 0.16 * (1.0 - grit));
    float crustFresnel = pow(1.0 - max(dot(crustN, V), 0.0), 4.0);
    vec3 skyCol = linearCs ? SrgbToLinearHdr(uSkyColor) : uSkyColor;
    float ambientLit = max(uAmbient, linearCs ? 0.045 : 0.20);
    vec3 litCrust = crustAlbedo * (ambientLit + crustNdotL * 0.72 * uDiffuseK)
                  + vec3(crustSpec) * (0.65 + 0.35 * crustNdotL)
                  + skyCol * (crustFresnel * 0.07);

    // Warm bounce from neighboring incandescent cracks onto raised basalt rims.
    float rimGlow = smoothstep(crackWidth * 2.1, crackWidth * 0.35, edgeDist) * (1.0 - primaryCrack * 0.6);
    vec3 rimBounce = vec3(0.55, 0.10, 0.012) * (rimGlow * (0.35 + 0.65 * surge) * (0.5 + 0.5 * bankHeat));

    // Self-illuminated blackbody magma emission.
    vec3 emission = lavaBlackbody(heat);
    if (linearCs)
    {
        emission = SrgbToLinearHdr(emission);
        rimBounce = SrgbToLinearHdr(rimBounce);
    }

    float moltenCover = smoothstep(0.22, 0.52, heat);
    vec3 lavaColor = litCrust * (1.0 - moltenCover * 0.88) + rimBounce + emission;

    // Gentle atmospheric haze so distant volcano calderas sit naturally in the world.
    lavaColor += evalAtmosphere(worldPos, V, radialDir) * 0.22;
    return lavaColor;
}

// ── 3D sphere-seamless procedural water ripples & organic shoreline foam ──
float evalWaterHeight(vec3 wp, float t, float scale)
{
    vec3 p1 = wp * (0.28 * scale) + vec3(t * 0.34, t * 0.12, -t * 0.26);
    vec3 p2 = wp * (0.68 * scale) + vec3(-t * 0.42, t * 0.19, t * 0.37) + vec3(13.7, 7.1, 21.4);
    vec3 p3 = wp * (1.55 * scale) + vec3(t * 0.58, -t * 0.24, t * 0.49) + vec3(31.2, 19.5, 5.8);
    float n1 = lavaNoise3(p1);
    float n2 = lavaNoise3(p2);
    float n3 = lavaNoise3(p3);
    return n1 * 0.52 + n2 * 0.31 + n3 * 0.17;
}

vec3 evalWaterDetailNormal(vec3 baseN, vec3 worldPos, vec3 T, vec3 B, float viewDist)
{
    float strength = max(uWaterRippleStrength, 0.0);
    if (strength <= 0.001) return baseN;

    // Fade fine ripples smoothly to zero at orbital/interplanetary range so far oceans stay clean.
    float farFade = 1.0 - smoothstep(1200.0, 5000.0, viewDist);
    if (farFade <= 0.001) return baseN;
    float distFade = exp(-viewDist * 0.0032);
    float effStrength = strength * mix(0.22, 1.0, distFade) * farFade;
    float scale = max(uWaterRippleScale, 0.1);
    float t = uTime * max(uWaterWaveSpeed, 0.0);
    vec3 wp = worldPos - uPlanetCenter;

    float eps = 0.22 / scale;
    float hC = evalWaterHeight(wp, t, scale);
    float hT = evalWaterHeight(wp + T * eps, t, scale);
    float hB = evalWaterHeight(wp + B * eps, t, scale);

    vec3 rippleN = normalize(baseN + T * ((hC - hT) * 1.45 * effStrength) + B * ((hC - hB) * 1.45 * effStrength));
    return rippleN;
}

float evalWaterGgxSpec(vec3 N, vec3 V, vec3 L, float roughness)
{
    float r = clamp(roughness, 0.025, 0.85);
    float a = r * r;
    float a2 = a * a;
    vec3 H = normalize(L + V);
    float NdotH = max(dot(N, H), 0.0);
    float NdotV = max(dot(N, V), 0.001);
    float NdotL = max(dot(N, L), 0.0);
    float denom = NdotH * NdotH * (a2 - 1.0) + 1.0;
    float D = a2 / max(3.14159265 * denom * denom, 0.0001);
    float k = (r + 1.0) * (r + 1.0) * 0.125;
    float Gv = NdotV / (NdotV * (1.0 - k) + k);
    float Gl = NdotL / (NdotL * (1.0 - k) + k);
    return (D * Gv * Gl) / max(4.0 * NdotV * max(NdotL, 0.001), 0.001) * NdotL;
}

float evalWaterFoam(vec3 worldPos, float shoreWetness, float waveCrest, float viewDist)
{
    float t = uTime * max(uWaterWaveSpeed, 0.0);
    vec3 wp = (worldPos - uPlanetCenter) * 0.55;
    float f1 = lavaNoise3(wp + vec3(t * 0.22, t * 0.08, -t * 0.18));
    float f2 = lavaNoise3(wp * 2.35 - vec3(t * 0.31, -t * 0.12, t * 0.27) + vec3(11.3, 5.7, 17.9));
    float lacy = f1 * 0.58 + f2 * 0.42;

    float shoreBand = 1.0 - smoothstep(0.0, max(uFoamThreshold, 0.05), shoreWetness);
    float shoreFoam = shoreBand * smoothstep(0.32, 0.72, lacy + shoreBand * 0.35);

    float crestBand = smoothstep(0.70, 0.98, waveCrest);
    float crestFoam = crestBand * smoothstep(0.46, 0.80, lacy) * 0.45;

    float farFade = 1.0 - smoothstep(1200.0, 5000.0, viewDist);
    float distFade = mix(0.35, 1.0, exp(-viewDist * 0.0025)) * farFade;
    return clamp((shoreFoam + crestFoam) * uFoamIntensity * distFade, 0.0, 1.0);
}

void main()
{
    float waterMask = clamp(vUV.y, 0.0, 1.0);
    if (waterMask < 0.02) discard;

    vec3 radialDir = normalize(vWorldPos - uPlanetCenter);
    vec3 N = normalize(vWorldNormal);

    vec3 up = abs(radialDir.y) < 0.99 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
    vec3 T = normalize(cross(up, radialDir));
    vec3 B = cross(radialDir, T);

    vec3 V = normalize(uCamPos - vWorldPos);
    vec3 L = normalize(-uLightDir);
    bool linearCs = uLinearColorSpace;

    int shorelineBiomeIdx = vShoreBiomeIdx;
    int bodyIdx = vBodyIdx;
    if (bodyIdx == 6)
    {
        vec3 lavaColor = evalLifelikeLava(vWorldPos, radialDir, T, B, V, L, waterMask, linearCs);
        if (uHdrOutput == 0)
            lavaColor = lavaColor / (lavaColor + vec3(1.0));
        FragColor = vec4(lavaColor, 0.99);
        return;
    }

    float tCoord = dot(vWorldPos, T);
    float bCoord = dot(vWorldPos, B);
    float viewDist = length(uCamPos - vWorldPos);

    if (uHasWaterNormalMap == 1)
    {
        vec2 uv1 = vec2(tCoord, bCoord) * 0.02 + vec2(uTime * 0.01, uTime * 0.008);
        vec2 uv2 = vec2(tCoord, bCoord) * 0.035 + vec2(-uTime * 0.007, uTime * 0.012);
        vec3 n1 = texture(uWaterNormalMap, uv1).rgb * 2.0 - 1.0;
        vec3 n2 = texture(uWaterNormalMap, uv2).rgb * 2.0 - 1.0;
        vec3 detailN = normalize(n1 + n2);
        N = normalize(N + (T * detailN.x + B * detailN.y + radialDir * detailN.z) * 0.3);
    }
    N = evalWaterDetailNormal(N, vWorldPos, T, B, viewDist);

    // Smooth view-angle & shore depth curve (no static per-pixel hash grain).
    float viewAngle = max(dot(V, radialDir), 0.0);
    float apparentDepth = clamp((1.0 - viewAngle) * 0.72 + waterMask * 0.32 - 0.10, 0.0, 1.0);

    vec4 shallowCol = uShallowColor;
    vec4 deepCol = uDeepColor;
    vec4 deepestCol = uDeepestColor;
    if (uWaterBodyCount > 0)
    {
        int clampedBody = clamp(bodyIdx, 0, min(7, uWaterBodyCount - 1));
        if (clampedBody == 0) { shallowCol = uBodyShallow[0]; deepCol = uBodyDeep[0]; deepestCol = uBodyDeepest[0]; }
        else if (clampedBody == 1) { shallowCol = uBodyShallow[1]; deepCol = uBodyDeep[1]; deepestCol = uBodyDeepest[1]; }
        else if (clampedBody == 2) { shallowCol = uBodyShallow[2]; deepCol = uBodyDeep[2]; deepestCol = uBodyDeepest[2]; }
        else if (clampedBody == 3) { shallowCol = uBodyShallow[3]; deepCol = uBodyDeep[3]; deepestCol = uBodyDeepest[3]; }
        else if (clampedBody == 4) { shallowCol = uBodyShallow[4]; deepCol = uBodyDeep[4]; deepestCol = uBodyDeepest[4]; }
        else if (clampedBody == 5) { shallowCol = uBodyShallow[5]; deepCol = uBodyDeep[5]; deepestCol = uBodyDeepest[5]; }
        else if (clampedBody == 6) { shallowCol = uBodyShallow[6]; deepCol = uBodyDeep[6]; deepestCol = uBodyDeepest[6]; }
        else { shallowCol = uBodyShallow[7]; deepCol = uBodyDeep[7]; deepestCol = uBodyDeepest[7]; }
    }

    vec3 waterColor;
    if (apparentDepth < 0.42)
        waterColor = mix(shallowCol.rgb, deepCol.rgb, apparentDepth / 0.42);
    else
        waterColor = mix(deepCol.rgb, deepestCol.rgb, (apparentDepth - 0.42) / 0.58);

    vec3 shorelineBiomeColor = sampleBiomeColor(shorelineBiomeIdx);
    float shoreWetness = smoothstep(
        max(0.0, uShorelineThreshold - uShorelineSoftness),
        min(1.0, uShorelineThreshold + uShorelineSoftness),
        waterMask);
    vec3 shoreTint = mix(shallowCol.rgb, shorelineBiomeColor, clamp(uShoreBiomeBlend * 0.75, 0.0, 1.0));
    waterColor = mix(shoreTint, waterColor, shoreWetness);

    if (uHasWaterTexture == 1)
    {
        vec2 texUV = vec2(tCoord, bCoord) * 0.01 + vec2(uTime * 0.005);
        vec3 texCol = texture(uWaterTexture, texUV).rgb;
        waterColor = mix(waterColor, texCol, 0.15);
    }
    if (linearCs) waterColor = SrgbToLinear(waterColor);

    // Physical Schlick Fresnel (IOR 1.33, F0 = 0.02) shaped by customizable power & reflectivity.
    float NdotV = max(dot(N, V), 0.0);
    float fresnelRaw = 0.02 + 0.98 * atmoPow(1.0 - NdotV, max(uFresnelPower, 1.0));
    float reflBlend = clamp(fresnelRaw * max(uReflectivity, 0.0), 0.0, 0.96);

    vec3 R = reflect(-V, N);
    float skyFactor = clamp(dot(R, radialDir) * 0.5 + 0.5, 0.0, 1.0);
    vec3 skyColor = linearCs ? SrgbToLinearHdr(uSkyColor) : uSkyColor;
    vec3 horizonCol = linearCs ? SrgbToLinearHdr(uAtmoHorizonTint) : uAtmoHorizonTint;
    vec3 zenithCol  = linearCs ? SrgbToLinearHdr(uAtmoZenithTint)  : uAtmoZenithTint;
    vec3 skyGrad = (uAtmoEnabled != 0)
        ? mix(horizonCol, zenithCol, smoothstep(0.15, 0.85, skyFactor))
        : skyColor * (0.45 + skyFactor * 0.55);
    float sunReflDisc = atmoPow(clamp(dot(R, L), 0.0, 1.0), 180.0) * 1.4;
    vec3 reflColor = mix(skyColor * 0.55, skyGrad, 0.7)
                   + evalAtmosphere(vWorldPos, V, radialDir) * 0.85
                   + vec3(1.0, 0.95, 0.84) * (sunReflDisc * max(uAtmoSunIntensity, 0.25));

    // Dual-lobe GGX sun glint (crisp sparkling core + softer wave shimmer).
    float rough = clamp(uWaterRoughness, 0.025, 0.85);
    float specSharp = evalWaterGgxSpec(N, V, L, rough) * 0.95;
    float specBroad = evalWaterGgxSpec(N, V, L, min(rough * 2.8, 0.75)) * 0.22;
    vec3 sunGlint = vec3(1.0, 0.97, 0.90) * ((specSharp + specBroad) * max(uDiffuseK, 0.2));

    // Subsurface turquoise scattering through wave crests and shallow sunlit water.
    float NdotL = max(dot(N, L), 0.0);
    float sunBack = atmoPow(clamp(dot(V, -L), 0.0, 1.0), 3.0);
    float crestLift = mix(0.35, 1.0, vWaveCrest) * mix(1.0, 0.45, apparentDepth);
    float scatterAmt = (sunBack * 0.75 + NdotL * 0.35) * crestLift * max(uWaterScatterStrength, 0.0);
    vec3 shallowLin = linearCs ? SrgbToLinear(shallowCol.rgb) : shallowCol.rgb;
    vec3 scatterColor = mix(shallowLin, vec3(0.05, 0.45, 0.48), 0.35) * (scatterAmt * 0.55);

    // Diffuse & ambient base with dusk floor so water never crushes to black at twilight.
    float lighting = max(uAmbient, linearCs ? 0.06 : 0.26) + NdotL * 0.58 * uDiffuseK;
    vec3 duskFloor = vec3(0.03, 0.12, 0.17);
    vec3 bodyLit = max(waterColor, linearCs ? SrgbToLinear(duskFloor) : duskFloor) * lighting + scatterColor;
    vec3 color = mix(bodyLit, reflColor, reflBlend) + sunGlint;

    color += evalAtmosphere(vWorldPos, V, radialDir) * 0.42;
    float viewExtinction = exp(-max(0.0, 1.0 - dot(V, radialDir)) * 2.0);
    color *= mix(0.84, 1.0, viewExtinction);

    if (uFoamEnabled == 1)
    {
        float foam = evalWaterFoam(vWorldPos, shoreWetness, vWaveCrest, viewDist);
        vec3 foamCol = linearCs ? SrgbToLinear(uFoamColor.rgb) : uFoamColor.rgb;
        foamCol *= max(uAmbient, linearCs ? 0.12 : 0.35) + NdotL * 0.85 * uDiffuseK;
        color = mix(color, foamCol, foam);
    }

    if (uHdrOutput == 0)
        color = color / (color + vec3(1.0));

    float alpha = mix(uTransparency, 0.98, clamp(fresnelRaw * 0.75 + apparentDepth * 0.25, 0.0, 1.0));
    alpha *= mix(0.55, 1.0, shoreWetness);
    if (alpha < 0.02) discard;
    FragColor = vec4(color, alpha);
}
