#pragma once

// Binding 0 — bound automatically by ShaderProgram.BindStandardUniformBlocks()
// (GL 3.3 Core & GLES 3.0 compatible: no layout(binding = N) qualifier)
layout(std140) uniform FrameGlobals
{
    mat4 uView;
    mat4 uProj;
    mat4 uViewProj;
    mat4 uInvView;
    mat4 uInvProj;
    vec4 uCamPosTime;      // xyz = camera world pos, w = elapsed time
    vec4 uScreenNearFar;   // xy = viewport width/height, z = near, w = far
    vec4 uRenderFlags;     // x = linear color space (0/1), yzw = temporal origin (see uTemporalOrigin)
    mat4 uPrevViewProj;      // previous frame's view-projection without TAA jitter, relative to uTemporalOrigin
    mat4 uViewProjNoJitter;  // this frame's view-projection without TAA jitter, relative to uTemporalOrigin
    vec4 uTemporalParams;    // x = motion vectors valid (0/1), y = frame index, zw = this frame's jitter in NDC
};

#define uCamPos     (uCamPosTime.xyz)
#define uFrameTime  (uCamPosTime.w)
#define uScreenSize (uScreenNearFar.xy)
#define uNearPlane  (uScreenNearFar.z)
#define uFarPlane   (uScreenNearFar.w)
#define uLinearColorSpace (uRenderFlags.x > 0.5)
// Camera position the temporal matrices are relative to (keeps planet-scale reprojection precise).
#define uTemporalOrigin (uRenderFlags.yzw)
