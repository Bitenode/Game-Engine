#version 330 core
#pragma multi_compile SHADOW_HARD SHADOW_PCF SHADOW_SOFT

in vec2 vUV;

// G-buffer textures
uniform sampler2D gAlbedoMetallic;   // RT0
uniform sampler2D gNormalRoughness;  // RT1
uniform sampler2D gEmissiveAO;       // RT2
uniform sampler2D gDepth;            // Depth buffer

// Global UBOs + Shadow (cascaded shadow maps)
#include "Common/FrameGlobals.glsl"
#include "Common/LightingGlobals.glsl"
#define SHADOW_CASCADES
#include "Common/Shadows.glsl"
#include "Common/PBR.glsl"
#include "Common/LocalShadows.glsl"
#include "Common/ColorSpace.glsl"
#include "Common/GBufferNormal.glsl"

uniform float uShadowBias;
uniform vec3  uSunDir;

// Inverse view-projection for world position reconstruction
uniform mat4  uInvViewProj;          // inverse(proj * view)

// Directional lights (max 4; first receives cascaded shadow)
#define MAX_DIR_LIGHTS 4
#if defined(TARGET_XBOX)
#define MAX_TILE_LIGHTS 12
#else
#define MAX_TILE_LIGHTS 32
#endif
uniform int   uDirLightCount;
uniform vec3  uDirLightDirs[MAX_DIR_LIGHTS];
uniform vec3  uDirLightColors[MAX_DIR_LIGHTS];
uniform float uDirLightIntensities[MAX_DIR_LIGHTS];

// Tiled point/spot lights (texture atlases)
uniform int   uLocalLightCount;
uniform int   uTilesX;
uniform int   uTilesY;
uniform sampler2D uTileMeta;
uniform sampler2D uTileLightIdx;
uniform sampler2D uLocalLightTex;

// Clustered lights (unit 11 when uClusteredLights != 0; replaces the tile textures)
uniform int uClusteredLights;
#include "Common/ClusteredLights.glsl"

// Optional reflection probe (specular IBL, unit 14)
uniform samplerCube uEnvMap;
uniform int         uHasEnvMap;
uniform float       uEnvIntensity;
uniform float       uEnvMaxMip;
#include "Common/ReflectionProbes.glsl"

// Ambient (uAmbient provided by LightingGlobals)
uniform int   uHasPlanetFill;
uniform vec3  uPlanetCenter;
uniform float uPlanetFillRadius;   // > 0: fill only inside this shell (per pixel); 0: everywhere

// SSAO (optional, unit 4)
uniform sampler2D uSSAOTex;
uniform int       uHasSSAO;
uniform float     uSSAOIntensity;
uniform int       uSpecOcclusionMode; // 0 = probe specular * AO (legacy), 1 = GTAO specular occlusion (Lagarde)

// Optional interior/cave 3D light probe volume (0 extra samplers — GLES 3.0 / ANGLE 16-unit safe)
uniform int       uHasLightProbe;
uniform mat4      uLightProbeWorldToUvw;
uniform vec4      uLightProbeParams;    // x = strength, y = minFloor, z = edgeBlendNorm, w = bounceScale
uniform vec4      uLightProbeCells[8];  // 2x2x2 trilinear corner probes (rgb = bounce, a = skyVis)

// HDR output & rendering debug view
uniform int       uHdrOutput;     // 0 = apply Reinhard in-shader (LDR target), 1 = linear HDR output
uniform int       uDebugViewMode; // 0=Lit, 1=Wireframe, 2=Albedo, 3=Normals, 4=Roughness, 5=Metallic, 6=Depth, 7=SSAO, 8=CsmCascades

out vec4 FragColor;

// Reconstruct world position from depth
vec3 WorldPosFromDepth(float depth, vec2 uv)
{
    vec2 ndc = uv * 2.0 - 1.0;
    vec4 clip = vec4(ndc, depth * 2.0 - 1.0, 1.0);
    vec4 world = uInvViewProj * clip;
    return world.xyz / world.w;
}

float ShadowCalc(vec3 worldPos, vec3 N)
{
    return SampleShadowCascaded(worldPos, N, uSunDir, max(uShadowBias * 2.0, 0.002), 0.12);
}

