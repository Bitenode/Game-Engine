#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Silk.NET.OpenGL;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// <c>GL_KHR_parallel_shader_compile</c> / <c>GL_ARB_parallel_shader_compile</c> support, probed once per context.
/// When present, <c>glMaxShaderCompilerThreadsKHR(0xFFFFFFFF)</c> lets the driver pick its thread count and
/// <see cref="CompletionStatus"/> can be polled without blocking. Absence (or any failure) is harmless.
/// </summary>
public static class ShaderParallelCompile
{
    /// <summary><c>GL_COMPLETION_STATUS_KHR</c>, valid for <c>glGetShaderiv</c> and <c>glGetProgramiv</c>.</summary>
    public const int CompletionStatus = 0x91B1;

    sealed class State
    {
        public bool Supported;
        public string? Extension;
    }

    static readonly ConditionalWeakTable<GL, State> s_states = new();

    /// <summary>Set false before a context's first shader compile to keep the extension unused on it.</summary>
    public static bool Enabled { get; set; } = true;

    public static bool IsSupported(GL gl) => Enabled && Get(gl).Supported;

    /// <summary>The detected extension name, or null.</summary>
    public static string? ExtensionName(GL gl) => Get(gl).Extension;

    /// <summary>Probe the extension and set the compiler thread count. Cheap after the first call per context.</summary>
    public static void EnsureInitialized(GL gl) => Get(gl);

    static State Get(GL gl)
    {
        if (s_states.TryGetValue(gl, out var st)) return st;
        st = Enabled ? Probe(gl) : new State();
        s_states.AddOrUpdate(gl, st);
        return st;
    }

    static unsafe State Probe(GL gl)
    {
        var st = new State();
        try
        {
            bool khr = false, arb = false;
            int count = gl.GetInteger(GetPName.NumExtensions);
            for (int i = 0; i < count; i++)
            {
                string? e = gl.GetStringS(StringName.Extensions, (uint)i);
                if (string.Equals(e, "GL_KHR_parallel_shader_compile", StringComparison.Ordinal)) khr = true;
                else if (string.Equals(e, "GL_ARB_parallel_shader_compile", StringComparison.Ordinal)) arb = true;
            }
            DrainErrors(gl);
            if (!khr && !arb) return st;

            st.Supported = true;
            st.Extension = khr ? "GL_KHR_parallel_shader_compile" : "GL_ARB_parallel_shader_compile";

            string fn = khr ? "glMaxShaderCompilerThreadsKHR" : "glMaxShaderCompilerThreadsARB";
            if (gl.Context.TryGetProcAddress(fn, out nint addr, null) && IsUsableProc(addr))
            {
                // APIENTRY is __stdcall on Win32 x86, the platform default for unmanaged calls there; x64/arm64 have one convention.
                ((delegate* unmanaged<uint, void>)addr)(0xFFFFFFFFu);
                DrainErrors(gl);
            }
            Log.Info($"[ShaderLibrary] {st.Extension} available; programs compile in the background.");
        }
        catch
        {
            try { DrainErrors(gl); } catch { }
        }
        return st;
    }

    // WGL can return small sentinel values instead of null for unsupported entry points.
    static bool IsUsableProc(nint addr) => addr != 0 && addr != 1 && addr != 2 && addr != 3 && addr != -1;

    static void DrainErrors(GL gl)
    {
        for (int i = 0; i < 16 && gl.GetError() != GLEnum.NoError; i++) { }
    }
}

/// <summary>One built-in program variant to prewarm.</summary>
public readonly record struct ShaderPrewarmRequest(string VertPath, string FragPath, ShaderVariantKey? Variant = null);

/// <summary>One custom <c>.shader</c> pass to prewarm.</summary>
public readonly record struct CustomShaderPrewarmRequest(string AbsolutePath, ShaderPassType Pass);

public sealed partial class ShaderLibrary
{
    /// <summary>Programs compiling concurrently when the driver has parallel shader compile.</summary>
    public const int MaxPrewarmInFlight = 32;

    private sealed class PrewarmJob
    {
        public PrewarmJob(BuiltinKey key, ShaderEntry entry)
        {
            Builtin = key;
            Entry = entry;
        }

