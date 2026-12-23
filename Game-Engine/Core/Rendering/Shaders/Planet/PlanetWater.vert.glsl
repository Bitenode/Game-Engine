#version 330 core

layout(location = 0) in vec3 aPosition;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec2 aUV;

#include "Common/FrameGlobals.glsl"

uniform mat4 uModel;
uniform mat4 uNormalMatrix;

uniform vec3 uPlanetCenter;
uniform float uTime;
uniform float uWaveAmp1;
uniform float uWaveFreq1;
uniform float uWaveSteep1;
uniform float uWaveAmp2;
uniform float uWaveFreq2;

out vec3 vWorldPos;
out vec3 vWorldNormal;
out vec2 vUV;
#ifdef MOTION_VECTORS
uniform float uPrevTime;
out vec3 vPrevWorldPos;
#endif

vec3 planetWaveDisplace(vec3 rest, vec3 radialDir, vec3 tangent, vec3 bitangent, float time, out float c1, out float c2)
{
    float tCoord = dot(rest, tangent);
    float bCoord = dot(rest, bitangent);
    float phase1 = (tCoord * 0.7 + bCoord * 0.7) * uWaveFreq1 + time;
    float s1 = sin(phase1);
    c1 = cos(phase1);
    float phase2 = (tCoord * -0.5 + bCoord * 0.86) * uWaveFreq2 + time * 0.8;
    c2 = cos(phase2);
    float s2 = sin(phase2);
    return radialDir * (uWaveAmp1 * s1 + uWaveAmp2 * s2) + tangent * uWaveSteep1 * uWaveAmp1 * c1;
}

void main()
{
    vec4 worldPos = uModel * vec4(aPosition, 1.0);
    vec3 rest = worldPos.xyz;
    vec3 radialDir = normalize(rest - uPlanetCenter);

    vec3 up = abs(radialDir.y) < 0.99 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
    vec3 tangent   = normalize(cross(up, radialDir));
    vec3 bitangent = cross(radialDir, tangent);

    float c1, c2;
    worldPos.xyz += planetWaveDisplace(rest, radialDir, tangent, bitangent, uTime, c1, c2);
#ifdef MOTION_VECTORS
    float pc1, pc2;
    vPrevWorldPos = rest + planetWaveDisplace(rest, radialDir, tangent, bitangent, uPrevTime, pc1, pc2);
#endif

    vec3 waveNormal = normalize(
        radialDir
        - tangent   * (uWaveFreq1 * uWaveAmp1 * c1 * 0.7 + uWaveFreq2 * uWaveAmp2 * c2 * -0.5)
        - bitangent * (uWaveFreq1 * uWaveAmp1 * c1 * 0.7 + uWaveFreq2 * uWaveAmp2 * c2 * 0.86)
    );

    vWorldPos = worldPos.xyz;
    vWorldNormal = normalize((uNormalMatrix * vec4(waveNormal, 0.0)).xyz);
    vUV = aUV;
    gl_Position = uProj * uView * worldPos;
}
