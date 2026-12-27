#version 330 core

// Image-based lighting filters (EnvironmentLighting.cs), drawn with the fullscreen triangle:
//   uMode 0: GGX-prefilter uSource into one face of one mip level of the target cubemap.
//   uMode 1: equirectangular RGBM projection of uSource for the CPU SH9 projection (row 0 = zenith).

uniform samplerCube uSource;
uniform int   uMode;
uniform int   uFace;            // GL face order +X -X +Y -Y +Z -Z
uniform float uRoughness;       // perceptual roughness of the target mip
uniform float uSourceSize;      // face size of uSource level 0
uniform float uSourceMaxLod;    // last mip level of uSource
uniform vec2  uTargetSize;      // render target size in pixels
uniform float uRgbmRange;

out vec4 FragColor;

#define PI 3.14159265359
#if defined(TARGET_ES)
#define GGX_SAMPLES 32
#else
#define GGX_SAMPLES 64
#endif

// Direction of texel (s, t) on a GL cubemap face (inverse of the spec's face selection table).
vec3 CubeFaceDirection(int face, vec2 uv)
{
    vec2 st = uv * 2.0 - 1.0;
    float sc = st.x;
    float tc = st.y;
    vec3 d;
    if (face == 0)      d = vec3( 1.0, -tc, -sc);
    else if (face == 1) d = vec3(-1.0, -tc,  sc);
    else if (face == 2) d = vec3( sc,  1.0,  tc);
    else if (face == 3) d = vec3( sc, -1.0, -tc);
    else if (face == 4) d = vec3( sc, -tc,  1.0);
    else                d = vec3(-sc, -tc, -1.0);
    return normalize(d);
}

float RadicalInverseVdC(uint bits)
{
    bits = (bits << 16u) | (bits >> 16u);
    bits = ((bits & 0x55555555u) << 1u) | ((bits & 0xAAAAAAAAu) >> 1u);
    bits = ((bits & 0x33333333u) << 2u) | ((bits & 0xCCCCCCCCu) >> 2u);
    bits = ((bits & 0x0F0F0F0Fu) << 4u) | ((bits & 0xF0F0F0F0u) >> 4u);
    bits = ((bits & 0x00FF00FFu) << 8u) | ((bits & 0xFF00FF00u) >> 8u);
    return float(bits) * 2.3283064365386963e-10;
}

vec2 Hammersley(int i, int n)
{
    return vec2(float(i) / float(n), RadicalInverseVdC(uint(i)));
}

// GGX half vector in tangent space (z = normal) for alpha = roughness^2.
vec3 ImportanceSampleGGX(vec2 xi, float alpha)
{
    float a2 = alpha * alpha;
    float phi = 2.0 * PI * xi.x;
    float cosTheta = sqrt((1.0 - xi.y) / (1.0 + (a2 - 1.0) * xi.y));
    float sinTheta = sqrt(max(0.0, 1.0 - cosTheta * cosTheta));
    return vec3(cos(phi) * sinTheta, sin(phi) * sinTheta, cosTheta);
}

float DistributionGGXAlpha(float NdotH, float alpha)
{
    float a2 = alpha * alpha;
    float d = NdotH * NdotH * (a2 - 1.0) + 1.0;
    return a2 / max(PI * d * d, 1e-6);
}

// Split-sum prefiltered radiance (N = V = R) with filtered importance sampling (Krivanek & Colbert)
// so few samples read the right source mip instead of aliasing.
vec3 PrefilterGGX(vec3 N, float roughness)
{
    if (roughness < 0.001)
        return textureLod(uSource, N, 0.0).rgb;

    float alpha = max(roughness * roughness, 0.0005);
    vec3 up = abs(N.z) < 0.999 ? vec3(0.0, 0.0, 1.0) : vec3(1.0, 0.0, 0.0);
    vec3 T = normalize(cross(up, N));
    vec3 B = cross(N, T);
    float saTexel = 4.0 * PI / (6.0 * uSourceSize * uSourceSize);

    vec3 sum = vec3(0.0);
    float weight = 0.0;
    for (int i = 0; i < GGX_SAMPLES; ++i)
    {
        vec3 ht = ImportanceSampleGGX(Hammersley(i, GGX_SAMPLES), alpha);
        vec3 H = normalize(T * ht.x + B * ht.y + N * ht.z);
        float NdotH = max(dot(N, H), 0.0);
        vec3 L = normalize(2.0 * NdotH * H - N);
        float NdotL = dot(N, L);
        if (NdotL <= 0.0) continue;
        float pdf = DistributionGGXAlpha(NdotH, alpha) * 0.25;
        float saSample = 1.0 / (float(GGX_SAMPLES) * pdf + 1e-4);
        float lod = clamp(0.5 * log2(saSample / saTexel) + 1.0, 0.0, uSourceMaxLod);
        sum += textureLod(uSource, L, lod).rgb * NdotL;
        weight += NdotL;
    }
    return sum / max(weight, 1e-4);
}

// Matches SphericalHarmonics.EquirectDirection: u -> longitude, v -> colatitude (v = 0 is +Y).
vec3 EquirectDirection(vec2 uv)
{
    float phi = (uv.x - 0.5) * 2.0 * PI;
    float theta = uv.y * PI;
    float st = sin(theta);
    return vec3(st * sin(phi), cos(theta), -st * cos(phi));
}

vec4 EncodeRgbm(vec3 c, float range)
{
    c = max(c, vec3(0.0)) / range;
    float m = clamp(max(max(c.r, c.g), max(c.b, 1e-6)), 0.0, 1.0);
    m = ceil(m * 255.0) / 255.0;
    return vec4(clamp(c / m, 0.0, 1.0), m);
}

void main()
{
    vec2 uv = gl_FragCoord.xy / uTargetSize;
    if (uMode == 1)
    {
        // Read a ~16px-per-face mip: the SH only keeps low frequencies.
        float lod = clamp(log2(max(uSourceSize, 1.0) / 16.0), 0.0, uSourceMaxLod);
        vec3 c = textureLod(uSource, EquirectDirection(uv), lod).rgb;
        FragColor = EncodeRgbm(c, uRgbmRange);
        return;
    }
    FragColor = vec4(PrefilterGGX(CubeFaceDirection(uFace, uv), uRoughness), 1.0);
}