        public PrewarmJob(CustomKey key, ShaderEntry entry)
        {
            Custom = key;
            Entry = entry;
            IsCustom = true;
        }

        public readonly BuiltinKey Builtin;
        public readonly CustomKey Custom;
        public readonly bool IsCustom;
        public readonly ShaderEntry Entry;
        public long TargetVersion;
        public HashSet<string>? Dependencies;
        public ParsedShaderFile? ParsedMeta;
        public ShaderProgram.PendingProgram? Pending;
    }

    private readonly Queue<PrewarmJob> _prewarmQueue = new();
    private readonly List<PrewarmJob> _prewarmInFlight = new();
    private readonly Dictionary<BuiltinKey, PrewarmJob> _prewarmByKey = new();
    private readonly Dictionary<CustomKey, PrewarmJob> _prewarmCustomByKey = new();

    /// <summary>Scheduled programs not yet finished (queued or compiling).</summary>
    public int PrewarmPendingCount => _prewarmQueue.Count + _prewarmInFlight.Count;

    public bool IsPrewarmComplete => PrewarmPendingCount == 0;

    /// <summary>Programs compiled by prewarm and inserted into the built-in cache.</summary>
    public int PrewarmCompletedCount { get; private set; }

    /// <summary>Programs whose prewarm failed; <see cref="GetBuiltin"/> recompiles and reports them as usual.</summary>
    public int PrewarmFailedCount { get; private set; }

    /// <summary>
    /// Queue built-in program variants for background compilation. Already compiled (or previously failed)
    /// variants and duplicates are skipped. Returns how many were queued. Call on the GL thread; nothing is
    /// compiled until <see cref="PumpPrewarm"/>.
    /// </summary>
    public int BeginPrewarm(IEnumerable<ShaderPrewarmRequest> programs)
    {
        if (_disposed || programs == null) return 0;
        int queued = 0;
        foreach (var r in programs)
        {
            if (string.IsNullOrWhiteSpace(r.VertPath) || string.IsNullOrWhiteSpace(r.FragPath)) continue;
            var key = new BuiltinKey(
                ShaderPreprocessor.NormalizeLogicalPath(r.VertPath),
                ShaderPreprocessor.NormalizeLogicalPath(r.FragPath),
                r.Variant ?? ShaderVariantKey.Empty);
            if (_prewarmByKey.ContainsKey(key)) continue;

            ShaderEntry entry;
            lock (_entryLock)
            {
                if (!_builtins.TryGetValue(key, out entry!))
                {
                    entry = new ShaderEntry();
                    entry.Dependencies.Add(key.VertPath);
                    entry.Dependencies.Add(key.FragPath);
                    _builtins[key] = entry;
                }
            }
            // Compiled programs are left to hot-reload; a clean entry without a program already failed once.
            if (entry.Program != null || !entry.IsDirty) continue;

            var job = new PrewarmJob(key, entry);
            _prewarmByKey[key] = job;
            _prewarmQueue.Enqueue(job);
            queued++;
        }
        return queued;
    }

    /// <inheritdoc cref="BeginPrewarm(IEnumerable{ShaderPrewarmRequest})"/>
    public int BeginPrewarm(IEnumerable<(string Vert, string Frag, ShaderVariantKey? Variant)> programs)
        => programs == null ? 0 : BeginPrewarm(programs.Select(p => new ShaderPrewarmRequest(p.Vert, p.Frag, p.Variant)));

    /// <summary>
    /// Queue custom <c>.shader</c> passes for background compilation. Already compiled (or previously failed)
    /// programs and duplicates are skipped. Does not compile unused keyword variants.
    /// </summary>
    public int BeginPrewarmCustom(IEnumerable<CustomShaderPrewarmRequest> programs)
    {
        if (_disposed || programs == null) return 0;
        int queued = 0;
        foreach (var r in programs)
        {
            if (string.IsNullOrWhiteSpace(r.AbsolutePath)) continue;
            string fullPath;
            try { fullPath = Path.GetFullPath(r.AbsolutePath); }
            catch { fullPath = r.AbsolutePath; }

            var key = new CustomKey(fullPath, r.Pass, ShaderVariantKey.Empty);
            if (_prewarmCustomByKey.ContainsKey(key)) continue;

            ShaderEntry entry;
            lock (_entryLock)
            {
                if (!_customs.TryGetValue(key, out entry!))
                {
                    entry = new ShaderEntry();
                    entry.Dependencies.Add(NormalizeDependencyKey(fullPath));
                    _customs[key] = entry;
                }
            }
            if (entry.Program != null || !entry.IsDirty) continue;

            var job = new PrewarmJob(key, entry);
            _prewarmCustomByKey[key] = job;
            _prewarmQueue.Enqueue(job);
            queued++;
        }
        return queued;
    }

