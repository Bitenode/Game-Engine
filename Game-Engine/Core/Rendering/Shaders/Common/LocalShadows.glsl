#pragma once

// Point/spot light shadows packed in one depth atlas (LocalShadowAtlas.cs). Every tile has its own
// power-of-two rectangle (ShadowAtlasPacker.cs). Spot lights own one tile slot; point lights own
// 6 consecutive slots (+X -X +Y -Y +Z -Z). Must match LocalShadowPlanner.MaxTilesFor().
#if defined(TARGET_ES) || defined(TARGET_XBOX)
#define MAX_LOCAL_SHADOW_TILES 16
#else
#define MAX_LOCAL_SHADOW_TILES 32
#endif

#include "Common/LightingGlobals.glsl"

// Depth-compare atlas (sampler2DShadow, see Common/Shadows.glsl).
uniform sampler2DShadow uLocalShadowAtlas;
uniform int  uLocalShadowTileCount;                          // 0 = no local shadows this frame
uniform mat4 uLocalShadowVP[MAX_LOCAL_SHADOW_TILES];
uniform vec4 uLocalShadowParams[MAX_LOCAL_SHADOW_TILES];     // x = bias (world units), y = strength, z = normal offset per unit distance, w = 1 for point lights
uniform vec4 uLocalShadowRect[MAX_LOCAL_SHADOW_TILES];       // xy = origin uv, zw = size uv

// Visibility (1 = lit) of worldPos from the light whose first atlas tile is 'slot'.
float SampleLocalShadow(int slot, vec3 worldPos, vec3 geoN, vec3 lightPos)
{
    if (slot < 0 || slot >= uLocalShadowTileCount)
        return 1.0;

    vec4 prm = uLocalShadowParams[slot];
    vec3 toLight = lightPos - worldPos;
    float dist = length(toLight);
    vec3 Ld = toLight / max(dist, 0.0001);

    int tile = slot;
    if (prm.w > 0.5)
    {
        vec3 d = -toLight;
        vec3 ad = abs(d);
        int face;
        if (ad.x >= ad.y && ad.x >= ad.z) face = d.x >= 0.0 ? 0 : 1;
        else if (ad.y >= ad.z)            face = d.y >= 0.0 ? 2 : 3;
        else                              face = d.z >= 0.0 ? 4 : 5;
        tile = min(slot + face, uLocalShadowTileCount - 1);
    }

    float cosT = clamp(dot(geoN, Ld), 0.0, 1.0);
    float sinT = sqrt(max(0.0, 1.0 - cosT * cosT));
    vec3 p = worldPos + Ld * prm.x + geoN * (prm.z * dist * (0.5 + sinT));

    vec4 sc = uLocalShadowVP[tile] * vec4(p, 1.0);
    if (sc.w <= 0.0001)
        return 1.0;
    vec3 proj = (sc.xyz / sc.w) * 0.5 + 0.5;
    if (proj.z > 1.0 || proj.x < 0.0 || proj.x > 1.0 || proj.y < 0.0 || proj.y > 1.0)
        return 1.0;

    vec4 rect = uLocalShadowRect[tile];
    vec2 origin = rect.xy;
    vec2 cell = rect.zw;
    vec2 size = vec2(textureSize(uLocalShadowAtlas, 0));
    vec2 texel = 1.0 / size;
    vec2 lo = origin + texel;
    vec2 hi = max(lo, origin + cell - texel);
    vec2 uv = origin + proj.xy * cell;

    // Hard (legacy): taps snapped to texel centers = nearest compare. PCF/Soft: bilinear compare taps,
    // clamped one texel inside the tile so the 2x2 footprint never reads a neighbouring tile.
    bool snap = uShadowFilterMode == 0;
    float lit = 0.0;
    for (int x = -1; x <= 1; ++x)
    {
        for (int y = -1; y <= 1; ++y)
        {
            vec2 suv = clamp(uv + vec2(float(x), float(y)) * texel, lo, hi);
            if (snap) suv = (floor(suv * size) + 0.5) * texel;
            lit += texture(uLocalShadowAtlas, vec3(suv, proj.z));
        }
    }
    lit /= 9.0;
    return mix(1.0, lit, clamp(prm.y, 0.0, 1.0));
}
