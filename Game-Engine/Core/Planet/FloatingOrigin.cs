#nullable enable
using System;
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Floating-origin world rebasing service for large-scale solar systems.
/// Keeps active gameplay coordinates near <c>(0, 0, 0)</c> in 32-bit float space while
/// accumulating the true world origin shift in 64-bit double precision.
/// </summary>
public static class FloatingOrigin
{
    public const float DefaultRebaseThreshold = 2500f;
    public const float DefaultQuantizeStep = 1f;

    /// <summary>Accumulated double-precision X offset: <c>absoluteX = worldX + WorldOffsetX</c>.</summary>
    public static double WorldOffsetX { get; private set; }

    /// <summary>Accumulated double-precision Y offset: <c>absoluteY = worldY + WorldOffsetY</c>.</summary>
    public static double WorldOffsetY { get; private set; }

    /// <summary>Accumulated double-precision Z offset: <c>absoluteZ = worldZ + WorldOffsetZ</c>.</summary>
    public static double WorldOffsetZ { get; private set; }

    /// <summary>Tuple view of the accumulated double-precision origin offset.</summary>
    public static (double X, double Y, double Z) WorldOffset => (WorldOffsetX, WorldOffsetY, WorldOffsetZ);

    /// <summary>Total number of rebases performed since the last <see cref="Reset"/>.</summary>
    public static int RebaseCount { get; private set; }

    /// <summary>Distance from world origin (meters) before <see cref="TryRebase"/> shifts the scene.</summary>
    public static float RebaseThreshold { get; set; } = DefaultRebaseThreshold;

    /// <summary>
    /// Quantization grid (meters) applied to computed rebase deltas to prevent sub-meter jitter.
    /// Set to <c>0</c> for exact continuous shifting.
    /// </summary>
    public static float QuantizeStep { get; set; } = DefaultQuantizeStep;

    /// <summary>
    /// Raised immediately after all root scene GameObjects are translated by <c>delta</c>.
    /// Listeners with cached world-space positions (planets, cameras, spacecraft) should add <c>delta</c>.
    /// </summary>
    public static event Action<SN.Vector3>? OriginRebased;

    static FloatingOrigin()
    {
        SceneService.SceneReplaced += Reset;
    }

    /// <summary>Convert a current float world position to double-precision absolute solar-system coordinates.</summary>
    public static (double X, double Y, double Z) WorldToAbsolute(SN.Vector3 worldPos)
        => (worldPos.X + WorldOffsetX, worldPos.Y + WorldOffsetY, worldPos.Z + WorldOffsetZ);

    /// <summary>Convert double-precision absolute coordinates into current rebased float world space.</summary>
    public static SN.Vector3 AbsoluteToWorld(double absX, double absY, double absZ)
        => new((float)(absX - WorldOffsetX), (float)(absY - WorldOffsetY), (float)(absZ - WorldOffsetZ));

    /// <summary>Convert a double-precision absolute tuple into current rebased float world space.</summary>
    public static SN.Vector3 AbsoluteToWorld((double X, double Y, double Z) abs)
        => AbsoluteToWorld(abs.X, abs.Y, abs.Z);

    /// <summary>
    /// Compute the quantized rebase translation delta that brings <paramref name="targetWorldPos"/> back near the origin.
    /// </summary>
    public static SN.Vector3 ComputeRebaseDelta(SN.Vector3 targetWorldPos, float quantizeStep = DefaultQuantizeStep)
    {
        if (quantizeStep > 1e-5f && float.IsFinite(quantizeStep))
        {
            float dx = -MathF.Round(targetWorldPos.X / quantizeStep) * quantizeStep;
            float dy = -MathF.Round(targetWorldPos.Y / quantizeStep) * quantizeStep;
            float dz = -MathF.Round(targetWorldPos.Z / quantizeStep) * quantizeStep;
            return new SN.Vector3(dx, dy, dz);
        }
        return -targetWorldPos;
    }