    /// <summary>
    /// Advance prewarm for about <paramref name="budgetMs"/> milliseconds (at least one unit of work per call).
    /// With parallel shader compile: finishes programs whose <c>GL_COMPLETION_STATUS_KHR</c> is set and keeps up
    /// to <see cref="MaxPrewarmInFlight"/> compiling. Without it: compiles programs synchronously one at a time
    /// until the budget is spent. Returns <see cref="IsPrewarmComplete"/>. Call on the GL thread.
    /// </summary>
    public bool PumpPrewarm(double budgetMs)
    {
        if (_disposed) return true;
        if (IsPrewarmComplete) return true;

        long start = Stopwatch.GetTimestamp();
        bool parallel = ShaderParallelCompile.IsSupported(_gl);
        bool didWork = false;

        for (int i = 0; i < _prewarmInFlight.Count;)
        {
            if (didWork && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs)
                return IsPrewarmComplete;
            var job = _prewarmInFlight[i];
            if (job.Pending == null || job.Pending.IsComplete(parallel))
            {
                _prewarmInFlight.RemoveAt(i);
                FinishPrewarmJob(job);
                didWork = true;
            }
            else
            {
                i++;
            }
        }

        int maxInFlight = parallel ? MaxPrewarmInFlight : 1;
        while (_prewarmQueue.Count > 0 && _prewarmInFlight.Count < maxInFlight)
        {
            if (didWork && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs)
                break;
            var job = _prewarmQueue.Dequeue();
            if (!IssuePrewarmJob(job))
            {
                ForgetPrewarmJob(job);
                continue;
            }
            didWork = true;
            if (!parallel || job.Pending == null || job.Pending.IsComplete(true))
                FinishPrewarmJob(job);
            else
                _prewarmInFlight.Add(job);
        }

        return IsPrewarmComplete;
    }

    private static string BuiltinLabel(BuiltinKey key)
        => $"{key.VertPath} + {key.FragPath}" + (key.Variant.IsEmpty ? "" : $" [{key.Variant}]");

    private static string CustomLabel(CustomKey key)
        => $"{Path.GetFileName(key.NormalizedAbsPath)} ({key.Pass})";

    private string JobLabel(PrewarmJob job)
        => job.IsCustom ? CustomLabel(job.Custom) : BuiltinLabel(job.Builtin);

    private void ForgetPrewarmJob(PrewarmJob job)
    {
        if (job.IsCustom) _prewarmCustomByKey.Remove(job.Custom);
        else _prewarmByKey.Remove(job.Builtin);
    }

    private bool IssuePrewarmJob(PrewarmJob job)
    {
        if (job.Entry.Program != null || !job.Entry.IsDirty) return false;
        return job.IsCustom ? IssueCustomPrewarmJob(job) : IssueBuiltinPrewarmJob(job);
    }

    private bool IssueBuiltinPrewarmJob(PrewarmJob job)
    {
        ShaderParallelCompile.EnsureInitialized(_gl);
        string label = BuiltinLabel(job.Builtin);
        try
        {
            job.TargetVersion = Volatile.Read(ref job.Entry.DirtyVersion);
            var opts = new ShaderCompileOptions
            {
                IsES = IsES,
                IsXbox = IsXbox,
                Defines = job.Builtin.Variant.ToDictionary()
            };

            var prepVert = ShaderPreprocessor.PreprocessBuiltin(job.Builtin.VertPath, opts);
            var prepFrag = ShaderPreprocessor.PreprocessBuiltin(job.Builtin.FragPath, opts);

            var deps = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { job.Builtin.VertPath, job.Builtin.FragPath };
            foreach (var d in prepVert.IncludedFiles) deps.Add(NormalizeDependencyKey(d));
            foreach (var d in prepFrag.IncludedFiles) deps.Add(NormalizeDependencyKey(d));
            job.Dependencies = deps;

            job.Pending = ShaderProgram.BeginCompile(
                _gl,
                prepVert.Source,
                prepFrag.Source,
                prepVert.SourceMap,
                prepFrag.SourceMap,
                label);
            return true;
        }
        catch (Exception ex)
        {
            PrewarmFailedCount++;
            Log.Warning($"[ShaderLibrary] Prewarm skipped {label}: {ex.Message}");
            return false;
        }
    }

