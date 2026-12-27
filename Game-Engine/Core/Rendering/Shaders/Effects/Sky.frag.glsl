#version 330 core

in vec2 vUV;

uniform mat4  uInvVP;
uniform vec3  uTopColor;
uniform vec3  uBotColor;
uniform vec3  uSunDir;
uniform int   uUseSun;
uniform sampler2D uSkyTex;
uniform int   uHasSkyTex;
uniform float uSkyBlend;
uniform float uSkyYaw;
uniform int   uHasPlanetUp;
uniform vec3  uPlanetUp;

// Skybox.Mode: 0 = gradient (legacy), 1 = HDRI panorama, 2 = physical sky.
uniform int   uSkyMode;
uniform sampler2D uHdriTex;     // RGBA16F / RGB9E5 equirect, linear radiance
uniform float uHdriScale;       // 2^HdriExposure
uniform int   uLinearOut;       // 0: Gamma pipeline expects display-referred values
// Physical sky
uniform vec3  uPhysSunDir;      // toward the sun
uniform float uPhysSunIntensity;
uniform float uPhysSunCosRadius;
uniform float uPhysRayleigh;
uniform float uPhysMie;
uniform float uPhysMieG;
uniform vec3  uPhysGround;

out vec4 FragColor;

#define PI 3.14159265359

#if defined(TARGET_ES)
#define SKY_VIEW_STEPS 8
#define SKY_LIGHT_STEPS 3
#else
#define SKY_VIEW_STEPS 16
#define SKY_LIGHT_STEPS 4
#endif

vec2 EquirectUV(vec3 dir)
{
    float u = 0.5 + atan(dir.x, -dir.z) / (2.0 * PI);
    float v = 0.5 - asin(clamp(dir.y, -1.0, 1.0)) / PI;
    return vec2(fract(u), clamp(v, 0.0, 1.0));
}

// ── Physical sky: single scattering through a spherical Earth atmosphere (Nishita-style) ──
const float kEarthR = 6360e3;
const float kAtmoR  = 6420e3;
const float kHr = 8000.0;
const float kHm = 1200.0;
const vec3  kBetaR = vec3(5.8e-6, 13.5e-6, 33.1e-6);
const vec3  kBetaM = vec3(21e-6);

vec2 RaySphere(vec3 ro, vec3 rd, float r)
{
    float b = dot(ro, rd);
    float c = dot(ro, ro) - r * r;
    float d = b * b - c;
    if (d < 0.0) return vec2(1e20, -1e20);
    d = sqrt(d);
    return vec2(-b - d, -b + d);
}

vec3 PhysicalSky(vec3 dir)
{
    vec3 ro = vec3(0.0, kEarthR + 2.0, 0.0);
    vec3 sun = normalize(uPhysSunDir);
    vec2 at = RaySphere(ro, dir, kAtmoR);
    float tMax = at.y;
    vec2 gt = RaySphere(ro, dir, kEarthR);
    bool hitsGround = gt.x > 0.0;
    if (hitsGround) tMax = min(tMax, gt.x);
    if (tMax <= 0.0) return vec3(0.0);

    vec3 betaR = kBetaR * uPhysRayleigh;
    vec3 betaM = kBetaM * uPhysMie;
    float seg = tMax / float(SKY_VIEW_STEPS);
    float odR = 0.0, odM = 0.0;
    vec3 sumR = vec3(0.0), sumM = vec3(0.0);
    for (int i = 0; i < SKY_VIEW_STEPS; ++i)
    {
        vec3 p = ro + dir * (seg * (float(i) + 0.5));
        float h = length(p) - kEarthR;
        float hr = exp(-h / kHr) * seg;
        float hm = exp(-h / kHm) * seg;
        odR += hr;
        odM += hm;

        vec2 lt = RaySphere(p, sun, kAtmoR);
        float lseg = max(lt.y, 0.0) / float(SKY_LIGHT_STEPS);
        float lodR = 0.0, lodM = 0.0;
        bool shadowed = false;
        for (int j = 0; j < SKY_LIGHT_STEPS; ++j)
        {
            vec3 q = p + sun * (lseg * (float(j) + 0.5));
            float lh = length(q) - kEarthR;
            if (lh < 0.0) { shadowed = true; break; }
            lodR += exp(-lh / kHr) * lseg;
            lodM += exp(-lh / kHm) * lseg;
        }
        if (shadowed) continue;
        vec3 tau = betaR * (odR + lodR) + betaM * 1.1 * (odM + lodM);
        vec3 att = exp(-tau);
        sumR += att * hr;
        sumM += att * hm;
    }

    float mu = dot(dir, sun);
    float phaseR = 3.0 / (16.0 * PI) * (1.0 + mu * mu);
    float g = clamp(uPhysMieG, 0.0, 0.99);
    float phaseM = 3.0 / (8.0 * PI) * ((1.0 - g * g) * (1.0 + mu * mu))
                 / ((2.0 + g * g) * pow(max(1.0 + g * g - 2.0 * g * mu, 1e-4), 1.5));
    vec3 col = uPhysSunIntensity * (sumR * betaR * phaseR + sumM * betaM * phaseM);

    vec3 viewTrans = exp(-(betaR * odR + betaM * 1.1 * odM));
    if (hitsGround)
    {
        // Lambert ground lit by the transmitted sun, seen through the atmosphere.
        float sunUp = clamp(sun.y, 0.0, 1.0);
        col += uPhysGround * (uPhysSunIntensity * 0.02 * sunUp) * viewTrans;
    }
    else if (mu > uPhysSunCosRadius)
    {
        // Sun disc with limb darkening.
        float r = sqrt(max(0.0, 1.0 - mu * mu)) / max(sqrt(max(0.0, 1.0 - uPhysSunCosRadius * uPhysSunCosRadius)), 1e-5);
        float limb = 1.0 - 0.6 * (1.0 - sqrt(max(0.0, 1.0 - r * r)));
        col += viewTrans * uPhysSunIntensity * 1000.0 * limb;
    }
    return col;
}

