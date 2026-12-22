#version 330 core

// Projected decal volume: unit cube (-0.5..0.5) scaled to the decal box by uModel.
layout(location = 0) in vec3 aPosition;

#include "Common/FrameGlobals.glsl"

uniform mat4 uModel;

void main()
{
    gl_Position = uProj * uView * (uModel * vec4(aPosition, 1.0));
}
