#version 330 core

// Ground-truth ambient occlusion (Jimenez et al. 2016, XeGTAO slice formulation), half resolution.
// Output r = visibility (1 = unoccluded), same convention as SSAO. Mirrored by GtaoMath for tests.

in vec2 vUV;

uniform sampler2D uDepth;         // full-resolution scene depth
uniform sampler2D uNormalRough;   // G-buffer RT1 (octahedral world normal)
uniform float uRadius;            // world-space radius
uniform float uPower;             // final visibility exponent
uniform float uProjScale;         // pixels per world unit at view depth 1 (target resolution)
uniform vec2  uTexel;             // texel size of this (half-resolution) target
uniform int   uSlices;
uniform int   uSteps;
uniform int   uNoiseFrame;
uniform mat4  uGtaoInvProj;       // inverse of the (jittered) projection used for the depth buffer
uniform mat4  uGtaoView;

#include "Common/GBufferNormal.glsl"

out vec4 FragColor;

#define GTAO_PI 3.14159265
#define GTAO_HALF_PI 1.57079633
#define MAX_SLICES 4
#define MAX_STEPS 8

vec3 ViewPos(vec2 uv, float d)
{
    vec4 v = uGtaoInvProj * vec4(uv * 2.0 - 1.0, d * 2.0 - 1.0, 1.0);
    return v.xyz / v.w;
}

float FastAcos(float x)
{
    float ax = abs(x);
    float r = (-0.156583 * ax + GTAO_HALF_PI) * sqrt(max(1.0 - ax, 0.0));
    return x >= 0.0 ? r : GTAO_PI - r;
}

float Ign(vec2 p) { return fract(52.9829189 * fract(dot(p, vec2(0.06711056, 0.00583715)))); }

void main()
{
    float d = textureLod(uDepth, vUV, 0.0).r;
    if (d >= 1.0) { FragColor = vec4(1.0); return; }

    vec3 P = ViewPos(vUV, d);
    vec3 V = normalize(-P);
    vec3 N = normalize(mat3(uGtaoView) * DecodeGBufferNormal(textureLod(uNormalRough, vUV, 0.0).xy));

    float radiusPx = uRadius * uProjScale / max(-P.z, 1e-3);
    if (radiusPx < 1.0) { FragColor = vec4(1.0); return; }
    radiusPx = min(radiusPx, 96.0);

    float frameOffset = float(uNoiseFrame - (uNoiseFrame / 8) * 8) * 5.588238;
    float noiseSlice = Ign(gl_FragCoord.xy + frameOffset);
    float noiseStep = Ign(gl_FragCoord.yx * 1.37 + 11.0 + frameOffset);

    float falloffRange = 0.615 * uRadius;
    float falloffMul = -1.0 / max(falloffRange, 1e-4);
    float falloffAdd = (uRadius - falloffRange) / max(falloffRange, 1e-4) + 1.0;

    float visibility = 0.0;
    for (int s = 0; s < MAX_SLICES; s++)
    {
        if (s >= uSlices) break;
        float phi = (float(s) + noiseSlice) * GTAO_PI / float(uSlices);
        vec2 omega = vec2(cos(phi), sin(phi));
        vec3 dirV = vec3(omega, 0.0);
        vec3 orthoDir = dirV - dot(dirV, V) * V;
        vec3 axis = normalize(cross(orthoDir, V));
        vec3 projN = N - axis * dot(N, axis);
        float projNLen = length(projN);
        float signN = dot(orthoDir, projN) >= 0.0 ? 1.0 : -1.0;
        float cosN = clamp(dot(projN, V) / max(projNLen, 1e-4), 0.0, 1.0);
        float n = signN * FastAcos(cosN);

        float lowC0 = cos(n + GTAO_HALF_PI);
        float lowC1 = cos(n - GTAO_HALF_PI);
        float hc0 = lowC0, hc1 = lowC1;
        for (int k = 0; k < MAX_STEPS; k++)
        {
            if (k >= uSteps) break;
            float t = (float(k) + noiseStep) / float(uSteps);
            vec2 off = omega * (t * t * radiusPx + 1.0) * uTexel;
            vec2 uv0 = vUV + off;
            vec2 uv1 = vUV - off;
            vec3 d0 = ViewPos(uv0, textureLod(uDepth, uv0, 0.0).r) - P;
            vec3 d1 = ViewPos(uv1, textureLod(uDepth, uv1, 0.0).r) - P;
            float l0 = length(d0), l1 = length(d1);
            float c0 = mix(lowC0, dot(d0, V) / max(l0, 1e-4), clamp(l0 * falloffMul + falloffAdd, 0.0, 1.0));
            float c1 = mix(lowC1, dot(d1, V) / max(l1, 1e-4), clamp(l1 * falloffMul + falloffAdd, 0.0, 1.0));
            hc0 = max(hc0, c0);
            hc1 = max(hc1, c1);
        }

        float h0 = -FastAcos(hc1);
        float h1 = FastAcos(hc0);
        h0 = n + clamp(h0 - n, -GTAO_HALF_PI, GTAO_HALF_PI);
        h1 = n + clamp(h1 - n, -GTAO_HALF_PI, GTAO_HALF_PI);
        float sinN = sin(n);
        float iarc0 = (cosN + 2.0 * h0 * sinN - cos(2.0 * h0 - n)) * 0.25;
        float iarc1 = (cosN + 2.0 * h1 * sinN - cos(2.0 * h1 - n)) * 0.25;
        visibility += projNLen * (iarc0 + iarc1);
    }
    visibility = clamp(visibility / float(uSlices), 0.0, 1.0);
    visibility = max(pow(visibility, uPower), 0.03);
    FragColor = vec4(visibility, visibility, visibility, 1.0);
}
