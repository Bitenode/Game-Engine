#pragma once

// Construct a cotangent-frame TBN matrix from screen-space derivatives.
// Allows normal mapping without per-vertex tangent attributes.
mat3 CotangentFrame(vec3 N, vec3 p, vec2 uv)
{
    vec3 dp1  = dFdx(p);
    vec3 dp2  = dFdy(p);
    vec2 duv1 = dFdx(uv);
    vec2 duv2 = dFdy(uv);

    vec3 dp2perp = cross(dp2, N);
    vec3 dp1perp = cross(N, dp1);

    vec3 T = dp2perp * duv1.x + dp1perp * duv2.x;
    vec3 B = dp2perp * duv1.y + dp1perp * duv2.y;

    // Guard against degenerate derivatives (edge-on surfaces, UV discontinuities)
    float maxLen = max(dot(T, T), dot(B, B));
    if (maxLen < 1e-6) return mat3(vec3(1.0, 0.0, 0.0), vec3(0.0, 1.0, 0.0), N);
    float invmax = inversesqrt(maxLen);
    return mat3(T * invmax, B * invmax, N);
}

// Orthonormal TBN from the interpolated per-vertex (MikkTSpace) tangent: xyz = world tangent,
// w = bitangent sign. T is Gram-Schmidt orthogonalized against N and B = cross(N, T) * w.
// When N was flipped for a back face, pass w negated so B keeps the surface's +V direction
// (the same frame CotangentFrame builds). Meshes drawn without a tangent stream deliver a
// zero tangent; those, and tangents parallel to N, use CotangentFrame.
mat3 TangentFrame(vec3 N, vec4 worldTangent, vec3 p, vec2 uv)
{
    // Derivatives outside the per-fragment branch: they are undefined in divergent control flow.
    mat3 cotangent = CotangentFrame(N, p, uv);
    vec3 T = worldTangent.xyz - N * dot(N, worldTangent.xyz);
    float t2 = dot(T, T);
    if (dot(worldTangent.xyz, worldTangent.xyz) < 1e-8 || t2 < 1e-8)
        return cotangent;
    T *= inversesqrt(t2);
    vec3 B = cross(N, T) * (worldTangent.w < 0.0 ? -1.0 : 1.0);
    return mat3(T, B, N);
}
