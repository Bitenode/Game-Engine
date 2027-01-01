#if !PLAYER
#nullable enable
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Game_Engine.Core;

/// <summary>
/// Reusable Roslyn-based script compiler used by both the Script Editor (hot-reload)
/// and the Build Settings (producing GameScripts.dll for standalone builds).
/// </summary>
public static class ScriptCompiler
{
    /// <summary>
    /// UI samples already compiled into Engine.Player — do not emit them again into GameScripts.dll.
    /// </summary>
    static readonly HashSet<string> s_playerBundledFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CrosshairController.cs",
        "HotbarController.cs",
        "MainMenuController.cs",
        "ServerHostController.cs"
    };

    static readonly Regex s_windowsCopyName = new(@" \(\d+\)$", RegexOptions.Compiled);
    /// <summary>
    /// Result returned from <see cref="CompileToDll"/>.
    /// </summary>
    public sealed class CompileResult
    {
        public bool Success { get; init; }
        public string? DllPath { get; init; }
        public string? ErrorText { get; init; }
        public int FileCount { get; init; }
    }

    
    /// Collect all .cs files under the given root directories (skipping bin/obj/.git),
    /// compile them with Roslyn, and write the resulting DLL to <paramref name="outputDllPath"/>.
    /// </summary>
    /// <param name="scriptRoots">Directories to search for .cs files.</param>
    /// <param name="outputDllPath">Full path for the output DLL file.</param>
    /// <param name="assemblyName">Optional assembly name. Auto-generated if null.</param>
    /// <param name="optimized">True for Release optimizations; false for Debug.</param>
    /// <param name="playerBuild">When true, omit editor extensions and scripts already linked into the player.</param>
    /// <returns>A <see cref="CompileResult"/> indicating success or failure.</returns>
    public static CompileResult CompileToDll(
        IEnumerable<string> scriptRoots,
        string outputDllPath,
        string? assemblyName = null,
        bool optimized = false,
        bool playerBuild = false)
    {
        var excluded = playerBuild ? new List<string>() : null;
        var allFiles = CollectProjectCsFiles(scriptRoots, playerBuild, excluded);
        if (excluded is { Count: > 0 })
        {
            Log.Warning($"[Build] {excluded.Count} editor-only script(s) left out of GameScripts.dll:\n  "
                        + string.Join("\n  ", excluded.Select(p => Path.GetFileName(p) + "  (" + p + ")")));
        }

        if (allFiles.Count == 0)
        {
            return new CompileResult
            {
                Success = true,
                FileCount = 0,
                ErrorText = "No .cs script files found — skipping script compilation."
            };
        }

        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        if (playerBuild)
            parseOpts = parseOpts.WithPreprocessorSymbols("PLAYER");

        var trees = ParseScripts(allFiles, parseOpts, playerBuild);
        var refs = CollectMetadataReferences();

        var compOpts = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithOptimizationLevel(optimized ? OptimizationLevel.Release : OptimizationLevel.Debug)
            .WithAllowUnsafe(true);

        var asmName = assemblyName ?? ("GameScripts_" + Guid.NewGuid().ToString("N"));
        var compilation = CSharpCompilation.Create(asmName, trees, refs, compOpts);

        using var ms = new MemoryStream();
        var result = compilation.Emit(ms);

        if (!result.Success)
        {
            var errors = string.Join("\n", result.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.ToString()));
            return new CompileResult
            {
                Success = false,
                FileCount = allFiles.Count,
                ErrorText = errors
            };
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputDllPath)!);
        File.WriteAllBytes(outputDllPath, ms.ToArray());

        return new CompileResult
        {
            Success = true,
            DllPath = outputDllPath,
            FileCount = allFiles.Count
        };
    }

    static List<SyntaxTree> ParseScripts(List<string> files, CSharpParseOptions parseOpts, bool playerBuild)
    {
        var trees = files
            .Select(f => CSharpSyntaxTree.ParseText(ReadScriptSource(f), parseOpts, f))
            .ToList();

        // Avalonia 11 used SystemDecorations; 12 renamed it to WindowDecorations.
        var prelude = playerBuild
            ? """
            global using Avalonia.Controls;
            global using Avalonia.Input.Platform;
            global using SystemDecorations = Avalonia.Controls.WindowDecorations;
            """
            : """
            global using Avalonia.Controls;
            global using Avalonia.Input.Platform;
            global using Game_Engine.Views;
            global using SystemDecorations = Avalonia.Controls.WindowDecorations;
            """;
        trees.Insert(0, CSharpSyntaxTree.ParseText(prelude, parseOpts, "ScriptPrelude.g.cs"));
        return trees;
    }

    /// <summary>
    /// Compile the player scripts against the player's own engine assembly (<paramref name="playerAssemblyPath"/>,
    /// e.g. the published <c>Engine.Player.dll</c>) without emitting anything. The shipped GameScripts.dll is built
    /// against the editor assembly, which also contains editor-only types and members (<c>#if !PLAYER</c>); a script
    /// that uses one of those compiles there but fails to bind in the game. This turns that into a build error.
    /// Assemblies that are not in the player folder (other than the .NET runtime) are not referenced either.
    /// </summary>
    public static CompileResult VerifyAgainstPlayerAssembly(IEnumerable<string> scriptRoots, string playerAssemblyPath)
    {
        var files = CollectProjectCsFiles(scriptRoots, playerBuild: true);
        if (files.Count == 0)
            return new CompileResult { Success = true, FileCount = 0 };

        var parseOpts = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview).WithPreprocessorSymbols("PLAYER");
        var trees = ParseScripts(files, parseOpts, playerBuild: true);

        var playerDir = Path.GetDirectoryName(Path.GetFullPath(playerAssemblyPath))!;
        var playerFiles = new HashSet<string>(
            Directory.EnumerateFiles(playerDir, "*.dll").Select(Path.GetFileName)!, StringComparer.OrdinalIgnoreCase);
        var runtimeDir = Path.GetFullPath(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        var editorAsm = typeof(ScriptCompiler).Assembly.Location;

        var refs = new List<MetadataReference>();
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                if (asm.IsDynamic) continue;
                var loc = asm.Location;
                if (string.IsNullOrWhiteSpace(loc) || !File.Exists(loc)) continue;
                if (string.Equals(loc, editorAsm, StringComparison.OrdinalIgnoreCase)) continue;
                var name = Path.GetFileName(loc);
                if (name.StartsWith("EditorScripts_", StringComparison.OrdinalIgnoreCase)) continue;
                bool framework = Path.GetFullPath(loc).StartsWith(runtimeDir, StringComparison.OrdinalIgnoreCase);
                if (!framework && !playerFiles.Contains(name)) continue;
                refs.Add(MetadataReference.CreateFromFile(loc));
            }
            catch { }
        }
        refs.Add(MetadataReference.CreateFromFile(playerAssemblyPath));

        var compilation = CSharpCompilation.Create("GameScripts_PlayerCheck", trees, refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithAllowUnsafe(true));
        var errors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToList();
        return new CompileResult
        {
            Success = errors.Count == 0,
            FileCount = files.Count,
            ErrorText = errors.Count == 0 ? null : string.Join("\n", errors.Take(50))
        };
    }

    /// <summary>
    /// True when project .cs files are newer than the last EditorScripts DLL
    /// (or no DLL exists yet). Used to compile on project load / Play without
    /// opening the Script Editor.
    /// </summary>
    public static bool AreEditorScriptsStale()
    {
        var proj = ProjectService.Current;
        if (proj == null) return false;

        var files = CollectProjectCsFiles(GetProjectScriptRoots(), playerBuild: false);
        if (files.Count == 0) return false;

        var newestCs = DateTime.MinValue;
        foreach (var f in files)
        {
            try
            {
                var t = File.GetLastWriteTimeUtc(f);
                if (t > newestCs) newestCs = t;
            }
            catch { /* skip unreadable */ }
        }

        var outRoot = string.IsNullOrWhiteSpace(proj.BuildsPath) ? proj.RootPath : proj.BuildsPath;
        var dir = Path.Combine(outRoot!, "EditorScripts");
        if (!Directory.Exists(dir)) return true;

        var newestDll = DateTime.MinValue;
        try
        {
            foreach (var dll in Directory.EnumerateFiles(dir, "EditorScripts_*.dll"))
            {
                try
                {
                    var t = File.GetLastWriteTimeUtc(dll);
                    if (t > newestDll) newestDll = t;
                }
                catch { /* skip */ }
            }
        }
        catch { return true; }

        if (newestDll == DateTime.MinValue) return true;
        return newestCs > newestDll + TimeSpan.FromSeconds(1);
    }

    /// <summary>True when a previous editor compile left an <c>EditorScripts_*.dll</c> for this project.</summary>
    public static bool HasCompiledEditorScripts()
    {
        var proj = ProjectService.Current;
        if (proj == null) return false;
        var outRoot = string.IsNullOrWhiteSpace(proj.BuildsPath) ? proj.RootPath : proj.BuildsPath;
        var dir = Path.Combine(outRoot!, "EditorScripts");
        if (!Directory.Exists(dir)) return false;
        try
        {
            foreach (var _ in Directory.EnumerateFiles(dir, "EditorScripts_*.dll"))
                return true;
        }
        catch { return false; }
        return false;
    }

    /// <summary>
    /// Get the script root directories for the current project (Assets/ and Packages/).
    /// </summary>
    public static IEnumerable<string> GetProjectScriptRoots()
    {
        var p = ProjectService.Current;
        if (p == null) yield break;

        var seeds = new[] { p.AssetsPath, p.PackagesPath };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in seeds)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var full = Path.GetFullPath(dir);
            if (!Directory.Exists(full)) continue;
            if (seen.Add(full)) yield return full;
        }
    }

    /// <summary>
    /// Enumerate compile candidates under <paramref name="scriptRoots"/>, skipping junk folders,
    /// Windows duplicate copies, copies that declare the same fully-qualified types (prefers <c>Assets/Scripts</c>
    /// over Standard Assets), and — for player builds — editor-only scripts (added to <paramref name="excluded"/>).
    /// </summary>
    public static List<string> CollectProjectCsFiles(IEnumerable<string> scriptRoots, bool playerBuild = false, List<string>? excluded = null)
    {
        var raw = new List<string>();
        var seenPath = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in scriptRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
                {
                    var s = f.Replace('/', Path.DirectorySeparatorChar);
                    var d = Path.DirectorySeparatorChar;
                    if (s.IndexOf($"{d}obj{d}", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (s.IndexOf($"{d}bin{d}", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (s.IndexOf($"{d}.git{d}", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                    var fileName = Path.GetFileNameWithoutExtension(s);
                    if (s_windowsCopyName.IsMatch(fileName)) continue;

                    var full = Path.GetFullPath(f);
                    if (seenPath.Add(full))
                        raw.Add(full);
                }
            }
            catch { /* skip unreadable directories */ }
        }

        var infos = new Dictionary<string, ScriptInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in raw)
            infos[path] = AnalyzeScript(path);

        if (playerBuild)
        {
            var kept = new List<string>(raw.Count);
            foreach (var p in raw)
            {
                if (IsExcludedFromPlayerBuild(p, infos[p])) excluded?.Add(p);
                else kept.Add(p);
            }
            raw = kept;
        }

        // Copies of the same script (a Standard Assets sample copied into Assets/Scripts) declare the same
        // fully-qualified types; keep the preferred one. Same-named files in different namespaces both compile.
        var claimedTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var path in raw.OrderBy(PreferUserScriptsThenPath))
        {
            var info = infos[path];
            if (!info.Readable) continue;

            string? clashType = null, clashOwner = null;
            foreach (var (fqn, partial) in info.Types)
            {
                if (!claimedTypes.TryGetValue(fqn, out var owner)) continue;
                // Partial types legitimately span files; a same-named file declaring it again is a copy.
                if (partial && !string.Equals(Path.GetFileName(owner), Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))
                    continue;
                clashType = fqn;
                clashOwner = owner;
                break;
            }
            if (clashType != null)
            {
                Log.Info($"[Scripts] Skipping '{path}' — type {clashType} already defined in {clashOwner}");
                continue;
            }

            foreach (var (fqn, _) in info.Types)
                claimedTypes.TryAdd(fqn, path);
            result.Add(path);
        }

        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    internal sealed class ScriptInfo
    {
        public bool Readable;
        public readonly List<(string FullName, bool Partial)> Types = new();
        public readonly List<string> UsingNamespaces = new();
        public readonly List<string> BaseTypeNames = new();
        public readonly List<string> QualifiedNames = new();
    }

    static readonly string[] s_editorNamespaces =
    {
        "Game_Engine.Core.Extensibility", "Game_Engine.Core.UIX", "Game_Engine.Core.Editor", "Game_Engine.Core.EditorWindows", "Game_Engine.Views"
    };

    static readonly string[] s_editorBaseTypes = { "EditorExtension", "ICustomInspector", "IEditorExtension", "EditorWindow" };

    /// <summary>Syntax-only facts about a script: declared types (with namespace), usings, base types, qualified names.</summary>
    internal static ScriptInfo AnalyzeScript(string path)
    {
        var info = new ScriptInfo();
        string text;
        try { text = File.ReadAllText(path); }
        catch { return info; }
        info.Readable = true;

        var root = CSharpSyntaxTree.ParseText(text, CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview)).GetRoot();
        foreach (var u in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.UsingDirectiveSyntax>())
            if (u.Name != null) info.UsingNamespaces.Add(u.Name.ToString());

        foreach (var decl in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax>())
        {
            if (decl.BaseList != null)
            {
                foreach (var bt in decl.BaseList.Types)
                {
                    var name = bt.Type.ToString();
                    int lt = name.IndexOf('<');
                    if (lt >= 0) name = name[..lt];
                    info.BaseTypeNames.Add(name[(name.LastIndexOf('.') + 1)..]);
                }
            }
            if (decl.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax) continue; // nested
            var ns = string.Join(".", decl.Ancestors().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.BaseNamespaceDeclarationSyntax>()
                .Reverse().Select(n => n.Name.ToString()));
            int arity = decl is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax td && td.TypeParameterList != null
                ? td.TypeParameterList.Parameters.Count : 0;
            var fqn = (ns.Length > 0 ? ns + "." : "") + decl.Identifier.Text + (arity > 0 ? "`" + arity : "");
            bool partial = decl.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword));
            info.Types.Add((fqn, partial));
        }

        foreach (var q in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.QualifiedNameSyntax>())
        {
            if (q.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.QualifiedNameSyntax) continue;
            info.QualifiedNames.Add(q.ToString());
        }
        foreach (var m in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax>())
        {
            if (m.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax) continue;
            var s = m.ToString();
            if (s.StartsWith("Game_Engine.", StringComparison.Ordinal)) info.QualifiedNames.Add(s);
        }
        return info;
    }

    static string PreferUserScriptsThenPath(string path)
    {
        var n = path.Replace('/', Path.DirectorySeparatorChar);
        var d = Path.DirectorySeparatorChar;
        bool std = n.IndexOf($"{d}Standard Assets{d}", StringComparison.OrdinalIgnoreCase) >= 0
                   || n.IndexOf($"{d}Standard Assets", StringComparison.OrdinalIgnoreCase) >= 0;
        bool scripts = n.IndexOf($"{d}Scripts{d}", StringComparison.OrdinalIgnoreCase) >= 0;
        int rank = std ? 2 : scripts ? 0 : 1;
        return rank.ToString("D1") + n;
    }

    /// <summary>
    /// Editor-only scripts stay out of GameScripts.dll: known editor folders, scripts already linked into the
    /// player, and (from the syntax tree, so comments and strings do not count) scripts that use an editor
    /// namespace or derive from an editor extension type.
    /// </summary>
    internal static bool IsExcludedFromPlayerBuild(string path, ScriptInfo? info = null)
    {
        var n = path.Replace('/', Path.DirectorySeparatorChar);
        var file = Path.GetFileName(n);
        if (s_playerBundledFileNames.Contains(file)) return true;
        if (file.Contains("EditorExtension", StringComparison.OrdinalIgnoreCase)) return true;
        if (ContainsFolder(n, "Custom Menu's") || ContainsFolder(n, "Custom Menus")) return true;
        if (ContainsFolder(n, "Scene Tools")) return true;
        if (ContainsFolder(n, "Project Tools")) return true;
        if (ContainsFolder(n, "Batch Tools")) return true;

        info ??= AnalyzeScript(path);
        if (!info.Readable) return true;
        if (info.UsingNamespaces.Any(IsEditorNamespace)) return true;
        if (info.QualifiedNames.Any(IsEditorNamespace)) return true;
        if (info.BaseTypeNames.Any(b => s_editorBaseTypes.Contains(b, StringComparer.Ordinal))) return true;
        if (info.Types.Any(t => IsEditorNamespace(t.FullName))) return true;
        return false;
    }

    static bool IsEditorNamespace(string name)
    {
        foreach (var ns in s_editorNamespaces)
        {
            if (name.Equals(ns, StringComparison.Ordinal) || name.StartsWith(ns + ".", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>Read a script, rewriting Avalonia 11 <c>SystemDecorations</c> to Avalonia 12 <c>WindowDecorations</c>.</summary>
    public static string ReadScriptSource(string path)
    {
        var src = File.ReadAllText(path);
        return src
            .Replace(".SystemDecorations", ".WindowDecorations")
            .Replace("SystemDecorations.", "WindowDecorations.");
    }

    static bool ContainsFolder(string path, string folder)
    {
        var d = Path.DirectorySeparatorChar;
        var needle = d + folder + d;
        return path.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    static List<MetadataReference> CollectMetadataReferences()
    {
        var list = new List<MetadataReference>();
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                if (asm.IsDynamic) continue;
                var loc = asm.Location;
                if (string.IsNullOrWhiteSpace(loc)) continue;
                if (!File.Exists(loc)) continue;
                list.Add(MetadataReference.CreateFromFile(loc));
            }
            catch { /* ignore assemblies that can't be resolved */ }
        }
        return list;
    }
}
#endif
