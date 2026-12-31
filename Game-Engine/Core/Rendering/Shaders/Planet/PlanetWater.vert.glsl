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
uniform float uWaterWaveSpeed;

out vec3 vWorldPos;
out vec3 vWorldNormal;
out vec2 vUV;
out float vWaveCrest;
// Packed body/biome IDs are discrete integers. Smoothly interpolating vUV.x
// across a river (7) to ocean/lake (0..5) triangle swept through 6 (lava) and
// painted orange zigzags along water edges.
flat out int vBodyIdx;
flat out int vShoreBiomeIdx;
#ifdef MOTION_VECTORS
uniform float uPrevTime;
out vec3 vPrevWorldPos;
#endif

vec3 planetWaveDisplace(
    vec3 rest, vec3 radialDir, vec3 tangent, vec3 bitangent, float time, float shoreScale,
    out float c1, out float c2, out float c3, out float crest)
{
    float spd = max(uWaterWaveSpeed, 0.0);
    float wt = time * spd;
    float tCoord = dot(rest, tangent);
    float bCoord = dot(rest, bitangent);

    float phase1 = (tCoord * 0.72 + bCoord * 0.69) * uWaveFreq1 + wt * 1.05;
    float s1 = sin(phase1);
    c1 = cos(phase1);

    float phase2 = (tCoord * -0.48 + bCoord * 0.88) * uWaveFreq2 + wt * 0.82;
    float s2 = sin(phase2);
    c2 = cos(phase2);

    float phase3 = (tCoord * 0.91 - bCoord * 0.41) * (uWaveFreq2 * 1.45) - wt * 1.28;
    float s3 = sin(phase3);
    c3 = cos(phase3);

    float amp1 = uWaveAmp1 * shoreScale;
    float amp2 = uWaveAmp2 * shoreScale;
    float amp3 = uWaveAmp2 * 0.45 * shoreScale;

    float h = amp1 * s1 + amp2 * s2 + amp3 * s3;
    float maxH = max(amp1 + amp2 + amp3, 0.001);
    crest = clamp((h / maxH) * 0.5 + 0.5, 0.0, 1.0);

    vec3 horiz = tangent * (uWaveSteep1 * (amp1 * c1 * 0.72 + amp2 * c2 * -0.48 + amp3 * c3 * 0.91))
               + bitangent * (uWaveSteep1 * (amp1 * c1 * 0.69 + amp2 * c2 * 0.88 + amp3 * c3 * -0.41));
    return radialDir * h + horiz;
}

vec3 planetLavaHeave(vec3 rest, vec3 radialDir, float time)
{
    // Slow, strictly non-negative magma swell so lava breathes without dipping below banks.
    vec3 p = (rest - uPlanetCenter) * 0.11;
    float s1 = sin(p.x * 1.3 + p.z * 0.9 + time * 0.45);
    float s2 = cos(p.y * 1.1 - p.x * 0.8 + p.z * 1.2 - time * 0.35);
    float swell = 0.5 + 0.5 * (0.6 * s1 + 0.4 * s2);
    return radialDir * (swell * 0.055);
}

void main()
{
    vec4 worldPos = uModel * vec4(aPosition, 1.0);
    vec3 rest = worldPos.xyz;
    vec3 radialDir = normalize(rest - uPlanetCenter);

    vec3 up = abs(radialDir.y) < 0.99 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
    vec3 tangent   = normalize(cross(up, radialDir));
    vec3 bitangent = cross(radialDir, tangent);

    float c1 = 1.0, c2 = 1.0, c3 = 1.0, crest = 0.0;
    int packedId = int(floor(aUV.x + 0.5));
    int bodyIdx = packedId / 8;
    int shoreBiomeIdx = packedId - bodyIdx * 8;
    float shoreScale = mix(0.35, 1.0, clamp(aUV.y, 0.0, 1.0));
    // Narrow carved rivers/streams should ripple gently instead of heaving with ocean swells.
    if (bodyIdx >= 7)
        shoreScale *= 0.12;
    // Lava sits in a shallow carved bed. Ocean waves pushed that sheet under the banks.
    bool lavaBody = bodyIdx == 6;
    if (!lavaBody)
        worldPos.xyz += planetWaveDisplace(rest, radialDir, tangent, bitangent, uTime, shoreScale, c1, c2, c3, crest);
    else
        worldPos.xyz += planetLavaHeave(rest, radialDir, uTime);
#ifdef MOTION_VECTORS
    float pc1 = 1.0, pc2 = 1.0, pc3 = 1.0, pcrest = 0.0;
    if (!lavaBody)
        vPrevWorldPos = rest + planetWaveDisplace(rest, radialDir, tangent, bitangent, uPrevTime, shoreScale, pc1, pc2, pc3, pcrest);
    else
        vPrevWorldPos = rest + planetLavaHeave(rest, radialDir, uPrevTime);
#endif

    vec3 waveNormal = radialDir;
    if (!lavaBody)
    {
        float amp1 = uWaveAmp1 * shoreScale;
        float amp2 = uWaveAmp2 * shoreScale;
        float amp3 = uWaveAmp2 * 0.45 * shoreScale;
        float f3 = uWaveFreq2 * 1.45;
        waveNormal = normalize(
            radialDir
            - tangent   * (uWaveFreq1 * amp1 * c1 * 0.72 + uWaveFreq2 * amp2 * c2 * -0.48 + f3 * amp3 * c3 * 0.91)
            - bitangent * (uWaveFreq1 * amp1 * c1 * 0.69 + uWaveFreq2 * amp2 * c2 * 0.88 + f3 * amp3 * c3 * -0.41)
        );
    }

    vWorldPos = worldPos.xyz;
    vWorldNormal = normalize((uNormalMatrix * vec4(waveNormal, 0.0)).xyz);
    vUV = aUV;
    vWaveCrest = crest;
    vBodyIdx = bodyIdx;
    vShoreBiomeIdx = shoreBiomeIdx;
    gl_Position = uProj * uView * worldPos;
}
