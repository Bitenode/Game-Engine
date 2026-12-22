using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

/// <summary>In-house 3D rigidbody upgrade: gravity settings, rotation, momentum exchange, OBB contacts, sleep, interpolation, joints.</summary>
[Collection("EngineStaticState")]
public sealed class PhysicsUpgradeTests : IDisposable
{
    const float Dt = 1f / 60f;

    public PhysicsUpgradeTests()
    {
        Reset();
    }

    public void Dispose() => Reset();

    static void Reset()
    {
        RuntimeLifecycle.End();
        SceneService.Clear();
        Time.Reset();
        PhysicsSettings.ResetToDefaults();
        Physics.Gravity = new SN.Vector3(0, -9.81f, 0);
        PhysicsLayers.ResetToDefaults();
        PhysicsJoint.SolverIterations = 10;
    }

    static void Step(int steps, params Rigidbody[] bodies)
    {
        for (int i = 0; i < steps; i++)
        {
            Time.BeginFixedUpdate(Dt);
            PhysicsCache.Invalidate();
            PhysicsJoint.SolveAll(Dt);
            foreach (var rb in bodies) rb.FixedUpdate();
        }
    }

    static (GameObject go, Rigidbody rb) Body(string name, SN.Vector3 pos, Collider collider, Rigidbody? rb = null)
    {
        var go = new GameObject(name);
        go.Transform.Position = new Vector3(pos.X, pos.Y, pos.Z);
        go.AddBehavior(collider);
        rb ??= new Rigidbody();
        go.AddBehavior(rb);
        SceneService.Add(go);
        return (go, rb);
    }

    static GameObject StaticBox(string name, SN.Vector3 pos, SN.Vector3 size, SN.Vector3? eulerDeg = null)
    {
        var go = new GameObject(name);
        go.Transform.Position = new Vector3(pos.X, pos.Y, pos.Z);
        if (eulerDeg is { } e) go.Transform.Rotation = new Vector3(e.X, e.Y, e.Z);
        go.AddBehavior(new BoxCollider { Size = new Vector3(size.X, size.Y, size.Z) });
        SceneService.Add(go);
        return go;
    }

    // ───────────────────────────── gravity / ground plane

