#pragma once

#ifndef PI
#define PI 3.14159265359
#endif

#include "Common/AmbientSH.glsl"

// ---------------------------------------------------------------------------
// Microfacet BRDF terms (Cook-Torrance / metallic-roughness)
// ---------------------------------------------------------------------------

// GGX / Trowbridge-Reitz normal distribution
float DistributionGGX(vec3 N, vec3 H, float roughness)
{
    float a  = max(roughness * roughness, 0.0025);
    float a2 = a * a;
    float NdotH = max(dot(N, H), 0.0);
    float NdotH2 = NdotH * NdotH;

    float denom = NdotH2 * (a2 - 1.0) + 1.0;
    denom = PI * denom * denom;
    return a2 / max(denom, 0.0001);
}

// Smith's Schlick-GGX geometry function (direct lighting; height-correlated k)
float GeometrySchlickGGX(float NdotV, float roughness)
{
    float r = roughness + 1.0;
    float k = (r * r) / 8.0;
    return NdotV / (NdotV * (1.0 - k) + k);
}

float GeometrySmith(vec3 N, vec3 V, vec3 L, float roughness)
{
    float NdotV = max(dot(N, V), 0.0);
    float NdotL = max(dot(N, L), 0.0);
    return GeometrySchlickGGX(NdotV, roughness) * GeometrySchlickGGX(NdotL, roughness);
}

// Fresnel-Schlick approximation
vec3 FresnelSchlick(float cosTheta, vec3 F0)
{
    return F0 + (1.0 - F0) * pow(clamp(1.0 - cosTheta, 0.0, 1.0), 5.0);
}

// Roughness-attenuated Fresnel for environment / IBL reflections
vec3 FresnelSchlickRoughness(float cosTheta, vec3 F0, float roughness)
{
    return F0 + (max(vec3(1.0 - roughness), F0) - F0) * pow(clamp(1.0 - cosTheta, 0.0, 1.0), 5.0);
}

// ---------------------------------------------------------------------------
// IBL helpers (split-sum approximation without a BRDF LUT texture)
// ---------------------------------------------------------------------------

// Karis / UE4 analytic EnvBRDF (scale + bias for F0)
vec3 EnvBRDFApprox(vec3 F0, float roughness, float NdotV)
{
    const vec4 c0 = vec4(-1.0, -0.0275, -0.572, 0.022);
    const vec4 c1 = vec4( 1.0,  0.0425,  1.04, -0.04);
    vec4 r = roughness * c0 + c1;
    float a004 = min(r.x * r.x, exp2(-9.28 * NdotV)) * r.x + r.y;
    vec2 AB = vec2(-1.04, 1.04) * a004 + r.zw;
    return F0 * AB.x + AB.y;
}

// Soft sky color tint in ~[0.7..1.2] — does NOT bake ambient intensity (callers multiply).
vec3 SkyHemisphereTint(vec3 dir)
{
    float up = clamp(dir.y * 0.5 + 0.5, 0.0, 1.0);
    vec3 groundCol = vec3(0.78, 0.74, 0.70);
    vec3 horizonCol = vec3(0.95, 0.97, 1.02);
    vec3 zenithCol = vec3(0.82, 0.90, 1.08);
    vec3 sky = mix(horizonCol, zenithCol, smoothstep(0.45, 1.0, up));
    return mix(groundCol, sky, smoothstep(0.2, 0.65, up));
}

// Smooth procedural sky-hemisphere reflection when no ReflectionProbe is active.
// minAmbient: legacy floor (0.08) for Gamma; Linear color space passes 0.
vec3 ProceduralSkyIBL(vec3 R, float roughness, float ambient, float minAmbient)
{
    vec3 env = SkyHemisphereTint(R);
    vec3 avg = vec3(0.92, 0.94, 0.98);
    env = mix(env, avg, clamp(roughness * roughness, 0.0, 1.0));
    return env * max(ambient, minAmbient);
}

vec3 ProceduralSkyIBL(vec3 R, float roughness, float ambient)
{
    return ProceduralSkyIBL(R, roughness, ambient, 0.08);
}

// Diffuse sky tint (unitless). Multiply by uAmbient outside.
// minAmbient: legacy floor (0.05) for Gamma; Linear color space passes 0.
vec3 DiffuseIrradianceApprox(vec3 N, float ambient, float minAmbient)
{
    return SkyHemisphereTint(N) * max(ambient, minAmbient);
}