vec3 SrgbEncode(vec3 c)
{
    c = clamp(c, 0.0, 1.0);
    return mix(c * 12.92, 1.055 * pow(c, vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), c));
}

void main()
{
    // Reconstruct world-space ray direction from screen UV
    vec2 ndc = vUV * 2.0 - 1.0;
    vec4 near4 = uInvVP * vec4(ndc, 0.0, 1.0);
    vec4 far4  = uInvVP * vec4(ndc, 1.0, 1.0);
    vec3 nearW = near4.xyz / near4.w;
    vec3 farW  = far4.xyz / far4.w;
    vec3 dir   = normalize(farW - nearW);

    if (uSkyMode == 2)
    {
        vec3 c = PhysicalSky(dir);
        FragColor = vec4(uLinearOut != 0 ? c : SrgbEncode(c / (1.0 + c)), 1.0);
        return;
    }

    // Apply sky yaw rotation around Y
    float s = sin(uSkyYaw);
    float c = cos(uSkyYaw);
    dir = vec3(c * dir.x + s * dir.z, dir.y, -s * dir.x + c * dir.z);

    if (uSkyMode == 1)
    {
        vec3 h = textureLod(uHdriTex, EquirectUV(dir), 0.0).rgb * uHdriScale;
        FragColor = vec4(uLinearOut != 0 ? h : SrgbEncode(h / (1.0 + h)), 1.0);
        return;
    }

    // On a planet, up is away from the center. World +Y smears the zenith
    // across the horizon once you leave the pole.
    vec3 skyUp = (uHasPlanetUp != 0 && dot(uPlanetUp, uPlanetUp) > 0.25)
        ? normalize(uPlanetUp)
        : vec3(0.0, 1.0, 0.0);
    float t = clamp(0.5 + 0.5 * dot(dir, skyUp), 0.0, 1.0);

    // Optional sun glow
    if (uUseSun != 0)
    {
        float sunNd = max(dot(dir, uSunDir), 0.0);
        float sunGlow = sunNd <= 0.0001 ? 0.0 : exp2(64.0 * log2(sunNd));
        t = clamp(t + sunGlow * 0.08, 0.0, 1.0);
    }

    vec3 gradColor = mix(uBotColor, uTopColor, t);

    // Equirectangular texture sampling
    if (uHasSkyTex != 0 && uSkyBlend > 0.001)
    {
        vec2 uv = EquirectUV(dir);
        vec4 texSamp = texture(uSkyTex, uv);

        // Feather the 0/1 longitude seam by blending to averaged edge texels.
        // This reduces visible vertical seams in non-perfectly seamless panoramas.
        float seamDist = min(uv.x, 1.0 - uv.x);
        float seamWidth = max(1.5 / float(textureSize(uSkyTex, 0).x), 0.002);
        if (seamDist < seamWidth)
        {
            vec4 edgeAvg = 0.5 * (texture(uSkyTex, vec2(0.0, uv.y)) + texture(uSkyTex, vec2(1.0, uv.y)));
            float keepOriginal = smoothstep(0.0, seamWidth, seamDist);
            texSamp = mix(edgeAvg, texSamp, keepOriginal);
        }

        gradColor = mix(gradColor, texSamp.rgb, uSkyBlend * texSamp.a);
    }

    FragColor = vec4(gradColor, 1.0);
}
