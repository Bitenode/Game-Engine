#version 330 core

in vec2 vUV;

uniform sampler2D uSceneColor;
uniform sampler2D gDepth;

uniform mat4  uInvViewProj;
uniform vec3  uCamPos;
uniform vec3  uLightDir;       // direction FROM light (negated for L)
uniform vec3  uLightColor;

// Volumetric fog parameters
uniform float uFogDensity;
uniform float uFogAnisotropy;
uniform float uFogScattering;
uniform float uFogHeightFalloff;
uniform float uFogBaseHeight;
uniform float uFogNoiseScale;
uniform float uFogNoiseSpeed;
uniform float uFogMaxDistance;
uniform vec3  uFogColor;
uniform int   uFogSteps;
uniform float uTime;
uniform vec2  uJitterOffset;   // 0 when TAA is on so history can accumulate the ray-start dither

// Shadow maps for light occlusion during ray march: up to 4 CSM cascades (or one plain map).
// Each sample uses the first cascade whose light frustum contains it.
#define MAX_FOG_STEPS 64
// Depth-compare samplers (see Common/Shadows.glsl).
uniform sampler2DShadow uShadowMap;
uniform sampler2DShadow uShadowMap1;
uniform sampler2DShadow uShadowMap2;
uniform sampler2DShadow uShadowMap3;
uniform mat4      uShadowVPs[4];
uniform int       uShadowCount;   // 0 = no shadows

// Local point/spot in-scattering from the clustered light lists (ProjectQualitySettings.VolumetricFogLocalLights).
// uFogLocalLights = lights per sample (0 = off, sun-only fog); evaluated every uFogLocalStride steps (no shadows).
#include "Common/ClusteredLights.glsl"
#include "Common/LocalLights.glsl"
#define MAX_FOG_LOCAL_LIGHTS 16
uniform int  uFogLocalLights;
uniform int  uFogLocalStride;
uniform vec3 uCamForward;         // view direction (view depth = t * dot(rayDir, uCamForward))

out vec4 FragColor;

// Simple 3D hash noise
float hash3D(vec3 p)
{
    p = fract(p * vec3(443.8975, 397.2973, 491.1871));
    p += dot(p, p.yzx + 19.19);
    return fract((p.x + p.y) * p.z);
}

float noise3D(vec3 p)
{
    vec3 i = floor(p);
    vec3 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);

    float a = hash3D(i);
    float b = hash3D(i + vec3(1, 0, 0));
    float c = hash3D(i + vec3(0, 1, 0));
    float d = hash3D(i + vec3(1, 1, 0));
    float e = hash3D(i + vec3(0, 0, 1));
    float f1 = hash3D(i + vec3(1, 0, 1));
    float g = hash3D(i + vec3(0, 1, 1));
    float h = hash3D(i + vec3(1, 1, 1));

    return mix(mix(mix(a, b, f.x), mix(c, d, f.x), f.y),
               mix(mix(e, f1, f.x), mix(g, h, f.x), f.y), f.z);
}

// Henyey-Greenstein phase function
float phaseHG(float cosTheta, float g)
{
    float g2 = g * g;
    float denom = max(1.0 + g2 - 2.0 * g * cosTheta, 0.0001);
    return (1.0 - g2) / (4.0 * 3.14159265 * exp2(1.5 * log2(denom)));
}

vec3 WorldPosFromDepth(float depth, vec2 uv)
{
    vec2 ndc = uv * 2.0 - 1.0;
    vec4 clip = vec4(ndc, depth * 2.0 - 1.0, 1.0);
    vec4 world = uInvViewProj * clip;
    return world.xyz / world.w;
}

float ShadowCheck(vec3 worldPos)
{
    for (int c = 0; c < 4; c++)
    {
        if (c >= uShadowCount) break;
        vec4 sc = uShadowVPs[c] * vec4(worldPos, 1.0);
        vec3 proj = sc.xyz / sc.w * 0.5 + 0.5;
        if (proj.x < 0.0 || proj.x > 1.0 || proj.y < 0.0 || proj.y > 1.0 || proj.z > 1.0)
            continue;
        // Texel-center tap keeps the bilinear compare equal to the legacy nearest test.
        vec3 sref = vec3(0.0, 0.0, proj.z - 0.005);
        if (c == 0)      { vec2 s = vec2(textureSize(uShadowMap, 0));  sref.xy = (floor(proj.xy * s) + 0.5) / s; return texture(uShadowMap, sref); }
        else if (c == 1) { vec2 s = vec2(textureSize(uShadowMap1, 0)); sref.xy = (floor(proj.xy * s) + 0.5) / s; return texture(uShadowMap1, sref); }
        else if (c == 2) { vec2 s = vec2(textureSize(uShadowMap2, 0)); sref.xy = (floor(proj.xy * s) + 0.5) / s; return texture(uShadowMap2, sref); }
        vec2 s3 = vec2(textureSize(uShadowMap3, 0));
        sref.xy = (floor(proj.xy * s3) + 0.5) / s3;
        return texture(uShadowMap3, sref);
    }
    return 1.0;
}

