#if !PLAYER
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Game_Engine.Core.Editor;

/// <summary>
/// Isolated prefab editing stage. Captures a JSON snapshot of the active scene,
/// opens a single <c>.prefab</c> hierarchy in <see cref="SceneService"/> for editing
/// while preserving nested child prefab references, and on save/close restores the
/// parent scene and propagates edits to matching instances (including nested prefabs).
/// </summary>
public static class PrefabStage
{
    private static bool _isOpen;
    private static string? _currentPrefabPath;
    private static string? _currentPrefabStoredPath;
    private static string? _currentPrefabName;
    private static string? _currentPrefabId;
    private static GameObject? _stageRoot;

    // Parent scene snapshot captured upon entering the stage from a regular scene.
    private static string? _savedSceneJson;
    private static string? _savedScenePath;
    private static bool _savedSceneDirty;
    private static string? _savedSelectionPath;

    // Tracks which prefabs were saved during this stage session so Close() propagates them.
    private static bool _pendingRefreshOnClose;
    private static readonly HashSet<string> _editedPrefabIds = new(StringComparer.Ordinal);
    private static readonly HashSet<string> _editedPrefabPaths = new(StringComparer.OrdinalIgnoreCase);
    // Prefab data as it was before this session's first save, keyed by normalized absolute path.
    private static readonly Dictionary<string, string> _baselineData = new(StringComparer.OrdinalIgnoreCase);
    private static string? _openedData;
    private static List<(string Name, string? Path, string Json)> _savedAdditive = new();
    private static List<PlayModeUndoRemap.Node>? _undoCapture;
    private static bool _undoHeld;
    private static Dictionary<string, (List<object> Textures, bool Transparent)> _savedTextures = new();

    /// <summary>True when the scene set aside by the stage has unsaved changes.</summary>
    public static bool ParentSceneDirty => _isOpen && _savedSceneDirty;

    static PrefabStage()
    {
        SceneService.StageSaveOverride = () =>
        {
            if (!_isOpen) return false;
            Save();
            return true;
        };
        // Something replaced the scene without going through the editor prompt: keep a recovery copy.
        SceneService.BeforeSceneLoad = () =>
        {
            if (!_isOpen) return;
            if (_savedSceneDirty)
            {
                try { SceneRecovery.WriteRecovery("prefab stage"); }
                catch (Exception ex) { Log.Error(ex, "PrefabStage recovery"); }
            }
            ReleaseUndo(null);
            ResetStateFields();
            StageChanged?.Invoke();
        };
        SceneRecovery.HeldSceneProvider = () => _isOpen && _savedSceneJson != null
            ? (_savedScenePath, _savedSceneJson, _savedSceneDirty)
            : null;
    }

    /// <summary>True while editing a prefab in isolation.</summary>
    public static bool IsOpen => _isOpen;

    /// <summary>Absolute path to the prefab currently open in the stage, or null.</summary>
    public static string? CurrentPrefabPath => _currentPrefabPath;

    /// <summary>Display name of the prefab currently open in the stage, or null.</summary>
    public static string? CurrentPrefabName => _currentPrefabName;

    /// <summary>Root GameObject currently loaded in the isolated stage, or null.</summary>
    public static GameObject? StageRoot => _stageRoot;

    /// <summary>Raised whenever the prefab stage opens, saves, or closes.</summary>
    public static event Action? StageChanged;

