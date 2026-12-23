#version 330 core

// Projected decal: reconstruct the scene surface from depth, keep pixels inside the decal box,
// map the box face to UVs and alpha-blend over the lit scene.
#include "Common/FrameGlobals.glsl"
#include "Common/ColorSpace.glsl"

uniform sampler2D uSceneDepth;   // unit 0
uniform sampler2D uDecalTex;     // unit 1
uniform int   uHasDecalTex;
uniform mat4  uInvModel;         // world -> unit box (-0.5..0.5)
uniform int   uProjAxis;         // 0 = project along local Z (UV = XY), 1 = along local Y (UV = XZ)
uniform vec3  uDecalNormal;      // world-space projection axis
uniform vec4  uDecalColor;       // rgb * a, a already includes opacity / lifetime fade
uniform float uAngleFadeCos;     // cos(AngleFade); <= 0 disables angle fade
uniform vec2  uViewportSize;

out vec4 FragColor;

void main()
{
    vec2 uvScreen = gl_FragCoord.xy / max(uViewportSize, vec2(1.0));
    float depth = texture(uSceneDepth, uvScreen).r;

    vec4 viewPos = uInvProj * vec4(uvScreen * 2.0 - 1.0, depth * 2.0 - 1.0, 1.0);
    viewPos /= viewPos.w;
    vec3 worldPos = (uInvView * viewPos).xyz;
    // Derivatives before any further discard so neighbouring pixels stay in the quad.
    vec3 n = cross(dFdx(worldPos), dFdy(worldPos));

    vec3 local = (uInvModel * vec4(worldPos, 1.0)).xyz;
    if (depth >= 1.0 || any(greaterThan(abs(local), vec3(0.5)))) discard;

    vec2 uv;
    float along;
    if (uProjAxis == 1) { uv = vec2(local.x + 0.5, 0.5 - local.z); along = local.y; }
    else                { uv = vec2(local.x + 0.5, 0.5 - local.y); along = local.z; }

    vec4 color = uDecalColor;
    if (uHasDecalTex != 0)
        color *= texture(uDecalTex, uv);

    // Soft cut at the near/far ends of the projection volume.
    color.a *= 1.0 - smoothstep(0.35, 0.5, abs(along));

    if (uAngleFadeCos > 0.0)
    {
        float len2 = dot(n, n);
        if (len2 > 1e-12)
        {
            // Mirrors Decal.AngleFadeFactor: linear fade below the cosine limit.
            float facing = abs(dot(n * inversesqrt(len2), uDecalNormal));
            if (facing < uAngleFadeCos)
                color.a *= facing / uAngleFadeCos;
        }
    }

    if (color.a <= 0.002) discard;
    // Decal color and texture are sRGB-authored; the lit scene is linear in the Linear color space.
    if (uLinearColorSpace) color.rgb = SrgbToLinear(color.rgb);
    FragColor = vec4(color.rgb, clamp(color.a, 0.0, 1.0));
}
