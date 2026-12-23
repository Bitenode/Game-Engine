#version 330 core

in vec3 vWorldPos;
in vec3 vRadialDir;

#include "Common/FrameGlobals.glsl"
#include "Common/ColorSpace.glsl"

uniform vec3 uPlanetCenter;
uniform float uPlanetRadius;
uniform float uAtmosphereHeight;
uniform vec3 uSunDir;
uniform float uSunIntensity;
uniform float uAtmoBlend;
uniform float uRayleighStrength;
uniform float uMieStrength;
uniform float uDensityFalloff;
uniform float uHorizonBlend;
uniform float uSunsetBoost;
uniform vec3 uZenithTint;
uniform vec3 uHorizonTint;
uniform float uAuroraEnabled;
uniform float uAuroraMinLat;
uniform float uAuroraIntensity;
uniform float uAuroraSpeed;
uniform float uAuroraScale;
uniform vec3 uAuroraColorA;
uniform vec3 uAuroraColorB;
// 1 = curtain-only pass at AuroraAltitude shell; 0 = haze shell (no aurora)
uniform float uAuroraOnlyPass;

out vec4 FragColor;

float atmoPow(float x, float e)
{
    // Xbox ANGLE compiles pow() to HLSL pow. pow(0, 2.1) is NaN there and blanks the sky.
    return x <= 0.0001 ? 0.0 : exp2(e * log2(x));
}

void sampleAurora(vec3 radialDir, vec3 sunDir, float limbFade, out vec3 auroraCol, out float auroraAlpha)
{
    auroraCol = vec3(0.0);
    auroraAlpha = 0.0;
    if (uAuroraEnabled < 0.5 || uAuroraIntensity < 0.001)
        return;

    float absLat = abs(radialDir.y);
    float latBand = smoothstep(uAuroraMinLat - 0.08, uAuroraMinLat + 0.06, absLat)
                  * (1.0 - smoothstep(0.93, 0.995, absLat));
    float nightMask = smoothstep(0.20, -0.18, dot(radialDir, sunDir));
    if (latBand * nightMask <= 0.002)
        return;

    float lon = atan(radialDir.z, radialDir.x + 1e-5);
    float t = uFrameTime * max(uAuroraSpeed, 0.01);
    float cScale = max(0.5, uAuroraScale);
    float wave1 = sin(lon * cScale + t * 0.9 + sin(absLat * 14.0 - t * 0.5) * 1.4);
    float wave2 = sin(lon * (cScale * 2.1) - t * 1.3 + absLat * 19.0);
    float curtain = smoothstep(0.15, 0.92, wave1 * 0.55 + wave2 * 0.45);
    float shimmer = 0.65 + 0.35 * sin(lon * (cScale * 5.0) + t * 2.4);
    // Soften dead-on face; keep curtains readable near the limb
    float faceFade = mix(0.55, 1.0, limbFade);
    float bandT = clamp((absLat - uAuroraMinLat) / max(0.05, 0.95 - uAuroraMinLat), 0.0, 1.0);
    auroraCol = mix(uAuroraColorA, uAuroraColorB, bandT);
    float aStrength = curtain * shimmer * latBand * nightMask * faceFade * clamp(uAuroraIntensity, 0.0, 2.0);
    auroraCol *= aStrength;
    auroraAlpha = clamp(aStrength * 0.72, 0.0, 0.92);
}

void main()
{
    vec3 fromCam = vWorldPos - uCamPos;
    vec3 fromCenter = vWorldPos - uPlanetCenter;
    vec3 V = length(fromCam) > 0.0001 ? normalize(fromCam) : vec3(0.0, 1.0, 0.0);
    vec3 radialDir = length(fromCenter) > 0.0001 ? normalize(fromCenter) : vec3(0.0, 1.0, 0.0);
    float sunLen = length(uSunDir);
    vec3 sunDir = sunLen > 0.0001 ? uSunDir / sunLen : vec3(0.0, 1.0, 0.0);

    float horizonBase = clamp(1.0 - abs(dot(V, radialDir)), 0.0, 1.0);
    float limbFade = clamp(atmoPow(horizonBase, 1.15), 0.0, 1.0);

    // Curtain pass: shell sits at GroundRadius + AuroraAltitude (set as uAtmosphereHeight)
    if (uAuroraOnlyPass > 0.5)
    {
        vec3 aCol;
        float aAlpha;
        sampleAurora(radialDir, sunDir, limbFade, aCol, aAlpha);
        aCol *= step(aCol, aCol);
        aAlpha *= step(aAlpha, aAlpha);
        // Gamma-space shading: decode so Linear color space matches the Gamma look.
        if (uLinearColorSpace) aCol = SrgbToLinearHdr(aCol);
        FragColor = vec4(aCol, aAlpha);
        return;
    }

    float horizon = atmoPow(horizonBase, 2.1) * max(uHorizonBlend, 0.0);
    float sunForward = atmoPow(clamp(dot(V, sunDir), 0.0, 1.0), 10.0);
    float sunset = atmoPow(1.0 - clamp(dot(radialDir, sunDir), 0.0, 1.0), 2.4) * max(uSunsetBoost, 0.0);
    float heightFade = exp(-max(uDensityFalloff, 0.05));
    float shellFade = clamp(atmoPow(horizonBase, 1.6), 0.0, 1.0) * heightFade;

    vec3 grad = mix(uHorizonTint, uZenithTint, clamp(radialDir.y * 0.5 + 0.5, 0.0, 1.0));
    vec3 rayleigh = grad * (0.08 + horizon * 0.70) * max(uRayleighStrength, 0.0);
    vec3 mie = vec3(1.0, 0.96, 0.90) * (sunForward * 0.28 + sunset * 0.18) * max(uMieStrength, 0.0);
    vec3 col = (rayleigh + mie) * max(uSunIntensity, 0.01);
    float camDist = length(uCamPos - uPlanetCenter);
    float inside01 = clamp(((uPlanetRadius + uAtmosphereHeight) - camDist) / max(uAtmosphereHeight, 1.0), 0.0, 1.0);
    float insideHaze = inside01 * (0.025 + (1.0 - horizonBase) * 0.05);
    float alpha = clamp((horizon * 0.22) * max(uAtmoBlend, 0.0) + insideHaze * max(uAtmoBlend, 0.0), 0.0, 0.38) * shellFade;

    col *= step(col, col);
    alpha *= step(alpha, alpha);
    if (uLinearColorSpace) col = SrgbToLinearHdr(col);
    FragColor = vec4(col, alpha);
}
