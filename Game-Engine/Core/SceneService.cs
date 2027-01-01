using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Threading;
using Game_Engine.Core.Component;
using Game_Engine.Core.Planet;

namespace Game_Engine.Core
{
    public static class SceneService
    {
        private static bool _suppressDirtyTracking;

        /// <summary>
        /// While true, <see cref="PlanetTerrain"/> skips applying vegetation from a synchronous .planet read so
        /// <see cref="PlanetVegetationSceneLoader"/> can deserialize off-thread after <see cref="LoadFromFile"/>.
        /// </summary>
        public static bool DeferPlanetVegetationImport { get; private set; }

        /// <summary>
        /// Editor project/scene open: create the hierarchy objects first and leave planet terrain
        /// setup until after the window has painted. Tests and play-mode reloads leave this false.
        /// </summary>
        public static bool DeferPlanetHeavyInit { get; private set; }

        /// <summary>
        /// True from the start of an editor scene reveal until the hierarchy has painted and
        /// deferred planets have initialized. Scene/Game views clear and return while set.
        /// </summary>
        public static bool EditorRevealPending { get; private set; }

        internal static void BeginEditorReveal()
        {
            DeferPlanetHeavyInit = true;
            EditorRevealPending = true;
            DeferPlanetVegetationImport = true;
        }

        internal static void EndEditorPlanetDeferral() => DeferPlanetHeavyInit = false;

        internal static void EndEditorReveal()
        {
            DeferPlanetHeavyInit = false;
            EditorRevealPending = false;
            DeferPlanetVegetationImport = false;
        }

        /// <summary>Finish planet setup that <see cref="DeferPlanetHeavyInit"/> skipped during instantiate.</summary>
        internal static void InitializeDeferredPlanets()
        {
            var planets = Component.PlanetTerrain.ActivePlanets.ToArray();
            for (int i = 0; i < planets.Length; i++)
                planets[i]?.EnsureInitializedForEditor();
        }

        private static string? _currentScenePath;
        private static bool _isDirty;

        // Backing store so we can rewire CollectionChanged when the root changes.
        private static ObservableCollection<GameObject> _root = new();
        public static string? CurrentScenePath => _currentScenePath;
        public static bool IsDirty => _isDirty;

        /// <summary>Top-level scene objects.</summary>
        public static ObservableCollection<GameObject> Root
        {
            get => _root;
            private set
            {
                if (ReferenceEquals(_root, value)) return;

                if (_root != null)
                    _root.CollectionChanged -= OnRootChanged;

                _root = value ?? new ObservableCollection<GameObject>();
                _root.CollectionChanged += OnRootChanged;
                Interlocked.Increment(ref s_sceneGeneration);

                Changed?.Invoke();
            }
        }

        static long s_sceneGeneration;

        /// <summary>Incremented whenever the whole scene is replaced (load, clear, new root collection).</summary>
        public static long SceneGeneration => Interlocked.Read(ref s_sceneGeneration);

        /// <summary>Replace the current root collection (e.g. when loading a scene).</summary>
        public static void AttachRoot(ObservableCollection<GameObject> root) => Root = root;

        /// <summary>True while Game view is in Play. Transform motion must not fire <see cref="Changed"/>.</summary>
        public static bool PlayMode { get; set; }

        static readonly List<Behavior> s_behaviorScratch = new(256);

        /// <summary>
        /// Walk enabled, visible scene behaviors without allocating per node.
        /// Snapshot first so Update can spawn/despawn safely.
        /// </summary>
        public static void ForEachActiveBehavior(Action<Behavior> action)
        {
            s_behaviorScratch.Clear();
            var roots = _root;
            for (int i = 0; i < roots.Count; i++)
                CollectActiveBehaviors(roots[i], s_behaviorScratch);
            for (int i = 0; i < s_behaviorScratch.Count; i++)
                action(s_behaviorScratch[i]);
        }

        /// <summary>
        /// Tick every active behavior for one phase. When script sampling is on,
        /// costs are attributed per type for the profiler breakdown.
        /// </summary>
        public static void TickActiveBehaviors(Profiler.ScriptPhase phase)
        {
            s_behaviorScratch.Clear();
            var roots = _root;
            for (int i = 0; i < roots.Count; i++)
                CollectActiveBehaviors(roots[i], s_behaviorScratch);
            for (int i = 0; i < s_behaviorScratch.Count; i++)
            {
                var b = s_behaviorScratch[i];
                bool wants = phase switch
                {
                    Profiler.ScriptPhase.LateUpdate => b.WantsLateUpdate,
                    Profiler.ScriptPhase.FixedUpdate => b.WantsFixedUpdate,
                    _ => b.WantsUpdate
                };
                if (!wants) continue;
                Profiler.InvokeAndRecord(b, phase);
            }
        }

