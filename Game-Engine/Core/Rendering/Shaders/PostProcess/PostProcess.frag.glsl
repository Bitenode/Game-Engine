#version 330 core

in vec2 vUV;

#include "Common/FrameGlobals.glsl"
#include "Common/ColorSpace.glsl"
#include "Common/ToneMapping.glsl"

uniform sampler2D uScene;       // unit 0
uniform sampler2D uDepthTex;    // unit 1
uniform int       uHasDepthTex;
uniform vec2 uTexelSize;        // 1.0 / resolution

// Bloom
uniform int   uBloomEnabled;
uniform float uBloomThreshold;
uniform float uBloomIntensity;
uniform int       uBloomMode;   // 0 = legacy single-pass 9-tap, 1 = mip-chain texture (BloomChain)
uniform sampler2D uBloomTex;    // unit 2

// Auto exposure (BloomChain.UpdateExposure: 1x1, log2 exposure encoded as (e + 8) / 16)
uniform int       uAutoExposure;
uniform sampler2D uExposureTex; // unit 3

// Lift / Gamma / Gain + color filter. Stored as offsets from neutral so unset uniforms (0) are neutral.
uniform int   uLGGEnabled;
uniform vec3  uLift;
uniform vec3  uGammaAdj;        // gamma - 1
uniform vec3  uGainAdj;         // gain - 1
uniform vec3  uColorFilterAdj;  // filter - 1

// Fog
uniform int   uFogEnabled;
uniform vec3  uFogColor;
uniform float uFogDensity;
uniform float uFogStart;
uniform float uFogEnd;
uniform int   uFogHeightBased;
uniform float uFogHeightFalloff;

// Color Grading
uniform int   uColorGradingEnabled;
uniform float uBrightness;
uniform float uContrast;
uniform float uSaturation;
uniform float uExposure;
uniform int   uToneMap;        // ToneMapping enum: 0=None, 1=Reinhard, 2=ACES, 3=Neutral, 4=AgX
uniform int   uToneMapCompare; // 1=5-way split: None | Reinhard | ACES | Neutral | AgX
uniform int   uToneMapLinear;  // 1 = Linear project: fitted ACES, AgX linearized for the sRGB encode

// Baked grading LUT (ColorGradingLut): replaces GradeColor and the sRGB encode when uGradingLut != 0.
uniform int       uGradingLut;
uniform sampler3D uGradingLutTex;    // unit 4
uniform vec4      uGradingLutParams; // x = shaper bias, y = min log2, z = 1 / (max log2 - min log2), w = LUT size

// Output dither (Linear only): triangular noise of +-1 LSB of the 8-bit target, before the clamp.
uniform int   uDither;

// Vignette
uniform int   uVignetteEnabled;
uniform float uVignetteIntensity;
uniform float uVignetteSmoothness;

// Linear color space: encode to sRGB right after tone mapping, so grading, vignette and
// underwater work in display space as they do in Gamma. FXAA runs as a separate pass (Fxaa.frag).
uniform int   uEncodeSrgb;

// Underwater
uniform int   uUnderwaterEnabled;
uniform vec3  uUnderwaterTint;
uniform float uUnderwaterFogDensity;
uniform float uUnderwaterCausticStr;
uniform float uUnderwaterDistortion;
uniform float uUnderwaterTime;
uniform float uUnderwaterDepth;    // how far below the surface (0 = at surface)

// Camera and lens effects. Strength 0 = off.
uniform float uSharpen;
uniform float uChromatic;
uniform float uGrain;
uniform float uGrainSeed;
uniform float uMotionBlur;
uniform mat4  uClipToPrevClip;
uniform float uSunShafts;
uniform vec2  uSunUv;
uniform vec3  uSunShaftColor;

out vec4 FragColor;

const float kToneMapComparePanes = 5.0;

vec3 ApplyToneMap(vec3 color)
{
    if (uToneMapCompare != 0)
    {
        int pane = int(clamp(floor(vUV.x * kToneMapComparePanes), 0.0, kToneMapComparePanes - 1.0));
        if (pane == 0)
            return clamp(color, 0.0, 1.0);
        return ToneMapById(pane, color, uToneMapLinear);
    }

    return ToneMapById(uToneMap, color, uToneMapLinear);
}

float AutoExposureScale()
{
    if (uAutoExposure == 0) return 1.0;
    return exp2(texture(uExposureTex, vec2(0.5)).r * 16.0 - 8.0);
}

