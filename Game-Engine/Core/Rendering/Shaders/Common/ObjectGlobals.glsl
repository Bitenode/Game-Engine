#pragma once
#define OBJECT_GLOBALS 1

// Binding 5 — bound automatically by ShaderProgram.BindStandardUniformBlocks()
// (GL 3.3 Core & GLES 3.0 compatible: no layout(binding = N) qualifier).
// Per-draw object transforms and vegetation weather. One upload replaces the old scalar uniforms.
layout(std140) uniform ObjectGlobals
{
    mat4 uObjModel;
    mat4 uObjNormalMatrix;
    mat4 uObjPrevModel;
    vec4 uObjFlags;     // x = instanced, y = hasBones, z = vegetation, w = rain
    vec4 uObjWeather;   // x = windStrength, y = wetness, z = snow, w = cloudiness
    vec4 uObjWeather2;  // x = sunIntensity, y = prevWindTime
};

#define uModel          (uObjModel)
#define uNormalMatrix   (uObjNormalMatrix)
#define uPrevModel      (uObjPrevModel)
#define uInstanced      (int(uObjFlags.x + 0.5))
#define uHasBones       (int(uObjFlags.y + 0.5))
#define uIsVegetation   (int(uObjFlags.z + 0.5))
#define uRain           (uObjFlags.w)
#define uWindStrength   (uObjWeather.x)
#define uWetness        (uObjWeather.y)
#define uSnow           (uObjWeather.z)
#define uCloudiness     (uObjWeather.w)
#define uSunIntensity   (uObjWeather2.x)
#define uPrevWindTime   (uObjWeather2.y)
