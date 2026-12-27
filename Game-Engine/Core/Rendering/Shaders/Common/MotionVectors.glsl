#pragma once

// Screen-space motion for the G-buffer velocity target (RT3, RG16F). Requires Common/FrameGlobals.glsl.
// Velocity = current UV - previous UV, both projected without TAA jitter. x >= MV_INVALID means
// "unknown" (TAA falls back to depth reprojection); mirrored by TemporalMath.InvalidVelocity.

#define MV_INVALID 4.0
// x in [MV_REACTIVE, MV_INVALID) = reactive overlay (atmosphere): depth reprojection + less history.
#define MV_REACTIVE 3.0

vec2 ComputeVelocity(vec3 worldPos, vec3 prevWorldPos)
{
    if (uTemporalParams.x < 0.5) return vec2(MV_INVALID + 1.0, 0.0);
    vec4 c = uViewProjNoJitter * vec4(worldPos - uTemporalOrigin, 1.0);
    vec4 p = uPrevViewProj * vec4(prevWorldPos - uTemporalOrigin, 1.0);
    if (c.w <= 1e-5 || p.w <= 1e-5) return vec2(MV_INVALID + 1.0, 0.0);
    return (c.xy / c.w - p.xy / p.w) * 0.5;
}

// Static geometry: only the camera moved.
vec2 ComputeCameraVelocity(vec3 worldPos) { return ComputeVelocity(worldPos, worldPos); }

vec4 EncodeVelocity(vec2 v) { return vec4(v, 0.0, 1.0); }
