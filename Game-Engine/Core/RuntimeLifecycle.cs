#nullable enable
using System.Collections.Generic;

namespace Game_Engine.Core
{
    /// <summary>
    /// Play-session lifecycle for objects created after the scene's initial Awake/Start pass:
    /// prefab instances, clones, new GameObjects attached to the scene, components added at runtime,
    /// and objects activated for the first time. They get Awake (once, immediately), OnEnable, and
    /// Start before their first Update/FixedUpdate. Driven by <see cref="PlayerSimulation"/> and the editor Game view.
    /// </summary>
    public static class RuntimeLifecycle
    {
        static readonly List<Behavior> s_pendingStart = new(64);
        static readonly List<Behavior> s_startScratch = new(64);
        static readonly List<(GameObject go, float due)> s_pendingDestroy = new();

        /// <summary>True from play start until play stops (including while paused in the editor).</summary>
        public static bool IsPlaying { get; private set; }

        /// <summary>Number of components waiting for their first Start.</summary>
        public static int PendingStartCount => s_pendingStart.Count;

        public static void Begin()
        {
            IsPlaying = true;
            s_pendingStart.Clear();
            s_pendingDestroy.Clear();
        }

        public static void End()
        {
            IsPlaying = false;
            // Put the scene back in authored coordinates even when no play snapshot is restored.
            Planet.FloatingOrigin.RestoreAuthoredOrigin();
            s_pendingStart.Clear();
            s_pendingDestroy.Clear();
        }

        /// <summary>In the scene and not under an engine-hidden object (hidden subtrees are not ticked either).</summary>
        internal static bool IsLive(GameObject go) => !go.IsHiddenInChain && go.IsInScene;

        internal static void QueueStart(Behavior b) => s_pendingStart.Add(b);

        /// <summary>
        /// Called after <paramref name="go"/> was attached to a parent or the scene root. During Play, awakens every
        /// component in the active part of the subtree and queues Start for enabled ones.
        /// </summary>
        internal static void OnAttached(GameObject go)
        {
            if (!IsPlaying || go == null) return;
            if (!go.IsActiveInHierarchy) return;
            if (IsLive(go)) AwakeSubtree(go);
            else if (go.IsInScene) EnableSubtree(go);
        }

        /// <summary>Engine-hidden subtrees are not awoken or ticked, but their components still get OnEnable.</summary>
        static void EnableSubtree(GameObject go)
        {
            if (!go.Enabled) return;
            var behaviors = go.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
                if (behaviors[i] is not Component.Transform) behaviors[i].RefreshEnableState(false, true);
            var children = go.Children;
            for (int i = 0; i < children.Count; i++)
                EnableSubtree(children[i]);
        }

        static void AwakeSubtree(GameObject go)
        {
            if (!go.Enabled) return;
            if (go.HideInHierarchy) { EnableSubtree(go); return; }
            var behaviors = go.Behaviors;
            for (int i = 0; i < behaviors.Count; i++)
            {
                var b = behaviors[i];
                if (b is Component.Transform || b.IsDestroyed) continue;
                if (!b.IsAwake) b.__Awake();
                b.RefreshEnableState(true, true);
                if (!b.HasStarted && b.IsActiveAndEnabled) s_pendingStart.Add(b);
            }
            var children = go.Children;
            for (int i = 0; i < children.Count; i++)
                AwakeSubtree(children[i]);
        }

        /// <summary>Run Start on queued components that are still active and enabled. Start may spawn more objects.</summary>
        public static void FlushPendingStarts()
        {
            int guard = 0;
            while (s_pendingStart.Count > 0 && guard++ < 16)
            {
                s_startScratch.Clear();
                s_startScratch.AddRange(s_pendingStart);
                s_pendingStart.Clear();
                for (int i = 0; i < s_startScratch.Count; i++)
                {
                    var b = s_startScratch[i];
                    // Disabled ones are re-queued by RefreshEnableState when they become enabled.
                    if (b.HasStarted || b.IsDestroyed || !b.IsActiveAndEnabled) continue;
                    b.__Start();
                }
            }
            s_startScratch.Clear();
        }

        internal static void DestroyLater(GameObject go, float delaySeconds)
            => s_pendingDestroy.Add((go, Time.time + delaySeconds));

        /// <summary>Process delayed destroys whose time has come (scaled game time).</summary>
        public static void Tick()
        {
            if (s_pendingDestroy.Count == 0) return;
            float now = Time.time;
            for (int i = s_pendingDestroy.Count - 1; i >= 0; i--)
            {
                var (go, due) = s_pendingDestroy[i];
                if (due > now) continue;
                s_pendingDestroy.RemoveAt(i);
                GameObject.Destroy(go);
            }
        }
    }
}