// One point/spot light from the packed rows (tiled or clustered layout share the encoding).
vec3 EvalLocalLight(vec4 r0, vec4 r1, vec4 r2, vec4 r3, vec3 worldPos, vec3 N, vec3 V,
                    vec3 albedo, float metallic, float roughness, vec3 F0, bool receiveShadows)
{
    vec3 lightPos = r0.xyz;
    float range = max(r0.w, 0.001);
    vec3 toLight = lightPos - worldPos;
    float dist = length(toLight);
    if (dist >= range) return vec3(0.0);
    vec3 L = toLight / max(dist, 0.0001);
    // Windowed to zero at range so tile/AABB edges never hard-cut. r3.w = falloff mode.
    float attenuation = LocalLightAttenuation(dist, range, int(r3.w + 0.5));
    if (r2.w > 0.5)
    {
        float cosTheta = dot(-L, normalize(r2.xyz));
        float cosOuter = r3.y;
        float cosInner = max(r3.x, cosOuter + 1e-4);
        attenuation *= smoothstep(cosOuter, cosInner, cosTheta);
    }
    float NdotL = max(dot(N, L), 0.0);
    if (NdotL <= 0.0 || attenuation <= 1e-4) return vec3(0.0);
    // r3.z = local shadow atlas slot (-1 = none)
    if (r3.z > -0.5 && receiveShadows)
        attenuation *= SampleLocalShadow(int(floor(r3.z + 0.5)), worldPos, N, lightPos);
    return EvaluateCookTorrance(N, V, L, albedo, metallic, roughness, F0, r1.xyz * r1.w * attenuation) * PI;
}

#if !defined(TARGET_ES)
// Screen-space contact shadow (Light.ContactShadows): march toward the light against the depth buffer
// to catch small-scale occlusion the shadow map misses. Desktop GL only.
float ContactShadow(vec3 worldPos, vec3 L, float rayLength)
{
    const int STEPS = 12;
    float jitter = ShadowInterleavedGradientNoise(gl_FragCoord.xy);
    for (int i = 0; i < STEPS; i++)
    {
        float t = (float(i) + jitter) / float(STEPS);
        vec3 p = worldPos + L * (rayLength * t);
        vec4 clip = uViewProj * vec4(p, 1.0);
        if (clip.w <= 0.0001) break;
        vec3 ndc = clip.xyz / clip.w;
        vec2 uv = ndc.xy * 0.5 + 0.5;
        if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0) break;
        float d = texture(gDepth, uv).r;
        if (d >= 1.0) continue;
        vec4 sv = uInvProj * vec4(ndc.xy, d * 2.0 - 1.0, 1.0);
        float sceneZ = -sv.z / sv.w;
        float rayZ = clip.w;
        float diff = rayZ - sceneZ;
        // Occluded when the ray passes behind a surface that is not much thicker than the ray step.
        if (diff > 0.002 * rayZ + 0.005 && diff < max(rayLength * 0.5, 0.05))
            return 0.0;
    }
    return 1.0;
}
#endif