    private bool IssueCustomPrewarmJob(PrewarmJob job)
    {
        ShaderParallelCompile.EnsureInitialized(_gl);
        string label = CustomLabel(job.Custom);
        string fullPath = job.Custom.NormalizedAbsPath;
        try
        {
            job.TargetVersion = Volatile.Read(ref job.Entry.DirtyVersion);
            if (!File.Exists(fullPath))
            {
                Log.Warning($"[ShaderLibrary] Prewarm skipped {label}: file not found.");
                return false;
            }

            string content = File.ReadAllText(fullPath);
            var parsed = ShaderFileParser.Parse(content, Path.GetFileNameWithoutExtension(fullPath));
            var (vertSrc, vertStartLine, fragSrc, fragStartLine) = ShaderFileParser.GeneratePassSources(parsed, job.Custom.Pass);
            if (string.IsNullOrWhiteSpace(vertSrc) || string.IsNullOrWhiteSpace(fragSrc))
            {
                Log.Warning($"[ShaderLibrary] Prewarm skipped {label}: no VERTEX/FRAGMENT or Surface sources.");
                return false;
            }

            var opts = new ShaderCompileOptions
            {
                IsES = IsES,
                IsXbox = IsXbox,
                Defines = job.Custom.Variant.ToDictionary()
            };

            string fileName = Path.GetFileName(fullPath);
            var prepVert = ShaderPreprocessor.PreprocessSource(vertSrc, fileName, opts, fullPath, vertStartLine);
            var prepFrag = ShaderPreprocessor.PreprocessSource(fragSrc, fileName, opts, fullPath, fragStartLine);

            var deps = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { NormalizeDependencyKey(fullPath) };
            foreach (var d in prepVert.IncludedFiles) deps.Add(NormalizeDependencyKey(d));
            foreach (var d in prepFrag.IncludedFiles) deps.Add(NormalizeDependencyKey(d));
            job.Dependencies = deps;
            job.ParsedMeta = parsed;

            job.Pending = ShaderProgram.BeginCompile(
                _gl,
                prepVert.Source,
                prepFrag.Source,
                prepVert.SourceMap,
                prepFrag.SourceMap,
                label);
            return true;
        }
        catch (Exception ex)
        {
            PrewarmFailedCount++;
            Log.Warning($"[ShaderLibrary] Prewarm skipped {label}: {ex.Message}");
            return false;
        }
    }

    private void FinishPrewarmJob(PrewarmJob job)
    {
        ForgetPrewarmJob(job);
        var pending = job.Pending;
        job.Pending = null;
        if (pending == null) return;

        ShaderProgram program;
        try
        {
            program = pending.Finish();
        }
        catch (Exception ex)
        {
            // The entry stays dirty so the first real GetBuiltin/GetCustom compiles it and throws/logs as before.
            PrewarmFailedCount++;
            Log.Warning($"[ShaderLibrary] Prewarm failed for {JobLabel(job)}: {ex.Message}");
            return;
        }

        ShaderProgram? old = null;
        bool installed = false;
        lock (_entryLock)
        {
            var entry = job.Entry;
            bool owned = job.IsCustom
                ? _customs.TryGetValue(job.Custom, out var customCurrent) && ReferenceEquals(customCurrent, entry)
                : _builtins.TryGetValue(job.Builtin, out var builtinCurrent) && ReferenceEquals(builtinCurrent, entry);
            bool alreadyCurrent = entry.Program != null && entry.CompiledVersion >= job.TargetVersion;
            if (owned && !alreadyCurrent)
            {
                old = entry.Program;
                entry.Program = program;
                if (job.Dependencies != null) entry.Dependencies = job.Dependencies;
                if (job.ParsedMeta != null) entry.ParsedMeta = job.ParsedMeta;
                entry.CompiledVersion = job.TargetVersion;
                installed = true;
            }
        }

        if (installed)
        {
            PrewarmCompletedCount++;
            old?.Dispose();
        }
        else
        {
            program.Dispose();
        }
    }

