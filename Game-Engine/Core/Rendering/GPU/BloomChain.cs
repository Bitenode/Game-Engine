#nullable enable
using System;
using System.Diagnostics;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// Per-view mip-chain bloom (threshold + 13-tap downsample, tent upsample with additive blend) and
/// eye adaptation (log-average luminance via mipmaps, adapted exposure ping-ponged in 1×1 targets).
/// Uses <c>PostProcess/Bloom.frag.glsl</c> and <c>PostProcess/Exposure.frag.glsl</c>.
/// </summary>
public sealed class BloomChain : IDisposable
{
    public const int MaxLevels = 8;
    const int LumSize = 64;
    const int LumMaxLod = 6;

    readonly GL _gl;
    readonly GPUFramebuffer?[] _mips = new GPUFramebuffer?[MaxLevels];
    int _mipW, _mipH, _levels;
    GPUFramebuffer? _lum;
    readonly GPUFramebuffer?[] _exposure = new GPUFramebuffer?[2];
    int _exposureIndex;
    bool _exposureValid;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    double _lastExposureTime = -1;

    public BloomChain(GL gl) => _gl = gl;

    /// <summary>Number of mips actually used for <paramref name="iterations"/> at a scene size (half-res base, stops before 2px).</summary>
    public static int LevelCount(int width, int height, int iterations)
    {
        int wanted = Math.Clamp(iterations, 1, MaxLevels);
        int w = Math.Max(1, width / 2), h = Math.Max(1, height / 2);
        int levels = 1;
        while (levels < wanted && w / 2 >= 2 && h / 2 >= 2)
        {
            w /= 2;
            h /= 2;
            levels++;
        }
        return levels;
    }

    /// <summary>Per-frame blend factor toward the target exposure for an adaptation speed (1/s).</summary>
    public static float AdaptationRate(float speed, float dt)
        => speed <= 0f ? 1f : 1f - MathF.Exp(-MathF.Max(0f, dt) * speed);

    /// <summary>
    /// Build the bloom texture (half resolution) for <paramref name="scene"/>; returns null when the chain cannot run.
    /// Result is the sum of all levels, so callers scale it by <c>1 / levels</c> (see <paramref name="levelsUsed"/>).
    /// </summary>
    public GPUTexture? RenderBloom(ShaderProgram shader, FullscreenQuad quad, GPUTexture scene, int width, int height,
        float threshold, float knee, int iterations, out int levelsUsed)
    {
        levelsUsed = 0;
        if (width < 8 || height < 8) return null;
        int levels = LevelCount(width, height, iterations);
        EnsureMips(Math.Max(1, width / 2), Math.Max(1, height / 2), levels);

        _gl.Disable(EnableCap.DepthTest);
        _gl.Disable(EnableCap.CullFace);
        _gl.Disable(EnableCap.Blend);
        _gl.DepthMask(false);
        shader.Use();
        shader.SetTexture("uSource", 0);
        shader.SetFloat("uThreshold", MathF.Max(0f, threshold));
        shader.SetFloat("uKnee", MathF.Max(0.0001f, knee));

        for (int i = 0; i < levels; i++)
        {
            var target = _mips[i]!;
            target.Bind();
            GPUTexture src = i == 0 ? scene : _mips[i - 1]!.ColorTexture!;
            int sw = i == 0 ? width : _mips[i - 1]!.Width;
            int sh = i == 0 ? height : _mips[i - 1]!.Height;
            src.Bind(TextureUnit.Texture0);
            shader.SetVector2("uSourceTexel", 1f / sw, 1f / sh);
            shader.SetInt("uMode", i == 0 ? 0 : 1);
            quad.Draw();
        }

        _gl.Enable(EnableCap.Blend);
        _gl.BlendFunc(BlendingFactor.One, BlendingFactor.One);
        shader.SetInt("uMode", 2);
        for (int i = levels - 2; i >= 0; i--)
        {
            _mips[i]!.Bind();
            var src = _mips[i + 1]!;
            src.ColorTexture!.Bind(TextureUnit.Texture0);
            shader.SetVector2("uSourceTexel", 1f / src.Width, 1f / src.Height);
            quad.Draw();
        }
        _gl.Disable(EnableCap.Blend);
        _gl.DepthMask(true);

        levelsUsed = levels;
        return _mips[0]!.ColorTexture;
    }

