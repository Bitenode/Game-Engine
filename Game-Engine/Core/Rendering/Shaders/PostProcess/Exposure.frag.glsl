#version 330 core

in vec2 vUV;

// Mode 0: scene -> encoded log2 luminance (small mipmapped target)
// Mode 1: mip-averaged log luminance + previous exposure -> adapted exposure (1x1)
// Both outputs are encoded into [0,1] so an RGBA8 fallback target still works.
uniform int       uMode;
uniform sampler2D uSource;        // unit 0
uniform vec2      uSourceTexel;
uniform float     uLumLod;        // mode 1: lod of the 1x1 mip of uSource
uniform sampler2D uPrevExposure;  // unit 1
uniform int       uHasPrev;
uniform float     uMinExposure;
uniform float     uMaxExposure;
uniform float     uKey;           // target average luminance (middle grey)
uniform float     uAdaptUp;       // 0..1 blend toward a brighter exposure this frame
uniform float     uAdaptDown;     // 0..1 blend toward a darker exposure this frame

out vec4 FragColor;

float EncodeLog2(float v, float range) { return clamp((v + range) / (2.0 * range), 0.0, 1.0); }
float DecodeLog2(float e, float range) { return e * 2.0 * range - range; }

void main()
{
    if (uMode == 0)
    {
        float sum = 0.0;
        for (int x = 0; x < 4; ++x)
        {
            for (int y = 0; y < 4; ++y)
            {
                vec2 o = (vec2(float(x), float(y)) - 1.5) * uSourceTexel;
                vec3 c = max(texture(uSource, vUV + o).rgb, vec3(0.0));
                float lum = dot(c, vec3(0.2126, 0.7152, 0.0722));
                sum += log2(max(lum, 0.0001));
            }
        }
        FragColor = vec4(EncodeLog2(sum / 16.0, 12.0), 0.0, 0.0, 1.0);
        return;
    }

    float avgLog2 = DecodeLog2(textureLod(uSource, vec2(0.5), uLumLod).r, 12.0);
    float avgLum = exp2(avgLog2);
    float target = log2(clamp(uKey / max(avgLum, 0.0001), uMinExposure, uMaxExposure));
    float prev = uHasPrev != 0 ? DecodeLog2(texture(uPrevExposure, vec2(0.5)).r, 8.0) : target;
    float rate = target > prev ? uAdaptUp : uAdaptDown;
    float adapted = mix(prev, target, clamp(rate, 0.0, 1.0));
    FragColor = vec4(EncodeLog2(adapted, 8.0), 0.0, 0.0, 1.0);
}
