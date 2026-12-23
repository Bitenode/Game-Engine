#version 330 core

in vec3 vWorldPos;
in vec2 vRingLocalXZ;

#include "Common/FrameGlobals.glsl"
#include "Common/ColorSpace.glsl"

uniform vec3 uPlanetCenter;
uniform float uPlanetRadius;
uniform float uInnerFrac;
uniform float uBandFrequency;
uniform float uOpacity;
uniform vec3 uRingColor;
uniform vec3 uSunDir;
uniform float uSunIntensity;

out vec4 FragColor;

float ringPow(float x, float e)
{
    return x <= 0.0001 ? 0.0 : exp2(e * log2(x));
}

void main()
{
    float r = length(vRingLocalXZ);
    if (r < uInnerFrac || r > 1.0)
        discard;

    float span = max(0.01, 1.0 - uInnerFrac);
    float u = clamp((r - uInnerFrac) / span, 0.0, 1.0);

    // Soft inner & outer radial alpha falloff
    float edgeIn = smoothstep(0.0, 0.06, u);
    float edgeOut = 1.0 - smoothstep(0.92, 1.0, u);
    float edgeFade = edgeIn * edgeOut;

    // Multi-frequency concentric ring bands with Cassini-like division
    float freq = max(1.0, uBandFrequency);
    float b1 = sin(u * freq * 6.2831853) * 0.5 + 0.5;
    float b2 = sin(u * freq * 15.7 + 1.3) * 0.5 + 0.5;
    float b3 = sin(u * freq * 31.4 + 2.7) * 0.5 + 0.5;
    float bands = clamp(0.42 + 0.35 * b1 + 0.16 * b2 + 0.07 * b3, 0.08, 1.0);

    // Subtle major division gap around u ~ 0.62
    float gap = 1.0 - 0.72 * exp(-ringPow((u - 0.62) / 0.032, 2.0));
    bands *= gap;

    // Planet sphere shadow casting onto the ring plane
    vec3 toRing = vWorldPos - uPlanetCenter;
    float sunLen = length(uSunDir);
    vec3 sunDir = sunLen > 0.0001 ? (uSunDir / sunLen) : vec3(0.0, 1.0, 0.0);
    float alongSun = dot(toRing, sunDir);
    float shadow = 1.0;
    if (alongSun < 0.0)
    {
        vec3 perp = toRing - sunDir * alongSun;
        float distAxis = length(perp);
        shadow = smoothstep(uPlanetRadius * 0.985, uPlanetRadius * 1.03, distAxis);
    }

    // Subtle forward/back scattering with view vector
    vec3 fromCam = vWorldPos - uCamPos;
    vec3 V = length(fromCam) > 0.0001 ? normalize(fromCam) : vec3(0.0, 1.0, 0.0);
    float scatter = 0.78 + 0.22 * ringPow(clamp(dot(V, sunDir) * 0.5 + 0.5, 0.0, 1.0), 2.0);

    vec3 tintVar = mix(uRingColor * 0.82, uRingColor * 1.12, b2);
    float lit = mix(0.08, 1.0, shadow) * max(uSunIntensity, 0.15) * scatter;
    vec3 col = tintVar * bands * lit;
    float alpha = clamp(edgeFade * bands * clamp(uOpacity, 0.0, 1.0), 0.0, 0.95);

    col *= step(col, col);
    alpha *= step(alpha, alpha);
    if (alpha < 0.005)
        discard;

    // Gamma-space shading: decode so Linear color space matches the Gamma look.
    if (uLinearColorSpace) col = SrgbToLinearHdr(col);
    FragColor = vec4(col, alpha);
}