vec3 LocalInScatter(vec3 pos, vec3 rayDir, float viewDepth)
{
    ivec2 cl = ClusterLookup(gl_FragCoord.xy, viewDepth);
    int n = min(cl.y, min(int(uClusterDims.w), uFogLocalLights));
    vec3 sum = vec3(0.0);
    for (int k = 0; k < MAX_FOG_LOCAL_LIGHTS; k++)
    {
        if (k >= n) break;
        vec4 r0, r1, r2, r3;
        ClusterLightData(ClusterLightIndex(cl.x + k), r0, r1, r2, r3);
        vec3 toL = r0.xyz - pos;
        float dist = length(toL);
        float range = max(r0.w, 0.001);
        if (dist >= range) continue;
        vec3 L = toL / max(dist, 0.0001);
        // Clamp the distance so inverse-square lights do not spike when a sample lands on the light.
        float atten = LocalLightAttenuation(max(dist, 0.25), range, int(r3.w + 0.5));
        if (r2.w > 0.5)
            atten *= smoothstep(r3.y, max(r3.x, r3.y + 0.0001), dot(-L, normalize(r2.xyz)));
        sum += r1.rgb * max(r1.a, 0.0) * atten * phaseHG(dot(rayDir, L), uFogAnisotropy);
    }
    return sum;
}

// Per-pixel ray-start jitter (Jimenez interleaved gradient noise); turns step banding into fine noise.
float InterleavedGradientNoise(vec2 p)
{
    return fract(52.9829189 * fract(dot(p, vec2(0.06711056, 0.00583715))));
}

void main()
{
    vec3 sceneColor = texture(uSceneColor, vUV).rgb;
    float depth = texture(gDepth, vUV).r;

    // No volumetric fog for sky pixels
    if (depth >= 1.0)
    {
        FragColor = vec4(sceneColor, 1.0);
        return;
    }

    vec3 worldPos = WorldPosFromDepth(depth, vUV);
    vec3 rayDir = normalize(worldPos - uCamPos);
    float maxDist = min(length(worldPos - uCamPos), uFogMaxDistance);
    int steps = clamp(uFogSteps, 1, MAX_FOG_STEPS);
    float stepSize = maxDist / float(steps);
    float jitter = InterleavedGradientNoise(gl_FragCoord.xy + uJitterOffset);

    // Phase function for directional light scattering
    float cosAngle = dot(rayDir, -uLightDir);
    float phase = phaseHG(cosAngle, uFogAnisotropy);

    vec3 fogAccum = vec3(0.0);
    float transmittance = 1.0;
    int localStride = max(uFogLocalStride, 1);
    float rayViewZ = max(dot(rayDir, uCamForward), 0.0);

    for (int i = 0; i < MAX_FOG_STEPS; i++)
    {
        if (i >= steps) break;
        float t = (float(i) + jitter) * stepSize;
        vec3 samplePos = uCamPos + rayDir * t;

        // Height-based density
        float heightAtten = exp(-max(samplePos.y - uFogBaseHeight, 0.0) * uFogHeightFalloff);

        // Noise-based density variation
        vec3 noiseCoord = samplePos * uFogNoiseScale + vec3(uTime * uFogNoiseSpeed, 0.0, uTime * uFogNoiseSpeed * 0.7);
        float noiseFactor = noise3D(noiseCoord) * 0.5 + 0.5;

        float localDensity = uFogDensity * heightAtten * noiseFactor;
        if (localDensity < 0.0001) continue;

        // Light contribution (check shadow)
        float shadowFactor = ShadowCheck(samplePos);
        vec3 lightContrib = uLightColor * phase * uFogScattering * shadowFactor;
        vec3 ambient = uFogColor * 0.15;
        if (uFogLocalLights > 0 && (i - (i / localStride) * localStride) == 0)
            lightContrib += LocalInScatter(samplePos, rayDir, t * rayViewZ) * uFogScattering * float(localStride);

        // Beer-Lambert extinction
        float extinction = exp(-localDensity * stepSize);

        // Accumulate in-scattered light
        fogAccum += transmittance * (lightContrib + ambient) * uFogColor * localDensity * stepSize;
        transmittance *= extinction;

        if (transmittance < 0.01) break;
    }

    vec3 finalColor = sceneColor * transmittance + fogAccum;
    FragColor = vec4(finalColor, 1.0);
}