    [Fact]
    public void Gravity_UsesPhysicsGravity_AndGravityScale()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        Physics.Gravity = new SN.Vector3(0, 0, -10f);
        var (_, a) = Body("A", new SN.Vector3(0, 10, 0), new SphereCollider(), new Rigidbody { Drag = 0f });
        var (_, b) = Body("B", new SN.Vector3(5, 10, 0), new SphereCollider(), new Rigidbody { Drag = 0f, GravityScale = 0f });
        Step(60, a, b);
        Assert.Equal(-10f, a.Velocity.Z, 2);
        Assert.Equal(0f, a.Velocity.Y, 4);
        Assert.Equal(SN.Vector3.Zero, b.Velocity);
    }

    [Fact]
    public void FallbackGroundPlane_Off_LetsBodiesFallThroughY0()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        var (go, rb) = Body("Falling", new SN.Vector3(0, 1, 0), new BoxCollider(), new Rigidbody { Bounciness = 0f });
        Step(90, rb);
        Assert.True(go.Transform.WorldPosition.Y < -2f);
        Assert.False(rb.IsGrounded);
    }

    // ───────────────────────────── rotation / inertia

    [Fact]
    public void InertiaTensor_Box_MatchesFormula()
    {
        var (_, rb) = Body("Box", SN.Vector3.Zero, new BoxCollider { Size = new Vector3(1, 2, 3) }, new Rigidbody { Mass = 12f });
        var I = rb.InertiaTensor;
        Assert.Equal(13f, I.X, 3);
        Assert.Equal(10f, I.Y, 3);
        Assert.Equal(5f, I.Z, 3);
    }

    [Fact]
    public void AngularVelocity_IntegratesQuaternionRotation()
    {
        var (go, rb) = Body("Spinner", new SN.Vector3(0, 5, 0), new BoxCollider(),
            new Rigidbody { UseGravity = false, AngularDrag = 0f, Drag = 0f });
        rb.AngularVelocity = new SN.Vector3(0, MathF.PI, 0); // 180°/s about +Y
        Step(60, rb);
        AssertNear(new SN.Vector3(0, 0, 1), go.Transform.Forward, 0.02f);
        Assert.False(rb.IsSleeping);
    }

    [Fact]
    public void AddForceAtPosition_OffCenter_ProducesSpin()
    {
        var (_, rb) = Body("Lever", new SN.Vector3(0, 5, 0), new BoxCollider(),
            new Rigidbody { UseGravity = false, AngularDrag = 0f, Drag = 0f });
        rb.AddForceAtPosition(new SN.Vector3(0, 0, -10f), new SN.Vector3(1, 5, 0));
        Step(1, rb);
        // r = +X, F = -Z → torque along +Y.
        Assert.True(rb.AngularVelocity.Y > 0.5f, $"w={rb.AngularVelocity}");
        Assert.True(rb.Velocity.Z < 0f);
    }

    // ───────────────────────────── contacts

    [Fact]
    public void RotatedBoxes_UseOrientedSeparation_NotAabb()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        // Yawed 45°: its AABB reaches ±0.707 and overlaps the static box's AABB, but the boxes themselves are apart.
        var go = new GameObject("Diamond");
        go.Transform.Position = new Vector3(0, 5, 0);
        go.Transform.Rotation = new Vector3(0, 45, 0);
        go.AddBehavior(new BoxCollider());
        var rb = new Rigidbody { UseGravity = false };
        go.AddBehavior(rb);
        SceneService.Add(go);
        StaticBox("Block", new SN.Vector3(1.15f, 5, 1.15f), SN.Vector3.One);

        Step(5, rb);
        AssertNear(new SN.Vector3(0, 5, 0), go.Transform.WorldPosition, 1e-4f);

        // A rotated static box (ramp) pushes along its face normal, not a world axis.
        var ramp = StaticBox("Ramp", new SN.Vector3(10, 0, 0), new SN.Vector3(10, 1, 10), new SN.Vector3(0, 0, 30));
        var (ball, brb) = Body("Ball", new SN.Vector3(10, 0.9f, 0), new SphereCollider { Radius = 0.5f },
            new Rigidbody { UseGravity = false, Bounciness = 0f });
        Step(1, brb);
        var n = SN.Vector3.Normalize(ball.Transform.WorldPosition - new SN.Vector3(10, 0.9f, 0));
        var faceUp = ramp.Transform.Up;
        Assert.True(SN.Vector3.Dot(n, faceUp) > 0.99f, $"push {n} vs face {faceUp}");
    }

    [Fact]
    public void DynamicBodies_ExchangeMomentum_ElasticEqualMasses()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        var (_, a) = Body("A", new SN.Vector3(0, 10, 0), new SphereCollider { Radius = 0.5f },
            new Rigidbody { UseGravity = false, Drag = 0f, Bounciness = 1f, Friction = 0f });
        var (_, b) = Body("B", new SN.Vector3(1.2f, 10, 0), new SphereCollider { Radius = 0.5f },
            new Rigidbody { UseGravity = false, Drag = 0f, Bounciness = 1f, Friction = 0f });
        a.Velocity = new SN.Vector3(3f, 0, 0);
        Step(30, a, b);
        Assert.InRange(a.Velocity.X, -0.05f, 0.05f);
        Assert.InRange(b.Velocity.X, 2.9f, 3.05f);
    }

    [Fact]
    public void DynamicBodies_InelasticHit_ConservesMomentumByMass()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        var (_, heavy) = Body("Heavy", new SN.Vector3(0, 10, 0), new SphereCollider { Radius = 0.5f },
            new Rigidbody { UseGravity = false, Drag = 0f, Bounciness = 0f, Friction = 0f, Mass = 10f });
        var (_, light) = Body("Light", new SN.Vector3(1.2f, 10, 0), new SphereCollider { Radius = 0.5f },
            new Rigidbody { UseGravity = false, Drag = 0f, Bounciness = 0f, Friction = 0f, Mass = 1f });
        heavy.Velocity = new SN.Vector3(2.2f, 0, 0);
        Step(30, heavy, light);
        float p = heavy.Mass * heavy.Velocity.X + light.Mass * light.Velocity.X;
        Assert.Equal(22f, p, 1);
        Assert.InRange(heavy.Velocity.X, 1.9f, 2.1f);
        Assert.True(light.Velocity.X >= heavy.Velocity.X - 0.01f);
    }

    [Fact]
    public void Friction_StopsSlidingBox_ZeroFrictionKeepsSliding()
    {
        StaticBox("Floor", new SN.Vector3(0, 0, 0), new SN.Vector3(100, 1, 100));
        var (_, rough) = Body("Rough", new SN.Vector3(0, 1.0f, 0), new BoxCollider(),
            new Rigidbody { Drag = 0f, Bounciness = 0f, Friction = 0.6f });
        var (_, slick) = Body("Slick", new SN.Vector3(0, 1.0f, 20), new BoxCollider(),
            new Rigidbody { Drag = 0f, Bounciness = 0f, Friction = 0f });
        rough.Velocity = new SN.Vector3(3f, 0, 0);
        slick.Velocity = new SN.Vector3(3f, 0, 0);
        Step(120, rough, slick);
        Assert.InRange(rough.Velocity.X, -0.01f, 0.05f);
        Assert.InRange(slick.Velocity.X, 2.9f, 3.01f);
    }

    // ───────────────────────────── sleep / interpolation

    [Fact]
    public void RestingBody_FallsAsleep_AndWakesWhenVelocitySet()
    {
        StaticBox("Floor", new SN.Vector3(0, 0, 0), new SN.Vector3(10, 1, 10));
        var (go, rb) = Body("Crate", new SN.Vector3(0, 1.0f, 0), new BoxCollider(), new Rigidbody { Bounciness = 0f });
        Step(120, rb);
        Assert.True(rb.IsSleeping);
        var y = go.Transform.WorldPosition.Y;
        Assert.InRange(y, 0.98f, 1.02f);

        rb.Velocity = new SN.Vector3(0, 5, 0);
        Step(1, rb);
        Assert.False(rb.IsSleeping);
        Assert.True(go.Transform.WorldPosition.Y > y);
    }

    [Fact]
    public void Interpolation_RendersBetweenPhysicsPoses()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        var (go, rb) = Body("Smooth", new SN.Vector3(0, 10, 0), new SphereCollider(),
            new Rigidbody { UseGravity = false, Drag = 0f, Interpolation = RigidbodyInterpolation.Interpolate });
        rb.Velocity = new SN.Vector3(6f, 0, 0); // 0.1 per step

        var stepper = new FixedStepper();
        stepper.BeforeStep = PhysicsCache.Invalidate;
        stepper.Advance(Dt * 1.5); // one step + half
        float shown = go.Transform.WorldPosition.X;
        Assert.InRange(shown, 0.04f, 0.06f); // halfway between 0 and 0.1

        stepper.Advance(Dt * 0.75); // completes step 2 (simulated 0.2) with a quarter step left over
        Assert.InRange(go.Transform.WorldPosition.X, 0.115f, 0.135f);

        // A script teleport while showing an interpolated pose is kept.
        go.Transform.WorldPosition = new SN.Vector3(50, 10, 0);
        stepper.Advance(Dt);
        Assert.InRange(go.Transform.WorldPosition.X, 49.99f, 50.2f);
    }

    // ───────────────────────────── joints

    static PhysicsJoint AddJoint(GameObject go, PhysicsJoint joint)
    {
        go.AddBehavior(joint);
        return joint;
    }

    [Fact]
    public void BallSocketToWorld_ActsAsPendulum_KeepingLength()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        var (go, rb) = Body("Bob", new SN.Vector3(1, 10, 0), new SphereCollider { Radius = 0.1f }, new Rigidbody { Drag = 0f });
        AddJoint(go, new PhysicsJoint
        {
            Type = JointType.BallSocket,
            Anchor = new Vector3(-1, 0, 0),
            ConnectedAnchor = new Vector3(0, 10, 0),
        });
        float minY = float.MaxValue;
        for (int i = 0; i < 120; i++)
        {
            Step(1, rb);
            var p = go.Transform.WorldPosition;
            minY = MathF.Min(minY, p.Y);
            Assert.InRange(SN.Vector3.Distance(p, new SN.Vector3(0, 10, 0)), 0.9f, 1.1f);
        }
        Assert.True(minY < 9.2f, $"bob should swing down, minY={minY}");
    }

    [Fact]
    public void FixedJoint_HoldsBodyAgainstGravity()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        var (go, rb) = Body("Held", new SN.Vector3(0, 10, 0), new BoxCollider(), new Rigidbody { Drag = 0f });
        AddJoint(go, new PhysicsJoint { Type = JointType.Fixed, AutoConfigureConnectedAnchor = true });
        Step(120, rb);
        AssertNear(new SN.Vector3(0, 10, 0), go.Transform.WorldPosition, 0.05f);
    }

    [Fact]
    public void FixedJoint_BetweenBodies_MovesThemTogether()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        var (ga, a) = Body("A", new SN.Vector3(0, 10, 0), new BoxCollider(), new Rigidbody { UseGravity = false, Drag = 0f });
        var (gb, b) = Body("B", new SN.Vector3(2, 10, 0), new BoxCollider(), new Rigidbody { UseGravity = false, Drag = 0f });
        AddJoint(ga, new PhysicsJoint { Type = JointType.Fixed, AutoConfigureConnectedAnchor = true }).ConnectedBody = b;
        a.Velocity = new SN.Vector3(2f, 0, 0); // along the link: no torque
        Step(60, a, b);
        var d = gb.Transform.WorldPosition - ga.Transform.WorldPosition;
        Assert.Equal(2f, d.Length(), 1);
        Assert.InRange(a.Velocity.X, 0.9f, 1.1f); // momentum shared by equal masses
        Assert.InRange(b.Velocity.X, 0.9f, 1.1f);
    }

    [Fact]
    public void HingeMotor_SpinsAboutAxis_AndLimitsStopIt()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        var (go, rb) = Body("Door", new SN.Vector3(0, 10, 0), new BoxCollider(), new Rigidbody { UseGravity = false, Drag = 0f, AngularDrag = 0f });
        var hinge = AddJoint(go, new PhysicsJoint
        {
            Type = JointType.Hinge,
            Axis = new Vector3(0, 1, 0),
            AutoConfigureConnectedAnchor = true,
            UseMotor = true,
            MotorTargetVelocity = 90f,
            MotorForce = 1000f,
        });
        Step(10, rb);
        Assert.Equal(MathF.PI / 2f, rb.AngularVelocity.Y, 1);
        Assert.InRange(MathF.Abs(rb.AngularVelocity.X) + MathF.Abs(rb.AngularVelocity.Z), 0f, 0.05f);

        hinge.UseLimits = true;
        hinge.LimitMin = -30f;
        hinge.LimitMax = 30f;
        Step(120, rb);
        Assert.InRange(hinge.HingeAngle, 20f, 34f);
        AssertNear(new SN.Vector3(0, 10, 0), go.Transform.WorldPosition, 0.05f);
    }

    [Fact]
    public void Spring_SettlesNearRestLengthPlusSag()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        var (go, rb) = Body("Weight", new SN.Vector3(0, 8, 0), new SphereCollider { Radius = 0.1f }, new Rigidbody { Drag = 0f, Mass = 1f });
        AddJoint(go, new PhysicsJoint
        {
            Type = JointType.Spring,
            ConnectedAnchor = new Vector3(0, 10, 0),
            SpringForce = 100f,
            SpringDamper = 5f,
            SpringTargetDistance = 2f,
        });
        Step(600, rb);
        // Static equilibrium: k·x = m·g → x ≈ 0.098 below the rest length.
        Assert.Equal(10f - 2f - 9.81f / 100f, go.Transform.WorldPosition.Y, 1);
    }

    [Fact]
    public void RopeDistance_OnlyLimitsMaximumLength()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        var (go, rb) = Body("Rope", new SN.Vector3(0, 9, 0), new SphereCollider { Radius = 0.1f }, new Rigidbody { Drag = 0f, UseGravity = false });
        AddJoint(go, new PhysicsJoint
        {
            Type = JointType.Distance,
            ConnectedAnchor = new Vector3(0, 10, 0),
            Distance = 3f,
            DistanceIsMaxOnly = true,
        });
        rb.Velocity = new SN.Vector3(0, -6f, 0);
        Step(60, rb);
        Assert.InRange(SN.Vector3.Distance(go.Transform.WorldPosition, new SN.Vector3(0, 10, 0)), 2.9f, 3.1f);

        rb.Velocity = new SN.Vector3(0, 3f, 0);
        Step(20, rb);
        Assert.True(SN.Vector3.Distance(go.Transform.WorldPosition, new SN.Vector3(0, 10, 0)) < 2.5f);
    }

    sealed class BreakListener : Behavior, IJointBreakHandler
    {
        public int Count;
        public float Force;
        public void OnJointBreak(PhysicsJoint joint, float breakForce) { Count++; Force = breakForce; }
    }

    [Fact]
    public void BreakForce_BreaksJoint_AndNotifiesHandlers()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        var (go, rb) = Body("Heavy", new SN.Vector3(0, 10, 0), new BoxCollider(), new Rigidbody { Drag = 0f, Mass = 5f });
        var listener = new BreakListener();
        go.AddBehavior(listener);
        var joint = AddJoint(go, new PhysicsJoint { Type = JointType.Fixed, AutoConfigureConnectedAnchor = true, BreakForce = 20f });
        int eventCount = 0;
        joint.OnJointBreak += () => eventCount++;

        Step(3, rb); // holding 5 kg needs ~49 N
        Assert.True(joint.IsBroken);
        Assert.Equal(1, listener.Count);
        Assert.Equal(1, eventCount);
        Assert.True(listener.Force > 20f);

        Step(30, rb);
        Assert.True(go.Transform.WorldPosition.Y < 9f);
    }

    [Fact]
    public void JointAnchor_RotatesWithBody()
    {
        PhysicsSettings.FallbackGroundPlane = false;
        var (go, rb) = Body("Arm", new SN.Vector3(0, 10, 0), new BoxCollider(), new Rigidbody { UseGravity = false });
        go.Transform.Rotation = new Vector3(0, 90, 0);
        AddJoint(go, new PhysicsJoint
        {
            Type = JointType.BallSocket,
            Anchor = new Vector3(0, 0, -1), // local forward → world -X after the 90° yaw
            ConnectedAnchor = new Vector3(-1, 10, 0),
        });
        Step(10, rb);
        AssertNear(new SN.Vector3(0, 10, 0), go.Transform.WorldPosition, 0.02f);
    }

    static void AssertNear(SN.Vector3 expected, SN.Vector3 actual, float tol)
        => Assert.True(SN.Vector3.Distance(expected, actual) <= tol, $"expected {expected}, got {actual}");
}
