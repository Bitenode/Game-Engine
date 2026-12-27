#version 330 core

layout(location = 0) in vec3 aPosition;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec2 aUV;
layout(location = 5) in vec4 aInstPosScale;
layout(location = 6) in vec4 aInstUpYaw;
layout(location = 7) in vec4 aInstTint;
layout(location = 8) in vec4 aInstMat3;

#include "Common/FrameGlobals.glsl"
#include "Common/LightingGlobals.glsl"
#include "Common/Skinning.glsl"
#include "Common/VertexTangent.glsl"

uniform mat4 uModel;
uniform mat4 uNormalMatrix;   // transpose(inverse(model))
uniform int  uInstanced;      // 0 = single, 1 = planet-aligned (posScale/upYaw), 2 = full mat4 (loc 5..8)

// Wind / vegetation animation
uniform float uWindStrength;
uniform int   uIsVegetation;  // 1 = apply wind displacement
uniform float uRain;

out vec3 vWorldPos;
out vec3 vWorldNormal;
out vec2 vUV;
out vec4 vShadowCoord;
out vec4 vWorldTangent;     // xyz unit tangent, w bitangent sign; vec4(0) when the mesh has no tangents

#ifdef MOTION_VECTORS
uniform mat4  uPrevModel;     // previous frame's uModel (== uModel when unknown)
uniform float uPrevWindTime;  // previous frame's wind time (vegetation)
out vec3 vPrevWorldPos;
#endif

// Wind vertex animation for vegetation (slow canopy sway + light leaf flutter)
vec3 WindOffset(vec3 worldPos, float windTime)
{
    float localY = max(aPosition.y, 0.0);
    float h = clamp(localY / 5.0, 0.0, 1.0);
    float side = clamp(length(aPosition.xz) / 3.2, 0.0, 1.0);
    float leaf = max(h, side * 0.7);
    float tip = leaf * leaf;
    float weatherKick = 1.0 + clamp(uRain, 0.0, 1.0) * 0.25;
    vec3 wdir = normalize(uWindDir + vec3(0.001, 0.0, 0.0));

    float phase1 = windTime * 0.48 + worldPos.x * 0.07 + worldPos.z * 0.05;
    vec3 trunkSway = wdir * uWindStrength * tip * sin(phase1) * weatherKick;

    float phase2 = windTime * 1.15 + dot(worldPos, vec3(0.19, 0.11, 0.16));
    vec3 flutter = wdir.zxy * uWindStrength * 0.32 * leaf * sin(phase2) * weatherKick;

    float phase3 = windTime * 1.85 + worldPos.x * 0.37 - worldPos.z * 0.29;
    flutter += vec3(0.0, 1.0, 0.0) * uWindStrength * 0.12 * leaf * sin(phase3);
    return trunkSway + flutter;
}

void main()
{
    vec3 localPos  = aPosition;
    vec3 localNorm = aNormal;
    vec4 localTan  = aTangent;

#ifdef MOTION_VECTORS
    vec3 prevLocalPos = ApplyPrevSkinningPosition(aPosition);
#endif
    ApplySkinning(localPos, localNorm, localTan.xyz);

    vec4 worldPos;
    vec3 worldNorm;
    vec4 worldTan;

    if (uInstanced == 2)
    {
        // Full 4x4 per-instance world matrix across locations 5..8 (column-major).
        mat4 instModel = mat4(aInstPosScale, aInstUpYaw, aInstTint, aInstMat3);
        worldPos = instModel * vec4(localPos, 1.0);
        worldNorm = normalize(transpose(inverse(mat3(instModel))) * localNorm);
        worldTan = TransformTangent(mat3(instModel), localTan);
#ifdef MOTION_VECTORS
        vPrevWorldPos = (instModel * vec4(prevLocalPos, 1.0)).xyz;
#endif
    }
    else
    {
        if (uInstanced == 1)
        {
            float instScale = aInstPosScale.w;
            if (instScale <= 0.0001)
            {
                vWorldPos = vec3(0.0);
                vWorldNormal = vec3(0.0, 1.0, 0.0);
                vUV = aUV;
                vShadowCoord = vec4(0.0);
                vWorldTangent = vec4(0.0);
#ifdef MOTION_VECTORS
                vPrevWorldPos = vec3(0.0);
#endif
                gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
                return;
            }
            vec3 up = normalize(aInstUpYaw.xyz);
            vec3 seed = abs(up.y) > 0.95 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0);
            vec3 side = normalize(cross(seed, up));
            vec3 fwd = normalize(cross(up, side));
            float cy = cos(aInstUpYaw.w);
            float sy = sin(aInstUpYaw.w);
            vec3 xAxis = side * cy + fwd * sy;
            vec3 zAxis = -side * sy + fwd * cy;

            localPos = aInstPosScale.xyz
                + xAxis * (localPos.x * instScale)
                + up    * (localPos.y * instScale)
                + zAxis * (localPos.z * instScale);
#ifdef MOTION_VECTORS
            prevLocalPos = aInstPosScale.xyz
                + xAxis * (prevLocalPos.x * instScale)
                + up    * (prevLocalPos.y * instScale)
                + zAxis * (prevLocalPos.z * instScale);
#endif
            localNorm = normalize(
                xAxis * localNorm.x
                + up  * localNorm.y
                + zAxis * localNorm.z);
            localTan = TransformTangent(mat3(xAxis, up, zAxis), localTan);
        }

        worldPos = uModel * vec4(localPos, 1.0);
        worldNorm = normalize((uNormalMatrix * vec4(localNorm, 0.0)).xyz);
        worldTan = TransformTangent(mat3(uModel), localTan);
#ifdef MOTION_VECTORS
        // Instances are static (moved renderers are never batched), so only single draws use uPrevModel.
        vPrevWorldPos = ((uInstanced == 0 ? uPrevModel : uModel) * vec4(prevLocalPos, 1.0)).xyz;
#endif
    }

    if (uIsVegetation == 1 && uWindStrength > 0.0)
    {
#ifdef MOTION_VECTORS
        vPrevWorldPos += WindOffset(vPrevWorldPos, uPrevWindTime);
#endif
        worldPos.xyz += WindOffset(worldPos.xyz, uWindTime);
    }

    vWorldPos = worldPos.xyz;
    vWorldNormal = worldNorm;
    vWorldTangent = worldTan;
    vUV = aUV;
    vShadowCoord = uShadowVP * worldPos;
    gl_Position = uProj * uView * worldPos;
}
