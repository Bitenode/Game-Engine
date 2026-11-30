#version 330 core

layout(location = 0) in vec3 aPosition;

#include "Common/FrameGlobals.glsl"

uniform mat4 uModel;

out vec3 vWorldPos;
out vec2 vRingLocalXZ;

void main()
{
    vRingLocalXZ = aPosition.xz;
    vec4 worldPos = uModel * vec4(aPosition, 1.0);
    vWorldPos = worldPos.xyz;
    gl_Position = uProj * uView * worldPos;
}
