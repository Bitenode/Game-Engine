#version 330 core

// FXAA on the final tone-mapped, graded (display-space) image.
in vec2 vUV;

uniform sampler2D uScene;   // unit 0
uniform vec2 uTexelSize;    // 1.0 / resolution

out vec4 FragColor;

void main()
{
    vec3 color = texture(uScene, vUV).rgb;
    vec3 rgbNW = texture(uScene, vUV + vec2(-1.0, -1.0) * uTexelSize).rgb;
    vec3 rgbNE = texture(uScene, vUV + vec2( 1.0, -1.0) * uTexelSize).rgb;
    vec3 rgbSW = texture(uScene, vUV + vec2(-1.0,  1.0) * uTexelSize).rgb;
    vec3 rgbSE = texture(uScene, vUV + vec2( 1.0,  1.0) * uTexelSize).rgb;

    vec3 luma = vec3(0.299, 0.587, 0.114);
    float lumaNW = dot(rgbNW, luma);
    float lumaNE = dot(rgbNE, luma);
    float lumaSW = dot(rgbSW, luma);
    float lumaSE = dot(rgbSE, luma);
    float lumaM  = dot(color, luma);

    float lumaMin = min(lumaM, min(min(lumaNW, lumaNE), min(lumaSW, lumaSE)));
    float lumaMax = max(lumaM, max(max(lumaNW, lumaNE), max(lumaSW, lumaSE)));
    float lumaRange = lumaMax - lumaMin;

    if (lumaRange > max(0.0312, lumaMax * 0.0625))
    {
        vec2 dir;
        dir.x = -((lumaNW + lumaNE) - (lumaSW + lumaSE));
        dir.y =  ((lumaNW + lumaSW) - (lumaNE + lumaSE));

        float dirReduce = max((lumaNW + lumaNE + lumaSW + lumaSE) * 0.25 * 0.25, 1.0 / 128.0);
        float rcpDirMin = 1.0 / (min(abs(dir.x), abs(dir.y)) + dirReduce);
        dir = clamp(dir * rcpDirMin, vec2(-8.0), vec2(8.0)) * uTexelSize;

        vec3 rgbA = 0.5 * (
            texture(uScene, vUV + dir * (1.0 / 3.0 - 0.5)).rgb +
            texture(uScene, vUV + dir * (2.0 / 3.0 - 0.5)).rgb);
        vec3 rgbB = rgbA * 0.5 + 0.25 * (
            texture(uScene, vUV + dir * -0.5).rgb +
            texture(uScene, vUV + dir *  0.5).rgb);

        float lumaB = dot(rgbB, luma);
        color = (lumaB < lumaMin || lumaB > lumaMax) ? rgbA : rgbB;
    }

    FragColor = vec4(color, 1.0);
}
