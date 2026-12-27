#version 330 core

in vec3 vWorldPos;
in vec3 vWorldNormal;
in vec2 vUV;      // sheet: x = across 0..1, y = seconds the water took to get here | mist: quad corner -1..1
in vec4 vData0;   // sheet: foam, steepness, speed, metres from the top             | mist: fade, phase, strength
in vec4 vData1;   // sheet: half width (m), cover, mist, fade at the two ends

#include "Common/FrameGlobals.glsl"
#include "Common/LightingGlobals.glsl"
#include "Common/LegacyGammaShading.glsl"

uniform float uTime;
uniform int uMode;          // 0 = water sheet, 1 = mist puffs
uniform float uFlowSpeed;
uniform float uOpacity;
uniform vec4 uWaterColor;   // calm stream water
uniform vec4 uFoamColor;    // lit white water
uniform vec3 uSkyTint;
uniform int uHdrOutput;     // 0 = tone-map here (LDR target), 1 = linear, the post chain does it

out vec4 FragColor;

// Hash without sine: stays stable for the large coordinates a long session produces.
float hash21(vec2 p)
{
    vec3 p3 = fract(vec3(p.x, p.y, p.x) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

float vnoise(vec2 p)
{
    vec2 i = floor(p);
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = hash21(i);
    float b = hash21(i + vec2(1.0, 0.0));
    float c = hash21(i + vec2(0.0, 1.0));
    float d = hash21(i + vec2(1.0, 1.0));
    return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

float fbm(vec2 p)
{
    float v = 0.0;
    float a = 0.5;
    for (int i = 0; i < 4; i++)
    {
        v += a * vnoise(p);
        p = p * 2.03 + vec2(13.1, 7.7);
        a *= 0.5;
    }
    return v / 0.9375;
}

vec4 shadeSheet()
{
    float u = vUV.x;
    float foam = clamp(vData0.x, 0.0, 1.0);
    float steep = clamp(vData0.y, 0.0, 1.0);
    float halfW = max(vData1.x, 0.25);
    float cover = clamp(vData1.y, 0.0, 1.0);
    float mist = clamp(vData1.z, 0.0, 1.0);
    float ends = clamp(vData1.w, 0.0, 1.0);

    // Metres from the centre line, and the moment this water left the top. Scrolling the
    // travel time makes every streak move at the speed the water has at that point.
    float x = (u - 0.5) * 2.0 * halfW;
    float ph = vUV.y - mod(uTime * uFlowSpeed, 4096.0);

    // Strands wander sideways as they fall.
    float xs = x + (vnoise(vec2(x * 0.30 + 3.1, ph * 0.45)) - 0.5) * 1.6;
    float clump = fbm(vec2(xs * 0.38, ph * 0.50));
    float strand = fbm(vec2(xs * 1.35 + 17.0, ph * 1.25 + 4.0));
    float fine = vnoise(vec2(xs * 4.2 + 5.0, ph * 3.4));
    // Short, quick flecks: without them fast water is all long smooth ribbons.
    float grain = vnoise(vec2(xs * 7.3 + 11.0, ph * 9.5 + 2.0));

    // Ragged edges, far more so once the water is in the air or landing.
    float edge = 1.0 - abs(u * 2.0 - 1.0);
    float rag = edge + (clump - 0.5) * mix(0.35, 1.4, foam) + (strand - 0.5) * 0.3 * foam + mist * 0.2;
    float body = smoothstep(0.05, 0.30, rag);

    // Falling water tears into strands toward its edges. The core stays a solid mass.
    float core = smoothstep(0.25, 0.85, edge);
    float tear = steep * smoothstep(0.25, 0.95, foam) * (1.0 - 0.55 * core) * (1.0 - 0.7 * mist);
    float gapAt = mix(-0.25, 0.34, tear);
    float gaps = smoothstep(gapAt, gapAt + 0.14, strand * 0.85 + clump * 0.15);

    vec3 N = normalize(vWorldNormal);
    vec3 L = normalize(-uLightDir);
    vec3 V = normalize(uCamPos - vWorldPos);
    float wrap = clamp(dot(N, L) * 0.5 + 0.5, 0.0, 1.0);
    // A dusk floor like the one the snow and the rivers keep, so white water does not go black at night.
    float light = max(uAmbient, 0.2) + wrap * 0.85 * uDiffuseK;

    // White water: lit crests, blue-grey in the creases between strands, and whole
    // clumps of it a little brighter or duller than the water beside them.
    float streak = smoothstep(0.22, 0.66, strand * 0.42 + fine * 0.33 + grain * 0.25);
    vec3 white = uFoamColor.rgb * mix(vec3(0.58, 0.69, 0.83), vec3(1.0), streak) * (0.90 + 0.14 * clump);

    // Calm water: the stream's own colour, a little sky, long glints riding the current.
    float fres = pow(1.0 - clamp(abs(dot(N, V)), 0.0, 1.0), 3.0);
    vec3 calm = mix(uWaterColor.rgb, uSkyTint, 0.18 + 0.42 * fres);
    float glint = vnoise(vec2(xs * 3.0 + 9.0, ph * 1.1));
    calm += vec3(0.32) * smoothstep(0.68, 0.94, glint);

    float whiteness = clamp(foam * 1.25 + (strand - 0.5) * 0.8 * foam, 0.0, 1.0);
    whiteness = max(whiteness, mist * 0.9);
    vec3 albedo = mix(calm, white, whiteness);

    float alpha = body * gaps * cover * ends * mix(0.74, 1.0, whiteness) * uOpacity;
    return vec4(albedo * light, alpha);
}

vec4 shadeMist()
{
    vec2 c = vUV;
    float d = length(c);
    float soft = 1.0 - smoothstep(0.15, 1.0, d);
    soft *= soft;
    float seed = vData0.y;
    // Wispy rather than a round blob: the noise carves the puff. Puffs overlap many deep,
    // so two octaves here, not the four the sheet uses.
    vec2 q = c * 1.6 + vec2(seed * 37.0, seed * 11.0 - mod(uTime, 4096.0) * 0.12);
    float n = vnoise(q) * 0.667 + vnoise(q * 2.03 + vec2(13.1, 7.7)) * 0.333;
    float wisp = 0.2 + 0.8 * smoothstep(0.32, 0.68, n);
    float alpha = soft * wisp * vData0.x * vData0.z * 0.5;
    // Spray scatters light from every side: it is as bright as the foam in full sun.
    float light = max(uAmbient, 0.2) + 0.85 * uDiffuseK;
    return vec4(uFoamColor.rgb * vec3(0.96, 0.98, 1.0) * light, alpha);
}

void main()
{
    vec4 c = uMode == 1 ? shadeMist() : shadeSheet();
    // The terrain around the fall is tone-mapped the same way. Left linear on an LDR
    // target, lit foam clips to flat white and loses every streak.
    if (uHdrOutput == 0)
        c.rgb = c.rgb / (c.rgb + vec3(1.0));
    FragColor = vec4(LegacyGammaToLinear(c.rgb), c.a);
}
