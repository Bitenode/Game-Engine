#version 330 core

in vec4 vColor;
in vec2 vUV;
in vec2 vQuadUV;
in vec3 vWorldPos;
flat in int vInstanceID;

#include "Common/FrameGlobals.glsl"
#include "Common/LightingGlobals.glsl"

uniform sampler2D uParticleTex;
uniform int uHasTexture;
uniform int uAlignVelocity;
uniform int uParticleLook;
uniform int uPremultiplied;  // 1 = blend One / OneMinusSrcAlpha (texture rgb already premultiplied)
uniform int uLit;            // 1 = tint by main light, ambient and the four nearest point lights

// Play views draw onto the presentation framebuffer, whose depth buffer may not hold
// the scene; sample the scene depth texture instead of relying on the hardware test.
uniform sampler2D uSceneDepth;
uniform int uUseSceneDepth;
uniform vec2 uSceneDepthSize;

out vec4 FragColor;

// Billboards have no surface normal: wrap the sun term around the view direction.
vec3 ParticleLighting(vec3 p)
{
    vec3 light = vec3(max(uAmbient, 0.05));
    if (uLightIsPoint == 0)
    {
        vec3 L = normalize(-uLightDir);
        vec3 N = normalize(uCamPos - p);
        float wrap = 0.5 + 0.5 * dot(N, L);
        light += uLightColor * max(uDiffuseK, 0.0) * (0.35 + 0.65 * wrap);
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

vec4 Finish(vec4 c, bool texPremultiplied)
{
    if (uLit != 0)
        c.rgb *= ParticleLighting(vWorldPos);
    if (uPremultiplied != 0 && !texPremultiplied)
        c.rgb *= c.a;
    return c;
}

void main()
{
    if (uUseSceneDepth != 0)
    {
        float sceneZ = texture(uSceneDepth, gl_FragCoord.xy / uSceneDepthSize).r;
        if (gl_FragCoord.z > sceneZ + 1e-5) discard;
    }

    if (uHasTexture != 0)
    {
        vec4 tex = texture(uParticleTex, vUV);
        vec4 col;
        if (uPremultiplied != 0)
            col = vec4(tex.rgb * vColor.rgb * vColor.a, tex.a * vColor.a);
        else
            col = tex * vColor;
        if (col.a < 0.01) discard;
        FragColor = Finish(col, true);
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
        vec3 col = mix(edge, vColor.rgb, clamp(body, 0.0, 1.0));
        col = mix(col, hot, clamp(core, 0.0, 1.0));
        float alpha = body * tip * base * vColor.a;
        if (alpha < 0.01) discard;
        FragColor = Finish(vec4(col, alpha), false);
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

    vec4 outColor = vec4(vColor.rgb, vColor.a * alpha);
    if (outColor.a < 0.01) discard;
    FragColor = Finish(outColor, false);
}