        static void CollectActiveBehaviors(GameObject go, List<Behavior> dst)
        {
            if (!go.Enabled || go.HideInHierarchy) return;
            var behaviors = go.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
                dst.Add(behaviors[i]);
            var children = go.Children;
            for (int i = 0; i < children.Count; i++)
                CollectActiveBehaviors(children[i], dst);
        }

        /// <summary>Signal listeners that something in the scene changed.</summary>
        public static void NotifyChanged() => RaiseChanged(markDirty: true);
        public static void NotifyChanged(bool markDirty) => RaiseChanged(markDirty);

        /// <summary>
        /// Request Scene/Game views to redraw without marking the scene dirty
        /// (animation preview, playhead scrub).
        /// </summary>
        public static event Action? FrameRequested;
        public static void RequestFrame()
        {
            if (EngineDispatcher.CheckAccess())
                FrameRequested?.Invoke();
            else
                EngineDispatcher.Post(() => FrameRequested?.Invoke());
        }

        public static event Action? Changed;
        public static event Action<bool>? DirtyStateChanged;

        /// <summary>
        /// Fired when the entire scene is replaced (e.g. loading a new .scene file).
        /// Subscribers should perform full cleanup (flush GPU caches, clear stale references, etc.).
        /// This fires BEFORE <see cref="Changed"/> during a scene replacement.
        /// </summary>
        public static event Action? SceneReplaced;

        // convenience helpers (all notify)
        public static void Add(GameObject go)
        {
            _root.Add(go);
            RaiseChanged(markDirty: true);
        }

        public static bool Remove(GameObject go)
        {
            if (!_root.Contains(go))
                return false;
            DestroyBehaviorsRecursive(go);
            var removed = _root.Remove(go);
            if (removed)
                RaiseChanged(markDirty: true);
            return removed;
        }

        /// <summary>
        /// Remove a root or child object and run lifecycle teardown recursively.
        /// Use this for deletion; <see cref="GameObject.RemoveFromParent"/> is for reparenting.
        /// </summary>
        public static bool Destroy(GameObject go)
        {
            if (go == null)
                return false;

            bool attached = go.Parent != null || _root.Contains(go);
            if (!attached)
                return false;

            DestroyBehaviorsRecursive(go);
            if (go.Parent != null)
                go.RemoveFromParent();
            else
                _root.Remove(go);
            RaiseChanged(markDirty: true);
            return true;
        }

        public static void ReplaceAll(IEnumerable<GameObject> items)
        {
            SceneReplaced?.Invoke();

            // Tear down ALL old behaviors (including those on disabled GameObjects)
            // so that static component registries (Canvas._all, Light._allLights, etc.)
            // are properly cleaned up. __OnDestroy is idempotent (_destroyed guard).
            foreach (var go in _root)
                DestroyBehaviorsRecursive(go);

            _root.CollectionChanged -= OnRootChanged;
            _root.Clear();
            foreach (var go in items) _root.Add(go);
            _root.CollectionChanged += OnRootChanged;
            if (RuntimeLifecycle.IsPlaying)
                foreach (var go in new List<GameObject>(_root)) RuntimeLifecycle.OnAttached(go);
            Interlocked.Increment(ref s_sceneGeneration);
            RaiseChanged(markDirty: true);
        }

        /// <summary>
        /// Recursively call __OnDestroy on all behaviors in the hierarchy,
        /// including those on disabled GameObjects. This ensures static
        /// component registries are cleaned up during scene replacement.
        /// </summary>
        private static void DestroyBehaviorsRecursive(GameObject go)
        {
            foreach (var b in go.Behaviors)
            {
                try { b.__OnDestroy(); } catch { }
            }
            foreach (var child in go.Children)
                DestroyBehaviorsRecursive(child);
        }

        public static void Clear()
        {
            SceneReplaced?.Invoke();
            foreach (var go in _root)
                DestroyBehaviorsRecursive(go);
            _root.CollectionChanged -= OnRootChanged;
            _root.Clear();
            _root.CollectionChanged += OnRootChanged;
            Interlocked.Increment(ref s_sceneGeneration);
            RaiseChanged(markDirty: true);
        }

