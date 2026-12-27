#nullable enable
using System;
using System.Runtime.CompilerServices;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// KHR_debug groups and object labels for GPU captures (RenderDoc, Nsight, PIX). Every call is a no-op unless
/// the context exposes the unsuffixed entry points: desktop GL 4.3+ or <c>GL_KHR_debug</c>, or GLES 3.2+.
/// GLES 3.0/3.1 (ANGLE on Xbox, older Android) only has the <c>...KHR</c> names and stays disabled.
/// </summary>
public static class GlDebug
{
    internal sealed class State { public bool Enabled; public int Depth; }

    static readonly ConditionalWeakTable<GL, State> s_states = new();

    static State Get(GL gl)
    {
        if (s_states.TryGetValue(gl, out var st)) return st;
        st = new State { Enabled = Probe(gl) };
        s_states.AddOrUpdate(gl, st);
        return st;
    }

    static bool Probe(GL gl)
    {
#if XBOX_UWP
        return false;
#else
        try
        {
            string ver = gl.GetStringS(StringName.Version) ?? "";
            bool es = ver.Contains("OpenGL ES", StringComparison.OrdinalIgnoreCase);
            int major = gl.GetInteger(GetPName.MajorVersion);
            int minor = gl.GetInteger(GetPName.MinorVersion);
            while (gl.GetError() != GLEnum.NoError) { }
            if (es) return major > 3 || (major == 3 && minor >= 2);
            if (major > 4 || (major == 4 && minor >= 3)) return true;
            int count = gl.GetInteger(GetPName.NumExtensions);
            for (int i = 0; i < count; i++)
            {
                if (string.Equals(gl.GetStringS(StringName.Extensions, (uint)i), "GL_KHR_debug", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
#endif
    }

    public static bool IsAvailable(GL gl) => Get(gl).Enabled;

    /// <summary>Open a debug group; dispose the result to close it.</summary>
    public static Scope Group(GL gl, string name)
    {
        var st = Get(gl);
        if (!st.Enabled) return default;
        try
        {
            gl.PushDebugGroup(DebugSource.DebugSourceApplication, 0, (uint)name.Length, name);
            st.Depth++;
            return new Scope(gl, st);
        }
        catch
        {
            st.Enabled = false;
            return default;
        }
    }

    /// <summary>Name a GL object (texture, framebuffer, program, buffer) in captures.</summary>
    public static void Label(GL gl, ObjectIdentifier type, uint handle, string? name)
    {
        if (handle == 0 || string.IsNullOrEmpty(name)) return;
        var st = Get(gl);
        if (!st.Enabled) return;
        // GL_MAX_LABEL_LENGTH is at least 256; longer labels raise GL_INVALID_VALUE.
        if (name.Length > 200) name = name[^200..];
        try
        {
            gl.ObjectLabel(type, handle, (uint)name.Length, name);
        }
        catch
        {
            st.Enabled = false;
        }
    }

    public readonly struct Scope : IDisposable
    {
        readonly GL? _gl;
        readonly State? _state;

        internal Scope(GL gl, State state)
        {
            _gl = gl;
            _state = state;
        }

        public void Dispose()
        {
            if (_gl == null || _state == null || _state.Depth <= 0) return;
            _state.Depth--;
            try { _gl.PopDebugGroup(); }
            catch { _state.Enabled = false; }
        }
    }
}
