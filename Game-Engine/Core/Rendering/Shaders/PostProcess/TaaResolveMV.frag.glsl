#version 330 core

// Motion-vector TAA resolve (TaaMode.MotionVectors). Mirrored by TemporalMath for tests.
//  - closest-depth velocity dilation (X pattern), G-buffer velocity or depth reprojection fallback
//  - 5-tap Catmull-Rom history fetch
//  - variance clip (mean ± gamma·sigma ∩ min/max) in tone-mapped YCoCg
//  - luma-weighted blend; disocclusion from history depth (alpha) and a reactive mask for transparents
// MRT: location 0 = next history (unsharpened, alpha = view depth), location 1 = display output.

in vec2 vUV;

uniform sampler2D uCurr;
uniform sampler2D uHistory;
uniform sampler2D uDepth;
uniform sampler2D uVelocity;
uniform sampler2D uSceneAlpha;
uniform int   uHasVelocity;
uniform int   uHasSceneAlpha;
uniform mat4  uInvViewProj;   // inverse of this frame's unjittered view-projection
uniform mat4  uViewProj;      // this frame's unjittered view-projection
uniform mat4  uPrevViewProj;  // previous frame's unjittered view-projection
uniform vec2  uJitterUV;      // this frame's sub-pixel jitter in UV units
uniform vec2  uTexel;
uniform float uAlpha;         // base current-frame weight
uniform float uVarianceGamma;
uniform float uSharpen;
uniform float uReactive;      // strength of the transparency reactive mask
uniform int   uReset;
uniform int   uDepthInAlpha;  // history alpha holds view depth (float history only)
uniform int   uHdr;           // input is linear HDR (tone-map for the clip box)

layout(location = 0) out vec4 HistoryOut;
layout(location = 1) out vec4 FragColor;

#define MV_INVALID 4.0
#define MV_REACTIVE 3.0

float Luma(vec3 c) { return dot(c, vec3(0.2126, 0.7152, 0.0722)); }

vec3 ToneMap(vec3 c)   { return uHdr != 0 ? c / (1.0 + Luma(c)) : c; }
vec3 UnToneMap(vec3 c) { return uHdr != 0 ? c / max(1.0 - Luma(c), 1e-4) : c; }

vec3 RgbToYCoCg(vec3 c)
{
    return vec3(dot(c, vec3(0.25, 0.5, 0.25)), dot(c, vec3(0.5, 0.0, -0.5)), dot(c, vec3(-0.25, 0.5, -0.25)));
}

vec3 YCoCgToRgb(vec3 y)
{
    float t = y.x - y.z;
    return vec3(t + y.y, y.x + y.z, t - y.y);
}

vec3 ClipToAabb(vec3 h, vec3 bmin, vec3 bmax)
{
    vec3 center = 0.5 * (bmax + bmin);
    vec3 extents = max(0.5 * (bmax - bmin), vec3(1e-5));
    vec3 offs = h - center;
    vec3 unit = abs(offs / extents);
    float m = max(unit.x, max(unit.y, unit.z));
    return m > 1.0 ? center + offs / m : h;
}

vec3 SampleHistoryCatmullRom(vec2 uv)
{
    vec2 texSize = 1.0 / uTexel;
    vec2 samplePos = uv * texSize;
    vec2 texPos1 = floor(samplePos - 0.5) + 0.5;
    vec2 f = samplePos - texPos1;
    vec2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    vec2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    vec2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    vec2 w3 = f * f * (-0.5 + 0.5 * f);
    vec2 w12 = w1 + w2;
    vec2 offset12 = w2 / w12;
    vec2 tc0 = (texPos1 - 1.0) * uTexel;
    vec2 tc3 = (texPos1 + 2.0) * uTexel;
    vec2 tc12 = (texPos1 + offset12) * uTexel;

    vec3 r = vec3(0.0);
    float wsum = 0.0;
    float w;
    w = w12.x * w0.y;  r += textureLod(uHistory, vec2(tc12.x, tc0.y), 0.0).rgb * w;  wsum += w;
    w = w0.x * w12.y;  r += textureLod(uHistory, vec2(tc0.x, tc12.y), 0.0).rgb * w;  wsum += w;
    w = w12.x * w12.y; r += textureLod(uHistory, vec2(tc12.x, tc12.y), 0.0).rgb * w; wsum += w;
    w = w3.x * w12.y;  r += textureLod(uHistory, vec2(tc3.x, tc12.y), 0.0).rgb * w;  wsum += w;
    w = w12.x * w3.y;  r += textureLod(uHistory, vec2(tc12.x, tc3.y), 0.0).rgb * w;  wsum += w;
    return max(r / max(wsum, 1e-4), vec3(0.0));
}