    /// <summary>
    /// Open <paramref name="prefabAbsPath"/> in an isolated prefab stage.
    /// When not already in a prefab stage, snapshots the current scene, path, dirty flag,
    /// and selection so nothing in the user's open scene is lost.
    /// </summary>
    public static bool Open(string prefabAbsPath)
    {
        if (string.IsNullOrWhiteSpace(prefabAbsPath))
            return false;
        if (SceneService.PlayMode || RuntimeLifecycle.IsPlaying)
        {
            Log.Warning("[PrefabStage] Stop Play mode before editing a prefab.");
            return false;
        }

        string absPath = ResolveAbsolutePath(prefabAbsPath);
        if (!File.Exists(absPath) && !File.Exists(absPath + ".bak"))
        {
            Log.Warning($"[PrefabStage] Prefab file not found: {absPath}");
            return false;
        }

        // Always read the latest on-disk data so external edits are reflected.
        Prefab.ClearCache();
        var prefab = Prefab.Load(absPath);
        if (prefab == null || string.IsNullOrEmpty(prefab.SerializedData))
        {
            Log.Error($"[PrefabStage] Failed to load prefab: {absPath}");
            return false;
        }

        var root = SceneSerialization.DeserializeGameObjectFromJson(prefab.SerializedData);
        if (root == null)
        {
            Log.Error($"[PrefabStage] Failed to deserialize prefab hierarchy: {absPath}");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(prefab.Name))
            root.Name = prefab.Name;

        string storedPath = MakeProjectRelativeOrFull(absPath);

        // Preserve any nested child prefab links (different PrefabId/PrefabPath),
        // only stamping root & own non-nested members with this prefab's identity.
        StampOwnPrefabMembers(root, prefab.PrefabId, storedPath, isRoot: true);

        if (!_isOpen)
        {
            var additive = SceneManager.GetAdditiveRootSet();
            var roots = SceneService.Root.Where(g => g != null && !g.IsRuntimeGenerated && !additive.Contains(g)).ToList();
            _savedSceneJson = SceneSerialization.SerializeSceneJson(roots);
            _savedAdditive = SceneManager.CaptureAdditiveScenes()
                .Select(a => (a.Name, a.Path, SceneSerialization.SerializeSceneJson(a.Roots))).ToList();
            _savedScenePath = SceneService.CurrentScenePath;
            _savedSceneDirty = SceneService.IsDirty;
            _savedSelectionPath = GetHierarchyPath(SelectionService.Current);
            _savedTextures = new();
            foreach (var r in roots) CacheTextures(r, "");
            _pendingRefreshOnClose = false;
            _editedPrefabIds.Clear();
            _editedPrefabPaths.Clear();
            _baselineData.Clear();

            if (!UndoService.IsPlaySessionActive)
            {
                _undoCapture = PlayModeUndoRemap.Capture(roots);
                UndoService.BeginPlaySession();
                _undoHeld = true;
            }
            SceneManager.ClearAdditiveTracking();
        }

        // Commands recorded against the previous objects must not run in the stage.
        UndoService.Clear();
        _openedData = prefab.SerializedData;

        _isOpen = true;
        _currentPrefabPath = absPath;
        _currentPrefabStoredPath = storedPath;
        _currentPrefabName = root.Name;
        _currentPrefabId = prefab.PrefabId;
        _stageRoot = root;

        SceneService.ReplaceAll(new[] { root });
        SceneService.SetCurrentScenePath(null);
        SceneService.SetDirty(false);
        SelectionService.Set(root);

        Log.Info($"[PrefabStage] Opened prefab '{_currentPrefabName}' ({absPath})");
        StageChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Serialize <see cref="StageRoot"/> back to <see cref="CurrentPrefabPath"/>, preserving
    /// nested prefab links on child nodes, and mark parent scene instances for refresh on exit.
    /// </summary>
    public static bool Save()
    {
        if (!_isOpen || _stageRoot == null || string.IsNullOrWhiteSpace(_currentPrefabPath))
            return false;
        if (!SceneService.Root.Contains(_stageRoot))
        {
            Log.Error("[PrefabStage] The prefab root was deleted or reparented. Undo that before saving.");
            return false;
        }

        // Objects created at the top level while editing belong to the prefab.
        foreach (var extra in SceneService.Root.ToList())
        {
            if (ReferenceEquals(extra, _stageRoot) || extra.IsRuntimeGenerated) continue;
            var worldPos = extra.Transform.WorldPosition;
            var worldRot = extra.Transform.WorldRotation;
            SceneService.DetachRoot(extra);
            _stageRoot.AddChild(extra);
            extra.Transform.WorldPosition = worldPos;
            extra.Transform.WorldRotation = worldRot;
            Log.Info($"[PrefabStage] Moved '{extra.Name}' under the prefab root.");
        }

        string absPath = _currentPrefabPath;
        var existing = Prefab.Load(absPath);
        var prefab = existing ?? new Prefab
        {
            PrefabId = !string.IsNullOrWhiteSpace(_currentPrefabId)
                ? _currentPrefabId
                : Guid.NewGuid().ToString("N")
        };

        string prefabId = prefab.PrefabId;
        string storedPath = _currentPrefabStoredPath ?? MakeProjectRelativeOrFull(absPath);

        // Clear overrides on own members (do NOT strip nested child prefabs' overrides or links).
        ClearOwnOverridesRecursive(_stageRoot, prefabId, isRoot: true);
        StampOwnPrefabMembers(_stageRoot, prefabId, storedPath, isRoot: true);

        prefab.Name = string.IsNullOrWhiteSpace(_stageRoot.Name)
            ? (_currentPrefabName ?? Path.GetFileNameWithoutExtension(absPath))
            : _stageRoot.Name;
        prefab.FilePath = absPath;
        prefab.SerializedData = SceneSerialization.SerializeGameObjectToJson(_stageRoot, includeAll: true);
        try { prefab.Save(); }
        catch (Exception ex)
        {
            Log.Error($"[PrefabStage] Could not save '{absPath}': {ex.Message}");
            Prefab.ClearCache();
            return false;
        }
        if (!string.IsNullOrEmpty(_openedData))
            _baselineData.TryAdd(NormalizePathKey(absPath), _openedData);

        // Invalidate cache so both relative and absolute path lookups reload fresh data.
        Prefab.ClearCache();

        _currentPrefabId = prefabId;
        _currentPrefabName = prefab.Name;
        _pendingRefreshOnClose = true;
        if (!string.IsNullOrEmpty(prefabId))
            _editedPrefabIds.Add(prefabId);
        _editedPrefabPaths.Add(NormalizePathKey(absPath));
        if (!string.IsNullOrEmpty(storedPath))
            _editedPrefabPaths.Add(NormalizePathKey(storedPath));

        SceneService.SetDirty(false);
        Log.Success($"[PrefabStage] Saved prefab '{prefab.Name}' → {absPath}");
        StageChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Exit the isolated prefab stage, optionally saving first, restoring the snapshotted
    /// parent scene into <see cref="SceneService"/>, and propagating saved prefab edits
    /// to all matching instances (including nested prefab instances) in the restored scene.
    /// </summary>
    public static bool Close(bool saveFirst = false)
    {
        if (!_isOpen)
            return false;

        // A failed save keeps the stage open so the edits are not lost.
        if (saveFirst && !Save())
            return false;

        string? savedSceneJson = _savedSceneJson;
        string? savedScenePath = _savedScenePath;
        bool savedSceneDirty = _savedSceneDirty;
        string? savedSelectionPath = _savedSelectionPath;
        bool shouldRefresh = _pendingRefreshOnClose;
        var editedIds = new HashSet<string>(_editedPrefabIds, StringComparer.Ordinal);
        var editedPaths = new HashSet<string>(_editedPrefabPaths, StringComparer.OrdinalIgnoreCase);

        var baselines = new Dictionary<string, string>(_baselineData, StringComparer.OrdinalIgnoreCase);
        var additive = _savedAdditive;
        var textures = _savedTextures;
        var dto = SceneSerialization.ParseSceneJson(savedSceneJson!, savedScenePath);

        // The regular load path also repairs materials and rebuilds vegetation.
        var hook = SceneService.BeforeSceneLoad;
        SceneService.BeforeSceneLoad = null;
        try { SceneService.LoadFromParsedDto(dto, savedScenePath ?? ""); }
        finally { SceneService.BeforeSceneLoad = hook; }
        var restoredRoots = SceneService.Root.ToList();
        foreach (var r in restoredRoots) RestoreTextures(r, "", textures);
        ReleaseUndo(restoredRoots);
        ResetStateFields();

        foreach (var a in additive)
        {
            var added = SceneService.LoadAdditiveFromParsedDto(SceneSerialization.ParseSceneJson(a.Json, a.Path));
            SceneManager.RestoreAdditiveScene(a.Name, a.Path, added);
        }

        SceneService.SetCurrentScenePath(savedScenePath);

        int refreshed = 0;
        if (shouldRefresh)
        {
            refreshed = RefreshMatchingInstances(SceneService.Root, editedIds, editedPaths, baselines);
        }

        // Refreshed instances only exist in memory until the scene is saved.
        SceneService.SetDirty(savedSceneDirty || refreshed > 0);
        if (refreshed > 0)
            SceneService.NotifyChanged(markDirty: false);

        if (!string.IsNullOrEmpty(savedSelectionPath))
        {
            var sel = FindByHierarchyPath(SceneService.Root, savedSelectionPath);
            SelectionService.Set(sel);
        }
        else
        {
            SelectionService.Clear();
        }

        Log.Info(refreshed > 0
            ? $"[PrefabStage] Closed prefab stage and refreshed {refreshed} instance(s) in parent scene."
            : "[PrefabStage] Closed prefab stage and restored parent scene.");
        StageChanged?.Invoke();
        return true;
    }

    private static void ReleaseUndo(List<GameObject>? restored)
    {
        if (!_undoHeld)
        {
            UndoService.Clear();
            return;
        }
        _undoHeld = false;
        var capture = _undoCapture;
        _undoCapture = null;
        UndoService.EndPlaySession(restored != null && capture != null ? PlayModeUndoRemap.BuildMap(capture, restored) : null);
        if (restored == null) UndoService.Clear();
    }

    // Material textures are not serialized; carry them across the round trip like Play mode does.
    private static void CacheTextures(GameObject go, string parent)
    {
        string path = parent + "/" + go.Name;
        int i = 0;
        foreach (var b in go.Behaviors)
            if (b is Component.MeshRenderer mr)
            {
                if (mr.Material is { Textures.Count: > 0 } m)
                    _savedTextures[$"{path}#{i}"] = (new List<object>(m.Textures), m.Transparent);
                i++;
            }
        foreach (var c in go.Children) CacheTextures(c, path);
    }

    private static void RestoreTextures(GameObject go, string parent, Dictionary<string, (List<object> Textures, bool Transparent)> cache)
    {
        if (cache.Count == 0) return;
        string path = parent + "/" + go.Name;
        int i = 0;
        foreach (var b in go.Behaviors)
            if (b is Component.MeshRenderer mr)
            {
                if (mr.Material is { } m && cache.TryGetValue($"{path}#{i}", out var saved))
                {
                    m.Textures.Clear();
                    m.Textures.AddRange(saved.Textures);
                    m.Transparent = saved.Transparent;
                }
                i++;
            }
        foreach (var c in go.Children) RestoreTextures(c, path, cache);
    }

    /// <summary>
    /// Recursively refresh prefab instances under <paramref name="roots"/> that match
    /// <paramref name="targetPrefabPathOrId"/> (or all prefab instances when null/empty),
    /// preserving nested child prefab links and instance root transforms/overrides.
    /// Safe against circular nested prefab references.
    /// </summary>
    public static int RefreshNestedPrefabInstances(
        IEnumerable<GameObject> roots,
        string? targetPrefabPathOrId = null)
    {
        if (roots == null)
            return 0;

        var targetIds = new HashSet<string>(StringComparer.Ordinal);
        var targetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(targetPrefabPathOrId))
        {
            targetIds.Add(targetPrefabPathOrId);
            string resolved = ResolveAbsolutePath(targetPrefabPathOrId);
            targetPaths.Add(NormalizePathKey(targetPrefabPathOrId));
            targetPaths.Add(NormalizePathKey(resolved));
            string rel = MakeProjectRelativeOrFull(resolved);
            targetPaths.Add(NormalizePathKey(rel));

            var loaded = Prefab.Load(resolved);
            if (loaded != null && !string.IsNullOrEmpty(loaded.PrefabId))
                targetIds.Add(loaded.PrefabId);
        }

        return RefreshMatchingInstances(roots, targetIds, targetPaths);
    }

    /// <summary>
    /// Instantiate a <see cref="Prefab"/> while keeping any nested child prefab links intact
    /// (unlike <see cref="Prefab.Instantiate(GameObject?)"/> which overwrites all child IDs with the root's).
    /// </summary>
    public static GameObject? InstantiatePreservingNested(Prefab prefab, GameObject? parent = null)
    {
        if (prefab == null || string.IsNullOrEmpty(prefab.SerializedData))
            return null;

        var go = SceneSerialization.DeserializeGameObjectFromJson(prefab.SerializedData);
        if (go == null)
            return null;

        if (!string.IsNullOrWhiteSpace(prefab.Name))
            go.Name = prefab.Name;

        StampOwnPrefabMembers(go, prefab.PrefabId, prefab.FilePath, isRoot: true);
        Prefab.ApplyOverrides(go);

        if (parent != null)
            parent.AddChild(go);
        else
            SceneService.Add(go);

        return go;
    }

    private static int RefreshMatchingInstances(
        IEnumerable<GameObject> roots,
        HashSet<string> targetIds,
        HashSet<string> targetPaths,
        Dictionary<string, string>? baselines = null)
    {
        _activeBaselines = baselines;
        try { return RefreshAll(roots, targetIds, targetPaths); }
        finally { _activeBaselines = null; }
    }

    private static Dictionary<string, string>? _activeBaselines;

    private static int RefreshAll(IEnumerable<GameObject> roots, HashSet<string> targetIds, HashSet<string> targetPaths)
    {
        Prefab.ClearCache();
        bool matchAll = targetIds.Count == 0 && targetPaths.Count == 0;
        int refreshed = 0;
        var rootSnapshot = roots.ToList();
        var ancestorPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in rootSnapshot)
            RefreshSubtree(root, targetIds, targetPaths, matchAll, ancestorPaths, ref refreshed);

        return refreshed;
    }

