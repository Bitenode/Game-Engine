#version 330 core

in vec3 vWorldPos;
in vec3 vWorldNormal;
in vec2 vUV;

// Water colors
uniform vec4  uShallowColor;
uniform vec4  uDeepColor;
uniform float uFresnelPower;
uniform float uReflectivity;
uniform float uTransparency;

// Foam
uniform int   uFoamEnabled;
uniform float uFoamThreshold;
uniform float uFoamIntensity;
uniform vec3  uFoamColor;

// Global UBOs (uCamPos, uLightDir, uAmbient, uDiffuseK)
#include "Common/FrameGlobals.glsl"
#include "Common/LightingGlobals.glsl"

// Sky reflection color (from skybox)
uniform vec3 uSkyColor;
uniform int  uHdrOutput;   // 1 = linear HDR scene target (PostProcess tone-maps)

// Physically based path (Water.Shading resolved on the CPU)
uniform int   uWaterPbr;
uniform float uTime;
uniform vec3  uSunColor;            // sun color (the water pass sets the UBO light color to white)
uniform float uDetailStrength;      // Water.NormalStrength
uniform float uDetailTiling;        // Water.NormalTiling
uniform float uDetailScroll;        // Water.NormalScrollSpeed
uniform float uRoughness;
uniform vec3  uAbsorption;          // Beer-Lambert extinction per meter
uniform float uShoreFade;           // meters of water depth to fade in at the shoreline
uniform float uRefractionStrength;
uniform int   uHasOpaque;           // 1 = opaque scene color + depth copies are bound
uniform int   uRefract;             // 1 = see the opaque copy through the water (else alpha blended)
uniform sampler2D uOpaqueColor;
uniform sampler2D uOpaqueDepth;
uniform vec2  uOpaqueInvSize;       // 1 / render target size
uniform int   uSsr;                 // 1 = trace screen-space reflections in the opaque copy

uniform samplerCube uEnvMap;
uniform int   uHasEnvMap;
uniform float uEnvIntensity;
uniform float uEnvMaxMip;
#include "Common/ReflectionProbes.glsl"
#include "Common/AmbientSH.glsl"

out vec4 FragColor;

const float WATER_F0 = 0.02;

vec4 ShadeLegacy()
{
    vec3 N = normalize(vWorldNormal);
    vec3 V = normalize(uCamPos - vWorldPos);
    vec3 L = -uLightDir;

    // Fresnel
    float fresnel = pow(1.0 - max(dot(N, V), 0.0), uFresnelPower);
    fresnel = clamp(fresnel, 0.0, 1.0);

    // Base water color (shallow/deep blend using fresnel)
    vec4 waterColor = mix(uShallowColor, uDeepColor, fresnel);

    // Reflection (sky color as simple reflection)
    vec3 R = reflect(-V, N);
    float upness = max(R.y, 0.0);
    vec3 reflColor = mix(uSkyColor * 0.5, uSkyColor, upness) * uReflectivity;

    // Specular highlight (sun reflection on water)
    vec3 H = normalize(L + V);
    float spec = pow(max(dot(N, H), 0.0), 128.0) * 0.8;

    // Lighting — water is primarily reflective; diffuse contribution is soft
    float NdotL = max(dot(N, L), 0.0);
    float diffuse = min(uDiffuseK, 1.0) * NdotL * 0.3;
    float lighting = uAmbient + diffuse;

    vec3 color = waterColor.rgb * lighting + reflColor * fresnel + vec3(spec) * min(uDiffuseK, 1.0);

    // Foam (based on wave height, simplified)
    if (uFoamEnabled != 0)
    {
        float foam = smoothstep(uFoamThreshold, uFoamThreshold + 0.3, N.y);
        float foamPattern = fract(sin(dot(vWorldPos.xz * 3.0, vec2(12.9898, 78.233))) * 43758.5453);
        foam *= foamPattern * uFoamIntensity;
        color = mix(color, uFoamColor, foam);
    }

    // LDR targets: Reinhard here to prevent whiteout. HDR targets are tone-mapped once in PostProcess.
    if (uHdrOutput == 0)
        color = clamp(color / (color + vec3(1.0)), 0.0, 1.0);

    float alpha = mix(uTransparency, 1.0, fresnel);
    return vec4(max(color, vec3(0.0)), alpha);
}

// ── Physically based path ──

vec3 Reinhard(vec3 c)
{
    return clamp(c / (c + vec3(1.0)), 0.0, 1.0);
}

