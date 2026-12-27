#version 330 core

// Marks pixels whose overlay cannot write reliable motion (planet atmosphere / aurora).
// TAA reprojects from depth and uses less history. Does not change the colour pass.

layout(location = 0) out vec4 FragVelocity;

#include "Common/FrameGlobals.glsl"
#include "Common/MotionVectors.glsl"

void main()
{
    FragVelocity = vec4(MV_REACTIVE, 0.0, 0.0, 1.0);
}
