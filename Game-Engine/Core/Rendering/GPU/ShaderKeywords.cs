#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>Keyword name helpers shared by the multi_compile / shader_feature system.</summary>
public static class ShaderKeyword
{
    /// <summary>Placeholder option meaning "no keyword from this group" (<c>_</c>; <c>__</c> is accepted too).</summary>
    public const string None = "_";

    public static bool IsNone(string? token)
        => string.IsNullOrEmpty(token) || token.All(c => c == '_');

    /// <summary>True for a valid GLSL preprocessor identifier that is not the "none" placeholder.</summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || IsNone(name)) return false;
        char c0 = name[0];
        if (!(c0 == '_' || (c0 >= 'A' && c0 <= 'Z') || (c0 >= 'a' && c0 <= 'z'))) return false;
        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            if (!(c == '_' || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')))
                return false;
        }
        // GLSL reserves the GL_ prefix and identifiers containing "__".
        return !name.StartsWith("GL_", StringComparison.Ordinal) && !name.Contains("__", StringComparison.Ordinal);
    }

    /// <summary>64-bit FNV-1a over the UTF-8 bytes of <paramref name="text"/>. Stable across runs and platforms.</summary>
    public static ulong Fnv1a64(string text)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong h = offset;
        foreach (byte b in Encoding.UTF8.GetBytes(text ?? string.Empty))
        {
            h ^= b;
            h *= prime;
        }
        return h;
    }
}

/// <summary>
/// One mutually exclusive keyword group, as declared by <c>#pragma multi_compile _ A B</c> or
/// <c>#pragma shader_feature A</c>. At most one option of a group is enabled in any variant.
/// </summary>
public sealed class ShaderKeywordGroup
{
    readonly string[] _options;
    readonly string[] _keywords;

    /// <param name="options">Options in declaration order; <c>_</c> means "none".</param>
    /// <param name="isFeature">
    /// True for <c>shader_feature</c> groups (material-driven, strippable by usage). A feature group with a
    /// single keyword implies the "none" option, matching Unity's <c>shader_feature A</c> == <c>shader_feature _ A</c>.
    /// </param>
    public ShaderKeywordGroup(IEnumerable<string> options, bool isFeature = false)
    {
        if (options == null) throw new ArgumentNullException(nameof(options));
        var list = new List<string>();
        bool hasNone = false;
        foreach (var raw in options)
        {
            string tok = (raw ?? string.Empty).Trim();
            if (ShaderKeyword.IsNone(tok))
            {
                if (!hasNone) list.Add(ShaderKeyword.None);
                hasNone = true;
                continue;
            }
            if (!ShaderKeyword.IsValidName(tok))
                throw new ArgumentException($"Invalid shader keyword '{tok}'.", nameof(options));
            if (!list.Contains(tok, StringComparer.Ordinal))
                list.Add(tok);
        }

        int kwCount = list.Count - (hasNone ? 1 : 0);
        if (kwCount == 0)
            throw new ArgumentException("A shader keyword group needs at least one keyword.", nameof(options));
        if (isFeature && !hasNone && kwCount == 1)
        {
            list.Insert(0, ShaderKeyword.None);
            hasNone = true;
        }

        _options = list.ToArray();
        _keywords = list.Where(o => !ShaderKeyword.IsNone(o)).ToArray();
        HasNone = hasNone;
        IsFeature = isFeature;
    }

    /// <summary>Options in declaration order (<c>_</c> = none).</summary>
    public IReadOnlyList<string> Options => _options;

    /// <summary>Real keywords of the group (options without the none placeholder).</summary>
    public IReadOnlyList<string> Keywords => _keywords;

    public bool HasNone { get; }
    public bool IsFeature { get; }

    public bool Contains(string keyword) => Array.IndexOf(_keywords, keyword) >= 0;

    public override string ToString()
        => (IsFeature ? "shader_feature " : "multi_compile ") + string.Join(" ", _options);
}