void main()
{
    // Sample G-buffer
    vec4 albedoMetal = texture(gAlbedoMetallic, vUV);
    vec4 normalRough = texture(gNormalRoughness, vUV);
    vec4 emissiveAO  = texture(gEmissiveAO, vUV);
    float depth      = texture(gDepth, vUV).r;

    // Skip sky pixels (depth == 1.0)
    if (depth >= 1.0)
        discard;

    bool  linearCs  = uLinearColorSpace;
    if (linearCs) g_ShadowMinVisibility = 0.0;
#if defined(TARGET_XBOX)
    // 384 CSM + Linear shadow floor 0 crushed planet props to black; keep the Gamma fill.
    if (linearCs) g_ShadowMinVisibility = 0.10;
#endif
    vec3  albedo    = linearCs ? SrgbToLinear(albedoMetal.rgb) : albedoMetal.rgb;
    float metallic  = albedoMetal.a;
    vec3  N         = DecodeGBufferNormal(normalRough.xy);
    float specMask  = normalRough.z;
    float roughness = normalRough.a;
    vec3  emissive  = emissiveAO.rgb;
    float ao        = UnpackAo(emissiveAO.a);
    bool  receiveShadows = UnpackReceiveShadows(emissiveAO.a);

    // SSAO (intensity scales how much occlusion affects ambient)
    float ssaoVal = 1.0;
    if (uHasSSAO != 0)
    {
        ssaoVal = texture(uSSAOTex, vUV).r;
        ao *= mix(1.0, ssaoVal, clamp(uSSAOIntensity, 0.0, 1.0));
    }

    // Reconstruct world position
    vec3 worldPos = WorldPosFromDepth(depth, vUV);

    // Non-lit G-buffer / diagnostic debug views (early out before lighting)
    if (uDebugViewMode == 2) { FragColor = vec4(albedoMetal.rgb, 1.0); return; }
    if (uDebugViewMode == 3) { FragColor = vec4(N * 0.5 + 0.5, 1.0); return; }
    if (uDebugViewMode == 4) { FragColor = vec4(vec3(roughness), 1.0); return; }
    if (uDebugViewMode == 5) { FragColor = vec4(vec3(metallic), 1.0); return; }
    if (uDebugViewMode == 6)
    {
        float viewDist = length(uCamPos - worldPos);
        float dVis = 1.0 - clamp(viewDist / 100.0, 0.0, 1.0);
        FragColor = vec4(vec3(dVis), 1.0);
        return;
    }
    if (uDebugViewMode == 7) { FragColor = vec4(vec3(ssaoVal), 1.0); return; }

    vec3 V = normalize(uCamPos - worldPos);

    // PBR: base reflectivity (specular mask matches Standard.frag)
    vec3 F0 = mix(vec3(0.04) * specMask, albedo, metallic);

    // Shadow for primary light (skipped for MeshRenderer.ReceiveShadows == false)
    float shadow = receiveShadows ? ShadowCalc(worldPos, N) : 1.0;

    vec3 Lo = vec3(0.0);

    float mainShadow = shadow;
#if !defined(TARGET_ES)
    if (uShadowParams.z > 0.5 && receiveShadows && uDirLightCount > 0 && mainShadow > 0.001)
        mainShadow *= ContactShadow(worldPos + N * 0.01, uDirLightDirs[0], uShadowParams.w);
#endif

    for (int i = 0; i < uDirLightCount && i < MAX_DIR_LIGHTS; i++)
    {
        vec3 L = uDirLightDirs[i];
        vec3 radiance = uDirLightColors[i] * uDirLightIntensities[i];
        float lightShadow = (i == 0) ? mainShadow : 1.0;
        // * PI: light intensities are authored for Lambert-scale response.
        Lo += EvaluateCookTorrance(N, V, L, albedo, metallic, roughness, F0, radiance) * lightShadow * PI;
    }

    if (uClusteredLights != 0)
    {
        float viewDepth = max(-(uView * vec4(worldPos, 1.0)).z, 0.0);
        ivec2 cl = ClusterLookup(vUV * uClusterScreen, viewDepth);
        int maxPer = int(uClusterDims.w);
        for (int k = 0; k < cl.y && k < maxPer; k++)
        {
            vec4 r0, r1, r2, r3;
            ClusterLightData(ClusterLightIndex(cl.x + k), r0, r1, r2, r3);
            Lo += EvalLocalLight(r0, r1, r2, r3, worldPos, N, V, albedo, metallic, roughness, F0, receiveShadows);
        }
    }
    else if (uLocalLightCount > 0)
    {
        ivec2 tile = ivec2(
            min(uTilesX - 1, int(floor(vUV.x * float(uTilesX)))),
            min(uTilesY - 1, int(floor(vUV.y * float(uTilesY)))));
        int tid = tile.y * uTilesX + tile.x;
        int lc = int(texelFetch(uTileMeta, tile, 0).r * 255.0 + 0.001);
        for (int k = 0; k < lc && k < MAX_TILE_LIGHTS; k++)
        {
            int li = int(texelFetch(uTileLightIdx, ivec2(k, tid), 0).r * 255.0 + 0.001);
            if (li < 0 || li >= uLocalLightCount) continue;

            vec4 r0 = texelFetch(uLocalLightTex, ivec2(li, 0), 0);
            vec4 r1 = texelFetch(uLocalLightTex, ivec2(li, 1), 0);
            vec4 r2 = texelFetch(uLocalLightTex, ivec2(li, 2), 0);
            vec4 r3 = texelFetch(uLocalLightTex, ivec2(li, 3), 0);
            Lo += EvalLocalLight(r0, r1, r2, r3, worldPos, N, V, albedo, metallic, roughness, F0, receiveShadows);
        }
    }

    // Split-sum specular IBL (EnvBRDF) + skybox ambient fill
    vec3 R = reflect(-V, N);
    float NdotV = max(dot(N, V), 0.0);
    vec3 Fenv = FresnelSchlickRoughness(NdotV, F0, roughness);
    vec3 prefiltered;
    float envI = uEnvIntensity;
    // Gamma keeps the legacy brightness floors; Linear lights with the authored values.
    if (uHasEnvMap != 0)
    {
        prefiltered = SampleReflectionProbes(R, worldPos, roughness, envI);
        if (!linearCs) envI = max(envI, 0.35);
    }
    else
    {
        prefiltered = linearCs ? ProceduralSkyIBL(R, roughness, uAmbient, 0.0)
                               : ProceduralSkyIBL(R, roughness, max(uAmbient, 0.12));
        envI = 0.45;
    }
    vec3 envSpec = EvaluateSpecularIBL(prefiltered, F0, roughness, NdotV, envI) * specMask;

    // Interior / cave 3D light probe attenuation (per-pixel trilinear sampling, 0 texture units).
    float probeSkyVis = 1.0;
    vec3  probeBounce = vec3(0.0);
    if (uHasLightProbe != 0)
    {
        vec3 uvw = (uLightProbeWorldToUvw * vec4(worldPos, 1.0)).xyz;
        if (uvw.x >= 0.0 && uvw.x <= 1.0 && uvw.y >= 0.0 && uvw.y <= 1.0 && uvw.z >= 0.0 && uvw.z <= 1.0)
        {
            float blend = max(uLightProbeParams.z, 0.01);
            vec3 edgeD = min(uvw, vec3(1.0) - uvw);
            vec3 edgeW = smoothstep(vec3(0.0), vec3(blend), edgeD);
            float w = edgeW.x * edgeW.y * edgeW.z;
            if (w > 0.0001)
            {
                vec4 c00 = mix(uLightProbeCells[0], uLightProbeCells[1], uvw.x);
                vec4 c10 = mix(uLightProbeCells[2], uLightProbeCells[3], uvw.x);
                vec4 c01 = mix(uLightProbeCells[4], uLightProbeCells[5], uvw.x);
                vec4 c11 = mix(uLightProbeCells[6], uLightProbeCells[7], uvw.x);
                vec4 pSample = mix(mix(c00, c10, uvw.y), mix(c01, c11, uvw.y), uvw.z);
                float rawSky = max(pSample.a, uLightProbeParams.y);
                probeSkyVis = mix(1.0, rawSky, w * uLightProbeParams.x);
                probeBounce = pSample.rgb * (w * uLightProbeParams.w);
            }
        }
    }

    vec3 ambient;
    vec3 kD = (vec3(1.0) - Fenv) * (1.0 - metallic);
    float irrFloor = linearCs ? 0.0 : 0.05;
    bool planetFill = uHasPlanetFill == 1
        && (uPlanetFillRadius <= 0.0 || length(worldPos - uPlanetCenter) < uPlanetFillRadius);
    if (planetFill)
    {
        vec3 radial = normalize(worldPos - uPlanetCenter);
        float sky = clamp(dot(N, radial), 0.0, 1.0);
        float aoLift = mix(0.7, 1.0, clamp(ao, 0.0, 1.0));
        float amb = linearCs ? uAmbient : max(uAmbient, 0.12);
#if defined(TARGET_XBOX)
        // Forward planet terrain used this floor; deferred Linear night otherwise leaves meshes unreadably black.
        if (linearCs) amb = max(uAmbient, 0.12);
#endif
        vec3 irr = DiffuseIrradianceApprox(radial, amb, irrFloor) * (0.90 + 0.55 * sky) * probeSkyVis + probeBounce;
        ambient = kD * albedo * irr * aoLift + envSpec * (aoLift * probeSkyVis);
    }
    else
    {
        // Keep sky/ambient mostly independent of CSM so indoor/flat scenes do not
        // go black outside a hard rectangular sun patch.
        float ambShadow = mix(0.72, 1.0, shadow);
        float amb = linearCs ? uAmbient : max(uAmbient, 0.18);
#if defined(TARGET_XBOX)
        if (linearCs) amb = max(uAmbient, 0.18);
#endif
        vec3 irr = AmbientIrradiance(N, amb, irrFloor) * probeSkyVis + probeBounce;
        if (uSpecOcclusionMode == 1)
        {
            // Lagarde & de Rousiers 2014: specular visibility from AO, view angle and roughness.
            float specAo = clamp(pow(NdotV + ao, exp2(-16.0 * roughness - 1.0)) - 1.0 + ao, 0.0, 1.0);
            ambient = kD * albedo * irr * ambShadow * ao + envSpec * (specAo * probeSkyVis);
        }
        else
            ambient = (kD * albedo * irr * ambShadow + envSpec * probeSkyVis) * ao;
    }

    vec3 color = ambient + Lo + emissive;

    // CSM cascade boundary visualization
    if (uDebugViewMode == 8)
    {
        float viewDepth = max(-(uView * vec4(worldPos, 1.0)).z, 0.0);
        int cIdx = SelectShadowCascade(viewDepth);
        vec3 cCol = (cIdx == 0) ? vec3(0.2, 0.9, 0.2)
                  : (cIdx == 1) ? vec3(0.95, 0.9, 0.2)
                  : (cIdx == 2) ? vec3(1.0, 0.5, 0.15)
                                : vec3(0.95, 0.2, 0.2);
        color = mix(color, cCol, 0.45);
    }

    // Apply in-shader Reinhard only for LDR targets; HDR SceneFbo outputs linear radiance
    // for single-pass tone mapping in PostProcess.
    if (uHdrOutput == 0)
        color = color / (color + vec3(1.0));

    FragColor = vec4(color, 1.0);
}
