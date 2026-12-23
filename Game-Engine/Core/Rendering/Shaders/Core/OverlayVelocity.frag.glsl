#version 330 core

// Overlay velocity (planet grass/forest/water, scene water). Depth-tested against the resolved
// scene; TAA samples this buffer when motion-vector TAA is on. Color is unchanged.

in vec3 vWorldPos;
in vec3 vPrevWorldPos;

uniform int   uAlphaTest;
uniform sampler2D uAlbedoTex;
uniform float uAlphaCutoff;
#ifdef OVERLAY_CUTOUT
in vec2 vUV;
#endif

layout(location = 0) out vec4 FragVelocity;

#include "Common/FrameGlobals.glsl"
#include "Common/MotionVectors.glsl"

void main()
{
#ifdef OVERLAY_CUTOUT
    if (uAlphaTest != 0 && texture(uAlbedoTex, vUV).a < uAlphaCutoff)
        discard;
#endif
    FragVelocity = EncodeVelocity(ComputeVelocity(vWorldPos, vPrevWorldPos));
}
