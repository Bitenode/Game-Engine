#nullable enable
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// std140 layout matching <c>Common/MaterialGlobals.glsl</c> (binding 4, 96 bytes).
/// Every member is a 16-byte <c>vec4</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct MaterialUboData
{
    public SN.Vector4 BaseColor;
    public SN.Vector4 Pbr;       // roughness, metallic, alphaCutoff, lumaClip
    public SN.Vector4 Flags0;    // transparent, doubleSided, hasAlbedo, hasOpacity
    public SN.Vector4 Flags1;    // hasNormal, normalStrength, hasSpec, hasMetal
    public SN.Vector4 Flags2;    // hasRough, hasAO, hasEmissive, noReceiveShadows
    public SN.Vector4 Emissive;  // rgb + intensity
}

/// <summary>
/// Per-GL-context owner of the per-draw <c>MaterialGlobals</c> UBO (binding 4).
/// </summary>
public sealed class MaterialUniforms : IDisposable
{
    public const uint BindingPoint = 4;
    public const int ExpectedUboSize = 96;

    static MaterialUniforms()
    {
        int size = Unsafe.SizeOf<MaterialUboData>();
        Debug.Assert(size == ExpectedUboSize,
            $"MaterialUboData std140 size mismatch: expected {ExpectedUboSize}, got {size}");
    }

    private static readonly ConditionalWeakTable<GL, MaterialUniforms> s_byContext = new();
    private static readonly object s_registryLock = new();

    private readonly GL _gl;
    private readonly UniformBuffer<MaterialUboData> _ubo;
    private MaterialUboData _data;
    private bool _disposed;

    private MaterialUniforms(GL gl)
    {
        _gl = gl;
        _ubo = new UniformBuffer<MaterialUboData>(gl);
        _data = new MaterialUboData
        {
            BaseColor = SN.Vector4.One,
            Pbr = new SN.Vector4(0.5f, 0f, 0f, 0f),
            Flags1 = new SN.Vector4(0f, 1f, 0f, 0f),
        };
        _ubo.Bind(BindingPoint);
        _ubo.Update(in _data);
    }

    public static MaterialUniforms GetOrCreate(GL gl)
    {
        lock (s_registryLock)
        {
            if (s_byContext.TryGetValue(gl, out var existing) && !existing._disposed)
                return existing;
            var created = new MaterialUniforms(gl);
            s_byContext.AddOrUpdate(gl, created);
            return created;
        }
    }

    public static MaterialUniforms ForContext(GL gl) => GetOrCreate(gl);

    public static void RemoveContext(GL gl)
    {
        MaterialUniforms? inst = null;
        lock (s_registryLock)
        {
            if (s_byContext.TryGetValue(gl, out var existing))
            {
                s_byContext.Remove(gl);
                inst = existing;
            }
        }
        inst?.Dispose();
    }

    /// <summary>Upload per-draw material data. Safe to call every draw; the buffer is small.</summary>
    public void Upload(in MaterialUboData data)
    {
        if (_disposed) return;
        _data = data;
        _ubo.Bind(BindingPoint);
        _ubo.Update(in _data);
    }

    public void Bind()
    {
        if (_disposed) return;
        _ubo.Bind(BindingPoint);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ubo.Dispose();
    }
}
