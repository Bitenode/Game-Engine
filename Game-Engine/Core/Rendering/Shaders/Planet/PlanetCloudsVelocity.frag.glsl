#version 330 core

// Planet cloud motion for TAA. Finds a representative density hit along the same shell ray as
// PlanetClouds.frag.glsl, then rewinds spherical wind so cloud edges follow the drifting field.

in vec3 vWorldPos;
in vec3 vWorldNormal;

#include "Common/FrameGlobals.glsl"
#include "Common/MotionVectors.glsl"

uniform vec3 uPlanetCenter;
uniform float uPlanetRadius;
uniform float uCloudBaseHeight;
uniform float uCloudTopHeight;
uniform float uCloudCoverage;
uniform float uCloudDensity;
uniform float uCloudScale;
uniform float uCloudSoftness;
uniform float uCloudSpeed;
uniform float uTime;
uniform float uPrevTime;

layout(location = 0) out vec4 FragVelocity;

#if defined(TARGET_XBOX)
const int MAX_CLOUD_STEPS = 8;
#elif defined(TARGET_ES)
const int MAX_CLOUD_STEPS = 6;
#else
const int MAX_CLOUD_STEPS = 10;
#endif

float hash31(vec3 p)
{
    p = fract(p * vec3(0.1031, 0.1030, 0.0973));
    p += dot(p, p.yxz + 33.33);
    return fract((p.x + p.y) * p.z);
}

float cloudNoise3(vec3 p)
{
    vec3 i = floor(p);
    vec3 f = fract(p);
    vec3 u = f * f * (3.0 - 2.0 * f);

    float n000 = hash31(i + vec3(0.0, 0.0, 0.0));
    float n100 = hash31(i + vec3(1.0, 0.0, 0.0));
    float n010 = hash31(i + vec3(0.0, 1.0, 0.0));
    float n110 = hash31(i + vec3(1.0, 1.0, 0.0));
    float n001 = hash31(i + vec3(0.0, 0.0, 1.0));
    float n101 = hash31(i + vec3(1.0, 0.0, 1.0));
    float n011 = hash31(i + vec3(0.0, 1.0, 1.0));
    float n111 = hash31(i + vec3(1.0, 1.0, 1.0));

    float nx00 = mix(n000, n100, u.x);
    float nx10 = mix(n010, n110, u.x);
    float nx01 = mix(n001, n101, u.x);
    float nx11 = mix(n011, n111, u.x);
    float nxy0 = mix(nx00, nx10, u.y);
    float nxy1 = mix(nx01, nx11, u.y);
    return mix(nxy0, nxy1, u.z);
}

float fbm2(vec3 p)
{
    float value = cloudNoise3(p) * 0.65;
    p = p * 2.11 + vec3(5.3, 13.7, 9.1);
    value += cloudNoise3(p) * 0.35;
    return value;
}

vec2 intersectSphere(vec3 ro, vec3 rd, float r)
{
    float b = dot(ro, rd);
    float c = dot(ro, ro) - r * r;
    float h = b * b - c;
    if (h < 0.0) return vec2(1e9, -1e9);
    h = sqrt(h);
    return vec2(-b - h, -b + h);
}

float sampleCloudBase(vec3 p, float rBase, float thickness, float cw, float sw)
{
    float r = length(p);
    float h = (r - rBase) / thickness;
    if (h <= 0.0 || h >= 1.0) return 0.0;

    float bottomFade = smoothstep(0.0, 0.18, h);
    float topFade = smoothstep(1.0, 0.34, h);
    float heightProfile = bottomFade * topFade;

    vec3 dir = p / max(r, 0.001);
    vec3 rotDir = vec3(dir.x * cw - dir.z * sw, dir.y, dir.x * sw + dir.z * cw);

    float scale = max(uCloudScale, 0.25);
    float swirl = sin(rotDir.y * 4.5 + rotDir.x * 2.0) * 0.08;
    vec3 sampleCoord = rotDir * scale + vec3(swirl, h * 0.48, -swirl);
    float baseN = fbm2(sampleCoord);

    float shape = baseN * heightProfile;
    float threshold = mix(0.66, 0.16, clamp(uCloudCoverage, 0.0, 1.0));
    float edge = max(0.025, uCloudSoftness * 0.30);
    return smoothstep(threshold - edge, threshold + edge, shape);
}

