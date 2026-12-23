#version 330 core

// Hi-Z SSR resolve.
//   default:       half-resolution reflection colour. Fetches last frame's colour at the reprojected hit with a
//                  roughness-cone mip, then accumulates temporally (history clamped to the cross neighbourhood).
//                  Output rgb = reflection * confidence (premultiplied), a = confidence.
//   SSR_COMPOSITE: full resolution. Replaces the probe specular already in the lit scene by the SSR result
//                  where it is confident: lit + specWeight * conf * (ssr - probe).

in vec2 vUV;
out vec4 FragColor;

uniform sampler2D uDepth;
uniform sampler2D uNormalRough;

#ifndef SSR_COMPOSITE

uniform sampler2D uTrace;          // SSRHiZ output (half resolution)
uniform sampler2D uPrevColor;      // last frame's scene colour with mips
uniform sampler2D uHistory;        // last frame's accumulated reflection
uniform sampler2D uVelocity;
uniform int   uHasVelocity;
uniform int   uPrevColorValid;     // 0: uPrevColor holds this frame's colour (no reprojection)
uniform int   uHistoryValid;
uniform float uPrevMips;
uniform mat4  uInvViewProjNoJitter;
uniform mat4  uPrevViewProjNoJitter;
uniform vec2  uJitterUV;
uniform vec2  uTexel;              // half-resolution texel
uniform float uBlend;

vec2 Reproject(vec2 uv)
{
    vec2 vel = vec2(5.0);
    if (uHasVelocity != 0) vel = textureLod(uVelocity, uv, 0.0).xy;
    if (vel.x >= 4.0)
    {
        float d = textureLod(uDepth, uv, 0.0).r;
        vec4 w = uInvViewProjNoJitter * vec4((uv - uJitterUV) * 2.0 - 1.0, d * 2.0 - 1.0, 1.0);
        w /= w.w;
        vec4 p = uPrevViewProjNoJitter * w;
        vel = p.w > 1e-5 ? (uv - uJitterUV) - (p.xy / p.w * 0.5 + 0.5) : vec2(0.0);
    }
    return uv - vel;
}

bool OffScreen(vec2 uv) { return any(lessThan(uv, vec2(0.0))) || any(greaterThan(uv, vec2(1.0))); }

vec4 EvalReflection(vec2 uv)
{
    vec4 tr = textureLod(uTrace, uv, 0.0);
    float conf = tr.z;
    if (conf <= 0.001) return vec4(0.0);
    vec2 cuv = tr.xy;
    if (uPrevColorValid != 0)
    {
        cuv = Reproject(tr.xy);
        if (OffScreen(cuv)) return vec4(0.0);
    }
    float roughness = textureLod(uNormalRough, uv, 0.0).a;
    float coneRadiusPx = roughness * roughness * tr.w * 0.5;
    float lod = clamp(log2(max(coneRadiusPx, 1.0)), 0.0, uPrevMips - 1.0);
    vec3 c = textureLod(uPrevColor, cuv, lod).rgb;
    return vec4(c * conf, conf);
}

void main()
{
    vec4 cur = EvalReflection(vUV);
    vec4 mn = cur, mx = cur;
    vec4 n0 = EvalReflection(vUV + vec2(uTexel.x, 0.0));
    vec4 n1 = EvalReflection(vUV - vec2(uTexel.x, 0.0));
    vec4 n2 = EvalReflection(vUV + vec2(0.0, uTexel.y));
    vec4 n3 = EvalReflection(vUV - vec2(0.0, uTexel.y));
    mn = min(min(min(mn, n0), min(n1, n2)), n3);
    mx = max(max(max(mx, n0), max(n1, n2)), n3);

    if (uHistoryValid == 0 || textureLod(uDepth, vUV, 0.0).r >= 1.0)
    {
        FragColor = cur;
        return;
    }
    vec2 huv = Reproject(vUV);
    if (OffScreen(huv))
    {
        FragColor = cur;
        return;
    }
    vec4 hist = clamp(textureLod(uHistory, huv, 0.0), mn, mx);
    FragColor = mix(hist, cur, uBlend);
}

#else

uniform sampler2D uLitScene;
uniform sampler2D uReflection;     // accumulated reflection (premultiplied by confidence)
uniform sampler2D uAlbedoMetal;
uniform mat4  uInvViewProj;        // this frame's (jittered) inverse view-projection
uniform vec3  uSsrCamPos;
uniform int   uAlbedoSrgb;
uniform float uIntensity;
uniform float uRoughnessCutoff;

uniform samplerCube uEnvMap;
uniform int         uHasEnvMap;
uniform float       uEnvIntensity;
uniform float       uEnvMaxMip;
#include "Common/ReflectionProbes.glsl"
#include "Common/ColorSpace.glsl"
#include "Common/GBufferNormal.glsl"

vec3 SsrEnvBRDF(vec3 F0, float roughness, float NdotV)
{
    const vec4 c0 = vec4(-1.0, -0.0275, -0.572, 0.022);
    const vec4 c1 = vec4( 1.0,  0.0425,  1.04, -0.04);
    vec4 r = roughness * c0 + c1;
    float a004 = min(r.x * r.x, exp2(-9.28 * NdotV)) * r.x + r.y;
    vec2 AB = vec2(-1.04, 1.04) * a004 + r.zw;
    return F0 * AB.x + AB.y;
}

void main()
{
    vec3 lit = textureLod(uLitScene, vUV, 0.0).rgb;
    float d = textureLod(uDepth, vUV, 0.0).r;
    vec4 refl = texture(uReflection, vUV);
    if (d >= 1.0 || refl.a <= 0.002)
    {
        FragColor = vec4(lit, 1.0);
        return;
    }
    vec4 nr = textureLod(uNormalRough, vUV, 0.0);
    float roughness = nr.a;
    if (roughness > uRoughnessCutoff)
    {
        FragColor = vec4(lit, 1.0);
        return;
    }
    vec4 am = textureLod(uAlbedoMetal, vUV, 0.0);
    vec3 albedo = uAlbedoSrgb != 0 ? SrgbToLinear(am.rgb) : am.rgb;
    float metallic = am.a;

    vec4 wp = uInvViewProj * vec4(vUV * 2.0 - 1.0, d * 2.0 - 1.0, 1.0);
    vec3 P = wp.xyz / wp.w;
    vec3 N = DecodeGBufferNormal(nr.xy);
    vec3 V = normalize(uSsrCamPos - P);
    vec3 R = reflect(-V, N);
    float NdotV = max(dot(N, V), 0.0);
    vec3 F0 = mix(vec3(0.04), albedo, metallic);
    vec3 specW = SsrEnvBRDF(F0, roughness, NdotV);

    float conf = clamp(refl.a, 0.0, 1.0) * uIntensity;
    vec3 ssr = refl.rgb / max(refl.a, 1e-3);
    vec3 probe = vec3(0.0);
    if (uHasEnvMap != 0)
    {
        float inten;
        probe = SampleReflectionProbes(R, P, roughness, inten) * inten;
    }
    vec3 outC = lit + specW * conf * (ssr - probe);
    FragColor = vec4(max(outC, vec3(0.0)), 1.0);
}

#endif
