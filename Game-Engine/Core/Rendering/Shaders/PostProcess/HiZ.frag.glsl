#version 330 core

// Mip-chain builder for Hi-Z SSR. The source level is isolated with TEXTURE_BASE_LEVEL/MAX_LEVEL by the
// caller, so every fetch reads level 0 of the bound view and no level is sampled while it is rendered.
//   uMode 0: linear view depth from the depth buffer (level 0 of the pyramid)
//   uMode 1: 2x2 min of the previous level (odd edges fold in the extra row/column)
//   uMode 2: bilinear colour downsample / copy (previous-frame colour mips)

in vec2 vUV;

uniform sampler2D uSrc;
uniform int   uMode;
uniform vec2  uSrcSizeF;         // source level size in texels
uniform mat4  uHiZInvProj;

out vec4 FragColor;

#define HIZ_FAR 60000.0

void main()
{
    ivec2 p = ivec2(gl_FragCoord.xy);
    ivec2 uSrcSize = ivec2(uSrcSizeF + 0.5);
    if (uMode == 0)
    {
        float d = texelFetch(uSrc, min(p, uSrcSize - 1), 0).r;
        float z = HIZ_FAR;
        if (d < 1.0)
        {
            vec4 v = uHiZInvProj * vec4(vUV * 2.0 - 1.0, d * 2.0 - 1.0, 1.0);
            z = clamp(-v.z / v.w, 0.0, HIZ_FAR);
        }
        FragColor = vec4(z, 0.0, 0.0, 1.0);
        return;
    }
    if (uMode == 1)
    {
        ivec2 s = p * 2;
        ivec2 lim = uSrcSize - 1;
        float m = texelFetch(uSrc, min(s, lim), 0).r;
        m = min(m, texelFetch(uSrc, min(s + ivec2(1, 0), lim), 0).r);
        m = min(m, texelFetch(uSrc, min(s + ivec2(0, 1), lim), 0).r);
        m = min(m, texelFetch(uSrc, min(s + ivec2(1, 1), lim), 0).r);
        bool oddX = (uSrcSize.x & 1) != 0 && s.x + 2 == lim.x;
        bool oddY = (uSrcSize.y & 1) != 0 && s.y + 2 == lim.y;
        if (oddX)
        {
            m = min(m, texelFetch(uSrc, min(s + ivec2(2, 0), lim), 0).r);
            m = min(m, texelFetch(uSrc, min(s + ivec2(2, 1), lim), 0).r);
        }
        if (oddY)
        {
            m = min(m, texelFetch(uSrc, min(s + ivec2(0, 2), lim), 0).r);
            m = min(m, texelFetch(uSrc, min(s + ivec2(1, 2), lim), 0).r);
        }
        if (oddX && oddY)
            m = min(m, texelFetch(uSrc, lim, 0).r);
        FragColor = vec4(m, 0.0, 0.0, 1.0);
        return;
    }
    vec4 c = textureLod(uSrc, vUV, 0.0);
    FragColor = vec4(max(c.rgb, vec3(0.0)), 1.0);
}
