#pragma once

// For shaders that still light in gamma space (sRGB uniforms, UNORM textures, gamma-tuned floors).
// Include after FrameGlobals + LightingGlobals. In the Linear color space the CPU linearizes the light
// color and ambient; this re-encodes them so the shader math is unchanged, and the caller decodes its
// final color with LegacyGammaToLinear so the frame matches the Gamma look.

#include "Common/ColorSpace.glsl"

vec3 LegacyGammaLightColor_()
{
    return uLinearColorSpace ? LinearToSrgb(uLightColorAmbient.xyz) : uLightColorAmbient.xyz;
}

float LegacyGammaAmbient_()
{
    return uLinearColorSpace ? LinearToSrgb(vec3(uLightColorAmbient.w)).r : uLightColorAmbient.w;
}

#undef uLightColor
#undef uAmbient
#define uLightColor (LegacyGammaLightColor_())
#define uAmbient    (LegacyGammaAmbient_())

vec3 LegacyGammaToLinear(vec3 c)
{
    return uLinearColorSpace ? SrgbToLinearHdr(max(c, vec3(0.0))) : c;
}