    /// <summary>
    /// If <paramref name="targetWorldPos"/> exceeds <paramref name="thresholdOverride"/> (or <see cref="RebaseThreshold"/>),
    /// shifts the entire scene back toward the origin and returns <c>true</c>.
    /// </summary>
    public static bool TryRebase(SN.Vector3 targetWorldPos, float? thresholdOverride = null, float? quantizeStepOverride = null)
    {
        if (!float.IsFinite(targetWorldPos.X) || !float.IsFinite(targetWorldPos.Y) || !float.IsFinite(targetWorldPos.Z))
            return false;

        float threshold = MathF.Max(1f, thresholdOverride ?? RebaseThreshold);
        if (targetWorldPos.LengthSquared() <= threshold * threshold)
            return false;

        float qStep = quantizeStepOverride ?? QuantizeStep;
        var delta = ComputeRebaseDelta(targetWorldPos, qStep);
        if (delta.LengthSquared() < 1e-6f)
            return false;

        Rebase(delta);
        return true;
    }

    /// <summary>
    /// Shift every root <see cref="GameObject"/> in <see cref="SceneService.Root"/> by <paramref name="delta"/>,
    /// update the double-precision offset, dirty the static physics broadphase, and raise <see cref="OriginRebased"/>.
    /// </summary>
    public static void Rebase(SN.Vector3 delta)
    {
        if (!float.IsFinite(delta.X) || !float.IsFinite(delta.Y) || !float.IsFinite(delta.Z))
            return;
        if (delta.LengthSquared() < 1e-12f)
            return;

        WorldOffsetX -= delta.X;
        WorldOffsetY -= delta.Y;
        WorldOffsetZ -= delta.Z;
        RebaseCount++;

        var roots = SceneService.Root;
        for (int i = 0; i < roots.Count; i++)
            if (roots[i] is { } root) TranslateRoot(root, delta);

        // Planets first: everything else may query their center while shifting.
        var planets = PlanetTerrain.ActivePlanets;
        for (int i = 0; i < planets.Count; i++)
            planets[i]?.OnOriginRebased(delta);
        for (int i = 0; i < roots.Count; i++)
            if (roots[i] is { } root) ShiftCachedState(root, delta);
        PlanetLifeStreaming.ShiftRoofs(delta, null);

        CollisionWorld.MarkStaticBroadphaseDirty();
        PhysicsCache.Invalidate();

        var handlers = OriginRebased;
        if (handlers != null)
        {
            foreach (var d in handlers.GetInvocationList())
            {
                try { ((Action<SN.Vector3>)d)(delta); }
                catch (Exception ex) { Log.Error(ex, "FloatingOrigin.OriginRebased"); }
            }
        }
    }

    /// <summary>True once the world has been shifted away from the authored scene coordinates.</summary>
    public static bool IsShifted => WorldOffsetX != 0.0 || WorldOffsetY != 0.0 || WorldOffsetZ != 0.0;

    /// <summary>
    /// Automatic rebasing and orbital motion are off while a network session runs: peers exchange
    /// raw world positions and would disagree about where the origin is.
    /// </summary>
    public static bool AutomaticShiftAllowed => !Game_Engine.Core.Networking.NetworkManager.IsActive;

    /// <summary>Undo every rebase so the scene is back in its authored coordinates.</summary>
    public static void RestoreAuthoredOrigin()
    {
        if (IsShifted)
            Rebase(new SN.Vector3((float)WorldOffsetX, (float)WorldOffsetY, (float)WorldOffsetZ));
        WorldOffsetX = WorldOffsetY = WorldOffsetZ = 0.0;
        RebaseCount = 0;
    }

    /// <summary>Move a root object and the world-space state cached on it (used when a planet carries its occupants).</summary>
    internal static void CarryRoot(GameObject root, SN.Vector3 delta)
    {
        TranslateRoot(root, delta);
        ShiftCachedState(root, delta);
    }

    static void TranslateRoot(GameObject root, SN.Vector3 delta)
    {
        var pos = root.Transform.Position;
        root.Transform.Position = new Vector3(pos.X + delta.X, pos.Y + delta.Y, pos.Z + delta.Z);
    }

