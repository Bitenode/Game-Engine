#nullable enable
using System;
using System.Runtime.CompilerServices;
using Game_Engine.Core.Component;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// Hardware depth-compare state for shadow maps (sampled through <c>sampler2DShadow</c> in
/// <c>Common/Shadows.glsl</c>, <c>Common/LocalShadows.glsl</c> and <c>VolumetricFog.frag</c>) and the
/// per-frame filter parameters uploaded to <c>LightingGlobals.uShadowParams</c>.
/// </summary>
public static class ShadowSampling
{
    /// <summary>Filter mode values understood by the shaders (<c>uShadowParams.x</c>).</summary>
    public const int ModeHard = 0, ModePcf = 1, ModeSoft = 2;

    public const string KeywordHard = "SHADOW_HARD";
    public const string KeywordPcf = "SHADOW_PCF";
    public const string KeywordSoft = "SHADOW_SOFT";

    /// <summary>Filter mode uploaded with the current lighting block. Draw paths compile the matching variant.</summary>
    public static int ActiveMode { get; set; } = ModePcf;

    public static string FilterKeyword(int mode) => mode switch
    {
        ModeHard => KeywordHard,
        ModeSoft => KeywordSoft,
        _ => KeywordPcf,
    };

    public static ShaderVariantKey FilterVariant(int? mode = null)
        => ShaderVariantKey.Of((FilterKeyword(mode ?? ActiveMode), null));

    /// <summary>Adds the active shadow-filter keyword to an existing variant.</summary>
    public static ShaderVariantKey WithFilter(ShaderVariantKey? baseKey, int? mode = null)
    {
        var dict = new System.Collections.Generic.Dictionary<string, string?>(StringComparer.Ordinal);
        var src = baseKey?.ToDictionary();
        if (src != null)
        {
            foreach (var kv in src)
                dict[kv.Key] = kv.Value;
        }
        dict[FilterKeyword(mode ?? ActiveMode)] = null;
        return ShaderVariantKey.FromDefines(dict);
    }

    /// <summary>Lit program for the active shadow filter, or <paramref name="fallback"/> when compile fails.</summary>
    public static ShaderProgram SelectLit(GL gl, ShaderProgram fallback, string vert, string frag, ShaderVariantKey? baseKey = null)
    {
        if (!ShaderLibrary.TryGet(gl, out var lib) || lib == null) return fallback;
        try
        {
            return lib.GetBuiltin(vert, frag, WithFilter(baseKey), throwOnInitialError: false) ?? fallback;
        }
        catch
        {
            return fallback;
        }
    }

    const TextureParameterName TextureCompareMode = (TextureParameterName)0x884C;
    const TextureParameterName TextureCompareFunc = (TextureParameterName)0x884D;
    const int CompareRefToTexture = 0x884E;
    const int Lequal = 0x0203;

    static readonly ConditionalWeakTable<GL, GPUTexture> s_fallback = new();

    /// <summary>
    /// Switch a depth texture to <c>GL_COMPARE_REF_TO_TEXTURE</c> with linear filtering, so every tap is a
    /// 2×2 bilinear PCF. Shaders that need the legacy nearest compare sample at texel centers.
    /// </summary>
    public static void EnableCompare(GL gl, GPUTexture depth)
    {
        gl.BindTexture(TextureTarget.Texture2D, depth.Handle);
        gl.TexParameter(TextureTarget.Texture2D, TextureCompareMode, CompareRefToTexture);
        gl.TexParameter(TextureTarget.Texture2D, TextureCompareFunc, Lequal);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>
    /// 1×1 compare-mode depth texture holding 1.0 (never shadowed). Bound to shadow sampler units that have
    /// no shadow map this frame: a color texture on a <c>sampler2DShadow</c> is undefined (and rejected by ANGLE).
    /// </summary>
    public static unsafe GPUTexture GetFallback(GL gl)
    {
        if (s_fallback.TryGetValue(gl, out var tex) && tex.Handle != 0) return tex;
        tex = new GPUTexture(gl);
        gl.BindTexture(TextureTarget.Texture2D, tex.Handle);
        uint far = uint.MaxValue;
        gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.DepthComponent24, 1, 1, 0,
            PixelFormat.DepthComponent, PixelType.UnsignedInt, &far);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        EnableCompare(gl, tex);
        s_fallback.AddOrUpdate(gl, tex);
        return tex;
    }

    /// <summary>Bind <see cref="GetFallback"/> to <paramref name="unit"/>.</summary>
    public static void BindFallback(GL gl, int unit) => GetFallback(gl).Bind(TextureUnit.Texture0 + unit);

    sealed class SamplerHandle { public uint Id; }
    static readonly ConditionalWeakTable<GL, SamplerHandle> s_rawSampler = new();

    /// <summary>
    /// Sampler object (nearest, no compare) for legacy custom shaders that read the shadow map through a plain
    /// <c>sampler2D</c>. Bind with <c>glBindSampler(unit, id)</c> for the draw and unbind with 0 afterwards.
    /// </summary>
    public static uint GetRawDepthSampler(GL gl)
    {
        var h = s_rawSampler.GetOrCreateValue(gl);
        if (h.Id != 0) return h.Id;
        h.Id = gl.GenSampler();
        gl.SamplerParameter(h.Id, GLEnum.TextureMinFilter, (int)TextureMinFilter.Nearest);
        gl.SamplerParameter(h.Id, GLEnum.TextureMagFilter, (int)TextureMagFilter.Nearest);
        gl.SamplerParameter(h.Id, GLEnum.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.SamplerParameter(h.Id, GLEnum.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        gl.SamplerParameter(h.Id, GLEnum.TextureCompareMode, (int)GLEnum.None);
        return h.Id;
    }

    /// <summary>
    /// Shader filter mode for a light's <see cref="ShadowFilterMode"/>. <see cref="ShadowFilterMode.Auto"/> keeps
    /// the legacy 3×3 nearest compare in Gamma projects and uses bilinear PCF in Linear.
    /// </summary>
    public static int ResolveMode(ShadowFilterMode mode, bool linear) => mode switch
    {
        ShadowFilterMode.Hard => ModeHard,
        ShadowFilterMode.PCF => ModePcf,
        ShadowFilterMode.Soft => ModeSoft,
        _ => linear ? ModePcf : ModeHard,
    };

    /// <summary>Soft filter radius in shadow-map texels (cascade 0), clamped to a cost-safe range.</summary>
    public static float ClampSoftness(float texels) => float.IsFinite(texels) ? Math.Clamp(texels, 0.5f, 8f) : 2f;

    /// <summary>
    /// <c>uShadowParams</c>: x = filter mode, y = soft radius (texels), z = contact shadows (desktop only),
    /// w = contact shadow length (world units).
    /// </summary>
    public static SN.Vector4 BuildParams(Light? light, bool linear, bool isES)
    {
        var mode = light?.ShadowFilter ?? ShadowFilterMode.Auto;
        bool contact = light is { ContactShadows: true, CastShadows: true } && !isES;
        float length = light != null && float.IsFinite(light.ContactShadowLength) ? Math.Clamp(light.ContactShadowLength, 0.01f, 5f) : 0.35f;
        return new SN.Vector4(ResolveMode(mode, linear), ClampSoftness(light?.ShadowSoftness ?? 2f), contact ? 1f : 0f, length);
    }
}
