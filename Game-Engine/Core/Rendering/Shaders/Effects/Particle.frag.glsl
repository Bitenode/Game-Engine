#version 330 core

in vec4 vColor;
in vec2 vUV;
in vec3 vUV2Blend;
in vec2 vQuadUV;
in vec3 vWorldPos;
flat in int vInstanceID;

#include "Common/FrameGlobals.glsl"
#include "Common/LightingGlobals.glsl"
#include "Common/ColorSpace.glsl"
#include "Common/AmbientSH.glsl"
#include "Common/ClusteredLights.glsl"
#include "Common/LocalLights.glsl"

uniform sampler2D uParticleTex;
uniform int uHasTexture;
uniform int uAlignVelocity;
uniform int uParticleLook;
uniform int uPremultiplied;  // 1 = blend One / OneMinusSrcAlpha (texture rgb already premultiplied)
uniform int uLit;            // 1 = tint by main light, ambient and the four nearest point lights
uniform int uFlipbookBlend;  // 1 = cross-fade the sprite-sheet frame pair (vUV2Blend)
uniform int uClusteredLights; // 1 = lit particles take every clustered point/spot light instead of the four nearest

// Scene depth as a texture (uHasSceneDepth). uUseSceneDepth = depth-test in the shader: play views
// draw onto the presentation framebuffer, whose depth buffer may not hold the scene.
uniform sampler2D uSceneDepth;
uniform int uHasSceneDepth;
uniform int uUseSceneDepth;
uniform vec2 uSceneDepthSize;   // size of the render target (gl_FragCoord -> scene depth UV)
uniform float uSoftFadeDistance; // > 0 = soft-particle fade over this view-depth gap (meters)

out vec4 FragColor;

float EyeDepth(vec2 uv, float depth)
{
    vec4 v = uInvProj * vec4(uv * 2.0 - 1.0, depth * 2.0 - 1.0, 1.0);
    return -v.z / v.w;
}

// Billboards have no surface normal: wrap the sun term around the view direction.
vec3 ParticleLighting(vec3 p)
{
    vec3 N = normalize(uCamPos - p);
    vec3 light = uHasAmbientSH != 0 ? EvaluateAmbientSH(N)
                                     : vec3(uLinearColorSpace ? uAmbient : max(uAmbient, 0.05));
    if (uLightIsPoint == 0)
    {
        vec3 L = normalize(-uLightDir);
        float wrap = 0.5 + 0.5 * dot(N, L);
        light += uLightColor * max(uDiffuseK, 0.0) * (0.35 + 0.65 * wrap);
    }
    if (uClusteredLights != 0)
    {
        float viewDepth = max(-(uView * vec4(p, 1.0)).z, 0.0);
        ivec2 cl = ClusterLookup(gl_FragCoord.xy, viewDepth);
        int maxPer = int(uClusterDims.w);
        for (int k = 0; k < cl.y && k < maxPer; k++)
        {
            vec4 r0, r1, r2, r3;
            ClusterLightData(ClusterLightIndex(cl.x + k), r0, r1, r2, r3);
            vec3 toP = r0.xyz - p;
            float dist = length(toP);
            float range = max(r0.w, 0.001);
            if (dist >= range) continue;
            float atten = LocalLightAttenuation(dist, range, int(r3.w + 0.5));
            if (r2.w > 0.5)
                atten *= smoothstep(r3.y, max(r3.x, r3.y + 0.0001), dot(-toP / max(dist, 0.0001), normalize(r2.xyz)));
            light += r1.rgb * max(r1.a, 0.0) * atten;
        }
        return light;
    }
    for (int i = 0; i < 4; i++)
    {
        if (i >= uPointCount) break;
        vec3 d = uPointPosRange[i].xyz - p;
        float t = length(d) / max(uPointPosRange[i].w, 0.001);
        if (t < 1.0)
        {
            float a = 1.0 - t * t;
            light += uPointColor[i].rgb * max(uPointColor[i].a, 0.0) * a * a;
        }
    }
    return light;
}

