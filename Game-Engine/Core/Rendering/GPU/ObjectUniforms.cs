#nullable enable
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>std140 layout matching <c>Common/ObjectGlobals.glsl</c> (binding 5, 240 bytes).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct ObjectUboData
{
    public SN.Matrix4x4 Model;
    public SN.Matrix4x4 NormalMatrix;
    public SN.Matrix4x4 PrevModel;
    public SN.Vector4 Flags;     // instanced, hasBones, vegetation, rain
    public SN.Vector4 Weather;   // windStrength, wetness, snow, cloudiness
    public SN.Vector4 Weather2;  // sunIntensity, prevWindTime, 0, 0
}

/// <summary>Per-GL-context owner of the per-draw <c>ObjectGlobals</c> UBO (binding 5).</summary>
public sealed class ObjectUniforms : IDisposable
{
    public const uint BindingPoint = 5;
    public const int ExpectedUboSize = 240;

    static ObjectUniforms()
    {
        int size = Unsafe.SizeOf<ObjectUboData>();
        Debug.Assert(size == ExpectedUboSize,
            $"ObjectUboData std140 size mismatch: expected {ExpectedUboSize}, got {size}");
    }

    static readonly ConditionalWeakTable<GL, ObjectUniforms> s_byContext = new();
    static readonly object s_registryLock = new();

    readonly GL _gl;
    readonly UniformBuffer<ObjectUboData> _ubo;
    ObjectUboData _data;
    bool _disposed;

    ObjectUniforms(GL gl)
    {
        _gl = gl;
        _ubo = new UniformBuffer<ObjectUboData>(gl);
        _data = new ObjectUboData
        {
            Model = SN.Matrix4x4.Identity,
            NormalMatrix = SN.Matrix4x4.Identity,
            PrevModel = SN.Matrix4x4.Identity,
            Weather2 = new SN.Vector4(1f, 0f, 0f, 0f),
        };
        _ubo.Bind(BindingPoint);
        _ubo.Update(in _data);
    }

    public static ObjectUniforms GetOrCreate(GL gl)
    {
        lock (s_registryLock)
        {
            if (s_byContext.TryGetValue(gl, out var existing) && !existing._disposed)
                return existing;
            var created = new ObjectUniforms(gl);
            s_byContext.AddOrUpdate(gl, created);
            return created;
        }
    }

    public static ObjectUniforms ForContext(GL gl) => GetOrCreate(gl);

    public static void RemoveContext(GL gl)
    {
        ObjectUniforms? inst = null;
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

    public void Upload(in ObjectUboData data)
    {
        if (_disposed) return;
        _data = data;
        _ubo.Bind(BindingPoint);
        _ubo.Update(in _data);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ubo.Dispose();
    }
}

/// <summary>Packs and uploads per-draw object state for Standard / G-buffer programs.</summary>
public static class ObjectDraw
{
    public static ObjectUboData Pack(
        in SN.Matrix4x4 model,
        in SN.Matrix4x4 normalMatrix,
        in SN.Matrix4x4 prevModel,
        int instanced,
        int hasBones,
        int vegetation,
        float rain,
        float windStrength,
        float wetness,
        float snow,
        float cloudiness,
        float sunIntensity,
        float prevWindTime)
    {
        return new ObjectUboData
        {
            Model = model,
            NormalMatrix = normalMatrix,
            PrevModel = prevModel,
            Flags = new SN.Vector4(instanced, hasBones, vegetation, rain),
            Weather = new SN.Vector4(windStrength, wetness, snow, cloudiness),
            Weather2 = new SN.Vector4(sunIntensity, prevWindTime, 0f, 0f),
        };
    }

    public static void Upload(GL gl, ShaderProgram shader, StandardDrawLocations loc, in ObjectUboData data)
    {
        if (shader.HasObjectUniformBlock)
        {
            ObjectUniforms.ForContext(gl).Upload(in data);
            return;
        }

        shader.SetMatrix4(loc.Model, data.Model);
        shader.SetMatrix4(loc.NormalMatrix, data.NormalMatrix);
        shader.SetMatrix4("uPrevModel", data.PrevModel);
        shader.SetInt(loc.Instanced, (int)(data.Flags.X + 0.5f));
        shader.SetInt(loc.HasBones, (int)(data.Flags.Y + 0.5f));
        shader.SetInt(loc.IsVegetation, (int)(data.Flags.Z + 0.5f));
        shader.SetFloat(loc.Rain, data.Flags.W);
        shader.SetFloat(loc.WindStrength, data.Weather.X);
        shader.SetFloat(loc.Wetness, data.Weather.Y);
        shader.SetFloat(loc.Snow, data.Weather.Z);
        shader.SetFloat(loc.Cloudiness, data.Weather.W);
        shader.SetFloat(loc.SunIntensity, data.Weather2.X);
        shader.SetFloat("uPrevWindTime", data.Weather2.Y);
    }

    public static void Upload(GL gl, ShaderProgram shader, in ObjectUboData data)
    {
        if (shader.HasObjectUniformBlock)
        {
            ObjectUniforms.ForContext(gl).Upload(in data);
            return;
        }

        shader.SetMatrix4("uModel", data.Model);
        shader.SetMatrix4("uNormalMatrix", data.NormalMatrix);
        shader.SetMatrix4("uPrevModel", data.PrevModel);
        shader.SetInt("uInstanced", (int)(data.Flags.X + 0.5f));
        shader.SetInt("uHasBones", (int)(data.Flags.Y + 0.5f));
        shader.SetInt("uIsVegetation", (int)(data.Flags.Z + 0.5f));
        shader.SetFloat("uRain", data.Flags.W);
        shader.SetFloat("uWindStrength", data.Weather.X);
        shader.SetFloat("uWetness", data.Weather.Y);
        shader.SetFloat("uSnow", data.Weather.Z);
        shader.SetFloat("uCloudiness", data.Weather.W);
        shader.SetFloat("uSunIntensity", data.Weather2.X);
        shader.SetFloat("uPrevWindTime", data.Weather2.Y);
    }
}