vec3 DiffuseIrradianceApprox(vec3 N, float ambient)
{
    // Keep near unit energy so skybox ambient still lifts the scene.
    return DiffuseIrradianceApprox(N, ambient, 0.05);
}

// Diffuse ambient: the sky/probe SH when bound (Skybox environment lighting), else the legacy hemisphere tint.
vec3 AmbientIrradiance(vec3 N, float ambient, float minAmbient)
{
    if (uHasAmbientSH != 0) return EvaluateAmbientSH(N);
    return DiffuseIrradianceApprox(N, ambient, minAmbient);
}

/// Specular IBL term using split-sum: prefilteredColor * EnvBRDF(F0, rough, NdotV)
vec3 EvaluateSpecularIBL(vec3 prefilteredColor, vec3 F0, float roughness, float NdotV, float intensity)
{
    // Clamp bias term to kill fireflies on noisy normals / zero-roughness imports.
    vec3 brdf = EnvBRDFApprox(F0, max(roughness, 0.08), NdotV);
    brdf = clamp(brdf, vec3(0.0), vec3(2.5));
    return prefilteredColor * brdf * intensity;
}

/// Diffuse + specular ambient for metallic-roughness (no probe).
/// legacyFloors: keep the Gamma-era ambient floors (false in Linear color space).
vec3 EvaluateAmbientPBR(
    vec3 albedo, float metallic, float roughness,
    vec3 N, vec3 V, float ambient, float ao, float shadowFill, bool legacyFloors)
{
    float NdotV = max(dot(N, V), 0.0);
    vec3 F0 = mix(vec3(0.04), albedo, metallic);
    vec3 Fenv = FresnelSchlickRoughness(NdotV, F0, roughness);
    vec3 kD = (vec3(1.0) - Fenv) * (1.0 - metallic);

    // Bright ambient matching prior Lambert fill: albedo * ambient * mild sky tint.
    vec3 irradiance = AmbientIrradiance(N, ambient, legacyFloors ? 0.05 : 0.0);
    vec3 diffuse = kD * albedo * irradiance;

    vec3 R = reflect(-V, N);
    vec3 prefiltered = ProceduralSkyIBL(R, roughness, ambient, legacyFloors ? 0.08 : 0.0);
    // Specular IBL is a highlight, not the main fill — keep it modest without a probe.
    vec3 specular = EvaluateSpecularIBL(prefiltered, F0, roughness, NdotV, 0.45);

    float fill = mix(0.45, 1.0, shadowFill);
    return (diffuse * fill + specular) * ao;
}

vec3 EvaluateAmbientPBR(
    vec3 albedo, float metallic, float roughness,
    vec3 N, vec3 V, float ambient, float ao, float shadowFill)
{
    return EvaluateAmbientPBR(albedo, metallic, roughness, N, V, ambient, ao, shadowFill, true);
}

// ---------------------------------------------------------------------------
// Direct lighting
// ---------------------------------------------------------------------------

#include "Common/LocalLights.glsl"

// Evaluate direct Cook-Torrance BRDF contribution for one light.
// radiance = lightColor * intensity (* attenuation). Engine lights are authored for a
// Lambert-scale response; callers typically multiply the result by PI for game brightness.
vec3 EvaluateCookTorrance(vec3 N, vec3 V, vec3 L, vec3 albedo, float metallic, float roughness, vec3 F0, vec3 radiance)
{
    vec3 H = normalize(V + L);
    float NdotL = max(dot(N, L), 0.0);
    float rough = clamp(roughness, 0.04, 1.0);
    float NDF = DistributionGGX(N, H, rough);
    float G   = GeometrySmith(N, V, L, rough);
    vec3  F   = FresnelSchlick(max(dot(H, V), 0.0), F0);
    vec3 numerator = NDF * G * F;
    float denominator = 4.0 * max(dot(N, V), 0.0) * NdotL + 0.0001;
    vec3 specular = numerator / denominator;
    // Soft-clamp specular to avoid cascade/normal fireflies on thin geometry.
    specular = min(specular, vec3(8.0));
    vec3 kD = (vec3(1.0) - F) * (1.0 - metallic);
    return (kD * albedo / PI + specular) * radiance * NdotL;
}