    private static void RefreshSubtree(
        GameObject go,
        HashSet<string> targetIds,
        HashSet<string> targetPaths,
        bool matchAll,
        HashSet<string> ancestorPaths,
        ref int refreshed)
    {
        if (go == null)
            return;

        string? matchedAbsPath = null;
        if (Prefab.IsPrefabInstanceRoot(go) && MatchesTarget(go, targetIds, targetPaths, matchAll))
        {
            matchedAbsPath = ResolvePrefabFileForInstance(go, targetPaths);
            if (!string.IsNullOrEmpty(matchedAbsPath))
            {
                string cycleKey = NormalizePathKey(matchedAbsPath);
                if (ancestorPaths.Add(cycleKey))
                {
                    try
                    {
                        if (RefreshSingleInstance(go, matchedAbsPath))
                            refreshed++;
                    }
                    finally
                    {
                        ancestorPaths.Remove(cycleKey);
                    }
                }
            }
        }

        // Continue walking children so nested prefab instances inside outer instances also refresh.
        var children = go.Children.ToList();
        foreach (var child in children)
            RefreshSubtree(child, targetIds, targetPaths, matchAll, ancestorPaths, ref refreshed);
    }

    private static bool RefreshSingleInstance(GameObject instanceRoot, string prefabAbsPath)
    {
        var prefab = Prefab.Load(prefabAbsPath);
        if (prefab == null || string.IsNullOrEmpty(prefab.SerializedData))
            return false;

        string? existingPath = instanceRoot.PrefabPath;
        string stampedPath = !string.IsNullOrWhiteSpace(existingPath)
            ? existingPath
            : MakeProjectRelativeOrFull(prefabAbsPath);

        GameObject? fresh = null;
        bool merged = false;
        if (_activeBaselines != null
            && _activeBaselines.TryGetValue(NormalizePathKey(ResolveAbsolutePath(prefabAbsPath)), out var baseline))
        {
            var before = PrefabInstanceMerge.Normalize(baseline);
            var nextGo = SceneSerialization.DeserializeGameObjectFromJson(prefab.SerializedData);
            if (before != null && nextGo != null)
            {
                before.Name = prefab.Name;
                StampOwnPrefabMembers(nextGo, prefab.PrefabId, stampedPath, isRoot: true);
                var next = PrefabInstanceMerge.Normalize(nextGo);
                SceneService.DestroyDetached(nextGo);
                var current = PrefabInstanceMerge.Normalize(instanceRoot);
                fresh = SceneSerialization.InstantiateGameObjectDto(PrefabInstanceMerge.Merge(before, current, next));
                merged = true;
            }
            else if (nextGo != null) SceneService.DestroyDetached(nextGo);
        }
        fresh ??= SceneSerialization.DeserializeGameObjectFromJson(prefab.SerializedData);
        if (fresh == null)
            return false;

        var rootOverrides = new Dictionary<string, string>(instanceRoot.PrefabOverrides, StringComparer.Ordinal);
        var memberOverrides = CollectOwnMemberOverrides(instanceRoot);

        Prefab.ReplaceContents(instanceRoot, fresh, keepRootState: true);

        // Merged content is already stamped; unlinked children were added to this instance.
        if (!merged)
            StampOwnPrefabMembers(instanceRoot, prefab.PrefabId, stampedPath, isRoot: true);

        instanceRoot.PrefabOverrides.Clear();
        foreach (var kv in rootOverrides)
            instanceRoot.PrefabOverrides[kv.Key] = kv.Value;

        RestoreOwnMemberOverrides(instanceRoot, memberOverrides);
        Prefab.ApplyOverrides(instanceRoot);
        return true;
    }

