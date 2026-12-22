#version 330 core

in vec2 vUV;

uniform sampler2D uSource;      // unit 0
uniform vec2  uSourceTexel;     // 1.0 / source resolution
uniform int   uMode;            // 0 = threshold + downsample, 1 = downsample, 2 = tent upsample (additively blended)
uniform float uThreshold;
uniform float uKnee;

out vec4 FragColor;

vec3 Tap(vec2 offset)
{
    return texture(uSource, vUV + offset * uSourceTexel).rgb;
}

// 13-tap "dual box" downsample (Jimenez, CoD: Advanced Warfare)
vec3 Downsample13()
{
    vec3 a = Tap(vec2(-2.0,  2.0));
    vec3 b = Tap(vec2( 0.0,  2.0));
    vec3 c = Tap(vec2( 2.0,  2.0));
    vec3 d = Tap(vec2(-2.0,  0.0));
    vec3 e = Tap(vec2( 0.0,  0.0));
    vec3 f = Tap(vec2( 2.0,  0.0));
    vec3 g = Tap(vec2(-2.0, -2.0));
    vec3 h = Tap(vec2( 0.0, -2.0));
    vec3 i = Tap(vec2( 2.0, -2.0));
    vec3 j = Tap(vec2(-1.0,  1.0));
    vec3 k = Tap(vec2( 1.0,  1.0));
    vec3 l = Tap(vec2(-1.0, -1.0));
    vec3 m = Tap(vec2( 1.0, -1.0));
    return e * 0.125
         + (a + c + g + i) * 0.03125
         + (b + d + f + h) * 0.0625
         + (j + k + l + m) * 0.125;
}

// 3x3 tent upsample
vec3 UpsampleTent()
{
    vec3 s = Tap(vec2(-1.0,  1.0)) + Tap(vec2(1.0,  1.0)) + Tap(vec2(-1.0, -1.0)) + Tap(vec2(1.0, -1.0));
    s += (Tap(vec2(0.0, 1.0)) + Tap(vec2(-1.0, 0.0)) + Tap(vec2(1.0, 0.0)) + Tap(vec2(0.0, -1.0))) * 2.0;
    s += Tap(vec2(0.0, 0.0)) * 4.0;
    return s * (1.0 / 16.0);
}

// Soft-knee bright pass
vec3 Prefilter(vec3 c)
{
    c = min(c, vec3(64.0)); // fireflies
    float br = max(c.r, max(c.g, c.b));
    float knee = max(uKnee, 0.0001);
    float rq = clamp(br - uThreshold + knee, 0.0, 2.0 * knee);
    rq = (rq * rq) / (4.0 * knee);
    float contrib = max(rq, br - uThreshold) / max(br, 0.0001);
    return c * max(contrib, 0.0);
}

void main()
{
    vec3 color;
    if (uMode == 0)
        color = Prefilter(Downsample13());
    else if (uMode == 1)
        color = Downsample13();
    else
        color = UpsampleTent();

    // NaN guard (an upstream NaN would smear across every mip)
    color *= step(color, color);
    FragColor = vec4(max(color, vec3(0.0)), 1.0);
}
