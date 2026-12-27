#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Game_Engine.Core.Component;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// Per-GL-context cache of baked grading LUTs (<c>GL_TEXTURE_3D</c>, RGBA8, linear, clamp-to-edge).
/// Keeps a few entries so views with different volumes (Scene view + Game view) do not rebake every frame.
/// </summary>
public sealed class ColorGradingLutTexture : IDisposable
{
    const int MaxEntries = 4;

    sealed class Entry
    {
        public ColorGradingLutKey Key;
        public uint Handle;
        public long LastUse;
    }

    static readonly ConditionalWeakTable<GL, ColorGradingLutTexture> s_byContext = new();

    readonly GL _gl;
    readonly List<Entry> _entries = new(MaxEntries);
    long _useCounter;

    ColorGradingLutTexture(GL gl) => _gl = gl;

    public static ColorGradingLutTexture ForContext(GL gl)
    {
        lock (s_byContext)
            return s_byContext.GetValue(gl, g => new ColorGradingLutTexture(g));
    }

    /// <summary>Texture unit of <c>uGradingLutTex</c> in <c>PostProcess.frag</c>.</summary>
    public const int LutUnit = 4;

    /// <summary>
    /// Set the tone-curve variant, grading-LUT and dither uniforms of <c>PostProcess.frag</c>, baking and
    /// binding the LUT when <paramref name="settings"/> grade through it (<see cref="PostProcessSettings.UsesLutGrading"/>).
    /// </summary>
    public static void SetPostProcessUniforms(GL gl, ShaderProgram shader, PostProcessSettings? settings,
        bool linear, bool hdrInput, bool allowLut, bool dither)
    {
        shader.SetInt("uToneMapLinear", linear ? 1 : 0);
        shader.SetInt("uDither", dither ? 1 : 0);
        // Always assigned so the sampler3D never shares unit 0 with the sampler2D uScene.
        shader.SetTexture("uGradingLutTex", LutUnit);

        uint handle = 0;
        if (allowLut && settings != null && settings.ColorGradingEnabled && settings.UsesLutGrading(linear))
        {
            var userLut = settings.LutContribution > 0f ? CubeLutCache.Get(settings.LutPath) : null;
            var key = ColorGradingLutKey.FromSettings(settings, linear, hdrInput, userLut);
            var cache = ForContext(gl);
            handle = cache.GetOrBake(key);
            if (handle != 0) cache.Bind(handle, TextureUnit.Texture0 + LutUnit);
        }

        shader.SetInt("uGradingLut", handle != 0 ? 1 : 0);
        if (handle != 0)
        {
            shader.SetVector4("uGradingLutParams",
                ToneMappingMath.ShaperBias,
                ToneMappingMath.ShaperMinLog2,
                1f / (ToneMappingMath.ShaperMaxLog2 - ToneMappingMath.ShaperMinLog2),
                ColorGradingLut.Size);
        }
    }

    /// <summary>Number of LUTs baked since startup (all contexts); for tests and stats.</summary>
    public static int BakeCount { get; private set; }

    /// <summary>The texture for <paramref name="key"/>, baking and uploading it when not cached; 0 on failure.</summary>
    public uint GetOrBake(in ColorGradingLutKey key)
    {
        _useCounter++;
        foreach (var e in _entries)
        {
            if (e.Key == key)
            {
                e.LastUse = _useCounter;
                return e.Handle;
            }
        }

        byte[] data;
        try
        {
            data = ColorGradingLut.BakeRgba8(key);
        }
        catch (Exception ex)
        {
            Log.Warning($"[ColorGrading] LUT bake failed: {ex.Message}");
            return 0;
        }

        Entry target;
        if (_entries.Count < MaxEntries)
        {
            target = new Entry { Handle = _gl.GenTexture() };
            _entries.Add(target);
        }
        else
        {
            target = _entries[0];
            foreach (var e in _entries)
                if (e.LastUse < target.LastUse) target = e;
        }
        Upload(target.Handle, data, ColorGradingLut.Size);
        target.Key = key;
        target.LastUse = _useCounter;
        BakeCount++;
        return target.Handle;
    }

    unsafe void Upload(uint handle, byte[] data, int size)
    {
        _gl.BindTexture(TextureTarget.Texture3D, handle);
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
        fixed (byte* p = data)
        {
            _gl.TexImage3D(TextureTarget.Texture3D, 0, InternalFormat.Rgba8,
                (uint)size, (uint)size, (uint)size, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        }
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMaxLevel, 0);
        _gl.BindTexture(TextureTarget.Texture3D, 0);
    }

    /// <summary>Bind <paramref name="handle"/> as a 3D texture on <paramref name="unit"/>.</summary>
    public void Bind(uint handle, TextureUnit unit)
    {
        _gl.ActiveTexture(unit);
        _gl.BindTexture(TextureTarget.Texture3D, handle);
        _gl.ActiveTexture(TextureUnit.Texture0);
    }

    public void Dispose()
    {
        foreach (var e in _entries)
            if (e.Handle != 0) _gl.DeleteTexture(e.Handle);
        _entries.Clear();
        lock (s_byContext) s_byContext.Remove(_gl);
    }
}