    private static bool MatchesTarget(
        GameObject go,
        HashSet<string> targetIds,
        HashSet<string> targetPaths,
        bool matchAll)
    {
        if (matchAll)
            return !string.IsNullOrWhiteSpace(go.PrefabPath);

        if (!string.IsNullOrEmpty(go.PrefabId) && targetIds.Contains(go.PrefabId))
            return true;

        if (!string.IsNullOrWhiteSpace(go.PrefabPath))
        {
            if (targetPaths.Contains(NormalizePathKey(go.PrefabPath)))
                return true;
            string abs = ResolveAbsolutePath(go.PrefabPath);
            if (targetPaths.Contains(NormalizePathKey(abs)))
                return true;
        }

        return false;
    }

    private static string? ResolvePrefabFileForInstance(GameObject go, HashSet<string> targetPaths)
    {
        if (!string.IsNullOrWhiteSpace(go.PrefabPath))
        {
            string abs = ResolveAbsolutePath(go.PrefabPath);
            if (File.Exists(abs) || File.Exists(abs + ".bak"))
                return abs;
        }

        foreach (var p in targetPaths)
        {
            if (File.Exists(p) || File.Exists(p + ".bak"))
                return p;
        }

        return null;
    }

    /// <summary>
    /// Stamp <paramref name="ownPrefabId"/> and <paramref name="ownPrefabPath"/> on the root and
    /// any descendant that belongs to this prefab (or has no prefab link yet), while leaving
    /// nested child prefabs (with a different <see cref="GameObject.PrefabId"/> or
    /// <see cref="GameObject.PrefabPath"/>) untouched.
    /// </summary>
    private static void StampOwnPrefabMembers(GameObject go, string ownPrefabId, string ownPrefabPath, bool isRoot)
    {
        if (!isRoot && IsDifferentPrefabLink(go, ownPrefabId, ownPrefabPath))
            return;

        go.PrefabId = ownPrefabId;
        go.PrefabPath = ownPrefabPath;

        foreach (var child in go.Children)
            StampOwnPrefabMembers(child, ownPrefabId, ownPrefabPath, isRoot: false);
    }

