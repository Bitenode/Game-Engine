#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using Silk.NET.OpenGL;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// Compiles and links a GLSL vertex + fragment shader pair.
/// Caches uniform locations for efficient per-frame updates, automatically binds
/// standard UBO blocks (<c>FrameGlobals</c>, <c>LightingGlobals</c>, <c>BoneGlobals</c>, <c>MaterialGlobals</c>),
/// and tracks the currently bound program per <see cref="GL"/> context to skip redundant <c>glUseProgram</c> calls.
/// </summary>
public sealed class ShaderProgram : IDisposable
{
    private sealed class CurrentProgramBox
    {
        public uint Handle;
    }

    private static readonly ConditionalWeakTable<GL, CurrentProgramBox> s_boundPrograms = new();

    private readonly GL _gl;
    private readonly CurrentProgramBox _boundProgram;
    private bool _disposed;
    internal GL GL => _gl;
    public uint Handle { get; }
    public string? DebugLabel { get; }
    private readonly Dictionary<string, int> _uniformCache = new();

    /// <summary>True when this program declares the <c>FrameGlobals</c> UBO block (binding 0).</summary>
    public bool HasFrameUniformBlock { get; private set; }

    /// <summary>True when this program declares the <c>LightingGlobals</c> UBO block (binding 1).</summary>
    public bool HasLightingUniformBlock { get; private set; }

    /// <summary>True when this program declares the <c>BoneGlobals</c> UBO block (binding 2).</summary>
    public bool HasBoneUniformBlock { get; private set; }

    /// <summary>True when this program declares the <c>MaterialGlobals</c> UBO block (binding 4).</summary>
    public bool HasMaterialUniformBlock { get; private set; }

    /// <summary>True when this program declares the <c>ObjectGlobals</c> UBO block (binding 5).</summary>
    public bool HasObjectUniformBlock { get; private set; }

    /// <summary>
    /// Notify the per-context program tracker that raw <c>glUseProgram(0)</c> (or external GL code
    /// such as Avalonia's compositor) unbound the active program.
    /// </summary>
    public static void NotifyProgramUnbound(GL gl)
    {
        if (s_boundPrograms.TryGetValue(gl, out var box))
            box.Handle = 0;
    }

    /// <summary>
    /// Folder for linked program binaries, or null to always compile from source. On ANGLE every
    /// link runs the HLSL compiler, which took about 37 s for the player's shader set, so the
    /// Xbox host points this at its local cache folder. A binary the driver rejects is recompiled.
    /// </summary>
    public static string? BinaryCacheDirectory { get; set; }

    /// <summary>
    /// Prefix of every cached binary file name, also hashed into the key. Bump it when shader sources or the
    /// G-buffer layout change in ways the source hash might not capture; files with another prefix are deleted.
    /// </summary>
    internal const string BinaryCacheVersion = "v4";

    static string? s_driverTag;
    static string? s_angleStamp;
    static string? s_cleanedCacheDirectory;

    public ShaderProgram(GL gl, string vertexSource, string fragmentSource)
        : this(gl, vertexSource, fragmentSource, null, null, null)
    {
    }

