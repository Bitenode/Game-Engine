#version 330 core

layout(location = 0) in vec3 aPosition;
layout(location = 1) in vec2 aUV;
layout(location = 2) in vec4 aInstPosScale;
layout(location = 3) in vec4 aInstUpYaw;

#include "Common/FrameGlobals.glsl"
#include "Common/LightingGlobals.glsl"

uniform mat4 uPlanetWorld;
uniform float uWindStrength;
uniform float uRain;
uniform float uStorm;
uniform float uCardWidth;
uniform float uAltitudeFade;

out vec2 vUV;
out vec3 vWorldPos;
out vec3 vWorldNormal;
out float vHeight;
#ifdef MOTION_VECTORS
uniform float uPrevWindTime;
out vec3 vPrevWorldPos;
#endif

vec3 grassWind(vec4 instPos, float tip, float windTime)
{
    vec3 wdir = normalize(uWindDir + vec3(0.001, 0.0, 0.0));
    float phase = windTime * 1.15 + dot(instPos.xyz, vec3(0.19, 0.11, 0.17));
    float gust = sin(phase) * 0.72 + sin(phase * 1.73 + tip * 2.4) * 0.28;
    float weatherKick = 1.0 + uRain * 0.28 + uStorm * 0.18;
    vec3 offset = wdir * (tip * tip * uWindStrength * weatherKick * gust);
    offset += wdir.zxy * (tip * uRain * 0.03 * sin(phase * 4.1));
    return offset;
}

void main()
{
    vec3 up = normalize(aInstUpYaw.xyz);
    vec3 seed = abs(up.y) > 0.95 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0);
    vec3 side = normalize(cross(seed, up));
    vec3 fwd = normalize(cross(up, side));
    float cy = cos(aInstUpYaw.w);
    float sy = sin(aInstUpYaw.w);
    vec3 xAxis = side * cy + fwd * sy;
    vec3 zAxis = -side * sy + fwd * cy;

    float fade = clamp(uAltitudeFade, 0.0, 1.0);
    float h = max(0.05, aInstPosScale.w) * fade;
    float w = h * max(0.25, uCardWidth);
    vec3 local = aInstPosScale.xyz
        + xAxis * (aPosition.x * w)
        + up * (aPosition.y * h)
        + zAxis * (aPosition.z * w);

    float tip = clamp(aPosition.y, 0.0, 1.0);
    vec4 world = uPlanetWorld * vec4(local, 1.0);
    world.xyz += grassWind(aInstPosScale, tip, uWindTime);
#ifdef MOTION_VECTORS
    vec4 prevWorld = uPlanetWorld * vec4(local, 1.0);
    prevWorld.xyz += grassWind(aInstPosScale, tip, uPrevWindTime);
    vPrevWorldPos = prevWorld.xyz;
#endif

    vWorldPos = world.xyz;
    vWorldNormal = normalize(mat3(uPlanetWorld) * up);
    vUV = aUV;
    vHeight = tip;
    gl_Position = uProj * uView * world;
}
