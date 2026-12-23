#pragma once

// Point/spot distance attenuation. mode 0: legacy smooth window (1 - (d/r)^2)^2 (unit at the light).
// mode 1: inverse-square 1/d^2 with the (1 - (d/r)^4)^2 window so the light still reaches zero at range.
float LocalLightAttenuation(float dist, float range, int mode)
{
    float t = dist / max(range, 0.001);
    if (mode == 0)
    {
        float a = clamp(1.0 - t * t, 0.0, 1.0);
        return a * a;
    }
    float t2 = t * t;
    float w = clamp(1.0 - t2 * t2, 0.0, 1.0);
    return (w * w) / max(dist * dist, 0.0001);
}