    public ShaderProgram(
        GL gl,
        string vertexSource,
        string fragmentSource,
        ShaderSourceMap? vertexSourceMap,
        ShaderSourceMap? fragmentSourceMap,
        string? debugLabel = null)
    {
        _gl = gl;
        _boundProgram = s_boundPrograms.GetOrCreateValue(gl);
        DebugLabel = debugLabel;

        string? cachePath = BinaryCachePath(gl, vertexSource, fragmentSource);
        if (cachePath != null && TryLoadBinary(gl, cachePath, out uint cached))
        {
            Handle = cached;
            BindStandardUniformBlocks();
            GlDebug.Label(_gl, ObjectIdentifier.Program, Handle, DebugLabel);
            return;
        }

        uint vert = CompileShader(ShaderType.VertexShader, vertexSource, vertexSourceMap);
        uint frag;
        try
        {
            frag = CompileShader(ShaderType.FragmentShader, fragmentSource, fragmentSourceMap);
        }
        catch
        {
            _gl.DeleteShader(vert);
            throw;
        }

        Handle = _gl.CreateProgram();
        _gl.AttachShader(Handle, vert);
        _gl.AttachShader(Handle, frag);
        _gl.LinkProgram(Handle);

        _gl.GetProgram(Handle, ProgramPropertyARB.LinkStatus, out int status);
        if (status == 0)
        {
            string log = _gl.GetProgramInfoLog(Handle);
            _gl.DeleteProgram(Handle);
            _gl.DeleteShader(vert);
            _gl.DeleteShader(frag);
            string tag = string.IsNullOrEmpty(DebugLabel) ? "" : $" [{DebugLabel}]";
            throw new Exception($"Shader link error{tag}: {log}");
        }

        _gl.DetachShader(Handle, vert);
        _gl.DetachShader(Handle, frag);
        _gl.DeleteShader(vert);
        _gl.DeleteShader(frag);

        BindStandardUniformBlocks();
        GlDebug.Label(_gl, ObjectIdentifier.Program, Handle, DebugLabel);

        if (cachePath != null)
            TrySaveBinary(cachePath);
    }

    /// <summary>Wraps an already linked (or binary-loaded) program and runs the same post-link work as the public constructor.</summary>
    private ShaderProgram(GL gl, uint linkedHandle, string? debugLabel, string? saveBinaryPath)
    {
        _gl = gl;
        _boundProgram = s_boundPrograms.GetOrCreateValue(gl);
        DebugLabel = debugLabel;
        Handle = linkedHandle;

        BindStandardUniformBlocks();
        GlDebug.Label(_gl, ObjectIdentifier.Program, Handle, DebugLabel);

        if (saveBinaryPath != null)
            TrySaveBinary(saveBinaryPath);
    }

    /// <summary>
    /// A program whose compile and link were issued without querying status, so a driver with
    /// <c>KHR_parallel_shader_compile</c> can work on it in the background. Finish it on the GL thread.
    /// </summary>
    internal sealed class PendingProgram
    {
        readonly GL _gl;
        readonly string? _label;
        readonly string? _cachePath;
        readonly ShaderSourceMap? _vertMap;
        readonly ShaderSourceMap? _fragMap;
        uint _program;
        uint _vert;
        uint _frag;
        ShaderProgram? _completed;
        bool _done;

        internal PendingProgram(GL gl, ShaderProgram completed)
        {
            _gl = gl;
            _completed = completed;
            _label = completed.DebugLabel;
        }

        internal PendingProgram(GL gl, uint program, uint vert, uint frag, string? cachePath,
            ShaderSourceMap? vertMap, ShaderSourceMap? fragMap, string? label)
        {
            _gl = gl;
            _program = program;
            _vert = vert;
            _frag = frag;
            _cachePath = cachePath;
            _vertMap = vertMap;
            _fragMap = fragMap;
            _label = label;
        }