    /// <summary>Update the adapted exposure from <paramref name="scene"/>; returns the 1×1 encoded exposure texture.</summary>
    public GPUTexture? UpdateExposure(ShaderProgram shader, FullscreenQuad quad, GPUTexture scene, int width, int height,
        float minExposure, float maxExposure, float key, float speedUp, float speedDown)
    {
        EnsureExposureTargets();
        if (_lum?.ColorTexture == null || _exposure[0]?.ColorTexture == null || _exposure[1]?.ColorTexture == null)
            return null;

        double now = _clock.Elapsed.TotalSeconds;
        float dt = _lastExposureTime < 0 ? 0f : (float)Math.Clamp(now - _lastExposureTime, 0.0, 0.25);
        _lastExposureTime = now;

        _gl.Disable(EnableCap.DepthTest);
        _gl.Disable(EnableCap.CullFace);
        _gl.Disable(EnableCap.Blend);
        _gl.DepthMask(false);
        shader.Use();
        shader.SetTexture("uSource", 0);
        shader.SetTexture("uPrevExposure", 1);

        _lum.Bind();
        scene.Bind(TextureUnit.Texture0);
        shader.SetInt("uMode", 0);
        shader.SetVector2("uSourceTexel", 1f / Math.Max(1, width), 1f / Math.Max(1, height));
        quad.Draw();

        int prev = _exposureIndex;
        int next = 1 - prev;
        _exposure[next]!.Bind();
        var lumTex = _lum.ColorTexture;
        lumTex.Bind(TextureUnit.Texture0);
        _gl.GenerateMipmap(TextureTarget.Texture2D);
        _exposure[prev]!.ColorTexture!.Bind(TextureUnit.Texture1);
        shader.SetInt("uMode", 1);
        shader.SetFloat("uLumLod", LumMaxLod);
        shader.SetInt("uHasPrev", _exposureValid ? 1 : 0);
        shader.SetFloat("uMinExposure", MathF.Max(0.001f, MathF.Min(minExposure, maxExposure)));
        shader.SetFloat("uMaxExposure", MathF.Max(0.001f, MathF.Max(minExposure, maxExposure)));
        shader.SetFloat("uKey", MathF.Max(0.001f, key));
        shader.SetFloat("uAdaptUp", _exposureValid ? AdaptationRate(speedUp, dt) : 1f);
        shader.SetFloat("uAdaptDown", _exposureValid ? AdaptationRate(speedDown, dt) : 1f);
        quad.Draw();
        _gl.DepthMask(true);

        _exposureIndex = next;
        _exposureValid = true;
        return _exposure[next]!.ColorTexture;
    }

    /// <summary>Forget the adapted exposure (next frame snaps to the target).</summary>
    public void ResetExposure() => _exposureValid = false;

    void EnsureMips(int baseW, int baseH, int levels)
    {
        if (baseW == _mipW && baseH == _mipH && levels <= _levels) return;
        for (int i = 0; i < MaxLevels; i++)
        {
            _mips[i]?.Dispose();
            _mips[i] = null;
        }
        int w = baseW, h = baseH;
        for (int i = 0; i < levels; i++)
        {
            var fbo = new GPUFramebuffer(_gl);
            fbo.SetupHdrColorDepth(Math.Max(1, w), Math.Max(1, h));
            SetLinearClamp(fbo.ColorTexture);
            _mips[i] = fbo;
            w /= 2;
            h /= 2;
        }
        _mipW = baseW;
        _mipH = baseH;
        _levels = levels;
    }

    void EnsureExposureTargets()
    {
        if (_lum != null) return;
        _lum = new GPUFramebuffer(_gl);
        _lum.SetupHdrColorDepth(LumSize, LumSize);
        if (_lum.ColorTexture != null)
        {
            _gl.BindTexture(TextureTarget.Texture2D, _lum.ColorTexture.Handle);
            _gl.GenerateMipmap(TextureTarget.Texture2D);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapNearest);
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        }
        for (int i = 0; i < 2; i++)
        {
            _exposure[i] = new GPUFramebuffer(_gl);
            _exposure[i]!.SetupHdrColorDepth(1, 1);
        }
        _exposureValid = false;
    }

    void SetLinearClamp(GPUTexture? tex)
    {
        if (tex == null) return;
        _gl.BindTexture(TextureTarget.Texture2D, tex.Handle);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
    }

    public void Dispose()
    {
        for (int i = 0; i < MaxLevels; i++)
        {
            _mips[i]?.Dispose();
            _mips[i] = null;
        }
        _lum?.Dispose();
        _lum = null;
        _exposure[0]?.Dispose();
        _exposure[1]?.Dispose();
        _exposure[0] = _exposure[1] = null;
        _mipW = _mipH = _levels = 0;
    }
}