    /// <summary>Finish an in-flight prewarm job for <paramref name="key"/> right away. Returns false when none is in flight.</summary>
    private bool TryFinishPrewarmNow(BuiltinKey key)
    {
        if (_prewarmByKey.Count == 0 || !_prewarmByKey.TryGetValue(key, out var job) || job.Pending == null)
            return false;
        _prewarmInFlight.Remove(job);
        FinishPrewarmJob(job);
        return true;
    }

    private bool TryFinishCustomPrewarmNow(CustomKey key)
    {
        if (_prewarmCustomByKey.Count == 0 || !_prewarmCustomByKey.TryGetValue(key, out var job) || job.Pending == null)
            return false;
        _prewarmInFlight.Remove(job);
        FinishPrewarmJob(job);
        return true;
    }

    private void AbandonPrewarm()
    {
        foreach (var job in _prewarmInFlight)
        {
            try { job.Pending?.Abandon(); } catch { }
            job.Pending = null;
        }
        _prewarmInFlight.Clear();
        _prewarmQueue.Clear();
        _prewarmByKey.Clear();
        _prewarmCustomByKey.Clear();
    }
}

/// <summary>
/// Entry points for shader prewarm. Schedule once after the initial built-in compile, then pump every frame
/// on the GL thread until <see cref="IsComplete"/>. Prewarmed programs land in the <see cref="ShaderLibrary"/>
/// built-in cache, so later <see cref="ShaderLibrary.GetBuiltin"/> calls with the same paths and variant return
/// them without compiling.
/// </summary>
public static class ShaderPrewarm
{
    public const double DefaultFrameBudgetMs = 2.0;

    public static int Schedule(ShaderLibrary library, IEnumerable<ShaderPrewarmRequest> programs)
        => library == null ? 0 : library.BeginPrewarm(programs);

    public static int Schedule(ShaderLibrary library, IEnumerable<(string Vert, string Frag, ShaderVariantKey? Variant)> programs)
        => library == null ? 0 : library.BeginPrewarm(programs);

    /// <summary>
    /// Schedule every keyword variant a built-in program declares (via <c>#pragma multi_compile</c> /
    /// <c>shader_feature</c>, including includes), after stripping. Keyword defines are merged over
    /// <paramref name="baseVariant"/>. A program without keyword pragmas schedules only <paramref name="baseVariant"/>.
    /// </summary>
    public static int ScheduleKeywordVariants(
        ShaderLibrary library,
        string vertPath,
        string fragPath,
        ShaderVariantStripOptions? strip = null,
        ShaderVariantKey? baseVariant = null)
    {
        if (library == null) return 0;
        try
        {
            var decl = ShaderKeywordDeclarations.ParseBuiltin(
                vertPath,
                fragPath,
                new ShaderCompileOptions { IsES = library.IsES, IsXbox = library.IsXbox, Defines = baseVariant?.ToDictionary() });
            var result = ShaderVariantStripper.Enumerate(decl, strip);
            if (result.Truncated)
                Log.Warning($"[ShaderLibrary] {vertPath} + {fragPath}: {result.TotalCombinations} keyword variants, prewarming the first {result.Variants.Count}.");
            return library.BeginPrewarm(result.Variants.Select(v => new ShaderPrewarmRequest(vertPath, fragPath, v.ToVariantKey(baseVariant))));
        }
        catch (Exception ex)
        {
            Log.Warning($"[ShaderLibrary] Could not schedule keyword variants for {vertPath} + {fragPath}: {ex.Message}");
            return 0;
        }
    }

    /// <summary>Advance prewarm within <paramref name="budgetMs"/>; returns true when nothing is left.</summary>
    public static bool Pump(ShaderLibrary library, double budgetMs = DefaultFrameBudgetMs)
        => library == null || library.PumpPrewarm(budgetMs);

    public static bool IsComplete(ShaderLibrary library) => library == null || library.IsPrewarmComplete;
}