vec4 Finish(vec4 c, bool texPremultiplied, float softFade)
{
    if (uLit != 0)
        c.rgb *= ParticleLighting(vWorldPos);
    c.a *= softFade;
    if (uPremultiplied != 0)
        c.rgb *= texPremultiplied ? softFade : c.a;
    return c;
}

void main()
{
    float softFade = 1.0;
    if (uHasSceneDepth != 0)
    {
        vec2 depthUV = gl_FragCoord.xy / uSceneDepthSize;
        float sceneZ = texture(uSceneDepth, depthUV).r;
        if (uUseSceneDepth != 0 && gl_FragCoord.z > sceneZ + 1e-5) discard;
        if (uSoftFadeDistance > 0.0)
        {
            float gap = EyeDepth(depthUV, sceneZ) - EyeDepth(depthUV, gl_FragCoord.z);
            softFade = clamp(gap / uSoftFadeDistance, 0.0, 1.0);
            if (softFade <= 0.0) discard;
        }
    }

    // Particle colors are authored in sRGB; textures already decode through sRGB formats.
    bool linearCs = uLinearColorSpace;
    vec4 vCol = linearCs ? vec4(SrgbToLinearHdr(vColor.rgb), vColor.a) : vColor;

    if (uHasTexture != 0)
    {
        vec4 tex = texture(uParticleTex, vUV);
        if (uFlipbookBlend != 0)
            tex = mix(tex, texture(uParticleTex, vUV2Blend.xy), vUV2Blend.z);
        vec4 col;
        if (uPremultiplied != 0)
            col = vec4(tex.rgb * vCol.rgb * vCol.a, tex.a * vCol.a);
        else
            col = tex * vCol;
        if (col.a < 0.01) discard;
        FragColor = Finish(col, true, softFade);
        return;
    }

    if (uParticleLook == 2)
    {
        float x = abs(vQuadUV.x - 0.5) * 2.0;
        float y = vQuadUV.y;
        float wobble = 0.84 + 0.16 * fract(sin(float(vInstanceID) * 12.9898 + y * 47.0) * 43758.5453);
        float halfW = mix(0.96, 0.16, y) * wobble;
        float radial = x / max(halfW, 0.05);
        float body = 1.0 - smoothstep(0.45, 1.0, radial);
        float tip = 1.0 - smoothstep(0.58, 1.0, y);
        float base = smoothstep(0.0, 0.06, y);
        float core = exp(-radial * radial * 1.7) * (1.0 - y * 0.8);
        vec3 hot = vec3(1.0, 0.97, 0.78);
        vec3 edge = vec3(0.72, 0.12, 0.01);
        if (linearCs) { hot = SrgbToLinear(hot); edge = SrgbToLinear(edge); }
        vec3 col = mix(edge, vCol.rgb, clamp(body, 0.0, 1.0));
        col = mix(col, hot, clamp(core, 0.0, 1.0));
        float alpha = body * tip * base * vCol.a;
        if (alpha < 0.01) discard;
        FragColor = Finish(vec4(col, alpha), false, softFade);
        return;
    }

    float alpha;
    if (uAlignVelocity != 0)
    {
        float ax = abs(vQuadUV.x - 0.5) * 2.0;
        float ay = abs(vQuadUV.y - 0.5) * 2.0;
        alpha = (1.0 - smoothstep(0.25, 1.0, ax)) * (1.0 - smoothstep(0.82, 1.0, ay));
    }
    else
    {
        float dist = length(vQuadUV - vec2(0.5));
        alpha = 1.0 - smoothstep(0.3, 0.5, dist);
    }

    vec4 outColor = vec4(vCol.rgb, vCol.a * alpha);
    if (outColor.a < 0.01) discard;
    FragColor = Finish(outColor, false, softFade);
}
