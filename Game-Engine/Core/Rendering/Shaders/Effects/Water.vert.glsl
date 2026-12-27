#version 330 core

layout(location = 0) in vec3 aPosition;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec2 aUV;

#include "Common/FrameGlobals.glsl"

uniform mat4 uModel;
uniform mat4 uNormalMatrix;

// Wave parameters
uniform float uTime;
uniform float uWaveAmp1;
uniform float uWaveFreq1;
uniform vec2  uWaveDir1;
uniform float uWaveSteep1;
uniform float uWaveAmp2;
uniform float uWaveFreq2;
uniform vec2  uWaveDir2;

out vec3 vWorldPos;
out vec3 vWorldNormal;
out vec2 vUV;
#ifdef MOTION_VECTORS
uniform float uPrevTime;
out vec3 vPrevWorldPos;
#endif

vec3 gerstnerDisplace(vec3 rest, float time, out float c1, out float c2)
{
    vec2 d1 = normalize(uWaveDir1);
    float dot1 = d1.x * rest.x + d1.y * rest.z;
    float phase1 = dot1 * uWaveFreq1 + time;
    c1 = cos(phase1);
    vec3 d = vec3(uWaveSteep1 * uWaveAmp1 * d1.x * c1, uWaveAmp1 * sin(phase1), uWaveSteep1 * uWaveAmp1 * d1.y * c1);

    vec2 d2 = normalize(uWaveDir2);
    float dot2 = d2.x * rest.x + d2.y * rest.z;
    float phase2 = dot2 * uWaveFreq2 + time * 0.7;
    c2 = cos(phase2);
    d.y += uWaveAmp2 * sin(phase2);
    return d;
}

void main()
{
    vec4 worldPos = uModel * vec4(aPosition, 1.0);
    vec3 rest = worldPos.xyz;
    float c1, c2;
    worldPos.xyz += gerstnerDisplace(rest, uTime, c1, c2);
#ifdef MOTION_VECTORS
    float pc1, pc2;
    vPrevWorldPos = rest + gerstnerDisplace(rest, uPrevTime, pc1, pc2);
#endif

    vec2 d1 = normalize(uWaveDir1);
    vec2 d2 = normalize(uWaveDir2);
    float phase1 = (d1.x * rest.x + d1.y * rest.z) * uWaveFreq1 + uTime;
    float phase2 = (d2.x * rest.x + d2.y * rest.z) * uWaveFreq2 + uTime * 0.7;

    // Compute normal from wave derivatives
    float nx = -(uWaveAmp1 * uWaveFreq1 * d1.x * cos(phase1) + uWaveAmp2 * uWaveFreq2 * d2.x * cos(phase2));
    float nz = -(uWaveAmp1 * uWaveFreq1 * d1.y * cos(phase1) + uWaveAmp2 * uWaveFreq2 * d2.y * cos(phase2));
    vec3 waveNormal = normalize(vec3(nx, 1.0, nz));

    vWorldPos = worldPos.xyz;
    vWorldNormal = normalize((uNormalMatrix * vec4(waveNormal, 0.0)).xyz);
    vUV = aUV;

    gl_Position = uProj * uView * worldPos;
}