// Exposure + single-pass tone mapping (HDR -> LDR) + display-space grading
vec3 GradeColor(vec3 color)
{
    color = max(color, vec3(0.0)) * (vec3(1.0) + uColorFilterAdj) * (uExposure * AutoExposureScale());
    color = ApplyToneMap(color);
    if (uEncodeSrgb != 0) color = LinearToSrgb(color);
    color += vec3(uBrightness);
    color = ((color - 0.5) * uContrast) + 0.5;
    float gray = dot(color, vec3(0.299, 0.587, 0.114));
    color = mix(vec3(gray), color, uSaturation);
    if (uLGGEnabled != 0)
    {
        color = clamp(color, 0.0, 1.0);
        color = (vec3(1.0) + uGainAdj) * (color + uLift * (vec3(1.0) - color));
        color = pow(max(color, vec3(0.0)), vec3(1.0) / max(vec3(1.0) + uGammaAdj, vec3(0.01)));
    }
    return color;
}

// Exposure, then the baked LUT (grading + tone map + display encode) through a log2 shaper.
vec3 SampleGradingLut(vec3 color)
{
    color = max(color, vec3(0.0)) * (uExposure * AutoExposureScale());
    vec3 t = clamp((log2(color + uGradingLutParams.x) - uGradingLutParams.y) * uGradingLutParams.z, 0.0, 1.0);
    float size = uGradingLutParams.w;
    vec3 uvw = (t * (size - 1.0) + 0.5) / size;
    return texture(uGradingLutTex, uvw).rgb;
}

// HDR scene color -> display-encoded color (grading/tone mapping when enabled).
vec3 GradeAndEncode(vec3 color)
{
    if (uGradingLut != 0)
        return SampleGradingLut(color);
    if (uColorGradingEnabled != 0)
        return GradeColor(color);
    if (uEncodeSrgb != 0)
        return LinearToSrgb(color);
    return color;
}

float InterleavedGradientNoise(vec2 p)
{
    return fract(52.9829189 * fract(dot(p, vec2(0.06711056, 0.00583715))));
}

float HashNoise(vec2 p)
{
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

// Triangular-PDF noise in [-1, 1] (sum of two uniform hashes).
float DitherNoise(vec2 fragCoord)
{
    return InterleavedGradientNoise(fragCoord) + HashNoise(fragCoord) - 1.0;
}

// Blur along the camera's own movement since the last frame.
vec3 MotionBlurred(vec3 color)
{
    float depth = texture(uDepthTex, vUV).r;
    vec4 prev = uClipToPrevClip * vec4(vUV * 2.0 - 1.0, depth * 2.0 - 1.0, 1.0);
    if (prev.w <= 0.0001) return color;
    vec2 velocity = (vUV - (prev.xy / prev.w * 0.5 + 0.5)) * uMotionBlur;
    float len = length(velocity);
    if (len < max(uTexelSize.x, uTexelSize.y)) return color;
    velocity *= min(1.0, 0.03 / len);
    float jitter = InterleavedGradientNoise(gl_FragCoord.xy) - 0.5;
    vec3 sum = color;
    for (int i = 0; i < 7; ++i)
    {
        float t = (float(i) + 0.5 + jitter) / 7.0 - 0.5;
        sum += textureLod(uScene, clamp(vUV + velocity * t, vec2(0.0), vec2(1.0)), 0.0).rgb;
    }
    return sum / 8.0;
}

// Light scattered toward the camera where the line to the sun crosses open sky.
vec3 SunShafts()
{
    vec2 toSun = uSunUv - vUV;
    float jitter = InterleavedGradientNoise(gl_FragCoord.xy);
    float open = 0.0;
    float total = 0.0;
    for (int i = 0; i < 12; ++i)
    {
        float t = (float(i) + jitter) / 12.0;
        vec2 uv = vUV + toSun * t * 0.9;
        float w = 1.0 - 0.6 * t;
        total += w;
        if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0) continue;
        open += w * step(0.9999, textureLod(uDepthTex, uv, 0.0).r);
    }
    vec2 d = toSun * vec2(uTexelSize.y / max(uTexelSize.x, 0.000001), 1.0);
    float falloff = 1.0 / (1.0 + dot(d, d) * 9.0);
    return uSunShaftColor * (open / total * falloff * uSunShafts);
}

