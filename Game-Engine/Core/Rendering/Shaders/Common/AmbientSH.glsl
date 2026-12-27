#pragma once

// L2 spherical-harmonic diffuse ambient (EnvironmentLighting.BindAmbient on the CPU).
// Coefficients are cosine-convolved and divided by PI, so EvaluateAmbientSH(N) is the outgoing radiance
// of a white Lambertian surface: diffuse ambient = albedo * EvaluateAmbientSH(N).
// uHasAmbientSH == 0 means the legacy hemisphere ambient (Gamma projects) is in effect.
uniform vec4 uAmbientSH[9];
uniform int  uHasAmbientSH;

vec3 EvaluateAmbientSH(vec3 n)
{
    vec3 r = uAmbientSH[0].rgb * 0.282095
           + uAmbientSH[1].rgb * (0.488603 * n.y)
           + uAmbientSH[2].rgb * (0.488603 * n.z)
           + uAmbientSH[3].rgb * (0.488603 * n.x)
           + uAmbientSH[4].rgb * (1.092548 * n.x * n.y)
           + uAmbientSH[5].rgb * (1.092548 * n.y * n.z)
           + uAmbientSH[6].rgb * (0.315392 * (3.0 * n.z * n.z - 1.0))
           + uAmbientSH[7].rgb * (1.092548 * n.x * n.z)
           + uAmbientSH[8].rgb * (0.546274 * (n.x * n.x - n.y * n.y));
    return max(r, vec3(0.0));
}
