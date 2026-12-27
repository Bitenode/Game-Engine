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
uniform int uAtmoSteps;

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

// Optical depth from a point toward a direction, in units of the density at that point times the scale
// height (Chapman function). Grows smoothly past the horizon, which is what makes twilight fade.
float airMass(float x, float mu)
{
    float c = sqrt(1.5707963 * x);
    if (mu >= 0.0)
        return c / ((c - 1.0) * mu + 1.0);
    float s = sqrt(max(1.0 - mu * mu, 0.0));
    return 2.0 * c * exp(min(x * (1.0 - s), 12.0)) - c / ((c - 1.0) * -mu + 1.0);
}

// Single scattering along the view ray. Sunlight at each step uses airMass, so there is no inner loop.
vec4 scatterAtmosphere(vec3 V, vec3 sunDir)
{
    float ground = max(uPlanetRadius, 1.0);
    float height = max(uAtmosphereHeight, 1.0);
    float outer = ground + height;
    vec3 ro = uCamPos - uPlanetCenter;
    float b = dot(ro, V);
    float rr = dot(ro, ro);
    float dOuter = b * b - rr + outer * outer;
    if (dOuter <= 0.0) return vec4(0.0);
    dOuter = sqrt(dOuter);
    float t0 = max(-b - dOuter, 0.0);
    float t1 = -b + dOuter;
    float dGround = b * b - rr + ground * ground;
    if (dGround > 0.0 && rr > ground * ground)
    {
        float tg = -b - sqrt(dGround);
        if (tg > 0.0) t1 = min(t1, tg);
    }
    if (t1 <= t0) return vec4(0.0);

    float scaleH = height / (4.0 * max(uDensityFalloff, 0.1));
    vec3 tauR = vec3(0.058, 0.135, 0.331) * max(uRayleighStrength, 0.0);
    float tauM = 0.10 * max(uMieStrength, 0.0);
    vec3 extinct = tauR + vec3(tauM * 1.1);

    int steps = clamp(uAtmoSteps, 3, 16);
    // Steps grow with distance from the camera when it is inside, where the near air is densest.
    bool inside = t0 <= 0.0;
    float noise = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
    // A longer path to the sun reddens it as it sets.
    float sunPath = 1.0 + 0.8 * max(uSunsetBoost, 0.0);
    float viewDepth = 0.0;
    vec3 light = vec3(0.0);
    float prev = 0.0;
    for (int i = 0; i < steps; ++i)
    {
        float edge = float(i + 1) / float(steps);
        if (inside) edge *= edge;
        float ds = (edge - prev) * (t1 - t0);
        vec3 p = ro + V * (t0 + (prev + (edge - prev) * mix(0.35, 0.65, noise)) * (t1 - t0));
        prev = edge;
        float r = max(length(p), 1.0);
        float density = exp(-max(r - ground, 0.0) / scaleH);
        float dTau = density * ds / scaleH;
        float sunTau = density * airMass(r / scaleH, dot(p, sunDir) / r);
        light += dTau * exp(-min(extinct * (viewDepth + 0.5 * dTau + sunTau * sunPath), vec3(40.0)));
        viewDepth += dTau;
    }

    float mu = dot(V, sunDir);
    float phaseR = 0.75 * (1.0 + mu * mu);
    const float g = 0.76;
    float d = max(1.0 + g * g - 2.0 * g * mu, 0.01);
    float phaseM = 0.42 * (1.0 + mu * mu) / (d * sqrt(d)) * 0.5;

    // The scene's tints steer the colour; dividing by the mean keeps their brightness out of the density.
    float low = clamp(viewDepth * 0.12, 0.0, 1.0);
    vec3 tint = mix(uZenithTint, uHorizonTint, low * clamp(uHorizonBlend, 0.0, 1.0));
    tint = mix(vec3(1.0), tint / max(dot(tint, vec3(0.3333)), 0.05), 0.45);
    vec3 localUp = ro / max(sqrt(rr), 1.0);
    float sunLow = 1.0 - smoothstep(0.0, 0.45, abs(dot(localUp, sunDir)));
    float mieGain = 1.0 + max(uSunsetBoost, 0.0) * sunLow;
    vec3 col = light * (tauR * phaseR * tint + vec3(tauM * phaseM * mieGain)) * max(uSunIntensity, 0.01);
    col = mix(vec3(dot(col, vec3(0.2126, 0.7152, 0.0722))), col, 0.62);
    col = vec3(1.0) - exp(-col * 2.1);
    col += (noise - 0.5) / 255.0 * step(0.004, col.b);
    col = max(col, vec3(0.0));

    // Gamma-space shading: decode so Linear color space matches the Gamma look.
    if (uLinearColorSpace) col = SrgbToLinearHdr(col);
    float peak = max(col.r, max(col.g, col.b));
    // Coverage follows brightness, so stars and the skybox return as the light goes.
    float alpha = clamp(peak * clamp(uAtmoBlend * 1.7, 0.0, 1.0), 0.0, 1.0);
    vec4 result = vec4(col / max(peak, 0.0001), alpha);
    return result * step(result, result);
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

    FragColor = scatterAtmosphere(V, sunDir);
}