void main()
{
    vec3 color = texture(uScene, vUV).rgb;

    if (uMotionBlur > 0.0 && uHasDepthTex != 0)
        color = MotionBlurred(color);

    if (uSharpen > 0.0)
    {
        vec3 a = texture(uScene, vUV + vec2(uTexelSize.x, 0.0)).rgb;
        vec3 b = texture(uScene, vUV - vec2(uTexelSize.x, 0.0)).rgb;
        vec3 c = texture(uScene, vUV + vec2(0.0, uTexelSize.y)).rgb;
        vec3 d = texture(uScene, vUV - vec2(0.0, uTexelSize.y)).rgb;
        vec3 lo = min(color, min(min(a, b), min(c, d)));
        vec3 hi = max(color, max(max(a, b), max(c, d)));
        // Limited to the range around the pixel, so bright edges get no halo.
        color = clamp(color + (color - (a + b + c + d) * 0.25) * uSharpen * 2.0, lo, hi);
    }

    if (uChromatic > 0.0)
    {
        vec2 offset = (vUV - 0.5) * dot(vUV - 0.5, vUV - 0.5) * uChromatic * 0.04;
        color.r = texture(uScene, vUV + offset).r;
        color.b = texture(uScene, vUV - offset).b;
    }

    if (uSunShafts > 0.0 && uHasDepthTex != 0)
        color += SunShafts();

    // Bloom (before tone mapping): mip-chain texture, or legacy bright-pass + 9-tap gather
    if (uBloomEnabled != 0 && uBloomMode != 0)
    {
        color += texture(uBloomTex, vUV).rgb * uBloomIntensity;
    }
    else if (uBloomEnabled != 0)
    {
        vec3 thresh = vec3(max(uBloomThreshold, 0.0));
        vec3 bloom = max(color - thresh, vec3(0.0));
        bloom += max(texture(uScene, vUV + vec2( 2.0,  0.0) * uTexelSize).rgb - thresh, vec3(0.0));
        bloom += max(texture(uScene, vUV + vec2(-2.0,  0.0) * uTexelSize).rgb - thresh, vec3(0.0));
        bloom += max(texture(uScene, vUV + vec2( 0.0,  2.0) * uTexelSize).rgb - thresh, vec3(0.0));
        bloom += max(texture(uScene, vUV + vec2( 0.0, -2.0) * uTexelSize).rgb - thresh, vec3(0.0));
        bloom += max(texture(uScene, vUV + vec2( 1.5,  1.5) * uTexelSize).rgb - thresh, vec3(0.0));
        bloom += max(texture(uScene, vUV + vec2(-1.5,  1.5) * uTexelSize).rgb - thresh, vec3(0.0));
        bloom += max(texture(uScene, vUV + vec2( 1.5, -1.5) * uTexelSize).rgb - thresh, vec3(0.0));
        bloom += max(texture(uScene, vUV + vec2(-1.5, -1.5) * uTexelSize).rgb - thresh, vec3(0.0));
        bloom *= (1.0 / 9.0);
        color += bloom * uBloomIntensity;
    }

    // Depth & Height Fog (real scene depth from uDepthTex + FrameGlobals)
    if (uFogEnabled != 0 && uHasDepthTex != 0)
    {
        float rawDepth = texture(uDepthTex, vUV).r;
        // Skip skybox pixels (depth >= 0.9999)
        if (rawDepth < 0.9999)
        {
            vec4 clipPos = vec4(vUV * 2.0 - 1.0, rawDepth * 2.0 - 1.0, 1.0);
            vec4 viewPos = uInvProj * clipPos;
            viewPos /= max(abs(viewPos.w), 1e-6) * (viewPos.w < 0.0 ? -1.0 : 1.0);
            vec3 worldPos = (uInvView * viewPos).xyz;

            float dist = length(worldPos - uCamPos);
            float dStart = max(dist - uFogStart, 0.0);

            float fogFactor;
            if (uFogDensity > 0.0001)
            {
                // Exponential distance fog starting at uFogStart
                fogFactor = 1.0 - exp(-uFogDensity * dStart);
                if (uFogEnd > uFogStart)
                {
                    float linFactor = clamp(dStart / max(uFogEnd - uFogStart, 0.001), 0.0, 1.0);
                    fogFactor = max(fogFactor, linFactor * clamp(uFogDensity * 25.0, 0.0, 1.0));
                }
            }
            else
            {
                // Pure linear fog when density is 0
                fogFactor = clamp(dStart / max(uFogEnd - uFogStart, 0.001), 0.0, 1.0);
            }

            if (uFogHeightBased != 0)
            {
                float heightTerm = exp(-max(worldPos.y, 0.0) * max(uFogHeightFalloff, 0.001));
                fogFactor *= clamp(heightTerm, 0.0, 1.0);
            }

            fogFactor = clamp(fogFactor, 0.0, 1.0);
            color = mix(color, uFogColor, fogFactor);
        }
    }

    // Exposure + Single-Pass Tone Mapping (HDR -> LDR) + Color Grading (display-space or baked LUT)
    color = GradeAndEncode(color);

    // Vignette
    if (uVignetteEnabled != 0)
    {
        float dist = distance(vUV, vec2(0.5));
        float vig = smoothstep(0.5 - uVignetteSmoothness, 0.5, dist);
        color *= 1.0 - vig * uVignetteIntensity;
    }

    // Underwater effect
    if (uUnderwaterEnabled != 0)
    {
        // Screen-space distortion (wavy wobble)
        float wobbleX = sin(vUV.y * 25.0 + uUnderwaterTime * 2.3) * uUnderwaterDistortion;
        float wobbleY = cos(vUV.x * 20.0 + uUnderwaterTime * 1.7) * uUnderwaterDistortion;
        vec2 distortedUV = vUV + vec2(wobbleX, wobbleY);
        distortedUV = clamp(distortedUV, 0.001, 0.999);
        color = texture(uScene, distortedUV).rgb;

        // Re-apply exposure, tone mapping, and color grading on distorted sample
        color = GradeAndEncode(color);

        // Underwater fog (depth-based tinting — stronger further below surface)
        float depthFactor = clamp(uUnderwaterDepth * uUnderwaterFogDensity, 0.0, 0.85);
        float screenFog = 0.0;
        if (uHasDepthTex != 0)
        {
            float uwRawDepth = texture(uDepthTex, distortedUV).r;
            float zNear = max(uNearPlane, 0.01);
            float zFar = max(uFarPlane, zNear + 1.0);
            float uwLin = (uwRawDepth >= 0.9999)
                ? zFar
                : (2.0 * zNear * zFar) / max(zFar + zNear - (uwRawDepth * 2.0 - 1.0) * (zFar - zNear), 0.001);
            screenFog = 1.0 - exp(-uUnderwaterFogDensity * 0.25 * uwLin);
        }
        else
        {
            float screenDepth = dot(color, vec3(0.299, 0.587, 0.114));
            screenFog = 1.0 - exp(-uUnderwaterFogDensity * 8.0 * screenDepth);
        }
        float totalFog = clamp(depthFactor + screenFog * 0.6, 0.0, 0.9);
        color = mix(color, uUnderwaterTint, totalFog);

        // Caustic light patterns (animated)
        vec2 cUV = vUV * 8.0;
        float c1 = sin(cUV.x * 3.0 + uUnderwaterTime * 1.1) * cos(cUV.y * 2.7 + uUnderwaterTime * 0.9);
        float c2 = sin(cUV.x * 2.1 - uUnderwaterTime * 0.7) * cos(cUV.y * 3.3 + uUnderwaterTime * 1.3);
        float caustic = (c1 + c2) * 0.5 + 0.5;
        caustic = caustic <= 0.0001 ? 0.0 : exp2(3.0 * log2(caustic));
        // Caustics are brighter near the surface
        float causticFade = clamp(1.0 - uUnderwaterDepth * 0.15, 0.1, 1.0);
        color += vec3(caustic) * uUnderwaterCausticStr * causticFade;

        // Color absorption (reds fade first, then greens, leaving blues)
        float absorption = clamp(uUnderwaterDepth * 0.08, 0.0, 0.7);
        color.r *= 1.0 - absorption;
        color.g *= 1.0 - absorption * 0.5;

        // Underwater vignette (stronger than normal)
        float uwDist = distance(vUV, vec2(0.5));
        float uwVig = smoothstep(0.3, 0.7, uwDist);
        color *= 1.0 - uwVig * 0.4;
    }

    if (uGrain > 0.0)
    {
        float grain = HashNoise(gl_FragCoord.xy + vec2(uGrainSeed * 61.7, uGrainSeed * 113.3)) - 0.5;
        // Strongest in the midtones, like film.
        float luma = clamp(dot(color, vec3(0.299, 0.587, 0.114)), 0.0, 1.0);
        color += vec3(grain * uGrain * 0.22 * (1.0 - abs(luma * 2.0 - 1.0) * 0.6));
    }

    // Break up 8-bit banding in smooth gradients (display-encoded value, before quantization).
    if (uDither != 0)
        color += vec3(DitherNoise(gl_FragCoord.xy) * (1.0 / 255.0));

    color = clamp(color, 0.0, 1.0);
    // A NaN from an earlier pass (D3D pow/normalize) would survive clamp and present black.
    color *= step(color, color);

    // 1px dark vertical dividers between the ToneMapCompare panes
    if (uToneMapCompare != 0)
    {
        float halfPx = max(uTexelSize.x * 0.55, 0.0005);
        float panePos = vUV.x * kToneMapComparePanes;
        float edgeDist = abs(panePos - floor(panePos + 0.5)) / kToneMapComparePanes;
        if (edgeDist < halfPx && vUV.x > halfPx && vUV.x < 1.0 - halfPx)
            color = vec3(0.05);
    }

    FragColor = vec4(color, 1.0);
}