/// <summary>
/// Immutable, order-independent set of enabled shader keywords. Maps to a <see cref="ShaderVariantKey"/>
/// whose defines are the keywords with no value (<c>#define KEYWORD</c>). The empty set maps to
/// <see cref="ShaderVariantKey.Empty"/>, so shaders without keywords keep their existing variant key.
/// </summary>
public sealed class ShaderKeywordSet : IEquatable<ShaderKeywordSet>
{
    public static readonly ShaderKeywordSet Empty = new(Array.Empty<string>());

    readonly string[] _sorted;
    readonly string _canonical;

    ShaderKeywordSet(string[] sorted)
    {
        _sorted = sorted;
        _canonical = string.Join(";", sorted);
        StableHash = ShaderKeyword.Fnv1a64(_canonical);
    }

    /// <summary>
    /// Build a set from keyword names. Null/blank and <c>_</c> entries are ignored, duplicates collapse.
    /// No group exclusivity is applied here; use <see cref="ShaderKeywordDeclarations.Resolve"/> for that.
    /// </summary>
    /// <exception cref="ArgumentException">A name is not a valid GLSL identifier.</exception>
    public static ShaderKeywordSet Of(params string[] keywords) => From(keywords);

    /// <inheritdoc cref="Of"/>
    public static ShaderKeywordSet From(IEnumerable<string>? keywords)
    {
        if (keywords == null) return Empty;
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var raw in keywords)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string k = raw.Trim();
            if (ShaderKeyword.IsNone(k)) continue;
            if (!ShaderKeyword.IsValidName(k))
                throw new ArgumentException($"Invalid shader keyword '{k}'.", nameof(keywords));
            set.Add(k);
        }
        return set.Count == 0 ? Empty : new ShaderKeywordSet(set.ToArray());
    }

    /// <summary>Keywords in ordinal order.</summary>
    public IReadOnlyList<string> Keywords => _sorted;
    public int Count => _sorted.Length;
    public bool IsEmpty => _sorted.Length == 0;

    /// <summary>Sorted keywords joined with <c>;</c> (same text as the mapped <see cref="ShaderVariantKey"/>).</summary>
    public string Canonical => _canonical;

    /// <summary>FNV-1a 64 of <see cref="Canonical"/>; stable across runs, usable in cache file names.</summary>
    public ulong StableHash { get; }

    /// <summary><see cref="StableHash"/> as 16 lowercase hex digits.</summary>
    public string StableHashHex => StableHash.ToString("x16");

    public bool Contains(string keyword) => Array.BinarySearch(_sorted, keyword, StringComparer.Ordinal) >= 0;

    public ShaderKeywordSet With(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword) || ShaderKeyword.IsNone(keyword.Trim()) || Contains(keyword.Trim())) return this;
        return From(_sorted.Append(keyword));
    }

    public ShaderKeywordSet Without(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword) || !Contains(keyword.Trim())) return this;
        string k = keyword.Trim();
        return From(_sorted.Where(s => !string.Equals(s, k, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Map to a variant key. Keywords become value-less defines merged over <paramref name="baseVariant"/>
    /// (a keyword replaces a same-named base define). An empty set returns <paramref name="baseVariant"/> unchanged.
    /// </summary>
    public ShaderVariantKey ToVariantKey(ShaderVariantKey? baseVariant = null)
    {
        if (_sorted.Length == 0) return baseVariant ?? ShaderVariantKey.Empty;
        if (baseVariant == null || baseVariant.IsEmpty)
        {
            var defs = new (string Name, string? Value)[_sorted.Length];
            for (int i = 0; i < _sorted.Length; i++) defs[i] = (_sorted[i], null);
            return ShaderVariantKey.Of(defs);
        }

        var merged = new Dictionary<string, string?>(StringComparer.Ordinal);
        var baseDefs = baseVariant.ToDictionary();
        if (baseDefs != null)
            foreach (var kv in baseDefs) merged[kv.Key] = kv.Value;
        foreach (var k in _sorted) merged[k] = null;
        return ShaderVariantKey.FromDefines(merged);
    }

    public bool Equals(ShaderKeywordSet? other)
        => other is not null && string.Equals(_canonical, other._canonical, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is ShaderKeywordSet other && Equals(other);
    public override int GetHashCode() => StableHash.GetHashCode();
    public override string ToString() => _canonical;
}

/// <summary>
/// Keyword groups declared by one shader (vertex + fragment + includes). Parsed from
/// <c>#pragma multi_compile[_local|_vertex|_fragment] ...</c> and <c>#pragma shader_feature[...] ...</c>.
/// </summary>
public sealed class ShaderKeywordDeclarations
{
    public static readonly ShaderKeywordDeclarations None = new(Array.Empty<ShaderKeywordGroup>());

    readonly List<ShaderKeywordGroup> _groups = new();
    readonly Dictionary<string, ShaderKeywordGroup> _byKeyword = new(StringComparer.Ordinal);

    /// <summary>
    /// Duplicate declarations (the same pragma in both stages or an include seen twice) collapse.
    /// A keyword already owned by an earlier group is dropped from later groups.
    /// </summary>
    public ShaderKeywordDeclarations(IEnumerable<ShaderKeywordGroup> groups)
    {
        foreach (var g in groups ?? Array.Empty<ShaderKeywordGroup>())
        {
            if (g == null) continue;
            var fresh = g.Keywords.Where(k => !_byKeyword.ContainsKey(k)).ToList();
            if (fresh.Count == 0) continue;
            var group = fresh.Count == g.Keywords.Count
                ? g
                : new ShaderKeywordGroup(g.HasNone ? fresh.Prepend(ShaderKeyword.None) : fresh, g.IsFeature);
            _groups.Add(group);
            foreach (var k in group.Keywords) _byKeyword[k] = group;
        }
    }

    public IReadOnlyList<ShaderKeywordGroup> Groups => _groups;
    public bool IsEmpty => _groups.Count == 0;
    public IReadOnlyCollection<string> AllKeywords => _byKeyword.Keys;

    public ShaderKeywordGroup? FindGroup(string keyword)
        => keyword != null && _byKeyword.TryGetValue(keyword, out var g) ? g : null;

    /// <summary>
    /// Enable <paramref name="keyword"/>; any other keyword of the same group is disabled (last wins).
    /// Undeclared keywords are added as plain defines. <c>_</c>/blank is a no-op.
    /// </summary>
    public ShaderKeywordSet Enable(ShaderKeywordSet set, string keyword)
    {
        set ??= ShaderKeywordSet.Empty;
        if (string.IsNullOrWhiteSpace(keyword)) return set;
        string k = keyword.Trim();
        if (ShaderKeyword.IsNone(k)) return set;
        var group = FindGroup(k);
        if (group == null) return set.With(k);
        return ShaderKeywordSet.From(set.Keywords.Where(e => !group.Contains(e)).Append(k));
    }

    public ShaderKeywordSet Disable(ShaderKeywordSet set, string keyword)
        => (set ?? ShaderKeywordSet.Empty).Without(keyword);

    /// <summary>Apply <see cref="Enable"/> in sequence, so the last keyword of a group wins.</summary>
    public ShaderKeywordSet Resolve(IEnumerable<string>? keywords)
    {
        var set = ShaderKeywordSet.Empty;
        if (keywords == null) return set;
        foreach (var k in keywords) set = Enable(set, k);
        return set;
    }

    /// <summary>Parse declarations from raw shader text (no <c>#include</c> expansion).</summary>
    public static ShaderKeywordDeclarations Parse(string? source)
        => FromPragmas(ExtractPragmaBodies(source ?? string.Empty));

    /// <summary>Parse declarations from several raw sources (e.g. vertex + fragment).</summary>
    public static ShaderKeywordDeclarations ParseAll(IEnumerable<string?> sources)
        => FromPragmas(sources.SelectMany(s => ExtractPragmaBodies(s ?? string.Empty)));

    /// <summary>
    /// Parse declarations of a built-in program, following <c>#include</c>s through <see cref="ShaderPreprocessor"/>.
    /// Pragmas inside <c>#if</c> blocks are collected regardless of the condition.
    /// </summary>
    public static ShaderKeywordDeclarations ParseBuiltin(string vertPath, string fragPath, ShaderCompileOptions? options = null)
    {
        var v = ShaderPreprocessor.PreprocessBuiltin(vertPath, options);
        var f = ShaderPreprocessor.PreprocessBuiltin(fragPath, options);
        return FromPragmas(v.KeywordPragmas.Concat(f.KeywordPragmas));
    }

    /// <summary>Build declarations from pragma bodies such as <c>"multi_compile _ DEBUG_VIEW"</c>. Malformed ones are skipped.</summary>
    public static ShaderKeywordDeclarations FromPragmas(IEnumerable<string> pragmaBodies)
    {
        var groups = new List<ShaderKeywordGroup>();
        foreach (var body in pragmaBodies)
        {
            if (TryParsePragma(body, out var g) && g != null)
                groups.Add(g);
        }
        return groups.Count == 0 ? None : new ShaderKeywordDeclarations(groups);
    }

    /// <summary>
    /// True when a <c>#pragma</c> body (text after <c>#pragma</c>) is a keyword declaration. The preprocessor
    /// removes these lines so GLSL compilers never see them.
    /// </summary>
    public static bool IsKeywordPragma(string? pragmaBody)
    {
        string first = FirstToken(pragmaBody);
        return first.StartsWith("multi_compile", StringComparison.Ordinal)
            || first.StartsWith("shader_feature", StringComparison.Ordinal);
    }

    /// <summary>Parse one pragma body. Returns false for non-keyword pragmas or declarations without valid keywords.</summary>
    public static bool TryParsePragma(string? pragmaBody, out ShaderKeywordGroup? group)
    {
        group = null;
        if (!IsKeywordPragma(pragmaBody)) return false;
        var tokens = pragmaBody!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2) return false;
        bool isFeature = tokens[0].StartsWith("shader_feature", StringComparison.Ordinal);
        var opts = tokens.Skip(1).Where(t => ShaderKeyword.IsNone(t) || ShaderKeyword.IsValidName(t)).ToList();
        if (!opts.Any(t => !ShaderKeyword.IsNone(t))) return false;
        try
        {
            group = new ShaderKeywordGroup(opts, isFeature);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    static string FirstToken(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string t = text.TrimStart();
        int end = 0;
        while (end < t.Length && !char.IsWhiteSpace(t[end])) end++;
        return t.Substring(0, end);
    }

    static IEnumerable<string> ExtractPragmaBodies(string source)
    {
        var result = new List<string>();
        var lines = source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        bool inBlock = false;
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            bool startedInBlock = inBlock;
            sb.Clear();
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                char next = i + 1 < line.Length ? line[i + 1] : '\0';
                if (inBlock)
                {
                    if (c == '*' && next == '/') { inBlock = false; i++; }
                    continue;
                }
                if (c == '/' && next == '/') break;
                if (c == '/' && next == '*') { inBlock = true; i++; continue; }
                sb.Append(c);
            }
            if (startedInBlock) continue;

            string code = sb.ToString().TrimStart();
            if (!code.StartsWith("#", StringComparison.Ordinal)) continue;
            string directive = code.Substring(1).TrimStart();
            if (!directive.StartsWith("pragma", StringComparison.Ordinal) || directive.Length == "pragma".Length) continue;
            if (!char.IsWhiteSpace(directive["pragma".Length])) continue;
            string body = directive.Substring("pragma".Length).Trim();
            if (IsKeywordPragma(body)) result.Add(body);
        }
        return result;
    }
}

/// <summary>Build-time variant stripping rules. All rules are optional; the default keeps every combination up to the cap.</summary>
public sealed class ShaderVariantStripOptions
{
    public const int DefaultMaxVariants = 256;
    public const int HardMaxVariants = 4096;

    /// <summary>Strip editor/debug keywords (player builds). See <see cref="IsEditorOnlyKeyword"/>.</summary>
    public bool StripEditorOnlyKeywords { get; init; }

    /// <summary>Strip desktop-only keywords (OpenGL ES / ANGLE targets). See <see cref="IsDesktopOnlyKeyword"/>.</summary>
    public bool StripDesktopOnlyKeywords { get; init; }

    /// <summary>Extra editor-only keyword names, in addition to <c>DEBUG</c>, <c>DEBUG_*</c> and <c>EDITOR_*</c>.</summary>
    public IReadOnlyCollection<string>? EditorOnlyKeywords { get; init; }

    /// <summary>Extra desktop-only keyword names, in addition to <c>DESKTOP_*</c>.</summary>
    public IReadOnlyCollection<string>? DesktopOnlyKeywords { get; init; }

    /// <summary>
    /// Keyword combinations actually used (e.g. collected from materials). When set, <c>shader_feature</c>
    /// combinations that no entry uses are stripped; the all-off feature combination is always kept as a fallback.
    /// <c>multi_compile</c> groups are never stripped by usage.
    /// </summary>
    public IReadOnlyCollection<ShaderKeywordSet>? UsedCombinations { get; init; }

    /// <summary>Optional final filter; return false to drop a variant.</summary>
    public Func<ShaderKeywordSet, bool>? Predicate { get; init; }

    /// <summary>Maximum variants returned (clamped to 1..<see cref="HardMaxVariants"/>).</summary>
    public int MaxVariants { get; init; } = DefaultMaxVariants;

    public static ShaderVariantStripOptions ForPlatform(bool isPlayerBuild, bool isES, bool isXbox = false) => new()
    {
        StripEditorOnlyKeywords = isPlayerBuild,
        StripDesktopOnlyKeywords = isES || isXbox,
    };

    public bool IsEditorOnlyKeyword(string keyword)
        => keyword == "DEBUG"
        || keyword.StartsWith("DEBUG_", StringComparison.Ordinal)
        || keyword.StartsWith("EDITOR_", StringComparison.Ordinal)
        || (EditorOnlyKeywords != null && EditorOnlyKeywords.Contains(keyword));

    public bool IsDesktopOnlyKeyword(string keyword)
        => keyword.StartsWith("DESKTOP_", StringComparison.Ordinal)
        || (DesktopOnlyKeywords != null && DesktopOnlyKeywords.Contains(keyword));

    public bool IsKeywordStripped(string keyword)
        => (StripEditorOnlyKeywords && IsEditorOnlyKeyword(keyword))
        || (StripDesktopOnlyKeywords && IsDesktopOnlyKeyword(keyword));
}

/// <summary>Result of <see cref="ShaderVariantStripper.Enumerate"/>.</summary>
public sealed class ShaderVariantEnumeration
{
    public required IReadOnlyList<ShaderKeywordSet> Variants { get; init; }

    /// <summary>Cartesian product size after keyword stripping, before usage/predicate filtering and the cap (saturates).</summary>
    public required long TotalCombinations { get; init; }

    /// <summary>True when the cap cut the list short.</summary>
    public required bool Truncated { get; init; }
}

/// <summary>GL-free variant enumeration with stripping, used to pick variants to compile or prewarm.</summary>
public static class ShaderVariantStripper
{
    const long MaxIterations = 1L << 20;

    /// <summary>
    /// Enumerate the cartesian product of all groups' surviving options. Groups keep declaration order and the
    /// last group varies fastest, so the first variant is every group's first option. Stripped keywords drop out
    /// of their group; if a group without <c>_</c> loses every keyword it collapses to "none".
    /// </summary>
    public static ShaderVariantEnumeration Enumerate(ShaderKeywordDeclarations? declarations, ShaderVariantStripOptions? options = null)
    {
        options ??= new ShaderVariantStripOptions();
        int cap = Math.Clamp(options.MaxVariants, 1, ShaderVariantStripOptions.HardMaxVariants);

        if (declarations == null || declarations.IsEmpty)
        {
            var only = ShaderKeywordSet.Empty;
            bool keep = options.Predicate == null || options.Predicate(only);
            return new ShaderVariantEnumeration
            {
                Variants = keep ? new[] { only } : Array.Empty<ShaderKeywordSet>(),
                TotalCombinations = 1,
                Truncated = false,
            };
        }

        HashSet<string>? usedFeatureKeywords = null;
        HashSet<string>? usedFeatureProjections = null;
        var featureKeywords = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in declarations.Groups)
            if (g.IsFeature) foreach (var k in g.Keywords) featureKeywords.Add(k);

        if (options.UsedCombinations != null && featureKeywords.Count > 0)
        {
            usedFeatureKeywords = new HashSet<string>(StringComparer.Ordinal);
            usedFeatureProjections = new HashSet<string>(StringComparer.Ordinal);
            foreach (var used in options.UsedCombinations)
            {
                if (used == null) continue;
                var proj = used.Keywords.Where(featureKeywords.Contains).ToList();
                foreach (var k in proj) usedFeatureKeywords.Add(k);
                usedFeatureProjections.Add(string.Join(";", proj));
            }
        }

        var groupOptions = new List<string[]>(declarations.Groups.Count);
        long total = 1;
        foreach (var g in declarations.Groups)
        {
            var opts = new List<string>();
            foreach (var o in g.Options)
            {
                if (ShaderKeyword.IsNone(o)) { opts.Add(o); continue; }
                if (options.IsKeywordStripped(o)) continue;
                if (g.IsFeature && usedFeatureKeywords != null && !usedFeatureKeywords.Contains(o)) continue;
                opts.Add(o);
            }
            if (g.IsFeature && usedFeatureKeywords != null && !g.HasNone && opts.Count == 0)
            {
                // A feature group without "_" must pick one keyword; keep the unstripped ones if none are used
                // and exclude them from usage matching so these variants survive.
                opts.AddRange(g.Keywords.Where(k => !options.IsKeywordStripped(k)));
                foreach (var k in g.Keywords) featureKeywords.Remove(k);
            }
            if (opts.Count == 0) opts.Add(ShaderKeyword.None);
            groupOptions.Add(opts.ToArray());
            total = total > long.MaxValue / opts.Count ? long.MaxValue : total * opts.Count;
        }

        var variants = new List<ShaderKeywordSet>();
        var seen = new HashSet<ShaderKeywordSet>();
        var idx = new int[groupOptions.Count];
        bool truncated = false;
        long iterations = 0;
        var current = new List<string>(groupOptions.Count);

        while (true)
        {
            if (++iterations > MaxIterations) { truncated = true; break; }

            current.Clear();
            for (int gi = 0; gi < groupOptions.Count; gi++)
            {
                string o = groupOptions[gi][idx[gi]];
                if (!ShaderKeyword.IsNone(o)) current.Add(o);
            }
            var set = ShaderKeywordSet.From(current);

            bool keep = true;
            if (usedFeatureProjections != null)
            {
                string proj = string.Join(";", set.Keywords.Where(featureKeywords.Contains));
                keep = proj.Length == 0 || usedFeatureProjections.Contains(proj);
            }
            if (keep && options.Predicate != null) keep = options.Predicate(set);

            if (keep && seen.Add(set))
            {
                if (variants.Count >= cap) { truncated = true; break; }
                variants.Add(set);
            }

            // Odometer step: last group varies fastest.
            int g2 = groupOptions.Count - 1;
            while (g2 >= 0)
            {
                idx[g2]++;
                if (idx[g2] < groupOptions[g2].Length) break;
                idx[g2] = 0;
                g2--;
            }
            if (g2 < 0) break;
        }

        return new ShaderVariantEnumeration
        {
            Variants = variants,
            TotalCombinations = total,
            Truncated = truncated,
        };
    }
}
