#version 330 core

layout(location = 0) in vec3 aPosition;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec2 aUV;
layout(location = 3) in vec4 aData0;
layout(location = 4) in vec4 aData1;

#include "Common/FrameGlobals.glsl"

uniform mat4 uModel;
uniform mat4 uNormalMatrix;
uniform float uTime;
uniform int uMode;   // 0 = water sheet, 1 = mist puffs

out vec3 vWorldPos;
out vec3 vWorldNormal;
out vec2 vUV;
out vec4 vData0;
out vec4 vData1;

void main()
{
    if (uMode == 1)
    {
        // Mist puff. aPosition = where it starts, aNormal = planet up, aUV = quad corner,
        // aData0 = size, rise, lifetime, phase. aData1 = drift (xyz), strength.
        float life = max(aData0.z, 0.5);
        float age = fract(mod(uTime, 4096.0) / life + aData0.w);
        vec3 up = normalize(mat3(uModel) * aNormal);
        vec3 drift = mat3(uModel) * aData1.xyz;
        vec3 centre = (uModel * vec4(aPosition, 1.0)).xyz + up * (aData0.y * age) + drift * (age * age);
        float size = aData0.x * mix(0.55, 1.5, age);

        vec4 viewPos = uView * vec4(centre, 1.0);
        float fade = smoothstep(0.0, 0.18, age) * (1.0 - smoothstep(0.55, 1.0, age));
        // A puff the camera is standing in would cover the whole screen, many layers deep.
        fade *= smoothstep(2.0, 9.0, length(viewPos.xyz));

        vWorldPos = centre;
        vWorldNormal = up;
        vUV = aUV;
        vData0 = vec4(fade, aData0.w, aData1.w, 0.0);
        vData1 = vec4(0.0);
        if (fade <= 0.004)
        {
            // Nothing to see: fold the quad away so it costs no pixels.
            gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
            return;
        }

        // Face the camera: grow the quad in view space.
        viewPos.xy += aUV * size;
        gl_Position = uProj * viewPos;
        return;
    }

    // The sheet is built already draped over the rock, so it is drawn where it lies.
    vec4 worldPos = uModel * vec4(aPosition, 1.0);
    vWorldPos = worldPos.xyz;
    vWorldNormal = normalize(mat3(uNormalMatrix) * aNormal);
    vUV = aUV;
    vData0 = aData0;
    vData1 = aData1;
    gl_Position = uProj * uView * worldPos;
}
