using System;
using System.Collections.Generic;
using System.IO;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class PhysicsCallbackTests : IDisposable
{
    const float Dt = 1f / 60f;
    readonly string _tempDir;

    public PhysicsCallbackTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PhysCallbacks_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        SceneService.Clear();
        Time.Reset();
        PhysicsLayers.ResetToDefaults();
        Physics2D.ResetContacts();
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "PhysCallbackTest",
            RootPath = _tempDir
        });
    }

    public void Dispose()
    {
        SceneService.Clear();
        Physics2D.ResetContacts();
        Time.Reset();
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    sealed class Recorder : Behavior
    {
        public int TriggerEnter2D, TriggerStay2D, TriggerExit2D;
        public int CollisionEnter2D, CollisionStay2D, CollisionExit2D;
        public int CollisionEnter3D, CollisionStay3D, CollisionExit3D;
        public Collider2D? LastTrigger;
        public Collision2D? LastCollision2D;
        public Collision? LastCollision3D;

        public override void OnTriggerEnter2D(Collider2D other) { TriggerEnter2D++; LastTrigger = other; }
        public override void OnTriggerStay2D(Collider2D other) { TriggerStay2D++; }
        public override void OnTriggerExit2D(Collider2D other) { TriggerExit2D++; }
        public override void OnCollisionEnter2D(Collision2D c) { CollisionEnter2D++; LastCollision2D = c; }
        public override void OnCollisionStay2D(Collision2D c) { CollisionStay2D++; LastCollision2D = c; }
        public override void OnCollisionExit2D(Collision2D c) { CollisionExit2D++; }
        public override void OnCollisionEnter(Collision c) { CollisionEnter3D++; LastCollision3D = c; }
        public override void OnCollisionStay(Collision c) { CollisionStay3D++; LastCollision3D = c; }
        public override void OnCollisionExit(Collision c) { CollisionExit3D++; LastCollision3D = c; }
    }

    static GameObject Make2D(string name, float x, float y, params Behavior[] behaviors)
    {
        var go = new GameObject(name);
        go.Transform.Position = new Vector3(x, y, 0);
        foreach (var b in behaviors) go.AddBehavior(b);
        SceneService.Add(go);
        return go;
    }

    static void Step2D(int steps)
    {
        for (int i = 0; i < steps; i++) Physics2D.Step(Dt);
    }

    // ───────────────────────────────────────────── 2D queries

    [Fact]
    public void Physics2D_Raycast_HitsBoxCircleAndTile_WithNormalAndDistance()
    {
        var box = new BoxCollider2D { SizeX = 1f, SizeY = 1f };
        Make2D("Box", 5f, 0f, box);
        var circle = new CircleCollider2D { Radius = 0.5f };
        Make2D("Circle", 0f, 5f, circle);
        var mapGo = new GameObject("Map");
        mapGo.Transform.Position = new Vector3(-20, 0, 0);
        var map = new Tilemap { Width = 4, Height = 4, CellSize = 1f };
        mapGo.AddBehavior(map);
        SceneService.Add(mapGo);
        map.SetTile(1, 0, 1, collision: true); // world x [-19,-18], y [0,1]

        var hitBox = Physics2D.Raycast(SN.Vector2.Zero, new SN.Vector2(1, 0));
        Assert.True(hitBox);
        Assert.Same(box, hitBox.collider);
        Assert.Equal(4.5f, hitBox.distance, 3);
        Assert.Equal(-1f, hitBox.normal.X, 3);
        Assert.Equal(4.5f, hitBox.point.X, 3);

        var hitCircle = Physics2D.Raycast(SN.Vector2.Zero, new SN.Vector2(0, 2), 10f);
        Assert.True(hitCircle.Hit);
        Assert.Same(circle, hitCircle.collider);
        Assert.Equal(4.5f, hitCircle.distance, 3);
        Assert.Equal(-1f, hitCircle.normal.Y, 3);
        Assert.Equal(0.45f, hitCircle.fraction, 3);

        var hitTile = Physics2D.Raycast(new SN.Vector2(-10f, 0.5f), new SN.Vector2(-1, 0));
        Assert.True(hitTile);
        Assert.Null(hitTile.collider);
        Assert.Same(map, hitTile.tilemap);
        Assert.Same(mapGo, hitTile.gameObject);
        Assert.Equal(8f, hitTile.distance, 3);
        Assert.Equal(1f, hitTile.normal.X, 3);

        var down = Physics2D.Raycast(new SN.Vector2(-18.5f, 3f), new SN.Vector2(0, -1));
        Assert.True(down);
        Assert.Equal(2f, down.distance, 3);
        Assert.Equal(1f, down.normal.Y, 3);

        Assert.False(Physics2D.Raycast(SN.Vector2.Zero, new SN.Vector2(1, 0), 3f));
        Assert.False(Physics2D.Raycast(SN.Vector2.Zero, new SN.Vector2(0, -1)));
        Assert.False(Physics2D.Raycast(SN.Vector2.Zero, new SN.Vector2(1, 0), 100f, layerMask: 1 << 5));
    }

    [Fact]
    public void Physics2D_RaycastAndOverlap_TriggersOptionalAndTilesReported()
    {
        var box = new BoxCollider2D();
        Make2D("Box", 5f, 0f, box);
        var trigger = new BoxCollider2D { IsTrigger = true };
        Make2D("Trigger", 2f, 0f, trigger);
        var mapGo = new GameObject("Map");
        var map = new Tilemap { Width = 4, Height = 4, CellSize = 1f };
        mapGo.Transform.Position = new Vector3(-10, -10, 0);
        mapGo.AddBehavior(map);
        SceneService.Add(mapGo);
        map.SetTile(0, 0, 1, collision: true); // world [-10,-9]

        Assert.Same(box, Physics2D.Raycast(SN.Vector2.Zero, SN.Vector2.UnitX).collider);
        var withTriggers = Physics2D.Raycast(SN.Vector2.Zero, SN.Vector2.UnitX, 100f, -1, QueryTriggerInteraction.Collide);
        Assert.Same(trigger, withTriggers.collider);
        Assert.Equal(1.5f, withTriggers.distance, 3);

        var all = Physics2D.RaycastAll(SN.Vector2.Zero, SN.Vector2.UnitX, 100f, -1, QueryTriggerInteraction.Collide);
        Assert.Equal(2, all.Length);
        Assert.True(all[0].distance < all[1].distance);

        Assert.Same(box, Physics2D.OverlapCircle(new SN.Vector2(5.9f, 0f), 0.5f));
        Assert.Null(Physics2D.OverlapCircle(new SN.Vector2(2f, 0f), 0.2f));
        Assert.Same(trigger, Physics2D.OverlapCircle(new SN.Vector2(2f, 0f), 0.2f, -1, QueryTriggerInteraction.Collide));
        Assert.Contains(box, Physics2D.OverlapBoxAll(new SN.Vector2(3.5f, 0f), new SN.Vector2(4f, 1f)));
        Assert.DoesNotContain(trigger, Physics2D.OverlapBoxAll(new SN.Vector2(3.5f, 0f), new SN.Vector2(4f, 1f)));

        Assert.True(Physics2D.CheckBox(new SN.Vector2(-9.5f, -9.5f), new SN.Vector2(0.2f, 0.2f)));
        Assert.True(Physics2D.CheckCircle(new SN.Vector2(-8.8f, -9.5f), 0.3f));
        Assert.False(Physics2D.CheckCircle(new SN.Vector2(-8.5f, -9.5f), 0.3f));
        var cols = new List<Collider2D>();
        var maps = new List<Tilemap>();
        int n = Physics2D.OverlapBoxNonAlloc(new SN.Vector2(-9.5f, -9.5f), SN.Vector2.One, cols, maps);
        Assert.Equal(1, n);
        Assert.Same(map, Assert.Single(maps));
    }

    // ───────────────────────────────────────────── 2D triggers

    [Fact]
    public void Physics2D_Trigger_EnterStayExit_OnBothObjects()
    {
        var zoneRec = new Recorder();
        var zone = new BoxCollider2D { SizeX = 2f, SizeY = 2f, IsTrigger = true };
        Make2D("Zone", 0f, 0f, zone, zoneRec);

        var bodyRec = new Recorder();
        var bodyCol = new BoxCollider2D { SizeX = 0.5f, SizeY = 0.5f };
        var rb = new Rigidbody2D { UseGravity = false, Drag = 0f };
        Make2D("Body", -5f, 0f, bodyCol, rb, bodyRec);
        rb.VelocityX = 6f; // 0.1 per step

        Step2D(120);

        Assert.Equal(1, bodyRec.TriggerEnter2D);
        Assert.Equal(1, bodyRec.TriggerExit2D);
        Assert.InRange(bodyRec.TriggerStay2D, 15, 30);
        Assert.Same(zone, bodyRec.LastTrigger);
        Assert.Equal(1, zoneRec.TriggerEnter2D);
        Assert.Equal(1, zoneRec.TriggerExit2D);
        Assert.Same(bodyCol, zoneRec.LastTrigger);
        Assert.Equal(0, bodyRec.CollisionEnter2D); // triggers never collide
    }

    [Fact]
    public void Physics2D_Trigger_ExitFiresWhenColliderDisabled()
    {
        var zoneRec = new Recorder();
        Make2D("Zone", 0f, 0f, new BoxCollider2D { SizeX = 2f, SizeY = 2f, IsTrigger = true }, zoneRec);
        var bodyCol = new CircleCollider2D { Radius = 0.25f };
        Make2D("Body", 0f, 0f, bodyCol, new Rigidbody2D { UseGravity = false });

        Step2D(3);
        Assert.Equal(1, zoneRec.TriggerEnter2D);
        Assert.Equal(2, zoneRec.TriggerStay2D);

        bodyCol.Enabled = false;
        Assert.Equal(1, zoneRec.TriggerExit2D);
        Step2D(2);
        Assert.Equal(1, zoneRec.TriggerExit2D);
    }

    [Fact]
    public void Physics2D_Frozen_DoesNotStepOrRaiseEvents()
    {
        var zoneRec = new Recorder();
        Make2D("Zone", 0f, 0f, new BoxCollider2D { SizeX = 2f, SizeY = 2f, IsTrigger = true }, zoneRec);
        Make2D("Body", 0f, 0f, new BoxCollider2D(), new Rigidbody2D { UseGravity = false });
        Time.paused = true;
        Step2D(5);
        Assert.Equal(0, zoneRec.TriggerEnter2D);
        Time.paused = false;
        Step2D(1);
        Assert.Equal(1, zoneRec.TriggerEnter2D);
    }

    // ───────────────────────────────────────────── 2D resolution

    [Fact]
    public void Physics2D_CeilingHit_ZeroesVelocityY()
    {
        Make2D("Ceiling", 0f, 2f, new BoxCollider2D { SizeX = 4f, SizeY = 1f }); // y [1.5, 2.5]
        var rb = new Rigidbody2D { UseGravity = false, Drag = 0f };
        var go = Make2D("Body", 0f, 0f, new BoxCollider2D(), rb);
        rb.VelocityY = 30f;

        Step2D(5);

        Assert.Equal(0f, rb.VelocityY);
        Assert.True(rb.IsTouchingCeiling);
        Assert.False(rb.IsGrounded);
        Assert.InRange((float)go.Transform.Position.Y, 0.99f, 1.001f);
    }

    [Fact]
    public void Physics2D_WallHit_ZeroesVelocityX()
    {
        Make2D("Wall", 3f, 0f, new BoxCollider2D { SizeX = 1f, SizeY = 4f }); // x [2.5, 3.5]
        var rb = new Rigidbody2D { UseGravity = false, Drag = 0f };
        var go = Make2D("Body", 0f, 0f, new BoxCollider2D(), rb);
        rb.VelocityX = 30f;

        Step2D(6);

        Assert.Equal(0f, rb.VelocityX);
        Assert.True(rb.IsTouchingWall);
        Assert.InRange((float)go.Transform.Position.X, 1.99f, 2.001f);
    }

    [Fact]
    public void Physics2D_Circle_RestsOnBox_WithCollisionEnterStayExit()
    {
        var groundRec = new Recorder();
        var ground = new BoxCollider2D { SizeX = 10f, SizeY = 1f }; // top y = 0.5
        Make2D("Ground", 0f, 0f, ground, groundRec);

        var rec = new Recorder();
        var circle = new CircleCollider2D { Radius = 0.5f };
        var rb = new Rigidbody2D();
        var go = Make2D("Ball", 0.3f, 3f, circle, rb, rec);

        Step2D(120);

        Assert.InRange((float)go.Transform.Position.Y, 0.98f, 1.02f);
        Assert.Equal(0.3f, (float)go.Transform.Position.X, 3);
        Assert.True(rb.IsGrounded);
        Assert.Equal(1, rec.CollisionEnter2D);
        Assert.True(rec.CollisionStay2D > 30);
        Assert.Equal(0, rec.CollisionExit2D);
        Assert.Same(ground, rec.LastCollision2D!.collider);
        Assert.Same(circle, rec.LastCollision2D.otherCollider);
        Assert.True(rec.LastCollision2D.normal.Y > 0.99f);
        Assert.Equal(1, groundRec.CollisionEnter2D);
        Assert.Same(circle, groundRec.LastCollision2D!.collider);
        Assert.Same(rb, groundRec.LastCollision2D.rigidbody);
        Assert.True(groundRec.LastCollision2D.normal.Y < -0.99f);

        rb.AddImpulse(new SN.Vector2(0f, 10f)); // mass 1 → +10 u/s
        Step2D(3);
        Assert.Equal(1, rec.CollisionExit2D);
        Assert.Equal(1, groundRec.CollisionExit2D);
        Assert.False(rb.IsGrounded);
    }

    [Fact]
    public void Physics2D_Circle_RestsOnTile_TilemapCollisionHasNullCollider()
    {
        var mapGo = new GameObject("Map");
        var map = new Tilemap { Width = 4, Height = 4, CellSize = 1f };
        mapGo.AddBehavior(map);
        SceneService.Add(mapGo);
        map.SetTile(1, 0, 1, collision: true);
        map.SetTile(2, 0, 1, collision: true);

        var rec = new Recorder();
        var rb = new Rigidbody2D();
        var go = Make2D("Ball", 2.0f, 3f, new CircleCollider2D { Radius = 0.4f }, rb, rec);
        Step2D(120);

        Assert.InRange((float)go.Transform.Position.Y, 1.38f, 1.42f);
        Assert.True(rb.IsGrounded);
        Assert.Equal(1, rec.CollisionEnter2D);
        Assert.Null(rec.LastCollision2D!.collider);
        Assert.True(rec.LastCollision2D.IsTilemap);
        Assert.Same(mapGo, rec.LastCollision2D.gameObject);
    }

    [Fact]
    public void Rigidbody2D_AddsBoxColliderOnlyWhenNoCollider2D()
    {
        var withCircle = Make2D("A", 0f, 10f, new CircleCollider2D(), new Rigidbody2D());
        var bare = Make2D("B", 5f, 10f, new Rigidbody2D());
        Step2D(1);
        Assert.Empty(System.Linq.Enumerable.OfType<BoxCollider2D>(withCircle.Behaviors));
        Assert.Single(System.Linq.Enumerable.OfType<BoxCollider2D>(bare.Behaviors));
        Assert.Contains(System.Linq.Enumerable.OfType<BoxCollider2D>(bare.Behaviors), b => BoxCollider2D.All.Contains(b));
    }

    // ───────────────────────────────────────────── 3D callbacks + CCD

    static void Step3D(Rigidbody rb, int steps)
    {
        for (int i = 0; i < steps; i++)
        {
            Time.BeginFixedUpdate(Dt);
            PhysicsCache.Invalidate();
            rb.FixedUpdate();
        }
    }

    [Fact]
    public void Rigidbody_CollisionEnter_FiresOnceThenStayThenExit()
    {
        var floorRec = new Recorder();
        var floorGo = new GameObject("Floor");
        floorGo.Transform.Position = new Vector3(0, 5, 0);
        var floor = new BoxCollider { Size = new Vector3(10, 1, 10) }; // top y = 5.5
        floorGo.AddBehavior(floor);
        floorGo.AddBehavior(floorRec);
        SceneService.Add(floorGo);

        var rec = new Recorder();
        var bodyGo = new GameObject("Body");
        bodyGo.Transform.Position = new Vector3(0, 8, 0);
        bodyGo.AddBehavior(new BoxCollider { Size = new Vector3(1, 1, 1) });
        var rb = new Rigidbody { Bounciness = 0f, Drag = 0f };
        bodyGo.AddBehavior(rb);
        bodyGo.AddBehavior(rec);
        SceneService.Add(bodyGo);

        int entered = 0, stayed = 0, exited = 0;
        rb.CollisionEntered += _ => entered++;
        rb.CollisionStayed += _ => stayed++;
        rb.CollisionExited += _ => exited++;

        Step3D(rb, 90);

        Assert.InRange((float)bodyGo.Transform.Position.Y, 5.9f, 6.1f);
        Assert.Equal(1, rec.CollisionEnter3D);
        Assert.True(rec.CollisionStay3D > 10, $"stay={rec.CollisionStay3D}");
        Assert.Equal(0, rec.CollisionExit3D);
        Assert.Equal(1, entered);
        Assert.Equal(rec.CollisionStay3D, stayed);
        var c = rec.LastCollision3D!;
        Assert.Same(floor, c.collider);
        Assert.Same(floorGo, c.gameObject);
        Assert.False(c.IsTerrain);
        Assert.True(c.normal.Y > 0.99f);

        Assert.Equal(1, floorRec.CollisionEnter3D);
        Assert.Same(rb, floorRec.LastCollision3D!.rigidbody);
        Assert.True(floorRec.LastCollision3D.normal.Y < -0.99f);

        bodyGo.Transform.Position = new Vector3(0, 20, 0);
        rb.Velocity = SN.Vector3.Zero;
        Step3D(rb, 1);
        Assert.Equal(1, rec.CollisionExit3D);
        Assert.Equal(1, floorRec.CollisionExit3D);
        Assert.Equal(1, exited);
        Step3D(rb, 5);
        Assert.Equal(1, rec.CollisionExit3D);
        Assert.Equal(1, rec.CollisionEnter3D);
    }

    [Fact]
    public void Rigidbody_FallbackGround_IsTerrainContact_AndDisableRaisesExit()
    {
        var rec = new Recorder();
        var bodyGo = new GameObject("Body");
        bodyGo.Transform.Position = new Vector3(0, 1, 0);
        bodyGo.AddBehavior(new BoxCollider { Size = new Vector3(1, 1, 1) });
        var rb = new Rigidbody { Bounciness = 0f };
        bodyGo.AddBehavior(rb);
        bodyGo.AddBehavior(rec);
        SceneService.Add(bodyGo);

        Step3D(rb, 60);
        Assert.Equal(1, rec.CollisionEnter3D);
        Assert.True(rec.LastCollision3D!.IsTerrain);
        Assert.Null(rec.LastCollision3D.collider);

        rb.Enabled = false;
        Assert.Equal(1, rec.CollisionExit3D);
    }

    static (GameObject body, Rigidbody rb, Recorder rec) MakeFastBody(CollisionDetectionMode mode)
    {
        var rec = new Recorder();
        var bodyGo = new GameObject("Fast");
        bodyGo.Transform.Position = new Vector3(0, 10, 0);
        bodyGo.AddBehavior(new BoxCollider { Size = new Vector3(1, 1, 1) });
        var rb = new Rigidbody { UseGravity = false, Drag = 0f, Bounciness = 0f, CollisionDetection = mode };
        bodyGo.AddBehavior(rb);
        bodyGo.AddBehavior(rec);
        SceneService.Add(bodyGo);
        rb.Velocity = new SN.Vector3(600f, 0f, 0f); // 10 units per fixed step
        return (bodyGo, rb, rec);
    }

    static void MakeThinWall()
    {
        var wall = new GameObject("Wall");
        wall.Transform.Position = new Vector3(5, 10, 0);
        wall.AddBehavior(new BoxCollider { Size = new Vector3(0.1, 4, 4) }); // x [4.95, 5.05]
        SceneService.Add(wall);
    }

    [Fact]
    public void Rigidbody_Discrete_FastBodyTunnelsThroughThinWall()
    {
        MakeThinWall();
        var (body, rb, rec) = MakeFastBody(CollisionDetectionMode.Discrete);
        Step3D(rb, 1);
        Assert.True(body.Transform.Position.X > 5.5, "discrete step should skip over the thin wall");
        Assert.Equal(0, rec.CollisionEnter3D);
    }

    [Fact]
    public void Rigidbody_Continuous_StopsFastBodyAtThinWall()
    {
        MakeThinWall();
        var (body, rb, rec) = MakeFastBody(CollisionDetectionMode.Continuous);
        Step3D(rb, 1);
        Assert.InRange(body.Transform.Position.X, 4.4, 4.46);
        Assert.True(rb.Velocity.X <= 0f);
        Assert.Equal(1, rec.CollisionEnter3D);
        Assert.Equal("Wall", rec.LastCollision3D!.gameObject!.Name);
        Assert.True(rec.LastCollision3D.relativeVelocity.X < -500f);

        Step3D(rb, 10);
        Assert.True(body.Transform.Position.X < 4.5);
    }
}
