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

[Collection("EngineStaticState")]
public sealed class PhysicsQueryUpgradeTests : IDisposable
{
    const float Sqrt2 = 1.41421356f;
    static readonly SN.Quaternion Yaw45 = SN.Quaternion.CreateFromAxisAngle(SN.Vector3.UnitY, MathF.PI / 4f);
    readonly string _tempDir;

    public PhysicsQueryUpgradeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PhysQuery_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        SceneService.Clear();
        Time.Reset();
        PhysicsLayers.ResetToDefaults();
        PhysicsCache.Invalidate();
        CollisionWorld.MarkStaticBroadphaseDirty();
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "PhysQueryTest",
            RootPath = _tempDir
        });
    }

    public void Dispose()
    {
        SceneService.Clear();
        Time.Reset();
        PhysicsCache.Invalidate();
        CollisionWorld.MarkStaticBroadphaseDirty();
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    static GameObject Spawn(string name, SN.Vector3 position, Behavior collider, SN.Quaternion? rotation = null, SN.Vector3? scale = null)
    {
        var go = new GameObject(name);
        go.Transform.Position = new Vector3(position.X, position.Y, position.Z);
        if (rotation.HasValue) go.Transform.LocalRotation = rotation.Value;
        if (scale.HasValue) go.Transform.Scale = new Vector3(scale.Value.X, scale.Value.Y, scale.Value.Z);
        go.AddBehavior(collider);
        SceneService.Add(go);
        CollisionWorld.MarkStaticBroadphaseDirty();
        return go;
    }

    static void Near(SN.Vector3 expected, SN.Vector3 actual, float tol = 2e-3f)
    {
        Assert.True(SN.Vector3.Distance(expected, actual) <= tol, $"expected {expected}, got {actual}");
    }

    // ── Oriented boxes ──

    [Fact]
    public void Raycast_RotatedBox_HitsRotatedFace_AndMissesAabbOnlyCorner()
    {
        var box = new BoxCollider { Size = new Vector3(2, 2, 2) };
        Spawn("Diamond", SN.Vector3.Zero, box, Yaw45);

        Assert.True(Physics.Raycast(new SN.Vector3(-5, 0, 0.3f), SN.Vector3.UnitX, out var hit, 20f));
        Assert.Same(box, hit.Collider);
        Assert.Equal(5f - (Sqrt2 - 0.3f), hit.Distance, 3);
        Near(SN.Vector3.Normalize(new SN.Vector3(-1, 0, 1)), hit.Normal);
        Near(new SN.Vector3(-(Sqrt2 - 0.3f), 0, 0.3f), hit.Point);

        // Inside the world AABB (±√2) but outside the rotated box.
        var aabb = box.GetWorldAABB();
        Assert.True(aabb.Max.X > 1.2f && aabb.Max.Z > 1.2f);
        Assert.False(Physics.Raycast(new SN.Vector3(1.2f, 5, 1.2f), -SN.Vector3.UnitY, out _, 20f));

        Assert.True(Physics.Raycast(new SN.Vector3(0.3f, 5, 0.3f), -SN.Vector3.UnitY, out var top, 20f));
        Assert.Equal(4f, top.Distance, 3);
        Near(SN.Vector3.UnitY, top.Normal);
    }

    [Fact]
    public void BoxCollider_WorldAabb_FollowsRotationAndScale()
    {
        var box = new BoxCollider { Size = new Vector3(2, 2, 2), Center = new Vector3(1, 0, 0) };
        Spawn("Box", new SN.Vector3(10, 0, 0), box, Yaw45, new SN.Vector3(2, 1, 1));

        var obb = box.GetWorldBox();
        Near(new SN.Vector3(2, 1, 1), obb.HalfExtents);
        Assert.True(SN.Vector3.Distance(new SN.Vector3(10, 0, 0), obb.Center) > 1f);
        obb.GetAabb(out var min, out var max);
        var aabb = box.GetWorldAABB();
        Near(min, aabb.Min);
        Near(max, aabb.Max);
        Assert.Equal(1f, aabb.Max.Y - obb.Center.Y, 3);
        Assert.Equal((2f + 1f) * Sqrt2 / 2f * 2f, aabb.Max.X - aabb.Min.X, 3);
    }

    [Fact]
    public void OrientedBox_Intersect_RotatedBoxes_ReturnsNormalAndDepth()
    {
        var a = new OrientedBox(SN.Vector3.Zero, new SN.Vector3(0.5f), Yaw45);
        var b = new OrientedBox(new SN.Vector3(1.2f, 0, 0), new SN.Vector3(0.5f), SN.Quaternion.Identity);

        Assert.True(OrientedBox.Intersect(a, b, out var n, out float depth));
        Near(-SN.Vector3.UnitX, n);
        Assert.Equal(Sqrt2 / 2f + 0.5f - 1.2f, depth, 4);

        var moved = new OrientedBox(a.Center + n * (depth + 1e-3f), a.HalfExtents, Yaw45);
        Assert.False(OrientedBox.Intersect(moved, b, out _, out _));

        // AABBs overlap, but the rotated face separates them.
        var c = new OrientedBox(new SN.Vector3(0.9f, 0, 0.9f), new SN.Vector3(0.5f), SN.Quaternion.Identity);
        a.GetAabb(out var aMin, out var aMax);
        c.GetAabb(out var cMin, out var cMax);
        Assert.True(aMax.X >= cMin.X && aMax.Z >= cMin.Z);
        Assert.False(OrientedBox.Intersect(a, c, out _, out _));

        Assert.True(OrientedBox.IntersectSphere(b, new SN.Vector3(2f, 0, 0), 0.6f, out var sn, out float sd));
        Near(SN.Vector3.UnitX, sn);
        Assert.Equal(0.3f, sd, 4);
    }

    [Fact]
    public void OverlapSphere_IsExact_ExcludesBoxCornersInsideTheAabb()
    {
        var diamond = new BoxCollider { Size = new Vector3(2, 2, 2) };
        Spawn("Diamond", SN.Vector3.Zero, diamond, Yaw45);
        var cube = new BoxCollider { Size = new Vector3(2, 2, 2) };
        Spawn("Cube", new SN.Vector3(20, 0, 0), cube);

        Assert.DoesNotContain(diamond, Physics.OverlapSphere(new SN.Vector3(1.2f, 0, 1.2f), 0.3f));
        Assert.Contains(diamond, Physics.OverlapSphere(new SN.Vector3(0.8f, 0, 0.8f), 0.3f));

        Assert.DoesNotContain(cube, Physics.OverlapSphere(new SN.Vector3(21.5f, 1.5f, 1.5f), 0.8f));
        Assert.Contains(cube, Physics.OverlapSphere(new SN.Vector3(21.5f, 1.5f, 1.5f), 0.9f));
        Assert.False(Physics.CheckSphere(new SN.Vector3(21.5f, 1.5f, 1.5f), 0.8f));
        Assert.True(Physics.CheckSphere(new SN.Vector3(21.5f, 1.5f, 1.5f), 0.9f));
    }

    // ── Spheres / capsules ──

    [Fact]
    public void SphereCollider_RaycastOverlapAndAabb_UseScaledRadius()
    {
        var sphere = new SphereCollider { Radius = 0.5f };
        Spawn("Ball", SN.Vector3.Zero, sphere, scale: new SN.Vector3(2, 1, 1));

        sphere.GetWorldSphere(out var c, out float r);
        Near(SN.Vector3.Zero, c);
        Assert.Equal(1f, r, 4);
        var aabb = sphere.GetWorldAABB();
        Near(new SN.Vector3(-1), aabb.Min);

        Assert.True(Physics.Raycast(new SN.Vector3(-5, 0, 0), SN.Vector3.UnitX, out var hit, 20f));
        Assert.Same(sphere, hit.Collider);
        Assert.Equal(4f, hit.Distance, 3);
        Near(-SN.Vector3.UnitX, hit.Normal);

        Assert.False(Physics.Raycast(new SN.Vector3(-5, 0.9f, 0.9f), SN.Vector3.UnitX, out _, 20f));
        Assert.Contains(sphere, Physics.OverlapSphere(new SN.Vector3(1.4f, 0, 0), 0.5f));
        Assert.DoesNotContain(sphere, Physics.OverlapSphere(new SN.Vector3(0.9f, 0.9f, 0.9f), 0.5f));
    }

    [Fact]
    public void SphereCast_IsExact_AgainstBoxEdgeSphereAndCapsule()
    {
        var box = new BoxCollider { Size = new Vector3(2, 2, 2) };
        Spawn("Box", SN.Vector3.Zero, box);

        // AABB inflation would report 3.5 at the face; the rounded edge is touched at 3.6.
        Assert.True(Physics.SphereCast(new SN.Vector3(-5, 0, 1.3f), SN.Vector3.UnitX, 0.5f, out var hit, 20f));
        Assert.Same(box, hit.Collider);
        Assert.Equal(3.6f, hit.Distance, 3);
        Near(new SN.Vector3(-0.8f, 0, 0.6f), hit.Normal);
        Near(new SN.Vector3(-1, 0, 1), hit.Point);

        var ball = new SphereCollider { Radius = 1f };
        Spawn("Ball", new SN.Vector3(0, 0, 20), ball);
        Assert.True(Physics.SphereCast(new SN.Vector3(-5, 0, 20), SN.Vector3.UnitX, 0.5f, out var sHit, 20f));
        Assert.Same(ball, sHit.Collider);
        Assert.Equal(3.5f, sHit.Distance, 3);
        Near(new SN.Vector3(-1, 0, 20), sHit.Point);

        var capsule = new CapsuleCollider { Radius = 0.5f, Height = 3f };
        Spawn("Capsule", new SN.Vector3(0, 0, 40), capsule);
        Assert.True(Physics.SphereCast(new SN.Vector3(-5, 0, 40), SN.Vector3.UnitX, 0.25f, out var cHit, 20f));
        Assert.Same(capsule, cHit.Collider);
        Assert.Equal(4.25f, cHit.Distance, 3);

        // Capsule vs capsule (conservative advancement path).
        Assert.True(Physics.CapsuleCast(new SN.Vector3(-5, -0.5f, 40), new SN.Vector3(-5, 0.5f, 40), 0.3f,
            SN.Vector3.UnitX, out var ccHit, 20f));
        Assert.Same(capsule, ccHit.Collider);
        Assert.InRange(ccHit.Distance, 4.2f - 2e-3f, 4.2f + 2e-3f);
        Near(-SN.Vector3.UnitX, ccHit.Normal, 1e-2f);
    }

    [Fact]
    public void OverlapBox_And_OverlapCapsule_TestActualShapes()
    {
        var box = new BoxCollider { Size = new Vector3(2, 2, 2) };
        Spawn("Box", SN.Vector3.Zero, box);
        var ball = new SphereCollider { Radius = 1f };
        Spawn("Ball", new SN.Vector3(10, 0, 0), ball);
        var capsule = new CapsuleCollider { Radius = 0.5f, Height = 4f };
        Spawn("Capsule", new SN.Vector3(20, 0, 0), capsule);

        // Rotated query box: its leading corner sits 0.5·√2 in front of its centre.
        var nearBox = Physics.OverlapBox(new SN.Vector3(1.6f, 0, 0), new SN.Vector3(0.5f), Yaw45);
        Assert.Contains(box, nearBox);
        var farBox = Physics.OverlapBox(new SN.Vector3(1.8f, 0, 0), new SN.Vector3(0.5f), Yaw45);
        Assert.DoesNotContain(box, farBox);

        // Query box AABB touches the sphere, but the box corner does not.
        Assert.DoesNotContain(ball, Physics.OverlapBox(new SN.Vector3(11.3f, 1.3f, 0), new SN.Vector3(0.5f), SN.Quaternion.Identity));
        Assert.Contains(ball, Physics.OverlapBox(new SN.Vector3(11.0f, 0, 0), new SN.Vector3(0.5f), SN.Quaternion.Identity));
        Assert.True(Physics.CheckBox(new SN.Vector3(11.0f, 0, 0), new SN.Vector3(0.5f), SN.Quaternion.Identity));

        var hits = Physics.OverlapCapsule(new SN.Vector3(20.9f, -1, 0), new SN.Vector3(20.9f, 1, 0), 0.5f);
        Assert.Contains(capsule, hits);
        Assert.DoesNotContain(box, hits);
        Assert.Empty(Physics.OverlapCapsule(new SN.Vector3(21.1f, -1, 0), new SN.Vector3(21.1f, 1, 0), 0.5f));
        Assert.True(Physics.CheckCapsule(new SN.Vector3(0, 3, 0), new SN.Vector3(0, 0.5f, 0), 0.1f));

        var buffer = new Collider[1];
        Assert.Equal(1, Physics.OverlapBoxNonAlloc(SN.Vector3.Zero, new SN.Vector3(30, 5, 5), SN.Quaternion.Identity, buffer));
        var list = new List<Collider> { box };
        Assert.Equal(3, Physics.OverlapCapsuleNonAlloc(new SN.Vector3(-5, 0, 0), new SN.Vector3(25, 0, 0), 0.5f, list));
        Assert.Equal(3, list.Count);
    }

    [Fact]
    public void BoxCast_SweepsOrientedBoxAgainstBoxSphereAndCapsule()
    {
        var box = new BoxCollider { Size = new Vector3(2, 2, 2) };
        Spawn("Box", SN.Vector3.Zero, box);

        Assert.True(Physics.BoxCast(new SN.Vector3(-5, 0, 0), new SN.Vector3(0.5f), SN.Quaternion.Identity, SN.Vector3.UnitX,
            out var hit, 20f));
        Assert.Same(box, hit.Collider);
        Assert.Equal(3.5f, hit.Distance, 3);
        Near(-SN.Vector3.UnitX, hit.Normal);

        Assert.True(Physics.BoxCast(new SN.Vector3(-5, 0, 0), new SN.Vector3(0.5f), Yaw45, SN.Vector3.UnitX, out var rot, 20f));
        Assert.Equal(5f - 1f - Sqrt2 / 2f, rot.Distance, 3);

        Assert.False(Physics.BoxCast(new SN.Vector3(-5, 0, 1.6f), new SN.Vector3(0.5f), SN.Quaternion.Identity, SN.Vector3.UnitX,
            out _, 20f));

        var ball = new SphereCollider { Radius = 1f };
        Spawn("Ball", new SN.Vector3(0, 0, 20), ball);
        Assert.True(Physics.BoxCast(new SN.Vector3(-5, 0, 20), new SN.Vector3(0.5f), SN.Quaternion.Identity, SN.Vector3.UnitX,
            out var sHit, 20f));
        Assert.Same(ball, sHit.Collider);
        Assert.Equal(3.5f, sHit.Distance, 3);

        var capsule = new CapsuleCollider { Radius = 0.5f, Height = 3f };
        Spawn("Capsule", new SN.Vector3(0, 0, 40), capsule);
        Assert.True(Physics.BoxCast(new SN.Vector3(-5, 0, 40), new SN.Vector3(0.5f), SN.Quaternion.Identity, SN.Vector3.UnitX,
            out var cHit, 20f));
        Assert.Same(capsule, cHit.Collider);
        Assert.InRange(cHit.Distance, 4f - 2e-3f, 4f + 2e-3f);
    }

    [Fact]
    public void BoxCast_AgainstMeshCollider_UsesTriangles()
    {
        var mesh = new MeshCollider { Mesh = Mesh.CreateCube(2f) };
        Spawn("MeshCube", SN.Vector3.Zero, mesh);

        Assert.True(Physics.BoxCast(new SN.Vector3(0, 5, 0), new SN.Vector3(0.25f), SN.Quaternion.Identity, -SN.Vector3.UnitY,
            out var hit, 20f));
        Assert.Same(mesh, hit.Collider);
        Assert.Equal(3.75f, hit.Distance, 3);
        Near(SN.Vector3.UnitY, hit.Normal);
    }

    [Fact]
    public void ClosestPoint_WorksForEveryColliderType()
    {
        var box = new BoxCollider { Size = new Vector3(2, 2, 2) };
        Spawn("Diamond", SN.Vector3.Zero, box, Yaw45);
        var p = Physics.ClosestPoint(box, new SN.Vector3(3, 0, 0));
        Near(new SN.Vector3(Sqrt2, 0, 0), p);
        Near(new SN.Vector3(0.1f, 0.2f, 0.3f), box.ClosestPoint(new SN.Vector3(0.1f, 0.2f, 0.3f)));

        var ball = new SphereCollider { Radius = 1f };
        Spawn("Ball", new SN.Vector3(10, 0, 0), ball);
        Near(new SN.Vector3(10, 1, 0), Physics.ClosestPoint(ball, new SN.Vector3(10, 5, 0)));

        var capsule = new CapsuleCollider { Radius = 0.5f, Height = 3f };
        Spawn("Capsule", new SN.Vector3(20, 0, 0), capsule);
        Near(new SN.Vector3(20.5f, 0.5f, 0), Physics.ClosestPoint(capsule, new SN.Vector3(23, 0.5f, 0)));
        Near(new SN.Vector3(20, 1.5f, 0), Physics.ClosestPoint(capsule, new SN.Vector3(20, 5, 0)));

        var mesh = new MeshCollider { Mesh = Mesh.CreateCube(2f) };
        Spawn("MeshCube", new SN.Vector3(30, 0, 0), mesh);
        Near(new SN.Vector3(31, 0.25f, 0), Physics.ClosestPoint(mesh, new SN.Vector3(35, 0.25f, 0)));
        Near(new SN.Vector3(31, 0.25f, 0), mesh.ClosestPoint(new SN.Vector3(30.9f, 0.25f, 0)));
    }

    // ── Filtering / non-alloc ──

    [Fact]
    public void QueryTriggerInteraction_IgnoreAndCollide()
    {
        var trigger = new BoxCollider { Size = new Vector3(2, 2, 2), IsTrigger = true };
        Spawn("Trigger", SN.Vector3.Zero, trigger);

        Assert.False(Physics.Raycast(new SN.Vector3(-5, 0, 0), SN.Vector3.UnitX, out _, 20f));
        Assert.True(Physics.Raycast(new SN.Vector3(-5, 0, 0), SN.Vector3.UnitX, out var hit, 20f,
            queryTriggers: QueryTriggerInteraction.Collide));
        Assert.Same(trigger, hit.Collider);

        Assert.Contains(trigger, Physics.OverlapSphere(SN.Vector3.Zero, 0.5f));
        Assert.DoesNotContain(trigger, Physics.OverlapSphere(SN.Vector3.Zero, 0.5f, -1, QueryTriggerInteraction.Ignore));
        Assert.Contains(trigger, Physics.OverlapSphere(SN.Vector3.Zero, 0.5f, -1, QueryTriggerInteraction.Collide));
        Assert.Empty(Physics.OverlapBox(SN.Vector3.Zero, new SN.Vector3(0.5f), SN.Quaternion.Identity,
            queryTriggers: QueryTriggerInteraction.Ignore));
        Assert.False(Physics.SphereCast(new SN.Vector3(-5, 0, 0), SN.Vector3.UnitX, 0.2f, out _, 20f));
        Assert.True(Physics.SphereCast(new SN.Vector3(-5, 0, 0), SN.Vector3.UnitX, 0.2f, out _, 20f,
            queryTriggers: QueryTriggerInteraction.Collide));
        Assert.False(Physics.BoxCast(new SN.Vector3(-5, 0, 0), new SN.Vector3(0.2f), SN.Quaternion.Identity, SN.Vector3.UnitX, out _, 20f));
        Assert.Empty(Physics.RaycastAll(new SN.Vector3(-5, 0, 0), SN.Vector3.UnitX, 20f, -1, QueryTriggerInteraction.Ignore));
    }

    [Fact]
    public void RaycastNonAlloc_FillsArrayAndListSortedByDistance()
    {
        var far = new BoxCollider { Size = new Vector3(1, 1, 1) };
        Spawn("Far", new SN.Vector3(9, 0, 0), far);
        var near = new SphereCollider { Radius = 0.5f };
        Spawn("Near", new SN.Vector3(3, 0, 0), near);
        var mid = new CapsuleCollider { Radius = 0.5f };
        Spawn("Mid", new SN.Vector3(6, 0, 0), mid);

        var small = new CollisionWorld.RaycastHit[2];
        int n = Physics.RaycastNonAlloc(SN.Vector3.Zero, SN.Vector3.UnitX, small, 20f);
        Assert.Equal(2, n);
        Assert.Same(near, small[0].Collider);
        Assert.Same(mid, small[1].Collider);
        Assert.Equal(2.5f, small[0].Distance, 3);

        var big = new CollisionWorld.RaycastHit[8];
        Assert.Equal(3, Physics.RaycastNonAlloc(SN.Vector3.Zero, SN.Vector3.UnitX, big, 20f));
        Assert.Same(far, big[2].Collider);
        Assert.Equal(8.5f, big[2].Distance, 3);

        var list = new List<CollisionWorld.RaycastHit>();
        Assert.Equal(3, Physics.RaycastNonAlloc(SN.Vector3.Zero, SN.Vector3.UnitX, list, 20f));
        Assert.True(list[0].Distance <= list[1].Distance && list[1].Distance <= list[2].Distance);
        Assert.Equal(1, Physics.RaycastNonAlloc(SN.Vector3.Zero, SN.Vector3.UnitX, list, 4f));

        var all = Physics.RaycastAll(SN.Vector3.Zero, SN.Vector3.UnitX, 20f);
        Assert.Equal(new[] { "Near", "Mid", "Far" }, all.Select(h => h.GameObject!.Name).ToArray());

        var colliders = new Collider[2];
        Assert.Equal(2, Physics.OverlapSphereNonAlloc(new SN.Vector3(5, 0, 0), 10f, colliders));
    }

    [Fact]
    public void MeshCollider_TargetMeshesWorld_MatchesAllocatingEnumeration()
    {
        var go = new GameObject("Model");
        go.Transform.Position = new Vector3(5, 0, 0);
        go.AddBehavior(new MeshFilter { Mesh = Mesh.CreateCube(1f) });
        go.AddBehavior(new MeshFilter { Mesh = Mesh.CreateCube(2f) });
        var mc = new MeshCollider();
        go.AddBehavior(mc);
        SceneService.Add(go);

        var legacy = mc.EnumerateTargetMeshesWorld().ToList();
        int count = 0;
        foreach (var (mesh, world) in mc.TargetMeshesWorld())
        {
            Assert.Same(legacy[count].mesh, mesh);
            Assert.Equal(legacy[count].world, world);
            count++;
        }
        Assert.Equal(2, count);
        Assert.Equal(5f, legacy[0].world.Translation.X, 4);
    }

    // ── Heightmap terrain ──

    [Fact]
    public void Raycast_HitsHeightmapTerrain_WithSlopeNormal()
    {
        var terrain = new Terrain { ResX = 9, ResZ = 9, SizeX = 16f, SizeZ = 16f, HeightScale = 10f, UseChunking = false, AutoLoadOnStart = false };
        var go = new GameObject("Terrain");
        go.AddBehavior(terrain);
        SceneService.Add(go);
        for (int z = 0; z < 9; z++)
            for (int x = 0; x < 9; x++)
                terrain.SetHeight(x, z, 0.5f * x / 8f);
        PhysicsCache.Invalidate();
        PhysicsCache.RefreshFrame();
        CollisionWorld.MarkStaticBroadphaseDirty();
        var terrainCollider = go.Behaviors.OfType<MeshCollider>().FirstOrDefault();

        // Local x = 2 → grid x = 5 → height 0.3125 · 10.
        Assert.True(Physics.Raycast(new SN.Vector3(2, 50, 3), -SN.Vector3.UnitY, out var hit, 100f));
        Assert.Same(terrain, hit.Terrain);
        Assert.Same(go, hit.GameObject);
        Assert.Same(terrainCollider, hit.Collider);
        Assert.Equal(50f - 3.125f, hit.Distance, 2);
        Near(new SN.Vector3(2, 3.125f, 3), hit.Point, 1e-2f);
        Near(SN.Vector3.Normalize(new SN.Vector3(-0.3125f, 1, 0)), hit.Normal, 1e-3f);

        // Slanted ray crossing several cells.
        var origin = new SN.Vector3(-7, 20, -7);
        var dir = SN.Vector3.Normalize(new SN.Vector3(1, -1.2f, 0.8f));
        Assert.True(Physics.Raycast(origin, dir, out var slant, 100f));
        float expectedY = 0.5f * ((slant.Point.X + 8f) / 2f) / 8f * 10f;
        Assert.Equal(expectedY, slant.Point.Y, 2);

        Assert.False(Physics.Raycast(new SN.Vector3(20, 50, 0), -SN.Vector3.UnitY, out _, 100f));
        Assert.False(Physics.Raycast(new SN.Vector3(2, -5, 3), -SN.Vector3.UnitY, out _, 100f));

        var all = Physics.RaycastAll(new SN.Vector3(2, 50, 3), -SN.Vector3.UnitY, 100f);
        Assert.Single(all);
        Assert.Same(terrain, all[0].Terrain);

        Assert.True(Physics.SphereCast(new SN.Vector3(-6, 30, 0), -SN.Vector3.UnitY, 0.5f, out var sHit, 100f));
        Assert.Same(terrain, sHit.Terrain);
        // Flat-ish slope: the sphere bottom touches near the column height (local x = -6 → 0.0625·10).
        Assert.InRange(sHit.Distance, 30f - 0.625f - 0.5f - 0.1f, 30f - 0.625f - 0.5f + 0.1f);

        if (terrainCollider != null)
        {
            Assert.Contains(terrainCollider, Physics.OverlapSphere(new SN.Vector3(2, 3.3f, 3), 0.5f));
            Assert.DoesNotContain(terrainCollider, Physics.OverlapSphere(new SN.Vector3(2, 6f, 3), 0.5f));
        }
        Assert.True(Physics.CheckSphere(new SN.Vector3(2, 3.3f, 3), 0.5f));
        Assert.False(Physics.CheckSphere(new SN.Vector3(2, 6f, 3), 0.5f));
    }
}
