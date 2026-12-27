#pragma once

// Vertex tangent stream written by GPUMesh (GPUMesh.TangentLocation): xyz = tangent along +U,
// w = bitangent sign (bitangent = w * cross(N, T)). VAOs without the stream leave the attribute
// disabled, so it reads the generic value (0,0,0,1); fragment shaders then fall back to CotangentFrame.
layout(location = 9) in vec4 aTangent;

// Tangents follow the surface, so they take the model matrix itself (not the normal matrix).
// A mirroring matrix flips the bitangent sign. Returns vec4(0) when the tangent is absent.
vec4 TransformTangent(mat3 m, vec4 tangent)
{
    vec3 t = m * tangent.xyz;
    float len2 = dot(t, t);
    if (len2 < 1e-12)
        return vec4(0.0);
    return vec4(t * inversesqrt(len2), determinant(m) < 0.0 ? -tangent.w : tangent.w);
}