vec3 rotateY(vec3 local, float angle)
{
    float c = cos(angle);
    float s = sin(angle);
    return vec3(local.x * c - local.z * s, local.y, local.x * s + local.z * c);
}

void main()
{
    if (uCloudDensity <= 0.001 || uCloudCoverage <= 0.001)
        discard;

    vec3 ro = uCamPos - uPlanetCenter;
    vec3 rayRaw = vWorldPos - uCamPos;
    float rayLen = length(rayRaw);
    if (rayLen < 0.0001) discard;
    vec3 rd = rayRaw / rayLen;

    float rPlanet = max(uPlanetRadius, 1.0);
    float rBase = rPlanet + max(uCloudBaseHeight, 1.0);
    float rTop = max(rBase + 1.0, rPlanet + uCloudTopHeight);
    float thickness = rTop - rBase;

    vec2 hitTop = intersectSphere(ro, rd, rTop);
    if (hitTop.y <= 0.0 || hitTop.x > hitTop.y)
        discard;

    vec2 hitBase = intersectSphere(ro, rd, rBase);
    vec2 hitPlanet = intersectSphere(ro, rd, rPlanet);

    float camR = length(ro);
    float tStart = 0.0;
    float tEnd = 0.0;
    float horizonFade = 1.0;

    if (camR < rBase)
    {
        tStart = max(0.0, hitBase.y);
        tEnd = hitTop.y;
        if (camR > rPlanet && hitPlanet.x > 0.0 && hitPlanet.x < tStart)
            discard;
        float upDot = dot(rd, ro / max(camR, 0.001));
        horizonFade = smoothstep(-0.02, 0.14, upDot);
        if (horizonFade <= 0.001) discard;
        tEnd = min(tEnd, tStart + thickness * 6.5);
    }
    else if (camR <= rTop)
    {
        tStart = 0.0;
        if (hitBase.x > 0.0)
            tEnd = min(hitTop.y, hitBase.x);
        else
            tEnd = hitTop.y;
        tEnd = min(tEnd, thickness * 6.5);
    }
    else
    {
        tStart = max(0.0, hitTop.x);
        if (hitPlanet.x > 0.0)
            tEnd = (hitBase.x > tStart) ? min(hitTop.y, hitBase.x) : min(hitTop.y, hitPlanet.x);
        else
            tEnd = hitTop.y;
    }

    float marchDist = tEnd - tStart;
    if (marchDist <= 0.01)
        discard;

    int steps = MAX_CLOUD_STEPS;
    float stepLen = marchDist / float(steps);

    float windAngle = uTime * uCloudSpeed * 0.25;
    float cw = cos(windAngle);
    float sw = sin(windAngle);

    float hitT = -1.0;
    float accum = 0.0;
    for (int i = 0; i < MAX_CLOUD_STEPS; i++)
    {
        float t = tStart + (float(i) + 0.5) * stepLen;
        vec3 p = ro + rd * t;
        float dens = sampleCloudBase(p, rBase, thickness, cw, sw) * max(uCloudDensity, 0.0);
        accum += dens;
        if (hitT < 0.0 && dens > 0.04)
            hitT = t;
        if (accum > 0.35)
            break;
    }
    if (hitT < 0.0 || accum * horizonFade < 0.04)
        discard;

    vec3 hitLocal = ro + rd * hitT;
    vec3 worldPos = uPlanetCenter + hitLocal;
    float delta = (uTime - uPrevTime) * uCloudSpeed * 0.25;
    vec3 prevWorld = uPlanetCenter + rotateY(hitLocal, delta);
    FragVelocity = EncodeVelocity(ComputeVelocity(worldPos, prevWorld));
}