        /// <summary>Save current root to a JSON scene file.</summary>
        public static void SaveToFile(string path)
        {
            // While an isolated editor stage is open, the live roots are not the user's scene.
            if (StageSaveOverride?.Invoke() == true) return;

            var additive = SceneManager.GetAdditiveRootSet();
            var roots = new System.Collections.Generic.List<GameObject>();
            foreach (var go in Root)
            {
                if (go.IsRuntimeGenerated) continue;
                if (additive.Contains(go)) continue;
                roots.Add(go);
            }
            // Scene files always hold authored coordinates.
            var shift = new System.Numerics.Vector3(
                (float)FloatingOrigin.WorldOffsetX, (float)FloatingOrigin.WorldOffsetY, (float)FloatingOrigin.WorldOffsetZ);
            bool shifted = FloatingOrigin.IsShifted;
            if (shifted) FloatingOrigin.Rebase(shift);
            string written;
            try
            {
                written = SceneSerialization.SaveScene(path, roots);
                SceneManager.SaveLoadedAdditiveScenes();
            }
            finally
            {
                if (shifted) FloatingOrigin.Rebase(-shift);
            }
            _currentScenePath = written;
            SetDirty(false);
        }

        /// <summary>Load a JSON scene file and replace the current root.</summary>
        public static void LoadFromFile(string path)
        {
            // Parse before touching the open scene: a corrupt file must leave it intact.
            var parseWatch = System.Diagnostics.Stopwatch.StartNew();
            var dto = SceneSerialization.ReadAndParseScene(path);
            Log.Info($"[SceneLoad] Parsed '{System.IO.Path.GetFileName(path)}' in {parseWatch.ElapsedMilliseconds} ms.");
            LoadFromParsedDto(dto, path);
        }

        /// <summary>Editor hook: handles SaveToFile while an isolated stage owns the live scene.</summary>
        internal static Func<bool>? StageSaveOverride;
        /// <summary>Editor hook: runs before another scene replaces the live one.</summary>
        internal static Action? BeforeSceneLoad;

        /// <summary>Instantiate a pre-parsed scene DTO and replace the current root (main thread).</summary>
        internal static void LoadFromParsedDto(SceneDTO dto, string path)
        {
            BeforeSceneLoad?.Invoke();
            _suppressDirtyTracking = true;
            DeferPlanetVegetationImport = true;
            Component.Asteroid.DeferAppearanceUntilDraw = true;
            var loadWatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                SceneManager.ClearAdditiveTracking();
                var loaded = SceneSerialization.InstantiateScene(dto);
                long instantiated = loadWatch.ElapsedMilliseconds;
                SceneService.ReplaceAll(loaded);
                MaterialRebind.RepairScene();
                RebuildVegetation();
                PlanetVegetationSceneLoader.ScheduleHydrateAfterSceneReplace();
                Log.Info($"[SceneLoad] Instantiated '{System.IO.Path.GetFileName(path)}' in {instantiated} ms ({loadWatch.ElapsedMilliseconds} ms with rebind).");
            }
            finally
            {
                // Editor reveal keeps vegetation deferred until the hierarchy has painted
                // and deferred planets have initialized. Clearing it here made graph apply
                // save the .planet and bake a missing surface on the UI thread.
                if (!EditorRevealPending)
                    DeferPlanetVegetationImport = false;
                Component.Asteroid.DeferAppearanceUntilDraw = false;
            }
            _currentScenePath = path;
            _suppressDirtyTracking = false;
            SetDirty(false);
            Changed?.Invoke();
        }

        /// <summary>Load a JSON scene file additively, appending its root objects to the current scene.</summary>
        public static List<GameObject> LoadAdditiveFromFile(string path)
        {
            var dto = SceneSerialization.ReadAndParseScene(path);
            return LoadAdditiveFromParsedDto(dto);
        }

