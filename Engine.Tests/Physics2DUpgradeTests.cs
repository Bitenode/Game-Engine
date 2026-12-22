using System;
using System.IO;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class Physics2DUpgradeTests : IDisposable
{
    const float Dt = 1f / 60f;
    readonly string _tempDir;

    public Physics2DUpgradeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "Phys2DUpgrade_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        SceneService.Clear();
        Time.Reset();
        PhysicsLayers.ResetToDefaults();
        Physics2D.ResetContacts();
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "Phys2DUpgradeTest",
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

    sealed class Recorder : Behavior, IJointBreak2DHandler
    {
        public int TriggerEnter2D, TriggerExit2D, CollisionEnter2D, JointBreaks;
        public Collision2D? LastCollision2D;

        public override void OnTriggerEnter2D(Collider2D other) => TriggerEnter2D++;
        public override void OnTriggerExit2D(Collider2D other) => TriggerExit2D++;
        public override void OnCollisionEnter2D(Collision2D c) { CollisionEnter2D++; LastCollision2D = c; }
        public override void OnCollisionStay2D(Collision2D c) => LastCollision2D = c;
        public void OnJointBreak2D(Joint2D joint) => JointBreaks++;
    }

    static GameObject Make2D(string name, float x, float y, params Behavior[] behaviors)
        => Make2D(name, x, y, 0f, behaviors);

    static GameObject Make2D(string name, float x, float y, float angleDeg, params Behavior[] behaviors)
    {
        var go = new GameObject(name);
        go.Transform.Position = new Vector3(x, y, 0);
        go.Transform.Rotation = new Vector3(0, 0, angleDeg);
        foreach (var b in behaviors) go.AddBehavior(b);
        SceneService.Add(go);
        return go;
    }

    static void Step2D(int steps)
    {
        for (int i = 0; i < steps; i++) Physics2D.Step(Dt);
    }

    static float X(GameObject go) => (float)go.Transform.Position.X;
    static float Y(GameObject go) => (float)go.Transform.Position.Y;

    // ───────────────────────────────────────────── world space + oriented boxes

    [Fact]
    public void RotatedBox_Raycast_HitsFaceWithRotatedNormal()
    {
        var box = new BoxCollider2D { SizeX = 1f, SizeY = 1f };
        Make2D("Diamond", 5f, 0f, 45f, box);

        var hit = Physics2D.Raycast(new SN.Vector2(0f, 0.2f), SN.Vector2.UnitX);
        Assert.True(hit);
        Assert.Same(box, hit.collider);
        float h = MathF.Sqrt(0.5f);
        Assert.Equal(5f - h + 0.2f, hit.point.X, 3);
        Assert.Equal(-h, hit.normal.X, 3);
        Assert.Equal(h, hit.normal.Y, 3);

        // The corner region of the unrotated AABB is empty for the diamond.
        Assert.False(Physics2D.Raycast(new SN.Vector2(4.6f, 5f), -SN.Vector2.UnitY, 4.55f));
        Assert.Null(Physics2D.OverlapCircle(new SN.Vector2(4.55f, 0.45f), 0.05f));
        Assert.Same(box, Physics2D.OverlapCircle(new SN.Vector2(5f, 0.6f), 0.05f));
    }

    [Fact]
    public void Collider_FollowsParentWorldTransform()
    {
        var parent = Make2D("Parent", 10f, 0f, 90f);
        var child = new GameObject("Child");
        child.Transform.Position = new Vector3(2, 0, 0);
        var box = new BoxCollider2D { SizeX = 1f, SizeY = 1f };
        child.AddBehavior(box);
        parent.AddChild(child);

        var center = box.WorldCenter;
        Assert.Equal(10f, center.X, 3);
        Assert.Equal(2f, center.Y, 3);
        var hit = Physics2D.Raycast(new SN.Vector2(10f, 10f), -SN.Vector2.UnitY);
        Assert.Same(box, hit.collider);
        Assert.Equal(7.5f, hit.distance, 3);
        Assert.Equal(1f, hit.normal.Y, 3);
    }

    [Fact]
    public void Body_LandingOn45DegreeBox_IsPushedAlongFaceNormal_AndSlides()
    {
        Make2D("Diamond", 0f, 0f, 45f, new BoxCollider2D { SizeX = 4f, SizeY = 4f });
        var rec = new Recorder();
        var rb = new Rigidbody2D { Drag = 0f };
        var go = Make2D("Body", 1.4f, 2.5f, new BoxCollider2D { SizeX = 0.5f, SizeY = 0.5f }, rb, rec);

        Step2D(30);

        Assert.True(rec.CollisionEnter2D >= 1);
        var n = rec.LastCollision2D!.normal;
        float h = MathF.Sqrt(0.5f);
        Assert.Equal(h, n.X, 2);
        Assert.Equal(h, n.Y, 2);
        Assert.True(X(go) > 1.8f, $"body should slide down the right face, x={X(go)}");
        // Lower-left corner of the body must stay on/above the face line x + y = 2√2.
        float cornerSum = X(go) - 0.25f + Y(go) - 0.25f;
        Assert.True(cornerSum > 2f * MathF.Sqrt(2f) - 0.05f, $"penetrated the rotated box: {cornerSum}");
    }

    [Fact]
    public void Circle_RestsOnRotatedBoxFace()
    {
        Make2D("Ramp", 0f, 0f, 30f, new BoxCollider2D { SizeX = 10f, SizeY = 1f });
        var rec = new Recorder();
        var rb = new Rigidbody2D { Drag = 0f };
        Make2D("Ball", 0f, 2f, new CircleCollider2D { Radius = 0.3f }, rb, rec);
        Step2D(40);
        var n = rec.LastCollision2D!.normal;
        Assert.Equal(-0.5f, n.X, 2);
        Assert.Equal(MathF.Sqrt(3f) * 0.5f, n.Y, 2);
        Assert.True(rb.IsGrounded);
    }

    // ───────────────────────────────────────────── mass, bounciness, friction

    [Fact]
    public void DynamicBodies_OfDifferentMass_ExchangeMomentum()
    {
        var rbA = new Rigidbody2D { UseGravity = false, Drag = 0f, Mass = 1f };
        Make2D("A", 0f, 0f, new BoxCollider2D(), rbA);
        var rbB = new Rigidbody2D { UseGravity = false, Drag = 0f, Mass = 3f };
        Make2D("B", 3f, 0f, new BoxCollider2D(), rbB);
        rbA.VelocityX = 6f;

        Step2D(60);

        Assert.Equal(6f, rbA.VelocityX * 1f + rbB.VelocityX * 3f, 2);
        Assert.Equal(1.5f, rbA.VelocityX, 2);
        Assert.Equal(1.5f, rbB.VelocityX, 2);
    }

    [Fact]
    public void DynamicBodies_ElasticMaterial_BounceApartByMassRatio()
    {
        var rbA = new Rigidbody2D { UseGravity = false, Drag = 0f, Mass = 1f };
        Make2D("A", 0f, 0f, new BoxCollider2D(), rbA, new PhysicsMaterial2D { Friction = 0f, Bounciness = 1f });
        var rbB = new Rigidbody2D { UseGravity = false, Drag = 0f, Mass = 3f };
        var goB = Make2D("B", 3f, 0f, new BoxCollider2D(), rbB);
        rbA.VelocityX = 6f;

        Step2D(60);

        Assert.Equal(-3f, rbA.VelocityX, 2);
        Assert.Equal(3f, rbB.VelocityX, 2);
        Assert.True(X(goB) > 4f);
    }

    [Fact]
    public void Bounciness_MakesBallBounce_DefaultDoesNot()
    {
        Make2D("Ground", 0f, 0f, new BoxCollider2D { SizeX = 10f, SizeY = 1f }, new PhysicsMaterial2D { Friction = 0f, Bounciness = 0.8f });
        Make2D("Ground2", 20f, 0f, new BoxCollider2D { SizeX = 10f, SizeY = 1f });
        var bouncy = new Rigidbody2D { Drag = 0f };
        Make2D("Bouncy", 0f, 5f, new CircleCollider2D { Radius = 0.5f }, bouncy);
        var dull = new Rigidbody2D { Drag = 0f };
        Make2D("Dull", 20f, 5f, new CircleCollider2D { Radius = 0.5f }, dull);

        float maxBouncyUp = 0f, maxDullUp = 0f;
        for (int i = 0; i < 90; i++)
        {
            Physics2D.Step(Dt);
            maxBouncyUp = MathF.Max(maxBouncyUp, bouncy.VelocityY);
            maxDullUp = MathF.Max(maxDullUp, dull.VelocityY);
        }

        Assert.True(maxBouncyUp > 7f, $"bounce speed {maxBouncyUp}");
        Assert.Equal(0f, maxDullUp, 3);
    }

    [Fact]
    public void Friction_SlowsSlidingBody_FrictionlessKeepsSpeed()
    {
        Make2D("Rough", 0f, 0f, new BoxCollider2D { SizeX = 40f, SizeY = 1f }, new PhysicsMaterial2D { Friction = 0.5f });
        Make2D("Ice", 0f, -50f, new BoxCollider2D { SizeX = 40f, SizeY = 1f });
        var rough = new Rigidbody2D { Drag = 0f };
        Make2D("OnRough", 0f, 1f, new BoxCollider2D(), rough);
        var ice = new Rigidbody2D { Drag = 0f };
        Make2D("OnIce", 0f, -49f, new BoxCollider2D(), ice);
        rough.VelocityX = 5f;
        ice.VelocityX = 5f;

        Step2D(60);

        Assert.True(MathF.Abs(rough.VelocityX) < 0.05f, $"rough vx={rough.VelocityX}");
        Assert.Equal(5f, ice.VelocityX, 3);
        Assert.True(rough.IsGrounded && ice.IsGrounded);
    }

    // ───────────────────────────────────────────── rotation

    [Fact]
    public void Torque_SpinsBody_OnlyWhenRotationUnfrozen()
    {
        var free = new Rigidbody2D { UseGravity = false, Drag = 0f, AngularDrag = 0f, FreezeRotation = false };
        var goFree = Make2D("Free", 0f, 0f, new BoxCollider2D(), free);
        var frozen = new Rigidbody2D { UseGravity = false, Drag = 0f, AngularDrag = 0f };
        var goFrozen = Make2D("Frozen", 10f, 0f, new BoxCollider2D(), frozen);
        Assert.True(frozen.FreezeRotation);

        for (int i = 0; i < 30; i++)
        {
            free.AddTorque(1f);
            frozen.AddTorque(1f);
            Physics2D.Step(Dt);
        }

        // I = m(w²+h²)/12 = 1/6 → α = 6 rad/s² → ω after 0.5 s = 3 rad/s.
        Assert.Equal(1f / 6f, free.Inertia, 4);
        Assert.Equal(3f * 180f / MathF.PI, free.AngularVelocity, 0);
        Assert.True(goFree.Transform.Rotation.Z > 30.0, $"rotation {goFree.Transform.Rotation.Z}");
        Assert.Equal(0f, frozen.AngularVelocity);
        Assert.Equal(0.0, goFrozen.Transform.Rotation.Z);
    }

    [Fact]
    public void AddForceAtPosition_ProducesTorque()
    {
        var rb = new Rigidbody2D { UseGravity = false, Drag = 0f, AngularDrag = 0f, FreezeRotation = false };
        Make2D("Body", 0f, 0f, new BoxCollider2D(), rb);
        rb.AddImpulseAtPosition(new SN.Vector2(0f, 1f), new SN.Vector2(0.5f, 0f));
        Physics2D.Step(Dt);
        Assert.Equal(1f, rb.VelocityY, 3);
        Assert.True(rb.AngularVelocity > 0f);
    }

    [Fact]
    public void UnfrozenBox_RestingFlat_DoesNotSpin()
    {
        Make2D("Ground", 0f, 0f, new BoxCollider2D { SizeX = 10f, SizeY = 1f }, new PhysicsMaterial2D());
        var rb = new Rigidbody2D { FreezeRotation = false };
        var go = Make2D("Box", 0.3f, 2f, new BoxCollider2D(), rb);
        Step2D(120);
        Assert.True(MathF.Abs(rb.Rotation) < 1f, $"rotation {rb.Rotation}");
        Assert.InRange(Y(go), 0.97f, 1.02f);
        Assert.True(rb.IsGrounded);
    }

    // ───────────────────────────────────────────── joints

    [Fact]
    public void DistanceJoint_PendulumKeepsDistanceToWorldPivot()
    {
        var rb = new Rigidbody2D { Drag = 0f };
        var joint = new DistanceJoint2D { AutoConfigureConnectedAnchor = false };
        var go = Make2D("Bob", 3f, 0f, new CircleCollider2D { Radius = 0.2f }, rb, joint);

        float minY = 0f, maxErr = 0f;
        for (int i = 0; i < 120; i++)
        {
            Physics2D.Step(Dt);
            float d = new SN.Vector2(X(go), Y(go)).Length();
            maxErr = MathF.Max(maxErr, MathF.Abs(d - 3f));
            minY = MathF.Min(minY, Y(go));
        }

        Assert.Equal(3f, joint.Distance, 3);
        Assert.True(maxErr < 0.1f, $"distance drift {maxErr}");
        Assert.True(minY < -2.5f, $"pendulum should swing down, minY={minY}");
    }

    [Fact]
    public void HingeJoint_PinsAnchor_AndBodyRotatesAroundIt()
    {
        var rb = new Rigidbody2D { Drag = 0f, AngularDrag = 0f, FreezeRotation = false };
        var hinge = new HingeJoint2D { AnchorX = -1f };
        var go = Make2D("Bar", 1f, 0f, new BoxCollider2D { SizeX = 2f, SizeY = 0.2f }, rb, hinge);

        float maxAnchorErr = 0f;
        for (int i = 0; i < 30; i++)
        {
            Physics2D.Step(Dt);
            maxAnchorErr = MathF.Max(maxAnchorErr, hinge.GetWorldAnchor().Length());
        }

        Assert.True(maxAnchorErr < 0.1f, $"anchor drift {maxAnchorErr}");
        Assert.True(rb.Rotation < -20f, $"bar should swing down, rotation={rb.Rotation}");
        Assert.Equal(1f, new SN.Vector2(X(go), Y(go)).Length(), 1);
        Assert.True(hinge.JointAngle < -20f);
    }

    [Fact]
    public void HingeJoint_Limits_StopRotation()
    {
        var rb = new Rigidbody2D { Drag = 0f, AngularDrag = 0f, FreezeRotation = false };
        var hinge = new HingeJoint2D { AnchorX = -1f, UseLimits = true, LowerAngle = -30f, UpperAngle = 30f };
        Make2D("Bar", 1f, 0f, new BoxCollider2D { SizeX = 2f, SizeY = 0.2f }, rb, hinge);
        Step2D(90);
        Assert.InRange(rb.Rotation, -36f, -24f);
    }

    [Fact]
    public void HingeJoint_Motor_DrivesAngularVelocity()
    {
        var rb = new Rigidbody2D { UseGravity = false, Drag = 0f, AngularDrag = 0f, FreezeRotation = false };
        var hinge = new HingeJoint2D { UseMotor = true, MotorSpeed = 90f, MaxMotorTorque = 100f };
        Make2D("Wheel", 0f, 0f, new CircleCollider2D { Radius = 0.5f }, rb, hinge);
        Step2D(30);
        Assert.Equal(90f, rb.AngularVelocity, 0);
        Assert.True(rb.Rotation > 30f);
    }

    [Fact]
    public void DistanceJoint_BetweenBodies_ConnectedByPath()
    {
        var anchorRb = new Rigidbody2D { IsKinematic = true, UseGravity = false };
        Make2D("Anchor", 0f, 5f, new CircleCollider2D { Radius = 0.1f }, anchorRb);
        var rb = new Rigidbody2D { Drag = 0f };
        var joint = new DistanceJoint2D { ConnectedBodyPath = "Anchor" };
        var go = Make2D("Bob", 2f, 5f, new CircleCollider2D { Radius = 0.1f }, rb, joint);
        Step2D(40);
        Assert.Same(anchorRb, joint.ConnectedBody);
        Assert.Equal(2f, SN.Vector2.Distance(new SN.Vector2(X(go), Y(go)), new SN.Vector2(0f, 5f)), 1);
        Assert.True(Y(go) < 4f);
    }

    [Fact]
    public void SpringJoint_OscillatesAroundRestLength()
    {
        var rb = new Rigidbody2D { UseGravity = false, Drag = 0f };
        var spring = new SpringJoint2D { AutoConfigureConnectedAnchor = false, AutoConfigureDistance = false, Distance = 2f, Frequency = 2f, DampingRatio = 1f };
        var go = Make2D("Bob", 4f, 0f, new CircleCollider2D { Radius = 0.1f }, rb, spring);
        Step2D(120);
        Assert.Equal(2f, X(go), 1);
    }

    [Fact]
    public void Joint_BreakForce_BreaksAndRaisesEvents()
    {
        var rec = new Recorder();
        var rb = new Rigidbody2D { Drag = 0f };
        var weak = new DistanceJoint2D { AutoConfigureConnectedAnchor = false, ConnectedAnchorY = 3f, BreakForce = 5f };
        var go = Make2D("Weak", 0f, 0f, new CircleCollider2D { Radius = 0.2f }, rb, weak, rec);
        int events = 0;
        weak.OnJointBreak += _ => events++;

        var rbStrong = new Rigidbody2D { Drag = 0f };
        var strong = new DistanceJoint2D { AutoConfigureConnectedAnchor = false, ConnectedAnchorX = 10f, ConnectedAnchorY = 3f, BreakForce = 100f };
        var goStrong = Make2D("Strong", 10f, 0f, new CircleCollider2D { Radius = 0.2f }, rbStrong, strong);

        Step2D(60);

        Assert.True(weak.IsBroken);
        Assert.Equal(1, events);
        Assert.Equal(1, rec.JointBreaks);
        Assert.True(Y(go) < -5f, "broken joint should release the body");
        Assert.False(strong.IsBroken);
        Assert.Equal(0f, Y(goStrong), 1);
        Assert.Equal(18f, strong.ReactionForce.Length(), 0);
    }

    [Fact]
    public void Joint_ConnectedBodies_DoNotCollideUnlessEnabled()
    {
        var rbA = new Rigidbody2D { UseGravity = false, Drag = 0f };
        var rbB = new Rigidbody2D { UseGravity = false, Drag = 0f };
        Make2D("A", 0f, 0f, new BoxCollider2D(), rbA);
        var joint = new DistanceJoint2D { AutoConfigureDistance = false, Distance = 0.5f };
        joint.ConnectedBody = rbA;
        var goB = Make2D("B", 0.6f, 0f, new BoxCollider2D(), rbB, joint);
        Step2D(30);
        Assert.Equal(0.5f, X(goB) - X(rbA.gameObject!), 1);
    }

    // ───────────────────────────────────────────── triggers

    [Fact]
    public void StaticTrigger_DetectsKinematicBodyAndTransformMovedCollider()
    {
        var zoneRec = new Recorder();
        Make2D("Zone", 0f, 0f, new BoxCollider2D { SizeX = 2f, SizeY = 2f, IsTrigger = true }, zoneRec);
        var kin = Make2D("Kinematic", -5f, 0f, new BoxCollider2D { SizeX = 0.5f, SizeY = 0.5f }, new Rigidbody2D { IsKinematic = true, UseGravity = false });
        var plain = Make2D("Plain", 5f, 0f, new CircleCollider2D { Radius = 0.25f });

        Step2D(2);
        Assert.Equal(0, zoneRec.TriggerEnter2D);

        kin.Transform.Position = new Vector3(0.5, 0, 0);
        Step2D(1);
        Assert.Equal(1, zoneRec.TriggerEnter2D);

        plain.Transform.Position = new Vector3(-0.5, 0.5, 0);
        Step2D(1);
        Assert.Equal(2, zoneRec.TriggerEnter2D);

        kin.Transform.Position = new Vector3(-5, 0, 0);
        Step2D(1);
        Assert.Equal(1, zoneRec.TriggerExit2D);
    }

    // ───────────────────────────────────────────── polygon / capsule / edge

    [Fact]
    public void PolygonCapsuleEdge_Raycasts()
    {
        var poly = new PolygonCollider2D();
        poly.SetPoints(new[] { new SN.Vector2(0, 0), new SN.Vector2(2, 0), new SN.Vector2(0, 2), new SN.Vector2(0.5f, 0.5f) });
        Make2D("Tri", 10f, 0f, poly);
        Assert.Equal(3, poly.GetHull().Length);
        var hit = Physics2D.Raycast(new SN.Vector2(10.5f, 5f), -SN.Vector2.UnitY);
        Assert.Same(poly, hit.collider);
        Assert.Equal(3.5f, hit.distance, 3);
        float h = MathF.Sqrt(0.5f);
        Assert.Equal(h, hit.normal.X, 3);
        Assert.Equal(h, hit.normal.Y, 3);

        var capsule = new CapsuleCollider2D { SizeX = 1f, SizeY = 3f };
        Make2D("Capsule", 0f, 10f, capsule);
        var up = Physics2D.Raycast(SN.Vector2.Zero, SN.Vector2.UnitY);
        Assert.Same(capsule, up.collider);
        Assert.Equal(8.5f, up.distance, 3);
        Assert.Equal(-1f, up.normal.Y, 3);
        var side = Physics2D.Raycast(new SN.Vector2(-5f, 10.5f), SN.Vector2.UnitX);
        Assert.Equal(4.5f, side.distance, 3);
        Assert.Equal(-1f, side.normal.X, 3);

        var edge = new EdgeCollider2D { Points = "-2,0;2,0" };
        Make2D("Edge", 0f, -10f, edge);
        var down = Physics2D.Raycast(new SN.Vector2(0.5f, -5f), -SN.Vector2.UnitY);
        Assert.Same(edge, down.collider);
        Assert.Equal(5f, down.distance, 3);
        Assert.Equal(1f, down.normal.Y, 3);

        Assert.Same(capsule, Physics2D.OverlapCircle(new SN.Vector2(0f, 11.4f), 0.2f));
        Assert.Null(Physics2D.OverlapCircle(new SN.Vector2(0.6f, 11.6f), 0.1f));
    }

    [Fact]
    public void CapsuleAndPolygonBodies_RestOnBoxAndEdgeGround()
    {
        Make2D("Ground", 0f, 0f, new BoxCollider2D { SizeX = 10f, SizeY = 1f });
        var capRb = new Rigidbody2D();
        var cap = Make2D("Capsule", 0f, 3f, new CapsuleCollider2D { SizeX = 0.5f, SizeY = 1.5f }, capRb);

        Make2D("EdgeGround", 20f, 0f, new EdgeCollider2D { Points = "-5,0;0,0;5,0.5" });
        var polyRb = new Rigidbody2D();
        var poly = new PolygonCollider2D();
        poly.SetPoints(new[] { new SN.Vector2(-0.5f, -0.5f), new SN.Vector2(0.5f, -0.5f), new SN.Vector2(0f, 0.5f) });
        var tri = Make2D("Tri", 18f, 3f, poly, polyRb);

        var ballRb = new Rigidbody2D();
        var ball = Make2D("Ball", 17f, 3f, new CircleCollider2D { Radius = 0.25f }, ballRb);

        Step2D(120);

        Assert.InRange(Y(cap), 1.23f, 1.27f);
        Assert.True(capRb.IsGrounded);
        Assert.InRange(Y(tri), 0.47f, 0.53f);
        Assert.True(polyRb.IsGrounded);
        Assert.InRange(Y(ball), 0.23f, 0.27f);
    }
}
