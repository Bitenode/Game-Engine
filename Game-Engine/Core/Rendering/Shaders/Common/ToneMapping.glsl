#pragma once

// Tone mappers. CPU mirrors (used to bake the grading LUT) live in ToneMappingMath.cs: keep them in sync.
// Ids match the ToneMapping enum: 0 None, 1 Reinhard, 2 ACES, 3 Neutral, 4 AgX.

// Legacy Narkowicz ACES fit with the 0.6 pre-scale (Gamma projects).
vec3 ACESFilm(vec3 x)
{
    x *= 0.6;
    float a = 2.51;
    float b = 0.03;
    float c = 2.43;
    float d = 0.59;
    float e = 0.14;
    return clamp((x*(a*x+b))/(x*(c*x+d)+e), 0.0, 1.0);
}

vec3 ReinhardTonemap(vec3 color)
{
    return color / (color + vec3(1.0));
}

// Stephen Hill's ACESFitted. Matrices are listed by HLSL row, so they multiply as v * M.
vec3 RRTAndODTFit(vec3 v)
{
    vec3 a = v * (v + 0.0245786) - 0.000090537;
    vec3 b = v * (0.983729 * v + 0.4329510) + 0.238081;
    return a / b;
}

vec3 ACESFitted(vec3 color)
{
    const mat3 acesInput = mat3(
        0.59719, 0.35458, 0.04823,
        0.07600, 0.90834, 0.01566,
        0.02840, 0.13383, 0.83777);
    const mat3 acesOutput = mat3(
         1.60475, -0.53108, -0.07367,
        -0.10208,  1.10813, -0.00605,
        -0.00327, -0.07276,  1.07602);
    color = color * acesInput;
    color = RRTAndODTFit(color);
    color = color * acesOutput;
    return clamp(color, 0.0, 1.0);
}

// Khronos PBR Neutral.
vec3 PbrNeutralTonemap(vec3 color)
{
    const float startCompression = 0.8 - 0.04;
    const float desaturation = 0.15;

    float x = min(color.r, min(color.g, color.b));
    float offset = x < 0.08 ? x - 6.25 * x * x : 0.04;
    color -= offset;

    float peak = max(color.r, max(color.g, color.b));
    if (peak < startCompression) return color;

    const float d = 1.0 - startCompression;
    float newPeak = 1.0 - d * d / (peak + d - startCompression);
    color *= newPeak / peak;

    float g = 1.0 - 1.0 / (desaturation * (peak - newPeak) + 1.0);
    return mix(color, vec3(newPeak), g);
}

// Sobotka AgX, default look (6th-order sigmoid fit). Matrices are column-major (multiply as M * v).
vec3 AgxContrastApprox(vec3 x)
{
    vec3 x2 = x * x;
    vec3 x4 = x2 * x2;
    return 15.5 * x4 * x2
         - 40.14 * x4 * x
         + 31.96 * x4
         - 6.868 * x2 * x
         + 0.4298 * x2
         + 0.1191 * x
         - 0.00232;
}

// linearize != 0: apply the 2.2 display EOTF so the result can be sRGB-encoded (Linear projects).
vec3 AgXTonemap(vec3 color, int linearize)
{
    const mat3 agxInset = mat3(
        0.842479062253094, 0.0423282422610123, 0.0423756549057051,
        0.0784335999999992, 0.878468636469772, 0.0784336,
        0.0792237451477643, 0.0791661274605434, 0.879142973793104);
    const mat3 agxOutset = mat3(
        1.19687900512017, -0.0528968517574562, -0.0529716355144438,
        -0.0980208811401368, 1.15190312990417, -0.0980434501171241,
        -0.0990297440797205, -0.0989611768448433, 1.15107367264116);
    const float minEv = -12.47393;
    const float maxEv = 4.026069;

    vec3 v = agxInset * max(color, vec3(0.0));
    v = clamp(log2(max(v, vec3(1e-10))), minEv, maxEv);
    v = (v - minEv) / (maxEv - minEv);
    v = AgxContrastApprox(v);
    v = clamp(agxOutset * v, 0.0, 1.0);
    if (linearize != 0) v = pow(v, vec3(2.2));
    return v;
}

// linearOutput != 0 (Linear projects): ACES uses the proper fit and AgX is linearized.
vec3 ToneMapById(int id, vec3 color, int linearOutput)
{
    if (id == 1) return ReinhardTonemap(color);
    if (id == 2) return linearOutput != 0 ? ACESFitted(color) : ACESFilm(color);
    if (id == 3) return PbrNeutralTonemap(color);
    if (id == 4) return AgXTonemap(color, linearOutput);
    return color;
}