void main()
{
    vec3 curr = textureLod(uCurr, vUV, 0.0).rgb;

    // Closest depth in an X pattern: edges take the foreground's motion.
    float bestD = textureLod(uDepth, vUV, 0.0).r;
    vec2 bestUV = vUV;
    for (int i = 0; i < 4; i++)
    {
        vec2 o = vec2((i & 1) == 0 ? -1.0 : 1.0, i < 2 ? -1.0 : 1.0) * uTexel;
        float d = textureLod(uDepth, vUV + o, 0.0).r;
        if (d < bestD) { bestD = d; bestUV = vUV + o; }
    }

    vec2 ndc = (bestUV - uJitterUV) * 2.0 - 1.0;
    vec4 world = uInvViewProj * vec4(ndc, bestD * 2.0 - 1.0, 1.0);
    vec3 wpos = world.xyz / world.w;
    vec4 pclip = uPrevViewProj * vec4(wpos, 1.0);
    float currW = (uViewProj * vec4(wpos, 1.0)).w;

    vec2 vel = vec2(MV_INVALID + 1.0, 0.0);
    if (uHasVelocity != 0) vel = textureLod(uVelocity, bestUV, 0.0).xy;
    bool reactiveVel = vel.x >= MV_REACTIVE && vel.x < MV_INVALID;
    bool objectMotion = vel.x < MV_INVALID * 0.5;
    float expectedPrevW = currW;
    if (!objectMotion)
    {
        vel = pclip.w > 1e-5 ? (bestUV - uJitterUV) - (pclip.xy / pclip.w * 0.5 + 0.5) : vec2(0.0);
        expectedPrevW = pclip.w;
    }
    vec2 huv = vUV - vel;

    // 3x3 neighbourhood moments in tone-mapped YCoCg.
    vec3 m1 = vec3(0.0), m2 = vec3(0.0);
    vec3 nmin = vec3(1e9), nmax = vec3(-1e9);
    vec3 rgbMin = curr, rgbMax = curr, rgbSum = vec3(0.0);
    for (int y = -1; y <= 1; y++)
    {
        for (int x = -1; x <= 1; x++)
        {
            vec3 s = (x == 0 && y == 0) ? curr : textureLod(uCurr, vUV + vec2(float(x), float(y)) * uTexel, 0.0).rgb;
            rgbMin = min(rgbMin, s); rgbMax = max(rgbMax, s); rgbSum += s;
            vec3 c = RgbToYCoCg(ToneMap(s));
            m1 += c; m2 += c * c;
            nmin = min(nmin, c); nmax = max(nmax, c);
        }
    }
    vec3 mean = m1 / 9.0;
    vec3 sigma = sqrt(max(m2 / 9.0 - mean * mean, vec3(0.0)));
    vec3 bmin = max(mean - uVarianceGamma * sigma, nmin);
    vec3 bmax = min(mean + uVarianceGamma * sigma, nmax);

    bool offscreen = any(lessThan(huv, vec2(0.0))) || any(greaterThan(huv, vec2(1.0)));
    vec3 resolved = curr;
    if (uReset == 0 && !offscreen)
    {
        vec3 hist = SampleHistoryCatmullRom(huv);
        vec3 histY = ClipToAabb(RgbToYCoCg(ToneMap(hist)), bmin, bmax);
        hist = UnToneMap(YCoCgToRgb(histY));

        float disocclusion = 0.0;
        if (uDepthInAlpha != 0 && bestD < 1.0)
        {
            float histW = textureLod(uHistory, huv, 0.0).a;
            float rel = abs(histW - expectedPrevW) / max(expectedPrevW, 1e-3);
            disocclusion = histW > 0.0 ? smoothstep(0.04, 0.2, rel) : 0.0;
        }
        float reactive = 0.0;
        if (uHasSceneAlpha != 0)
            reactive = clamp((1.0 - textureLod(uSceneAlpha, vUV, 0.0).a) * 4.0, 0.0, 1.0) * uReactive;
        if (reactiveVel)
            reactive = max(reactive, uReactive);

        float velPixels = length(vel / uTexel);
        float a = clamp(uAlpha, 0.02, 1.0);
        a = max(a, clamp(velPixels * 0.05, 0.0, 0.35) + a * 0.5);
        a = max(a, disocclusion);
        a = max(a, reactive);

        float wc = a / (1.0 + Luma(curr));
        float wh = (1.0 - a) / (1.0 + Luma(hist));
        resolved = (curr * wc + hist * wh) / max(wc + wh, 1e-6);
    }
    resolved = max(resolved, vec3(0.0));
    HistoryOut = vec4(resolved, uDepthInAlpha != 0 ? (bestD < 1.0 ? currW : 0.0) : 1.0);

    // Sharpen against the neighbourhood mean, clamped to its range (no ringing).
    vec3 outC = resolved;
    if (uSharpen > 0.0)
        outC = clamp(resolved + (resolved - rgbSum / 9.0) * uSharpen * 0.5, min(resolved, rgbMin), max(resolved, rgbMax));
    FragColor = vec4(outC, 1.0);
}