vec2 SineSlope(vec2 p, vec2 dir, float k, float phaseSpeed)
{
    return dir * cos(dot(dir, p) * k + phaseSpeed * uTime);
}

// Height-field slope (dh/dx, dh/dz) of two scrolling ripple layers; each fades out with distance before it aliases.
vec2 DetailSlope(vec2 p, float viewDist)
{
    float k = max(uDetailTiling, 0.01) * 0.6;
    float w = 6.2831853 * uDetailScroll * 10.0;
    float fadeA = clamp(1.0 - viewDist * k * 0.004, 0.0, 1.0);
    float fadeB = clamp(1.0 - viewDist * k * 2.3 * 0.004, 0.0, 1.0);
    vec2 s = (SineSlope(p, vec2(0.80, 0.60), k, w) * 0.50
            + SineSlope(p, vec2(-0.45, 0.89), k * 1.13, w * 0.9) * 0.35) * fadeA;
    s += (SineSlope(p, vec2(0.96, -0.28), k * 2.3, -w * 1.37) * 0.25
        + SineSlope(p, vec2(-0.71, -0.70), k * 2.71, -w * 1.21) * 0.20) * fadeB;
    return s * (uDetailStrength * 0.12);
}

vec3 ViewPosFromDepth(vec2 uv, float depth)
{
    vec4 v = uInvProj * vec4(uv * 2.0 - 1.0, depth * 2.0 - 1.0, 1.0);
    return v.xyz / v.w;
}

float FresnelSchlick(float cosTheta)
{
    float m = 1.0 - clamp(cosTheta, 0.0, 1.0);
    float m2 = m * m;
    return WATER_F0 + (1.0 - WATER_F0) * m2 * m2 * m;
}

#ifndef TARGET_ES
// Linear view-space march through the opaque depth copy; a = hit confidence (0 = fall back to probes / sky).
vec4 TraceScreenReflection(vec3 originV, vec3 dirV)
{
    const int STEPS = 24;
    const float MAX_DIST = 60.0;
    float jitter = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
    float prevT = 0.0;
    for (int i = 0; i < STEPS; i++)
    {
        float s = (float(i) + jitter) / float(STEPS);
        float t = MAX_DIST * s * s + 0.05;
        vec3 p = originV + dirV * t;
        vec4 clip = uProj * vec4(p, 1.0);
        if (clip.w <= 0.0) break;
        vec2 suv = clip.xy / clip.w * 0.5 + 0.5;
        if (suv.x < 0.0 || suv.y < 0.0 || suv.x > 1.0 || suv.y > 1.0) break;
        float d = textureLod(uOpaqueDepth, suv, 0.0).r;
        if (d < 0.99999)
        {
            vec3 sp = ViewPosFromDepth(suv, d);
            float behind = sp.z - p.z;   // view space looks down -z: > 0 = ray passed behind the surface
            if (behind > 0.0 && behind < (t - prevT) + 0.3)
            {
                vec2 edge = smoothstep(vec2(0.0), vec2(0.08), suv) * (vec2(1.0) - smoothstep(vec2(0.92), vec2(1.0), suv));
                float conf = edge.x * edge.y * (1.0 - s * s);
                return vec4(textureLod(uOpaqueColor, suv, 0.0).rgb, conf);
            }
        }
        prevT = t;
    }
    return vec4(0.0);
}
#endif

