using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
#if !PLAYER
using Game_Engine.Core.Extensibility;
#endif

namespace Game_Engine.Core;

public static class ProjectValidator
{
    public enum Severity { Warning, Error }

    public sealed record Issue(Severity Severity, string Source, string Message)
    {
        public override string ToString() => $"{Severity}: {(string.IsNullOrEmpty(Source) ? "" : Source + ": ")}{Message}";
    }

#if !PLAYER
    /// <summary>
    /// Checks run before every player build: the build scene list, each scene's format and component types,
    /// files the asset collector could not find, and extension diagnostics. Errors make the build unusable
    /// (a scene that will not load, a component type the player cannot create); warnings are reported only.
    /// </summary>
    public static List<Issue> ValidateForBuild(Project project, IReadOnlyList<string> scenePaths, Game_Engine.Core.Editor.BuildAssetCollector.Result? collected)
    {
        var issues = new List<Issue>();
        if (ProjectTrust.IsRestricted)
            issues.Add(new Issue(Severity.Error, "Project", "The project is open in Restricted Mode, so its scripts are not compiled. Trust the project before building."));

        if (scenePaths.Count == 0)
            issues.Add(new Issue(Severity.Error, "Build", "No scenes in the build list."));

        foreach (var group in scenePaths.GroupBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            issues.Add(new Issue(Severity.Error, "Build",
                $"Scene file name '{group.Key}' is used by more than one build scene ({string.Join(", ", group.Select(p => Path.GetRelativePath(project.RootPath, p)))}). " +
                "Scenes are loaded by name in the player; rename one of them."));
        }

        var unresolvedTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scenePath in scenePaths)
        {
            var name = Path.GetFileName(scenePath);
            if (!File.Exists(scenePath))
            {
                issues.Add(new Issue(Severity.Error, name, "Scene file does not exist."));
                continue;
            }
            int fileVersion = IO.FormatVersionGuard.PeekVersion(scenePath, "version") ?? 0;
            if (fileVersion > SceneSerialization.CurrentSceneVersion)
            {
                issues.Add(new Issue(Severity.Error, name, $"Saved by a newer engine (scene format {fileVersion}, this engine reads up to {SceneSerialization.CurrentSceneVersion})."));
                continue;
            }
            SceneDTO dto;
            try { dto = SceneSerialization.ParseSceneJson(File.ReadAllText(scenePath)); }
            catch (Exception ex)
            {
                issues.Add(new Issue(Severity.Error, name, "Scene does not parse: " + ex.Message));
                continue;
            }
            foreach (var go in dto.Root)
                CheckBehaviorTypes(go, name, issues, unresolvedTypes);
        }

        if (collected != null)
        {
            foreach (var missing in collected.Unresolved)
                issues.Add(new Issue(Severity.Warning, "Assets", "Referenced file not found, not in the build: " + missing));
        }

        foreach (var line in ExtensionDiagnostics.GetValidationIssues())
            issues.Add(new Issue(Severity.Warning, "Extensions", line));
        return issues;
    }

    static readonly string[] s_editorOnlyNamespaces =
    {
        "Game_Engine.Core.Editor", "Game_Engine.Core.Extensibility", "Game_Engine.Core.UIX", "Game_Engine.Core.EditorWindows", "Game_Engine.Views"
    };

    static void CheckBehaviorTypes(GameObjectDTO go, string scene, List<Issue> issues, HashSet<string> reported)
    {
        if (go.Behaviors != null)
        {
            foreach (var b in go.Behaviors)
            {
                if (string.IsNullOrWhiteSpace(b?.Type) || !reported.Add(b.Type)) continue;
                var t = SceneSerialization.ResolveType(b.Type);
                var display = b.Type.Split(',')[0].Trim();
                if (t == null)
                {
                    issues.Add(new Issue(Severity.Error, scene, $"Component type '{display}' does not exist (object '{go.Name}'). The player would show it as a missing script."));
                    continue;
                }
                var ns = t.Namespace ?? "";
                if (Array.Exists(s_editorOnlyNamespaces, p => ns == p || ns.StartsWith(p + ".", StringComparison.Ordinal)))
                    issues.Add(new Issue(Severity.Error, scene, $"Component '{display}' is editor-only and does not exist in the player (object '{go.Name}')."));
            }
        }
        if (go.Children != null)
            foreach (var c in go.Children)
                CheckBehaviorTypes(c, scene, issues, reported);
    }
#endif

    public static IReadOnlyList<string> ValidateCurrentProject()
    {
        var project = ProjectService.Current;
        var issues = new List<string>();
        if (project == null)
        {
            issues.Add("No project is currently open.");
            return issues;
        }

        foreach (var scenePath in Directory.EnumerateFiles(project.ScenesPath, "*.scene", SearchOption.AllDirectories))
            ValidateScene(scenePath, project.RootPath, issues);

#if !PLAYER
        foreach (var line in ExtensionDiagnostics.GetValidationIssues())
            issues.Add(line);
#endif

        return issues;
    }

    private static void ValidateScene(string scenePath, string projectRoot, List<string> issues)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(scenePath));
            WalkElement(doc.RootElement, scenePath, projectRoot, issues);
        }
        catch (Exception ex)
        {
            issues.Add($"{scenePath}: failed to parse scene ({ex.Message})");
        }
    }

    private static void WalkElement(JsonElement element, string scenePath, string projectRoot, List<string> issues)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryGetPropertyIgnoreCase(element, "type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
            {
                var behaviorType = typeProp.GetString();
                if (!string.IsNullOrWhiteSpace(behaviorType) && SceneSerialization.ResolveType(behaviorType) == null)
                    issues.Add($"{scenePath}: unresolved behavior type '{behaviorType}'.");
            }

            foreach (var prop in element.EnumerateObject())
            {
                var key = prop.Name.ToLowerInvariant();
                if (prop.Value.ValueKind == JsonValueKind.String && key.Contains("path"))
                {
                    var value = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        var abs = ResolvePath(projectRoot, value);
                        if (!File.Exists(abs))
                            issues.Add($"{scenePath}: missing file for '{prop.Name}' -> {value}");
                    }
                }

                WalkElement(prop.Value, scenePath, projectRoot, issues);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                WalkElement(item, scenePath, projectRoot, issues);
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string ResolvePath(string projectRoot, string path)
    {
        if (Path.IsPathRooted(path))
            return path;
        return Path.GetFullPath(Path.Combine(projectRoot, path));
    }
}
