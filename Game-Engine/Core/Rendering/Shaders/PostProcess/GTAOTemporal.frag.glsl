#version 330 core

// Temporal accumulation of half-resolution GTAO: reprojects last frame's AO with the velocity buffer
// (or camera depth reprojection) and clamps it to the current 3x3 neighbourhood.

in vec2 vUV;

uniform sampler2D uCurrAO;        // blurred GTAO this frame (r)
uniform sampler2D uHistoryAO;     // accumulated AO from last frame (r)
uniform sampler2D uDepth;         // full-resolution depth
uniform sampler2D uVelocity;      // current - previous UV (optional)
uniform int   uHasVelocity;
uniform mat4  uInvViewProjNoJitter;
uniform mat4  uPrevViewProjNoJitter;
uniform vec2  uJitterUV;          // this frame's jitter in UV
uniform vec2  uTexel;             // texel size of the AO target
uniform float uBlend;             // weight of the current frame
uniform int   uReset;

out vec4 FragColor;

void main()
{
    float a = texture(uCurrAO, vUV).r;
    float d = textureLod(uDepth, vUV, 0.0).r;
    if (uReset != 0 || d >= 1.0) { FragColor = vec4(a, a, a, 1.0); return; }

    float mn = a, mx = a;
    for (int y = -1; y <= 1; y++)
    for (int x = -1; x <= 1; x++)
    {
        if (x == 0 && y == 0) continue;
        float s = texture(uCurrAO, vUV + vec2(float(x), float(y)) * uTexel).r;
        mn = min(mn, s);
        mx = max(mx, s);
    }

    vec2 vel = vec2(5.0);
    if (uHasVelocity != 0) vel = textureLod(uVelocity, vUV, 0.0).xy;
    if (vel.x >= 4.0)
    {
        vec4 world = uInvViewProjNoJitter * vec4((vUV - uJitterUV) * 2.0 - 1.0, d * 2.0 - 1.0, 1.0);
        world /= world.w;
        vec4 prev = uPrevViewProjNoJitter * world;
        vel = prev.w > 1e-5 ? vUV - uJitterUV - (prev.xy / prev.w * 0.5 + 0.5) : vec2(0.0);
    }
    vec2 huv = vUV - vel;
    if (any(lessThan(huv, vec2(0.0))) || any(greaterThan(huv, vec2(1.0))))
    {
        FragColor = vec4(a, a, a, 1.0);
        return;
    }
    float h = clamp(texture(uHistoryAO, huv).r, mn, mx);
    float r = mix(h, a, uBlend);
    FragColor = vec4(r, r, r, 1.0);
}