    private static void ClearOwnOverridesRecursive(GameObject go, string ownPrefabId, bool isRoot)
    {
        if (!isRoot && !string.IsNullOrEmpty(go.PrefabId)
            && !string.Equals(go.PrefabId, ownPrefabId, StringComparison.Ordinal))
            return;

        go.PrefabOverrides.Clear();
        foreach (var child in go.Children)
            ClearOwnOverridesRecursive(child, ownPrefabId, isRoot: false);
    }

    private static bool IsDifferentPrefabLink(GameObject go, string ownPrefabId, string ownPrefabPath)
    {
        if (!string.IsNullOrEmpty(go.PrefabId)
            && !string.Equals(go.PrefabId, ownPrefabId, StringComparison.Ordinal))
            return true;

        if (!string.IsNullOrWhiteSpace(go.PrefabPath) && !string.IsNullOrWhiteSpace(ownPrefabPath))
        {
            string a = NormalizePathKey(ResolveAbsolutePath(go.PrefabPath));
            string b = NormalizePathKey(ResolveAbsolutePath(ownPrefabPath));
            if (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static Dictionary<string, Dictionary<string, string>> CollectOwnMemberOverrides(GameObject root)
    {
        var map = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        Walk(root, "");
        return map;

        void Walk(GameObject go, string path)
        {
            if (path.Length > 0 && go.PrefabOverrides.Count > 0)
                map[path] = new Dictionary<string, string>(go.PrefabOverrides, StringComparer.Ordinal);

            foreach (var child in go.Children)
            {
                if (string.Equals(child.PrefabId, root.PrefabId, StringComparison.Ordinal))
                    Walk(child, path.Length == 0 ? child.Name : path + "/" + child.Name);
            }
        }
    }

    private static void RestoreOwnMemberOverrides(GameObject root, Dictionary<string, Dictionary<string, string>> map)
    {
        foreach (var kv in map)
        {
            var cur = root;
            foreach (var part in kv.Key.Split('/'))
            {
                GameObject? next = null;
                foreach (var c in cur.Children)
                {
                    if (string.Equals(c.Name, part, StringComparison.Ordinal))
                    {
                        next = c;
                        break;
                    }
                }
                if (next == null)
                {
                    cur = null;
                    break;
                }
                cur = next;
            }

            if (cur == null) continue;
            foreach (var o in kv.Value)
                cur.PrefabOverrides[o.Key] = o.Value;
            Prefab.ApplyOverrides(cur);
        }
    }

    private static void ResetStateFields()
    {
        _isOpen = false;
        _currentPrefabPath = null;
        _currentPrefabStoredPath = null;
        _currentPrefabName = null;
        _currentPrefabId = null;
        _stageRoot = null;
        _savedSceneJson = null;
        _savedScenePath = null;
        _savedSceneDirty = false;
        _savedSelectionPath = null;
        _pendingRefreshOnClose = false;
        _editedPrefabIds.Clear();
        _editedPrefabPaths.Clear();
        _baselineData.Clear();
        _openedData = null;
        _savedAdditive = new();
        _savedTextures = new();
    }

    private static string ResolveAbsolutePath(string path)
    {
        try
        {
            var proj = ProjectService.Current;
            if (proj != null && !Path.IsPathRooted(path))
                return Path.GetFullPath(Path.Combine(proj.RootPath, path));
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private static string MakeProjectRelativeOrFull(string absPath)
    {
        try
        {
            var proj = ProjectService.Current;
            if (proj != null && !string.IsNullOrWhiteSpace(proj.RootPath))
            {
                var root = Path.GetFullPath(proj.RootPath);
                var full = Path.GetFullPath(absPath);
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    return Path.GetRelativePath(root, full).Replace('\\', '/');
            }
            return Path.GetFullPath(absPath);
        }
        catch
        {
            return absPath;
        }
    }

    private static string NormalizePathKey(string path)
        => path.Trim().Replace('\\', '/');

    private static string? GetHierarchyPath(GameObject? go)
    {
        if (go == null) return null;
        var parts = new List<string>();
        for (var cur = go; cur != null; cur = cur.Parent)
        {
            int idx = 0;
            if (cur.Parent != null)
                idx = Math.Max(0, cur.Parent.Children.IndexOf(cur));
            else
                idx = Math.Max(0, SceneService.Root.IndexOf(cur));
            parts.Add($"{cur.Name}[{idx}]");
        }
        parts.Reverse();
        return string.Join("/", parts);
    }

    private static GameObject? FindByHierarchyPath(IEnumerable<GameObject> roots, string path)
    {
        var segments = path.Split('/');
        IList<GameObject> level = roots as IList<GameObject> ?? roots.ToList();
        GameObject? current = null;

        for (int s = 0; s < segments.Length; s++)
        {
            var seg = segments[s];
            string name = seg;
            int preferredIdx = -1;
            int lb = seg.LastIndexOf('[');
            if (lb > 0 && seg.EndsWith(']') && int.TryParse(seg[(lb + 1)..^1], out int parsedIdx))
            {
                name = seg[..lb];
                preferredIdx = parsedIdx;
            }

            GameObject? hit = null;
            if (preferredIdx >= 0 && preferredIdx < level.Count
                && string.Equals(level[preferredIdx].Name, name, StringComparison.Ordinal))
            {
                hit = level[preferredIdx];
            }
            else
            {
                for (int i = 0; i < level.Count; i++)
                {
                    if (string.Equals(level[i].Name, name, StringComparison.Ordinal))
                    {
                        hit = level[i];
                        break;
                    }
                }
            }

            if (hit == null) return null;
            current = hit;
            level = hit.Children;
        }

        return current;
    }
}
#endif
