#version 330 core

// AMD FidelityFX Super Resolution 1.0 — RCAS (Robust Contrast Adaptive Sharpening), float path with
// noise removal. Port of ffx_fsr1.h FsrRcasF. Copyright (c) 2021 AMD, MIT licence.
//
//      b
//    d e f
//      h

in vec2 vUV;
out vec4 FragColor;

uniform sampler2D uInput;
uniform float uSharpness;   // exp2(-stops); 0 = pass-through
uniform vec2  uInputSize;

#define FSR_RCAS_LIMIT (0.25 - (1.0 / 16.0))

float Luma(vec3 c) { return c.b * 0.5 + (c.r * 0.5 + c.g); }

void main()
{
    ivec2 p = ivec2(gl_FragCoord.xy);
    ivec2 lim = ivec2(uInputSize) - 1;
    vec3 b = texelFetch(uInput, clamp(p + ivec2(0, -1), ivec2(0), lim), 0).rgb;
    vec3 d = texelFetch(uInput, clamp(p + ivec2(-1, 0), ivec2(0), lim), 0).rgb;
    vec3 e = texelFetch(uInput, clamp(p, ivec2(0), lim), 0).rgb;
    vec3 f = texelFetch(uInput, clamp(p + ivec2(1, 0), ivec2(0), lim), 0).rgb;
    vec3 h = texelFetch(uInput, clamp(p + ivec2(0, 1), ivec2(0), lim), 0).rgb;
    if (uSharpness <= 0.0)
    {
        FragColor = vec4(e, 1.0);
        return;
    }

    float bL = Luma(b), dL = Luma(d), eL = Luma(e), fL = Luma(f), hL = Luma(h);
    float nz = 0.25 * bL + 0.25 * dL + 0.25 * fL + 0.25 * hL - eL;
    float lumaRange = max(max(max(bL, dL), max(eL, fL)), hL) - min(min(min(bL, dL), min(eL, fL)), hL);
    nz = clamp(abs(nz) / max(lumaRange, 1e-5), 0.0, 1.0);
    nz = -0.5 * nz + 1.0;

    vec3 mn4 = min(min(b, d), min(f, h));
    vec3 mx4 = max(max(b, d), max(f, h));
    vec2 peakC = vec2(1.0, -4.0);
    vec3 hitMin = min(mn4, e) / max(4.0 * mx4, vec3(1e-5));
    vec3 hitMax = (peakC.x - max(mx4, e)) / min(4.0 * mn4 + peakC.y, vec3(-1e-5));
    vec3 lobeRGB = max(-hitMin, hitMax);
    float lobe = max(-FSR_RCAS_LIMIT, min(max(lobeRGB.r, max(lobeRGB.g, lobeRGB.b)), 0.0)) * uSharpness;
    lobe *= nz;
    float rcpL = 1.0 / (4.0 * lobe + 1.0);
    vec3 c = (lobe * b + lobe * d + lobe * h + lobe * f + e) * rcpL;
    FragColor = vec4(clamp(c, 0.0, 1.0), 1.0);
}
