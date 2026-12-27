#version 330 core

// G-buffer decal (deferred, before lighting). Same box projection as Decal.frag.
//   default:            writes albedo into RT0 (blended SrcAlpha / OneMinusSrcAlpha, metallic kept by the blend).
//   DECAL_NORMAL_PASS:  rewrites RT1 from a pre-decal copy: luminance bump on the normal and a roughness blend.
#include "Common/FrameGlobals.glsl"
#include "Common/GBufferNormal.glsl"

uniform sampler2D uSceneDepth;   // unit 0
uniform sampler2D uDecalTex;     // unit 1
uniform int   uHasDecalTex;
uniform mat4  uInvModel;
uniform int   uProjAxis;
uniform vec3  uDecalNormal;
uniform vec4  uDecalColor;       // a includes opacity / lifetime fade
uniform float uAngleFadeCos;
uniform vec2  uViewportSize;

#ifdef DECAL_NORMAL_PASS
uniform sampler2D uNormalCopy;   // unit 2: RT1 before decals
uniform float uRoughness;
uniform float uRoughnessBlend;
uniform float uBumpStrength;
#endif

out vec4 FragColor;

void main()
{
    vec2 uvScreen = gl_FragCoord.xy / max(uViewportSize, vec2(1.0));
    float depth = texture(uSceneDepth, uvScreen).r;

    vec4 viewPos = uInvProj * vec4(uvScreen * 2.0 - 1.0, depth * 2.0 - 1.0, 1.0);
    viewPos /= viewPos.w;
    vec3 worldPos = (uInvView * viewPos).xyz;
    vec3 dpdx = dFdx(worldPos);
    vec3 dpdy = dFdy(worldPos);
    vec3 n = cross(dpdx, dpdy);

    vec3 local = (uInvModel * vec4(worldPos, 1.0)).xyz;
    vec2 uv;
    float along;
    if (uProjAxis == 1) { uv = vec2(local.x + 0.5, 0.5 - local.z); along = local.y; }
    else                { uv = vec2(local.x + 0.5, 0.5 - local.y); along = local.z; }

    vec4 tex = uHasDecalTex != 0 ? texture(uDecalTex, uv) : vec4(1.0);
#ifdef DECAL_NORMAL_PASS
    // Height derivatives before any discard so the 2x2 quad stays complete.
    float height = dot(tex.rgb, vec3(0.299, 0.587, 0.114)) * tex.a;
    float dhdx = dFdx(height);
    float dhdy = dFdy(height);
#endif

    if (depth >= 1.0 || any(greaterThan(abs(local), vec3(0.5)))) discard;

    vec4 color = uDecalColor * tex;
    color.a *= 1.0 - smoothstep(0.35, 0.5, abs(along));
    if (uAngleFadeCos > 0.0)
    {
        float len2 = dot(n, n);
        if (len2 > 1e-12)
        {
            float facing = abs(dot(n * inversesqrt(len2), uDecalNormal));
            if (facing < uAngleFadeCos)
                color.a *= facing / uAngleFadeCos;
        }
    }
    if (color.a <= 0.002) discard;
    float a = clamp(color.a, 0.0, 1.0);

#ifndef DECAL_NORMAL_PASS
    // RT0 holds display-encoded albedo in both colour spaces, like the authored decal colour.
    FragColor = vec4(color.rgb, a);
#else
    vec4 g1 = texture(uNormalCopy, uvScreen);
    vec3 N = DecodeGBufferNormal(g1.xy);
    vec3 Nb = N;
    if (uBumpStrength > 0.0)
    {
        // Surface-gradient bump (Mikkelsen 2010) from screen-space height derivatives.
        vec3 r1 = cross(dpdy, N);
        vec3 r2 = cross(N, dpdx);
        float det = dot(dpdx, r1);
        vec3 grad = sign(det) * (dhdx * r1 + dhdy * r2) * uBumpStrength;
        vec3 bumped = abs(det) * N - grad;
        if (dot(bumped, bumped) > 1e-12) Nb = normalize(bumped);
    }
    vec3 Nout = normalize(mix(N, Nb, a));
    float rough = mix(g1.a, uRoughness, a * uRoughnessBlend);
    FragColor = vec4(EncodeGBufferNormal(Nout), g1.b, rough);
#endif
}
