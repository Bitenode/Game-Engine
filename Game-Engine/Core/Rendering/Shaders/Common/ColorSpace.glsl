#pragma once

// sRGB transfer helpers. The project color space flag is uLinearColorSpace (FrameGlobals);
// post-process passes that do not include FrameGlobals take it as a plain uniform instead.

vec3 SrgbToLinear(vec3 c)
{
    c = max(c, vec3(0.0));
    vec3 lo = c / 12.92;
    vec3 hi = pow((c + 0.055) / 1.055, vec3(2.4));
    return mix(lo, hi, step(vec3(0.04045), c));
}

// Decode an authored color whose channels may exceed 1 (HDR tint): decode the chroma, keep the scale.
vec3 SrgbToLinearHdr(vec3 c)
{
    float m = max(max(c.r, c.g), max(c.b, 1.0));
    return SrgbToLinear(c / m) * m;
}

vec3 LinearToSrgb(vec3 c)
{
    c = max(c, vec3(0.0));
    vec3 lo = c * 12.92;
    vec3 hi = 1.055 * pow(c, vec3(1.0 / 2.4)) - 0.055;
    return mix(lo, hi, step(vec3(0.0031308), c));
}
