#pragma once

// Binding 4 — bound automatically by ShaderProgram.BindStandardUniformBlocks()
// (GL 3.3 Core & GLES 3.0 compatible: no layout(binding = N) qualifier).
// Per-draw material scalars and flags; samplers stay as uniforms.
layout(std140) uniform MaterialGlobals
{
    vec4 uMatBaseColor;     // RGBA tint
    vec4 uMatPbr;           // x = roughness, y = metallic, z = alphaCutoff, w = lumaClip
    vec4 uMatFlags0;        // x = transparent, y = doubleSided, z = hasAlbedoTex, w = hasOpacityTex
    vec4 uMatFlags1;        // x = hasNormalMap, y = normalStrength, z = hasSpecularTex, w = hasMetallicTex
    vec4 uMatFlags2;        // x = hasRoughnessTex, y = hasAOTex, z = hasEmissiveTex, w = noReceiveShadows
    vec4 uMatEmissive;      // rgb = emissive color, a = intensity
};

#define uBaseColor         (uMatBaseColor)
#define uRoughness         (uMatPbr.x)
#define uMetallic          (uMatPbr.y)
#define uAlphaCutoff       (uMatPbr.z)
#define uLumaClip          (uMatPbr.w)
// Flags live in vec4 lanes, but the fragment shaders compare them with integer 0/1.
// GLES rejects float != int, so expose the flags as ints. Strength stays a float.
#define uTransparent       (int(uMatFlags0.x + 0.5))
#define uDoubleSided       (int(uMatFlags0.y + 0.5))
#define uHasAlbedoTex      (int(uMatFlags0.z + 0.5))
#define uHasOpacityTex     (int(uMatFlags0.w + 0.5))
#define uHasNormalMap      (int(uMatFlags1.x + 0.5))
#define uNormalStrength    (uMatFlags1.y)
#define uHasSpecularTex    (int(uMatFlags1.z + 0.5))
#define uHasMetallicTex    (int(uMatFlags1.w + 0.5))
#define uHasRoughnessTex   (int(uMatFlags2.x + 0.5))
#define uHasAOTex          (int(uMatFlags2.y + 0.5))
#define uHasEmissiveTex    (int(uMatFlags2.z + 0.5))
#define uNoReceiveShadows  (int(uMatFlags2.w + 0.5))
#define uEmissiveColor     (uMatEmissive.rgb)
#define uEmissiveIntensity (uMatEmissive.a)
