#pragma once

// G-buffer RT1.xy: octahedral world normal in [0,1]. Keeps back-facing normals exact (rebuilding
// z from xy loses its sign) and frees RT1.z for the specular mask.

vec2 GBufferOctWrap(vec2 v)
{
    return (1.0 - abs(v.yx)) * vec2(v.x >= 0.0 ? 1.0 : -1.0, v.y >= 0.0 ? 1.0 : -1.0);
}

vec2 EncodeGBufferNormal(vec3 n)
{
    n /= max(abs(n.x) + abs(n.y) + abs(n.z), 1e-6);
    vec2 e = n.z >= 0.0 ? n.xy : GBufferOctWrap(n.xy);
    return e * 0.5 + 0.5;
}

vec3 DecodeGBufferNormal(vec2 e)
{
    vec2 f = e * 2.0 - 1.0;
    vec3 n = vec3(f, 1.0 - abs(f.x) - abs(f.y));
    float t = clamp(-n.z, 0.0, 1.0);
    n.x += n.x >= 0.0 ? -t : t;
    n.y += n.y >= 0.0 ? -t : t;
    return normalize(n);
}