        /// <summary>
        /// True once <see cref="Finish"/> will not block: always without parallel compile (the work then happens
        /// in <see cref="Finish"/>), otherwise when <c>GL_COMPLETION_STATUS_KHR</c> reports the link finished.
        /// </summary>
        internal bool IsComplete(bool parallelCompile)
        {
            if (_done || _completed != null || !parallelCompile) return true;
            try
            {
                _gl.GetProgram(_program, (ProgramPropertyARB)ShaderParallelCompile.CompletionStatus, out int complete);
                return complete != 0;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>Query link status and build the <see cref="ShaderProgram"/>; throws with the same messages as the constructor.</summary>
        internal ShaderProgram Finish()
        {
            if (_completed != null)
            {
                _done = true;
                return _completed;
            }
            if (_done) throw new InvalidOperationException("Pending shader program was already finished or abandoned.");
            _done = true;

            string tag = string.IsNullOrEmpty(_label) ? "" : $" [{_label}]";
            _gl.GetProgram(_program, ProgramPropertyARB.LinkStatus, out int status);
            if (status == 0)
            {
                string message;
                if (ShaderCompiled(_vert, ShaderType.VertexShader, _vertMap, tag, out message)
                    && ShaderCompiled(_frag, ShaderType.FragmentShader, _fragMap, tag, out message))
                    message = $"Shader link error{tag}: {_gl.GetProgramInfoLog(_program)}";
                DeleteObjects();
                throw new Exception(message);
            }

            _gl.DetachShader(_program, _vert);
            _gl.DetachShader(_program, _frag);
            _gl.DeleteShader(_vert);
            _gl.DeleteShader(_frag);
            _vert = 0;
            _frag = 0;
            uint handle = _program;
            _program = 0;
            _completed = new ShaderProgram(_gl, handle, _label, _cachePath);
            return _completed;
        }

        /// <summary>Delete GL objects of an unfinished program (library disposal).</summary>
        internal void Abandon()
        {
            if (_done) return;
            _done = true;
            if (_completed != null)
            {
                _completed.Dispose();
                _completed = null;
                return;
            }
            try { DeleteObjects(); } catch { }
        }

        bool ShaderCompiled(uint shader, ShaderType type, ShaderSourceMap? map, string tag, out string message)
        {
            _gl.GetShader(shader, ShaderParameterName.CompileStatus, out int ok);
            if (ok != 0)
            {
                message = string.Empty;
                return true;
            }
            string log = _gl.GetShaderInfoLog(shader);
            if (map != null) log = map.FormatErrorLog(log);
            message = $"Shader compile error ({type}){tag}: {log}";
            return false;
        }

        void DeleteObjects()
        {
            if (_program != 0) _gl.DeleteProgram(_program);
            if (_vert != 0) _gl.DeleteShader(_vert);
            if (_frag != 0) _gl.DeleteShader(_frag);
            _program = _vert = _frag = 0;
        }
    }

    /// <summary>
    /// Issue compile + link for a program without querying any status (first phase of prewarm).
    /// A binary-cache hit completes immediately. Must run on the thread that owns <paramref name="gl"/>.
    /// </summary>
    internal static PendingProgram BeginCompile(
        GL gl,
        string vertexSource,
        string fragmentSource,
        ShaderSourceMap? vertexSourceMap,
        ShaderSourceMap? fragmentSourceMap,
        string? debugLabel)
    {
        string? cachePath = BinaryCachePath(gl, vertexSource, fragmentSource);
        if (cachePath != null && TryLoadBinary(gl, cachePath, out uint cached))
            return new PendingProgram(gl, new ShaderProgram(gl, cached, debugLabel, null));

        uint vert = gl.CreateShader(ShaderType.VertexShader);
        gl.ShaderSource(vert, vertexSource);
        gl.CompileShader(vert);
        uint frag = gl.CreateShader(ShaderType.FragmentShader);
        gl.ShaderSource(frag, fragmentSource);
        gl.CompileShader(frag);

        uint program = gl.CreateProgram();
        gl.AttachShader(program, vert);
        gl.AttachShader(program, frag);
        gl.LinkProgram(program);

        return new PendingProgram(gl, program, vert, frag, cachePath, vertexSourceMap, fragmentSourceMap, debugLabel);
    }

    /// <summary>
    /// Bind standard std140 UBO blocks by name for OpenGL 3.3 Core &amp; OpenGL ES 3.0 compatibility
    /// (<c>layout(std140, binding = N)</c> is invalid in GLSL 330 core / 300 es).
    /// Must be called after BOTH fresh linking and <c>glProgramBinary</c> loading.
    /// </summary>
    private void BindStandardUniformBlocks()
    {
        const uint InvalidIndex = 0xFFFFFFFFu;

        uint frameIdx = _gl.GetUniformBlockIndex(Handle, "FrameGlobals");
        if (frameIdx != InvalidIndex)
        {
            _gl.UniformBlockBinding(Handle, frameIdx, GlobalUniforms.FrameBindingPoint);
            HasFrameUniformBlock = true;
        }

        uint lightIdx = _gl.GetUniformBlockIndex(Handle, "LightingGlobals");
        if (lightIdx != InvalidIndex)
        {
            _gl.UniformBlockBinding(Handle, lightIdx, GlobalUniforms.LightingBindingPoint);
            HasLightingUniformBlock = true;
        }

        uint boneIdx = _gl.GetUniformBlockIndex(Handle, "BoneGlobals");
        if (boneIdx != InvalidIndex)
        {
            _gl.UniformBlockBinding(Handle, boneIdx, GlobalUniforms.BoneBindingPoint);
            HasBoneUniformBlock = true;
        }

        uint matIdx = _gl.GetUniformBlockIndex(Handle, "MaterialGlobals");
        if (matIdx != InvalidIndex)
        {
            _gl.UniformBlockBinding(Handle, matIdx, MaterialUniforms.BindingPoint);
            HasMaterialUniformBlock = true;
        }

        uint objIdx = _gl.GetUniformBlockIndex(Handle, "ObjectGlobals");
        if (objIdx != InvalidIndex)
        {
            _gl.UniformBlockBinding(Handle, objIdx, ObjectUniforms.BindingPoint);
            HasObjectUniformBlock = true;
        }

        AssignDefaultShadowSamplerUnits();
    }

    static readonly string[] s_shadowSamplerNames = { "uShadowMap", "uShadowMapC1", "uShadowMapC2", "uShadowMapC3", "uLocalShadowAtlas" };
    static readonly int[] s_shadowSamplerUnits = { 7, 8, 9, 10, 13 };

    /// <summary>
    /// Shadow samplers are <c>sampler2DShadow</c>; left at the default unit 0 they would share a unit with a
    /// <c>sampler2D</c> and fail draw validation. Park them on the engine's shadow units until a pass binds them.
    /// </summary>
    void AssignDefaultShadowSamplerUnits()
    {
        int prev = -1;
        for (int i = 0; i < s_shadowSamplerNames.Length; i++)
        {
            int loc = _gl.GetUniformLocation(Handle, s_shadowSamplerNames[i]);
            if (loc < 0) continue;
            if (prev < 0)
            {
                _gl.GetInteger(GetPName.CurrentProgram, out prev);
                _gl.UseProgram(Handle);
            }
            _gl.Uniform1(loc, s_shadowSamplerUnits[i]);
        }
        if (prev >= 0) _gl.UseProgram((uint)prev);
    }

    static string? BinaryCachePath(GL gl, string vertexSource, string fragmentSource)
    {
        var dir = BinaryCacheDirectory;
        if (string.IsNullOrEmpty(dir)) return null;
        try
        {
            // A binary is only valid for the driver that produced it. Debug and release
            // ANGLE report the same GL_VERSION / RENDERER, so the on-disk libGLESv2
            // stamp must be part of the key — otherwise a DLL swap reuses bad binaries
            // and DrawElements can AV (ExecutionEngineException).
            // The preprocessed sources already carry the variant #defines and platform preamble.
            s_driverTag ??= (gl.GetStringS(StringName.Renderer) ?? "") + "|" + (gl.GetStringS(StringName.Version) ?? "");
            s_angleStamp ??= AngleModuleStamp();
            DeleteStaleBinaries(dir);
            var bytes = System.Text.Encoding.UTF8.GetBytes(
                BinaryCacheVersion + "\0" + s_driverTag + "\0" + s_angleStamp + "\0" + vertexSource + "\0" + fragmentSource);
            var hash = System.Security.Cryptography.SHA256.HashData(bytes);
            return Path.Combine(dir, BinaryCacheVersion + "_" + Convert.ToHexString(hash, 0, 16) + ".glbin");
        }
        catch { return null; }
    }

    /// <summary>Once per folder and process, delete binaries written under another <see cref="BinaryCacheVersion"/>.</summary>
    static void DeleteStaleBinaries(string dir)
    {
        if (string.Equals(s_cleanedCacheDirectory, dir, StringComparison.OrdinalIgnoreCase)) return;
        s_cleanedCacheDirectory = dir;
        try
        {
            if (!System.IO.Directory.Exists(dir)) return;
            string prefix = BinaryCacheVersion + "_";
            foreach (var file in System.IO.Directory.EnumerateFiles(dir, "*.glbin*"))
            {
                string name = Path.GetFileName(file);
                bool binary = name.EndsWith(".glbin", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".glbin.tmp", StringComparison.OrdinalIgnoreCase);
                if (!binary || name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                try { System.IO.File.Delete(file); } catch { }
            }
        }
        catch
        {
            // Stale files only cost disk space.
        }
    }

    static string AngleModuleStamp()
    {
        try
        {
            foreach (ProcessModule module in Process.GetCurrentProcess().Modules)
            {
                if (!module.ModuleName.Equals("libGLESv2.dll", StringComparison.OrdinalIgnoreCase))
                    continue;
                long length = 0;
                long ticks = 0;
                try
                {
                    var info = new FileInfo(module.FileName);
                    length = info.Length;
                    ticks = info.LastWriteTimeUtc.Ticks;
                }
                catch { }
                return length.ToString() + "|" + ticks.ToString();
            }
        }
        catch { }
        return "unknown";
    }

    static unsafe bool TryLoadBinary(GL gl, string path, out uint program)
    {
        program = 0;
        try
        {
            if (!System.IO.File.Exists(path)) return false;
            var data = System.IO.File.ReadAllBytes(path);
            if (data.Length <= 4) return false;
            var format = (GLEnum)BitConverter.ToUInt32(data, 0);

            while (gl.GetError() != GLEnum.NoError) { }
            uint p = gl.CreateProgram();
            fixed (byte* ptr = &data[4])
                gl.ProgramBinary(p, format, ptr, (uint)(data.Length - 4));
            gl.GetProgram(p, ProgramPropertyARB.LinkStatus, out int status);
            if (status == 0 || gl.GetError() != GLEnum.NoError)
            {
                gl.DeleteProgram(p);
                try { System.IO.File.Delete(path); } catch { }
                return false;
            }
            program = p;
            return true;
        }
        catch
        {
            return false;
        }
    }

    unsafe void TrySaveBinary(string path)
    {
        try
        {
            while (_gl.GetError() != GLEnum.NoError) { }
            _gl.GetProgram(Handle, (ProgramPropertyARB)0x8741 /* GL_PROGRAM_BINARY_LENGTH */, out int length);
            if (length <= 0) return;
            var data = new byte[length + 4];
            uint written = 0;
            GLEnum format = 0;
            fixed (byte* ptr = &data[4])
                _gl.GetProgramBinary(Handle, (uint)length, &written, &format, ptr);
            if (written == 0 || _gl.GetError() != GLEnum.NoError) return;
            BitConverter.TryWriteBytes(new Span<byte>(data, 0, 4), (uint)format);

            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            using (var fs = System.IO.File.Create(tmp))
                fs.Write(data, 0, (int)written + 4);
            System.IO.File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // The cache is an optimization. A failed write only costs the next launch a recompile.
        }
    }

    public void Use()
    {
        if (_boundProgram.Handle == Handle) return;
        _gl.UseProgram(Handle);
        _boundProgram.Handle = Handle;
    }

    public int GetUniformLocation(string name)
    {
        if (_uniformCache.TryGetValue(name, out int loc))
            return loc;
        loc = _gl.GetUniformLocation(Handle, name);
        _uniformCache[name] = loc;
        return loc;
    }

    public void SetInt(string name, int value) => SetInt(GetUniformLocation(name), value);

    public void SetInt(int loc, int value)
    {
        if (loc >= 0) _gl.Uniform1(loc, value);
    }

    public void SetFloat(string name, float value) => SetFloat(GetUniformLocation(name), value);

    public void SetFloat(int loc, float value)
    {
        if (loc >= 0) _gl.Uniform1(loc, value);
    }

    public void SetVector3(string name, SN.Vector3 value) => SetVector3(GetUniformLocation(name), value);

    public void SetVector3(int loc, SN.Vector3 value)
    {
        if (loc >= 0) _gl.Uniform3(loc, value.X, value.Y, value.Z);
    }

    public void SetVector2(string name, float x, float y) => SetVector2(GetUniformLocation(name), x, y);

    public void SetVector2(int loc, float x, float y)
    {
        if (loc >= 0) _gl.Uniform2(loc, x, y);
    }

    public void SetVector4(string name, float x, float y, float z, float w)
        => SetVector4(GetUniformLocation(name), x, y, z, w);

    public void SetVector4(int loc, float x, float y, float z, float w)
    {
        if (loc >= 0) _gl.Uniform4(loc, x, y, z, w);
    }

    public void SetMatrix4(string name, in SN.Matrix4x4 mat) => SetMatrix4(GetUniformLocation(name), in mat);

    public unsafe void SetMatrix4(int loc, in SN.Matrix4x4 mat)
    {
        if (loc < 0) return;
        // System.Numerics.Matrix4x4 is row-major; passing with transpose=false
        // makes GL read the data as column-major, which effectively gives us
        // the transposed matrix. GLSL's mat * vec then matches System.Numerics' vec * mat.
        // NOTE: transpose=true is INVALID on OpenGL ES and would silently fail.
        fixed (SN.Matrix4x4* ptr = &mat)
        {
            _gl.UniformMatrix4(loc, 1, false, (float*)ptr);
        }
    }

    public unsafe void SetMatrix4Array(string name, ReadOnlySpan<SN.Matrix4x4> matrices)
    {
        int loc = GetUniformLocation(name);
        if (loc >= 0) SetMatrix4Array(loc, matrices);
    }

    public unsafe void SetMatrix4Array(int loc, ReadOnlySpan<SN.Matrix4x4> matrices)
    {
        if (loc < 0 || matrices.IsEmpty) return;
        fixed (SN.Matrix4x4* ptr = matrices)
        {
            _gl.UniformMatrix4(loc, (uint)matrices.Length, false, (float*)ptr);
        }
    }

    public unsafe void SetVector4Array(string name, ReadOnlySpan<SN.Vector4> values)
    {
        int loc = GetUniformLocation(name);
        if (loc < 0 || values.IsEmpty) return;
        fixed (SN.Vector4* ptr = values)
        {
            _gl.Uniform4(loc, (uint)values.Length, (float*)ptr);
        }
    }

    public void SetTexture(string name, int unit) => SetTexture(GetUniformLocation(name), unit);

    public void SetTexture(int loc, int unit)
    {
        if (loc >= 0) _gl.Uniform1(loc, unit);
    }

    private uint CompileShader(ShaderType type, string source, ShaderSourceMap? sourceMap)
    {
        uint shader = _gl.CreateShader(type);
        _gl.ShaderSource(shader, source);
        _gl.CompileShader(shader);

        _gl.GetShader(shader, ShaderParameterName.CompileStatus, out int status);
        if (status == 0)
        {
            string log = _gl.GetShaderInfoLog(shader);
            _gl.DeleteShader(shader);
            if (sourceMap != null)
                log = sourceMap.FormatErrorLog(log);
            string tag = string.IsNullOrEmpty(DebugLabel) ? "" : $" [{DebugLabel}]";
            throw new Exception($"Shader compile error ({type}){tag}: {log}");
        }
        return shader;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_boundProgram.Handle == Handle)
            _boundProgram.Handle = 0;
        if (Handle != 0)
            _gl.DeleteProgram(Handle);
    }
}
