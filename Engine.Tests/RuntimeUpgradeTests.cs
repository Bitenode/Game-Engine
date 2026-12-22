using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

/// <summary>Play lifecycle for runtime objects, active-in-hierarchy, Transform world API, scripting API, fixed timestep.</summary>
[Collection("EngineStaticState")]
public sealed class RuntimeUpgradeTests : IDisposable
{
    readonly string _tempDir;

    public RuntimeUpgradeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "RuntimeUpgrade_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(_tempDir, "Scenes"));
        RuntimeLifecycle.End();
        SceneManager.Reset();
        SceneService.Clear();
        Time.Reset();
        PhysicsSettings.ResetToDefaults();
        Time.ConfigureProjectDefaults(Time.DefaultFixedDeltaTime, Time.DefaultMaximumDeltaTime, Time.DefaultMaximumFixedStepsPerFrame);
        ProjectService.SetRuntime(new Project { Id = Guid.NewGuid(), Name = "RuntimeUpgrade", RootPath = _tempDir });
    }

    public void Dispose()
    {
        RuntimeLifecycle.End();
        SceneManager.Reset();
        SceneService.Clear();
        Time.Reset();
        PhysicsSettings.ResetToDefaults();
        Time.ConfigureProjectDefaults(Time.DefaultFixedDeltaTime, Time.DefaultMaximumDeltaTime, Time.DefaultMaximumFixedStepsPerFrame);
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    sealed class Probe : Behavior
    {
        public readonly List<string> Calls = new();
        public string Label = "";
        public override void Awake() => Calls.Add(Label + "Awake");
        public override void OnEnable() { base.OnEnable(); Calls.Add(Label + "OnEnable"); }
        public override void Start() => Calls.Add(Label + "Start");
        public override void Update() => Calls.Add(Label + "Update");
        public override void OnDisable() { base.OnDisable(); Calls.Add(Label + "OnDisable"); }
        public override void OnDestroy() => Calls.Add(Label + "OnDestroy");
    }

    sealed class Marker : Behavior { }

    static void AssertNear(SN.Vector3 expected, SN.Vector3 actual, float tol = 1e-4f)
        => Assert.True(SN.Vector3.Distance(expected, actual) <= tol, $"expected {expected}, got {actual}");

    // ───────────────────────────── lifecycle

    [Fact]
    public void RuntimeSpawnedObject_GetsAwakeOnEnableThenStartBeforeFirstUpdate()
    {
        RuntimeLifecycle.Begin();
        var go = new GameObject("Spawned");
        var probe = new Probe();
        go.AddBehavior(probe);
        Assert.Empty(probe.Calls); // not in the scene yet

        SceneService.Add(go);
        Assert.Equal(new[] { "Awake", "OnEnable" }, probe.Calls);

        RuntimeLifecycle.FlushPendingStarts();
        SceneService.TickActiveBehaviors(Profiler.ScriptPhase.Update);
        Assert.Equal(new[] { "Awake", "OnEnable", "Start", "Update" }, probe.Calls);
    }

    [Fact]
    public void ComponentAddedDuringPlay_IsAwokenImmediately_AndStartedOnFlush()
    {
        var go = new GameObject("Host");
        SceneService.Add(go);
        RuntimeLifecycle.Begin();

        var probe = go.AddComponent<Probe>();
        Assert.Equal(new[] { "Awake", "OnEnable" }, probe.Calls);
        Assert.Equal(1, RuntimeLifecycle.PendingStartCount);
        RuntimeLifecycle.FlushPendingStarts();
        Assert.Equal("Start", probe.Calls[^1]);
    }

    [Fact]
    public void ComponentOnInactiveObject_WaitsUntilActivated()
    {
        var go = new GameObject("Inactive") { Enabled = false };
        SceneService.Add(go);
        RuntimeLifecycle.Begin();
        var probe = go.AddComponent<Probe>();
        Assert.Empty(probe.Calls);

        go.SetActive(true);
        Assert.Equal(new[] { "Awake", "OnEnable" }, probe.Calls);
        RuntimeLifecycle.FlushPendingStarts();
        Assert.Equal("Start", probe.Calls[^1]);
    }

    [Fact]
    public void AddBehavior_Disabled_DoesNotCallOnEnable()
    {
        var go = new GameObject("Host");
        SceneService.Add(go);
        var probe = new Probe { Enabled = false };
        go.AddBehavior(probe);
        Assert.DoesNotContain("OnEnable", probe.Calls);
        probe.Enabled = true;
        Assert.Contains("OnEnable", probe.Calls);
    }

    [Fact]
    public void TogglingAncestor_FiresOnDisableAndOnEnable_OnDescendantBehaviors()
    {
        var root = new GameObject("Root");
        var child = new GameObject("Child");
        root.AddChild(child);
        SceneService.Add(root);
        var probe = child.AddComponent<Probe>();
        probe.Calls.Clear();

        root.SetActive(false);
        Assert.Equal(new[] { "OnDisable" }, probe.Calls);
        Assert.False(probe.IsActiveAndEnabled);
        Assert.True(probe.Enabled);

        // Disabling the child while the parent is already inactive changes nothing visible.
        child.SetActive(false);
        root.SetActive(true);
        Assert.Equal(new[] { "OnDisable" }, probe.Calls);

        child.SetActive(true);
        Assert.Equal(new[] { "OnDisable", "OnEnable" }, probe.Calls);
        Assert.True(probe.IsActiveAndEnabled);
    }

    [Fact]
    public void RemoveBehavior_CallsOnDisableThenOnDestroy()
    {
        var go = new GameObject("Host");
        SceneService.Add(go);
        var probe = go.AddComponent<Probe>();
        probe.Calls.Clear();

        go.RemoveBehavior(probe);
        Assert.Equal(new[] { "OnDisable", "OnDestroy" }, probe.Calls);
        Assert.Null(probe.gameObject);
    }

    [Fact]
    public void DestroyGameObject_CallsOnDestroyOnWholeSubtree()
    {
        var root = new GameObject("Root");
        var child = new GameObject("Child");
        root.AddChild(child);
        SceneService.Add(root);
        var a = root.AddComponent<Probe>();
        var b = child.AddComponent<Probe>();

        GameObject.Destroy(root);
        Assert.Contains("OnDestroy", a.Calls);
        Assert.Contains("OnDestroy", b.Calls);
        Assert.DoesNotContain(root, SceneService.Root);
    }

    [Fact]
    public void DestroyWithDelay_UsesGameTime()
    {
        var go = new GameObject("Timed");
        SceneService.Add(go);
        RuntimeLifecycle.Begin();
        GameObject.Destroy(go, 0.5f);
        Time.BeginUpdate(0.25);
        RuntimeLifecycle.Tick();
        Assert.Contains(go, SceneService.Root);
        Time.BeginUpdate(0.3);
        RuntimeLifecycle.Tick();
        Assert.DoesNotContain(go, SceneService.Root);
    }

    // ───────────────────────────── transform world API

    [Fact]
    public void Transform_WorldPositionRotation_FollowParent()
    {
        var parent = new GameObject("Parent");
        parent.Transform.Position = new Vector3(10, 0, 0);
        parent.Transform.Rotation = new Vector3(0, 90, 0); // yaw 90°: local -Z (forward) → world -X
        var child = new GameObject("Child");
        parent.AddChild(child);
        child.Transform.Position = new Vector3(0, 0, -2);

        AssertNear(new SN.Vector3(8, 0, 0), child.Transform.WorldPosition);
        AssertNear(new SN.Vector3(-1, 0, 0), child.Transform.Forward);
        AssertNear(parent.Transform.TransformPoint(new SN.Vector3(0, 0, -2)), child.Transform.WorldPosition);
        AssertNear(new SN.Vector3(0, 0, -2), parent.Transform.InverseTransformPoint(child.Transform.WorldPosition));

        child.Transform.WorldPosition = new SN.Vector3(10, 3, 5);
        AssertNear(new SN.Vector3(10, 3, 5), child.Transform.WorldPosition);

        var want = SN.Quaternion.CreateFromYawPitchRoll(0.3f, -0.4f, 0.2f);
        child.Transform.WorldRotation = want;
        Assert.True(MathF.Abs(SN.Quaternion.Dot(want, child.Transform.WorldRotation)) > 0.9999f);
    }

    [Fact]
    public void Transform_WorldMatrixCache_InvalidatesWhenParentMoves()
    {
        var parent = new GameObject("Parent");
        var child = new GameObject("Child");
        parent.AddChild(child);
        child.Transform.Position = new Vector3(1, 0, 0);
        AssertNear(new SN.Vector3(1, 0, 0), child.Transform.WorldPosition);

        parent.Transform.Position.X = 5; // in-place vector edit
        AssertNear(new SN.Vector3(6, 0, 0), child.Transform.WorldPosition);

        parent.Transform.Scale = new Vector3(2, 2, 2);
        AssertNear(new SN.Vector3(7, 0, 0), child.Transform.WorldPosition);
        AssertNear(new SN.Vector3(2, 2, 2), child.Transform.LossyScale);
    }

    [Fact]
    public void Transform_EulerQuaternionRoundTrip_IsStable()
    {
        var rng = new System.Random(7);
        var t = new GameObject("T").Transform;
        for (int i = 0; i < 200; i++)
        {
            var q = SN.Quaternion.Normalize(new SN.Quaternion(
                (float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f,
                (float)rng.NextDouble() - 0.5f, (float)rng.NextDouble() - 0.5f));
            t.LocalRotation = q;
            Assert.True(MathF.Abs(SN.Quaternion.Dot(q, t.LocalRotation)) > 0.9999f, $"iteration {i}");
        }
    }

    [Fact]
    public void Transform_LookAt_PointsForwardAtTarget()
    {
        var t = new GameObject("Eye").Transform;
        t.Position = new Vector3(1, 2, 3);
        t.LookAt(new SN.Vector3(4, 2, -1));
        AssertNear(SN.Vector3.Normalize(new SN.Vector3(3, 0, -4)), t.Forward, 1e-3f);
        AssertNear(SN.Vector3.UnitY, t.Up, 1e-3f);
    }

    [Fact]
    public void Transform_ReplacingPositionVector_StopsListeningToOldOne()
    {
        var t = new GameObject("T").Transform;
        var old = t.Position;
        t.Position = new Vector3(1, 1, 1);
        old.X = 100;
        AssertNear(new SN.Vector3(1, 1, 1), t.WorldPosition);
    }

    // ───────────────────────────── scripting API

    [Fact]
    public void Find_ByNameAndPath_AndTags_AndTypes()
    {
        var level = new GameObject("Level");
        var door = new GameObject("Door") { Tag = "Interactable" };
        level.AddChild(door);
        var hidden = new GameObject("Hidden") { Enabled = false, Tag = "Interactable" };
        level.AddChild(hidden);
        SceneService.Add(level);
        door.AddComponent<Marker>();
        hidden.AddComponent<Marker>();

        Assert.Same(door, GameObject.Find("Door"));
        Assert.Same(door, GameObject.Find("Level/Door"));
        Assert.Same(door, GameObject.Find("/Level/Door"));
        Assert.Null(GameObject.Find("Hidden"));
        Assert.Same(door, GameObject.FindWithTag("Interactable"));
        Assert.Single(GameObject.FindGameObjectsWithTag("Interactable"));
        Assert.Single(GameObject.FindObjectsOfType<Marker>());
        Assert.Equal(2, GameObject.FindObjectsOfType<Marker>(includeInactive: true).Count);

        Assert.NotNull(level.GetComponentInChildren<Marker>());
        Assert.Null(level.GetComponent<Marker>());
        Assert.True(door.TryGetComponent<Marker>(out var m));
        Assert.Same(door, m!.gameObject);
        var knob = new GameObject("Knob");
        door.AddChild(knob);
        Assert.Same(door.GetComponent<Marker>(), knob.GetComponentInParent<Marker>());
    }

    [Fact]
    public void InstantiateGameObject_ClonesHierarchy_WithIndependentTransforms()
    {
        var original = new GameObject("Crate");
        original.Transform.Position = new Vector3(1, 2, 3);
        original.AddChild(new GameObject("Lid"));
        original.AddComponent<Marker>();
        SceneService.Add(original);

        var clone = GameObject.Instantiate(original, new SN.Vector3(5, 0, 0), SN.Quaternion.Identity)!;
        Assert.Equal("Crate(Clone)", clone.Name);
        Assert.Single(clone.Children);
        Assert.NotNull(clone.GetComponent<Marker>());
        Assert.Contains(clone, SceneService.Root);
        AssertNear(new SN.Vector3(5, 0, 0), clone.Transform.WorldPosition);

        clone.Transform.Position.X = 42;
        Assert.Equal(1, original.Transform.Position.X, 5);
    }

    [Fact]
    public void PrefabInstantiate_AtPose_ReusesParsedData_WithoutSharingVectors()
    {
        var src = new GameObject("Enemy");
        src.AddComponent<Marker>();
        var prefab = Prefab.CreateFrom(src, "Enemy.prefab");

        var a = prefab.Instantiate(new SN.Vector3(1, 0, 0), SN.Quaternion.Identity)!;
        var b = prefab.Instantiate(new SN.Vector3(2, 0, 0), SN.Quaternion.Identity)!;
        Assert.NotSame(a.Transform.Position, b.Transform.Position);
        AssertNear(new SN.Vector3(1, 0, 0), a.Transform.WorldPosition);
        AssertNear(new SN.Vector3(2, 0, 0), b.Transform.WorldPosition);
        Assert.NotNull(a.GetComponent<Marker>());
        Assert.Equal(prefab.PrefabId, b.PrefabId);

        var parent = new GameObject("Parent");
        parent.Transform.Position = new Vector3(10, 0, 0);
        SceneService.Add(parent);
        var c = prefab.Instantiate(new SN.Vector3(11, 0, 0), SN.Quaternion.Identity, parent)!;
        Assert.Same(parent, c.Parent);
        AssertNear(new SN.Vector3(11, 0, 0), c.Transform.WorldPosition);
        Assert.Equal(1, c.Transform.Position.X, 4);
    }

    [Fact]
    public void DontDestroyOnLoad_RootSurvivesSingleSceneLoad()
    {
        var scenePath = Path.Combine(_tempDir, "Scenes", "Next.scene");
        SceneSerialization.SaveScene(scenePath, new List<GameObject> { new GameObject("NextRoot") });

        var keeper = new GameObject("GameManager");
        var probe = keeper.AddComponent<Probe>();
        SceneService.Add(keeper);
        SceneService.Add(new GameObject("Temporary"));
        SceneManager.DontDestroyOnLoad(keeper);

        SceneManager.LoadScene("Next");
        Assert.True(SceneManager.ProcessPendingLoad(
            () => SceneService.ForEachActiveBehavior(b => b.__OnDestroy()), () => { }, () => { }, () => { }));

        Assert.Contains(keeper, SceneService.Root);
        Assert.Contains(SceneService.Root, g => g.Name == "NextRoot");
        Assert.DoesNotContain(SceneService.Root, g => g.Name == "Temporary");
        Assert.DoesNotContain("OnDestroy", probe.Calls);
        Assert.Contains(keeper, SceneManager.DontDestroyOnLoadObjects);
    }

    // ───────────────────────────── fixed timestep / time

    [Fact]
    public void FixedStepper_TimeScaleScalesStepCount_NotStepSize()
    {
        var stepper = new FixedStepper();
        int steps = 0;
        float seenDt = 0f;
        stepper.AfterStep = () => { steps++; seenDt = Time.fixedDeltaTime; };

        Time.timeScale = 0.5f;
        for (int i = 0; i < 60; i++) stepper.Advance(1.0 / 60.0);

        Assert.InRange(steps, 29, 31);
        Assert.Equal(1f / 60f, seenDt, 5);
        Assert.InRange(Time.fixedInterpolationFactor, 0f, 1f);
        Assert.Equal(steps, Time.fixedFrameCount);
        Assert.Equal(steps / 60f, Time.fixedTime, 3);
    }

    [Fact]
    public void FixedStepper_CapsStepsPerFrame_AndMaximumDeltaTime()
    {
        var stepper = new FixedStepper();
        Time.maximumDeltaTime = 1f;
        Time.maximumFixedStepsPerFrame = 4;
        Assert.Equal(4, stepper.Advance(0.5)); // 30 steps due, 4 allowed, rest dropped
        Assert.True(stepper.Accumulator < Time.fixedDeltaTime);

        stepper.Reset();
        Time.maximumDeltaTime = 0.06f;
        Time.maximumFixedStepsPerFrame = 100;
        Assert.Equal(3, stepper.Advance(10.0)); // clamped to 0.06 s = 3.6 steps
    }

    [Fact]
    public void FixedDeltaTime_SetterChangesStep_AndResetRestoresProjectDefault()
    {
        Time.fixedDeltaTime = 0.025f;
        var stepper = new FixedStepper();
        Assert.Equal(3, stepper.Advance(0.09));
        Assert.Equal(0.025f, Time.fixedDeltaTime, 5);

        Time.ConfigureProjectDefaults(0.01f, 0.1f, 8);
        Time.fixedDeltaTime = 0.05f;
        Time.Reset();
        Assert.Equal(0.01f, Time.fixedDeltaTime, 5);
    }

    [Fact]
    public void FixedStepper_FrozenTime_RunsNoSteps()
    {
        var stepper = new FixedStepper();
        Time.paused = true;
        Assert.Equal(0, stepper.Advance(0.5));
        Time.paused = false;
        Time.timeScale = 0f;
        Assert.Equal(0, stepper.Advance(0.5));
    }

    // ───────────────────────────── helpers

    [Fact]
    public void Mathf_And_Rand_Basics()
    {
        Assert.Equal(-10f, Mathf.DeltaAngle(355f, 345f), 4);
        Assert.Equal(20f, Mathf.DeltaAngle(350f, 10f), 4);
        Assert.Equal(0.5f, Mathf.InverseLerp(2f, 4f, 3f), 5);
        Assert.Equal(1f, Mathf.PingPong(3f, 2f), 5);
        Assert.Equal(16, Mathf.NextPowerOfTwo(9));
        float vel = 0f, x = 0f;
        for (int i = 0; i < 300; i++) x = Mathf.SmoothDamp(x, 10f, ref vel, 0.2f, float.PositiveInfinity, 1f / 60f);
        Assert.Equal(10f, x, 2);

        Rand.InitState(42);
        var first = Enumerable.Range(0, 5).Select(_ => Rand.Range(0, 100)).ToArray();
        Rand.InitState(42);
        Assert.Equal(first, Enumerable.Range(0, 5).Select(_ => Rand.Range(0, 100)).ToArray());
        for (int i = 0; i < 100; i++)
        {
            Assert.InRange(Rand.Range(-1f, 1f), -1f, 1f);
            Assert.InRange(Rand.insideUnitSphere.Length(), 0f, 1.0001f);
            Assert.Equal(1f, Rand.onUnitSphere.Length(), 3);
        }
    }

    [Fact]
    public void GameObjectPool_ReusesInstances_WithEnableDisable()
    {
        var template = new GameObject("Bullet");
        template.AddComponent<Probe>();
        SceneService.Add(template);
        var pool = new GameObjectPool(template, prewarm: 2);
        Assert.Equal(2, pool.CountInactive);

        var a = pool.Spawn(new SN.Vector3(1, 2, 3), SN.Quaternion.Identity);
        Assert.True(a.IsActiveInHierarchy);
        AssertNear(new SN.Vector3(1, 2, 3), a.Transform.WorldPosition);
        var probe = a.GetComponent<Probe>()!;
        probe.Calls.Clear();

        pool.Release(a);
        Assert.False(a.IsActiveInHierarchy);
        Assert.Equal(new[] { "OnDisable" }, probe.Calls);

        var again = pool.Spawn();
        Assert.Same(a, again);
        Assert.Equal("OnEnable", probe.Calls[^1]);
        Assert.Throws<InvalidOperationException>(() => { pool.Release(again); pool.Release(again); });
    }

    [Fact]
    public void Resources_Load_FindsPrefabInResourcesFolder_WithoutExtension()
    {
        var dir = Path.Combine(_tempDir, "Assets", "Resources", "Enemies");
        Directory.CreateDirectory(dir);
        var src = new GameObject("Orc");
        var prefab = Prefab.CreateFrom(src, Path.Combine(dir, "Orc.prefab"));
        prefab.Save();

        var loaded = Resources.Load<Prefab>("Enemies/Orc");
        Assert.NotNull(loaded);
        Assert.Equal("Orc", loaded!.Name);
        Assert.Null(Resources.Load<Prefab>("Enemies/Missing"));

        File.WriteAllText(Path.Combine(_tempDir, "Assets", "Resources", "note.txt"), "hello");
        Assert.Equal("hello", Resources.Load<string>("note"));
        Assert.Equal("hello", Resources.LoadAsync<string>("note").GetAwaiter().GetResult());
    }
}
