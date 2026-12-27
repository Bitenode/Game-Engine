#version 330 core

// Hi-Z screen-space reflection trace (half resolution). Walks the min-view-depth pyramid built by HiZ.frag:
// cells the ray passes in front of are skipped at increasing levels, candidate cells are descended, and a
// level-0 hit is refined with a short binary search.
// Output: xy = hit UV, z = confidence (0 = miss), w = screen-space ray length to the hit in pixels.

in vec2 vUV;

uniform sampler2D uDepth;          // full-resolution depth
uniform sampler2D uHiZ;            // linear view depth pyramid (min)
uniform sampler2D uNormalRough;    // G-buffer RT1
uniform mat4  uSsrProj;            // projection used for this frame's depth (jittered)
uniform mat4  uSsrInvProj;
uniform mat4  uSsrView;
uniform vec2  uHiZSize;            // level-0 size in pixels (scene resolution)
uniform int   uHiZLevels;
uniform int   uMaxSteps;
uniform float uMaxDistance;
uniform float uRoughnessCutoff;
uniform float uThickness;
uniform int   uNoiseFrame;

out vec4 FragColor;

#include "Common/GBufferNormal.glsl"

vec3 ViewPos(vec2 uv, float d)
{
    vec4 v = uSsrInvProj * vec4(uv * 2.0 - 1.0, d * 2.0 - 1.0, 1.0);
    return v.xyz / v.w;
}

float HiZ(vec2 cell, int level)
{
    ivec2 size = max(ivec2(uHiZSize) >> level, ivec2(1));
    return texelFetch(uHiZ, clamp(ivec2(cell), ivec2(0), size - 1), level).r;
}

float Ign(vec2 p) { return fract(52.9829189 * fract(dot(p, vec2(0.06711056, 0.00583715)))); }

void main()
{
    FragColor = vec4(vUV, 0.0, 0.0);
    float d = textureLod(uDepth, vUV, 0.0).r;
    if (d >= 1.0) return;
    vec4 nr = textureLod(uNormalRough, vUV, 0.0);
    float roughness = nr.a;
    if (roughness > uRoughnessCutoff) return;

    vec3 P = ViewPos(vUV, d);
    vec3 N = normalize(mat3(uSsrView) * DecodeGBufferNormal(nr.xy));
    vec3 V = normalize(P);
    vec3 R = normalize(reflect(V, N));
    if (R.z > 0.0 && P.z + R.z * uMaxDistance > -0.05)
    {
        // Ray towards the camera: clip it before it crosses the near plane.
        float tNear = (-0.05 - P.z) / R.z;
        if (tNear <= 0.01) return;
    }
    float rayLen = uMaxDistance;
    if (R.z > 0.0) rayLen = min(rayLen, (-0.05 - P.z) / R.z);

    vec3 P0 = P + N * 0.02 * max(-P.z * 0.01, 1.0);
    vec3 P1 = P0 + R * rayLen;
    vec4 c0 = uSsrProj * vec4(P0, 1.0);
    vec4 c1 = uSsrProj * vec4(P1, 1.0);
    float k0 = 1.0 / c0.w, k1 = 1.0 / c1.w;
    vec2 s0 = (c0.xy * k0 * 0.5 + 0.5) * uHiZSize;
    vec2 s1 = (c1.xy * k1 * 0.5 + 0.5) * uHiZSize;
    // view depth (positive) is linear in k along the screen-space segment
    float z0 = -P0.z * k0, z1 = -P1.z * k1;

    vec2 delta = s1 - s0;
    float lenPx = length(delta);
    if (lenPx < 1.0) return;
    vec2 dir = delta / lenPx;
    vec2 safeDelta = mix(delta, vec2(1e-5), lessThan(abs(delta), vec2(1e-5)));

    float t = (1.5 + Ign(gl_FragCoord.xy + float(uNoiseFrame & 7) * 7.37)) / lenPx;
    int level = 0;
    int maxLevel = max(uHiZLevels - 1, 0);
    bool hit = false;
    float tHit = 0.0;
    for (int i = 0; i < 128; i++)
    {
        if (i >= uMaxSteps || t > 1.0) break;
        vec2 pos = s0 + delta * t;
        if (pos.x < 0.0 || pos.y < 0.0 || pos.x >= uHiZSize.x || pos.y >= uHiZSize.y) break;

        float cellSize = exp2(float(level));
        vec2 cell = floor(pos / cellSize);
        vec2 boundary = (cell + step(vec2(0.0), delta)) * cellSize;
        vec2 tb = (boundary - s0) / safeDelta;
        tb = mix(tb, vec2(2.0), lessThan(abs(delta), vec2(1e-5)));
        float tExit = min(min(tb.x, tb.y), 1.0) + 0.01 / lenPx;

        float zA = 1.0 / mix(k0, k1, t) * mix(z0, z1, t);
        float zB = 1.0 / mix(k0, k1, tExit) * mix(z0, z1, tExit);
        float rayNear = min(zA, zB);
        float rayFar = max(zA, zB);
        float cellMin = HiZ(cell, level);

        if (rayNear < cellMin)
        {
            t = tExit;
            level = min(level + 1, maxLevel);
        }
        else if (level > 0)
        {
            level--;
        }
        else
        {
            float thickness = uThickness + cellMin * 0.02;
            if (rayNear < cellMin + thickness && rayFar >= cellMin)
            {
                // Binary refinement between cell entry and exit against full-precision depth.
                float a = t, b = tExit;
                for (int j = 0; j < 5; j++)
                {
                    float m = 0.5 * (a + b);
                    vec2 uvm = (s0 + delta * m) / uHiZSize;
                    float zr = 1.0 / mix(k0, k1, m) * mix(z0, z1, m);
                    float zs = -ViewPos(uvm, textureLod(uDepth, uvm, 0.0).r).z;
                    if (zr >= zs) b = m; else a = m;
                }
                tHit = b;
                hit = true;
                break;
            }
            t = tExit;
        }
    }
    if (!hit) return;

    vec2 hitUV = (s0 + delta * tHit) / uHiZSize;
    vec3 hitN = normalize(mat3(uSsrView) * DecodeGBufferNormal(textureLod(uNormalRough, hitUV, 0.0).xy));
    if (dot(hitN, R) > 0.2) return;   // hit a back face: the reflected surface faces away from the ray

    vec2 edge = smoothstep(vec2(0.0), vec2(0.06), hitUV) * smoothstep(vec2(1.0), vec2(0.94), hitUV);
    float conf = edge.x * edge.y;
    conf *= 1.0 - smoothstep(0.6, 1.0, tHit);
    conf *= 1.0 - smoothstep(uRoughnessCutoff * 0.6, uRoughnessCutoff, roughness);
    FragColor = vec4(hitUV, conf, lenPx * tHit);
}