vec4 ShadePhysical()
{
    vec3 Ngeo = normalize(vWorldNormal);
    vec3 toCam = uCamPos - vWorldPos;
    float viewDist = length(toCam);
    vec3 V = toCam / max(viewDist, 1e-4);
    // Seen from below: shade the underside; the underwater post effect supplies the fog.
    bool below = dot(V, Ngeo) < 0.0;
    if (below) Ngeo = -Ngeo;
    vec2 slope = DetailSlope(vWorldPos.xz, viewDist);
    vec3 N = normalize(Ngeo + vec3(-slope.x, 0.0, -slope.y));
    vec3 L = normalize(-uLightDir);

    float NdotV = max(dot(N, V), 1e-4);
    float F = FresnelSchlick(NdotV);
    float rough = clamp(uRoughness, 0.02, 1.0);

    vec3 ambient = uHasAmbientSH != 0 ? EvaluateAmbientSH(vec3(0.0, 1.0, 0.0)) : vec3(max(uAmbient, 0.0));
    vec3 sunRad = uLightIsPoint == 0 ? uSunColor * max(uDiffuseK, 0.0) : vec3(0.0);
    float sunUp = clamp(L.y, 0.0, 1.0);

    // Reflection: probes / sky, optionally replaced by screen-space hits.
    vec3 R = reflect(-V, N);
    if (!below) R = normalize(vec3(R.x, max(R.y, 0.02), R.z));
    vec3 refl;
    if (uHasEnvMap != 0)
    {
        float envI;
        refl = SampleReflectionProbes(R, vWorldPos, rough, envI) * envI;
    }
    else
    {
        refl = mix(uSkyColor * 0.5, uSkyColor, clamp(R.y, 0.0, 1.0));
    }

    vec3 waterView = (uView * vec4(vWorldPos, 1.0)).xyz;
#ifndef TARGET_ES
    if (uSsr != 0 && uHasOpaque != 0)
    {
        vec4 hit = TraceScreenReflection(waterView, normalize(mat3(uView) * R));
        refl = mix(refl, hit.rgb, hit.a);
    }
#endif

    // GGX sun highlight (Smith-Schlick visibility).
    vec3 spec = vec3(0.0);
    float NdotL = max(dot(N, L), 0.0);
    if (NdotL > 0.0)
    {
        vec3 H = normalize(L + V);
        float NdotH = max(dot(N, H), 0.0);
        float a = rough * rough;
        float a2 = a * a;
        float dd = NdotH * NdotH * (a2 - 1.0) + 1.0;
        float D = a2 / (3.14159265 * dd * dd);
        float kv = a * 0.5;
        float vis = 0.25 / ((NdotL * (1.0 - kv) + kv) * (NdotV * (1.0 - kv) + kv));
        spec = sunRad * min(D * vis * FresnelSchlick(max(dot(V, H), 0.0)), 64.0) * NdotL;
    }

    vec3 lit = refl * F + spec;
    vec3 scatter = uDeepColor.rgb * (ambient + sunRad * sunUp * 0.5);

    vec3 opaquePart = vec3(0.0);
    vec3 rest;
    float alpha;
    if (uHasOpaque != 0 && uRefract != 0)
    {
        // Refraction through the water body (Beer-Lambert) with in-scattering filling what was absorbed.
        vec2 uv = gl_FragCoord.xy * uOpaqueInvSize;
        float waterDist = length(waterView);
        float thick = max(length(ViewPosFromDepth(uv, texture(uOpaqueDepth, uv).r)) - waterDist, 0.0);
        vec2 offset = (mat3(uView) * (N - Ngeo)).xy * uRefractionStrength * clamp(thick, 0.0, 1.0);
        vec2 uvR = clamp(uv + offset, vec2(0.0), vec2(1.0));
        float thickR = length(ViewPosFromDepth(uvR, texture(uOpaqueDepth, uvR).r)) - waterDist;
        if (thickR < 0.0) { uvR = uv; thickR = thick; }   // refracted sample lies in front of the water
        if (below) thickR = 0.0;
        vec3 T = exp(-max(uAbsorption, vec3(0.0)) * thickR);
        opaquePart = texture(uOpaqueColor, uvR).rgb * T * (1.0 - F);
        rest = scatter * (vec3(1.0) - T) * (1.0 - F) + lit;
        alpha = (uShoreFade > 0.0 && !below) ? clamp(thick / uShoreFade, 0.0, 1.0) : 1.0;
    }
    else
    {
        rest = uShallowColor.rgb * (ambient + sunRad * sunUp * 0.5) * (1.0 - F) + lit;
        alpha = mix(uTransparency, 1.0, F);
    }

    if (uFoamEnabled != 0)
    {
        float foam = smoothstep(uFoamThreshold, uFoamThreshold + 0.3, Ngeo.y);
        float foamPattern = fract(sin(dot(vWorldPos.xz * 3.0, vec2(12.9898, 78.233))) * 43758.5453);
        foam = clamp(foam * foamPattern * uFoamIntensity, 0.0, 1.0);
        opaquePart *= 1.0 - foam;
        rest = mix(rest, uFoamColor * (ambient + sunRad * sunUp), foam);
    }

    // LDR targets: the opaque copy is already display-mapped; Reinhard only the light added here.
    if (uHdrOutput == 0)
        rest = Reinhard(rest);
    return vec4(max(opaquePart + rest, vec3(0.0)), alpha);
}

void main()
{
    FragColor = uWaterPbr != 0 ? ShadePhysical() : ShadeLegacy();
}