        /// <summary>Instantiate a pre-parsed scene DTO and append its root objects to the current scene (main thread).</summary>
        internal static List<GameObject> LoadAdditiveFromParsedDto(SceneDTO dto)
        {
            _suppressDirtyTracking = true;
            DeferPlanetVegetationImport = true;
            Component.Asteroid.DeferAppearanceUntilDraw = true;
            List<GameObject> loaded;
            try
            {
                loaded = SceneSerialization.InstantiateScene(dto);
                if (FloatingOrigin.IsShifted)
                {
                    foreach (var go in loaded)
                    {
                        var p = go.Transform.Position;
                        go.Transform.Position = new Vector3(
                            p.X - FloatingOrigin.WorldOffsetX, p.Y - FloatingOrigin.WorldOffsetY, p.Z - FloatingOrigin.WorldOffsetZ);
                    }
                }
                _root.CollectionChanged -= OnRootChanged;
                foreach (var go in loaded)
                    _root.Add(go);
                _root.CollectionChanged += OnRootChanged;
                if (RuntimeLifecycle.IsPlaying)
                    foreach (var go in loaded) RuntimeLifecycle.OnAttached(go);

                MaterialRebind.RepairScene();
                RebuildVegetation(loaded);
                PlanetVegetationSceneLoader.ScheduleHydrateAfterSceneReplace();
            }
            finally
            {
                DeferPlanetVegetationImport = false;
                Component.Asteroid.DeferAppearanceUntilDraw = false;
                _suppressDirtyTracking = false;
            }
            RaiseChanged(markDirty: false);
            return loaded;
        }

        /// <summary>Rebuild grass for any VegetationPainter with GrassBuilt=true (grass is not serialized).</summary>
        private static void RebuildVegetation(IEnumerable<GameObject>? roots = null)
        {
            try
            {
                foreach (var root in roots ?? Root)
                    RebuildVegetationRecursive(root);
            }
            catch { }
        }

        private static void RebuildVegetationRecursive(GameObject go)
        {
            foreach (var b in go.Behaviors)
            {
                if (b is Component.VegetationPainter vp && vp.GrassBuilt)
                {
                    try { vp.BuildOnTerrain(); }
                    catch (System.Exception ex) { Log.Warning($"[VegetationPainter] Rebuild failed: {ex.Message}"); }
                }
            }
            foreach (var child in go.Children)
                RebuildVegetationRecursive(child);
        }



        private static void OnRootChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (RuntimeLifecycle.IsPlaying && e.NewItems != null
                && (e.Action == NotifyCollectionChangedAction.Add || e.Action == NotifyCollectionChangedAction.Replace))
            {
                foreach (var item in e.NewItems)
                    if (item is GameObject go) RuntimeLifecycle.OnAttached(go);
            }
            RaiseChanged(markDirty: true);
        }

        /// <summary>Lifecycle teardown for an object that is not attached to the scene (no-op for already destroyed components).</summary>
        public static void DestroyDetached(GameObject go)
        {
            if (go == null) return;
            DestroyBehaviorsRecursive(go);
        }

        /// <summary>Remove a root object from the scene without destroying it (DontDestroyOnLoad carry-over).</summary>
        internal static bool DetachRoot(GameObject go)
        {
            _root.CollectionChanged -= OnRootChanged;
            try { return _root.Remove(go); }
            finally { _root.CollectionChanged += OnRootChanged; }
        }

        internal static void ReattachRoot(GameObject go)
        {
            if (_root.Contains(go)) return;
            _root.CollectionChanged -= OnRootChanged;
            try { _root.Add(go); }
            finally { _root.CollectionChanged += OnRootChanged; }
        }

        static int _pendingRaise;
        static int _pendingMarkDirty;

        private static void RaiseChanged(bool markDirty)
        {
            if (PlayMode)
                return;

            // Transform/GameObject construction (model import) may run off the UI thread.
            // SceneView/GameView handlers call Avalonia RequestNextFrameRendering and must not.
            if (!EngineDispatcher.CheckAccess())
            {
                if (markDirty && !_suppressDirtyTracking)
                    Interlocked.Exchange(ref _pendingMarkDirty, 1);
                if (Interlocked.Exchange(ref _pendingRaise, 1) != 0)
                    return;
                EngineDispatcher.Post(FlushPendingChanged);
                return;
            }

            if (markDirty && !_suppressDirtyTracking)
                SetDirty(true);
            Changed?.Invoke();
        }

        static void FlushPendingChanged()
        {
            Interlocked.Exchange(ref _pendingRaise, 0);
            var dirty = Interlocked.Exchange(ref _pendingMarkDirty, 0) == 1;
            if (PlayMode)
                return;
            if (dirty && !_suppressDirtyTracking)
                SetDirty(true);
            Changed?.Invoke();
        }

        public static void SetCurrentScenePath(string? path) => _currentScenePath = path;

        public static void SetDirty(bool dirty)
        {
            if (_isDirty == dirty) return;
            _isDirty = dirty;
            DirtyStateChanged?.Invoke(_isDirty);
        }

    }
}