    /// <summary>Shift world-space positions cached by components in <paramref name="go"/>'s subtree.</summary>
    internal static void ShiftCachedState(GameObject go, SN.Vector3 delta)
    {
        var behaviors = go.Behaviors;
        for (int i = 0; i < behaviors.Count; i++)
        {
            try
            {
                switch (behaviors[i])
                {
                    case Transform: break;
                    case Rigidbody rb: rb.ShiftCachedWorld(delta); break;
                    case RigidbodyPlayer player: player.ShiftCachedWorld(delta); break;
                    case CharacterController cc: cc.ShiftCachedWorld(delta); break;
                    case Camera cam:
                        cam.LookEye += delta;
                        if (delta.LengthSquared() > 100f) cam.InvalidateTemporalHistory = true;
                        break;
                    case Game_Engine.Core.VirtualCamera.VirtualCamera vcam: vcam.ShiftCachedWorld(delta); break;
                    case ParticleEmitter emitter: emitter.ShiftCachedWorld(delta); break;
                    case PlanetVegetationSystem veg: veg.ShiftCachedWorld(delta); break;
                    case PlanetFaunaTableBehavior fauna: fauna.ShiftCachedWorld(delta); break;
                    case PlanetNavRegion region: region.Grid.Translate(delta); break;
                    case PlanetTool tool: tool.ShiftCachedWorld(delta); break;
                    case SpacecraftController ship: ship.ShiftCachedWorld(delta); break;
                    case AudioSource src: src.ShiftCachedWorld(delta); break;
                    case AudioListener listener: listener.ShiftCachedWorld(delta); break;
                    case PhysicsJoint joint: joint.ShiftCachedWorld(delta); break;
                }
            }
            catch (Exception ex) { Log.Error(ex, "FloatingOrigin.ShiftCachedState"); }
        }
        var children = go.Children;
        for (int i = 0; i < children.Count; i++)
            ShiftCachedState(children[i], delta);
    }

    /// <summary>Reset accumulated offset and restore default threshold/quantization.</summary>
    public static void Reset()
    {
        WorldOffsetX = 0.0;
        WorldOffsetY = 0.0;
        WorldOffsetZ = 0.0;
        RebaseCount = 0;
        RebaseThreshold = DefaultRebaseThreshold;
        QuantizeStep = DefaultQuantizeStep;
    }
}

/// <summary>
/// Attachable tracker component that automatically rebases the world via <see cref="FloatingOrigin"/>
/// whenever the owner GameObject (or main camera) moves beyond <see cref="RebaseThreshold"/>.
/// </summary>
[ComponentCategory("Environment")]
public sealed class FloatingOriginTracker : Behavior
{
    [Persist] public float RebaseThreshold { get; set; } = FloatingOrigin.DefaultRebaseThreshold;
    [Persist] public float QuantizeStep { get; set; } = FloatingOrigin.DefaultQuantizeStep;
    [Persist] public bool TrackMainCamera { get; set; } = false;
    /// <summary>Runtime-only opt-in for tooling and tests. Never saved, so an edited scene cannot drift.</summary>
    public bool SimulateInEditMode { get; set; } = false;

    Camera? _camera;

    /// <summary>Optional explicit runtime target to track instead of this GameObject.</summary>
    public GameObject? TargetOverride { get; set; }

    public override void LateUpdate()
    {
        if (!SceneService.PlayMode && !SimulateInEditMode)
            return;
        if (!FloatingOrigin.AutomaticShiftAllowed)
            return;

        CheckRebase();
    }

    /// <summary>Evaluate the tracked target's world position and trigger a floating-origin rebase if needed.</summary>
    public bool CheckRebase()
    {
        SN.Vector3 targetPos;
        if (TargetOverride != null)
        {
            targetPos = TargetOverride.Transform.WorldPosition;
        }
        else if (TrackMainCamera && ResolveMainCamera() is { } mainCam)
        {
            targetPos = mainCam.UseLookOverride ? mainCam.LookEye : mainCam.Transform.WorldPosition;
        }
        else if (gameObject != null)
        {
            targetPos = Transform.WorldPosition;
        }
        else
        {
            return false;
        }

        return FloatingOrigin.TryRebase(targetPos, RebaseThreshold, QuantizeStep);
    }

    Camera? ResolveMainCamera()
    {
        var registered = CameraService.MainOrFirst();
        if (registered != null && registered.IsActiveAndEnabled) return registered;
        if (_camera != null && _camera.IsActiveAndEnabled && _camera.gameObject?.IsInScene == true) return _camera;
        return _camera = FindMainCamera();
    }

    static Camera? FindMainCamera()
    {
        Camera? fallback = null;
        foreach (var cam in SceneQuery.FindBehaviors<Camera>())
        {
            if (!cam.IsActiveAndEnabled) continue;
            if (cam.IsMain) return cam;
            fallback ??= cam;
        }
        return fallback;
    }
}
