#pragma once
// Box-projected, two-probe blended specular IBL.
// Include AFTER the uEnvMap / uHasEnvMap / uEnvIntensity / uEnvMaxMip declarations.
// Per probe i: uEnvBoxMin[i].xyz / uEnvBoxMax[i].xyz = world AABB, uEnvBoxMin[i].w = box projection flag,
// uEnvBoxMax[i].w = blend distance outside the box, uEnvProbePos[i].xyz = capture position.

uniform samplerCube uEnvMap2;
uniform int         uHasEnvMap2;
uniform float       uEnvIntensity2;
uniform float       uEnvMaxMip2;
uniform vec4        uEnvBoxMin[2];
uniform vec4        uEnvBoxMax[2];
uniform vec4        uEnvProbePos[2];

vec3 EnvBoxProject(vec3 R, vec3 P, int i)
{
    if (uEnvBoxMin[i].w < 0.5) return R;
    vec3 bmin = uEnvBoxMin[i].xyz;
    vec3 bmax = uEnvBoxMax[i].xyz;
    if (any(lessThan(P, bmin)) || any(greaterThan(P, bmax))) return R;
    vec3 safeR = mix(R, vec3(1e-5), lessThan(abs(R), vec3(1e-5)));
    vec3 tMax = (bmax - P) / safeR;
    vec3 tMin = (bmin - P) / safeR;
    vec3 t = mix(tMin, tMax, step(vec3(0.0), safeR));
    float d = min(min(t.x, t.y), t.z);
    vec3 dir = P + R * max(d, 0.0) - uEnvProbePos[i].xyz;
    return dot(dir, dir) > 1e-8 ? normalize(dir) : R;
}

float EnvInfluence(vec3 P, int i)
{
    vec3 outside = max(max(uEnvBoxMin[i].xyz - P, P - uEnvBoxMax[i].xyz), vec3(0.0));
    float d = max(max(outside.x, outside.y), outside.z);
    return 1.0 - clamp(d / max(uEnvBoxMax[i].w, 0.001), 0.0, 1.0);
}

// Prefiltered radiance from up to two probes at world position P; intensity receives the blended probe intensity.
vec3 SampleReflectionProbes(vec3 R, vec3 P, float roughness, out float intensity)
{
    vec3 c0 = textureLod(uEnvMap, EnvBoxProject(R, P, 0), roughness * max(uEnvMaxMip, 0.0)).rgb;
    intensity = uEnvIntensity;
    if (uHasEnvMap2 == 0) return c0;
    // Both influences zero -> t = 0 -> nearest (primary) probe.
    float w0 = EnvInfluence(P, 0);
    float w1 = EnvInfluence(P, 1);
    float t = w1 / max(w0 + w1, 1e-4);
    if (t <= 0.001) return c0;
    vec3 c1 = textureLod(uEnvMap2, EnvBoxProject(R, P, 1), roughness * max(uEnvMaxMip2, 0.0)).rgb;
    intensity = mix(uEnvIntensity, uEnvIntensity2, t);
    return mix(c0, c1, t);
}
