using Game_Engine.Core;
using Xunit;
using V = System.Numerics.Vector3;

namespace Engine.Tests;

public sealed class PlanetSurfaceFrameTests
{
    [Fact]
    public void WorldYawProjectionFlipsAfterWalkingTowardTheHorizon()
    {
        var worldForward = PlanetSurfaceFrame.WorldYawForward(0f);
        V? previous = null;
        bool flipped = false;

        for (int deg = 0; deg <= 140; deg++)
        {
            float angle = deg * MathF.PI / 180f;
            var up = new V(0f, MathF.Cos(angle), -MathF.Sin(angle));
            var projected = worldForward - up * V.Dot(worldForward, up);
            if (projected.LengthSquared() < 1e-8f)
            {
                flipped = true;
                continue;
            }

            projected = V.Normalize(projected);
            if (previous.HasValue && V.Dot(previous.Value, projected) < 0f)
                flipped = true;
            previous = projected;
        }

        Assert.True(flipped);
    }

    [Fact]
    public void TransportedForwardStaysContinuousAroundThePlanet()
    {
        var up = V.UnitY;
        var forward = PlanetSurfaceFrame.WorldYawForward(0f);

        for (int deg = 1; deg <= 270; deg++)
        {
            float angle = deg * MathF.PI / 180f;
            var nextUp = new V(0f, MathF.Cos(angle), -MathF.Sin(angle));
            var nextForward = PlanetSurfaceFrame.Transport(forward, nextUp);
            var right = V.Normalize(V.Cross(nextForward, nextUp));

            Assert.InRange(MathF.Abs(V.Dot(nextForward, nextUp)), 0f, 1e-4f);
            Assert.InRange(MathF.Abs(V.Dot(right, nextUp)), 0f, 1e-4f);
            Assert.True(V.Dot(forward, nextForward) > 0.98f, $"Heading flipped at {deg} deg.");
            Assert.True(V.Dot(V.Cross(forward, up), right) > 0.9f, $"Strafe axis flipped at {deg} deg.");

            forward = nextForward;
            up = nextUp;
        }
    }

    [Fact]
    public void LocalYawStaysOnTheTangentAndTurnsTheStrafeAxis()
    {
        float angle = 90f * MathF.PI / 180f;
        var up = new V(0f, MathF.Cos(angle), -MathF.Sin(angle));
        var forward = PlanetSurfaceFrame.Transport(PlanetSurfaceFrame.WorldYawForward(0f), up);
        var turned = PlanetSurfaceFrame.RotateYaw(forward, up, 90f);
        var expected = V.Normalize(V.Cross(up, forward));

        Assert.InRange(MathF.Abs(V.Dot(turned, up)), 0f, 1e-4f);
        Assert.True(V.Dot(turned, expected) > 0.999f);
        Assert.True(V.Dot(turned, forward) < 0.01f);
    }

    [Fact]
    public void SprintingAtASheerCliffWall_StopsOutsideInsteadOfClippingIntoCaveMode()
    {
        const float planetR = 10000f;
        // Sheer 15 m rock wall starting at x >= 0.5 m on the +Y pole.
        float StandAt(V dir) => dir.X * planetR >= 0.5f ? planetR + 15f : planetR;

        var up = V.UnitY;
        var pos = up * (planetR + 1f);
        bool hitWall = Game_Engine.Core.Component.RigidbodyPlayer.StepSurfaceHorizontal(
            V.Zero,
            ref pos,
            ref up,
            V.UnitX,
            moveDist: 38.5f * 0.05f, // full sprint tick (~1.925 m)
            radius: 0.4f,
            capsuleH: 1f,
            stepUp: 0.5f,
            airborne: false,
            StandAt,
            stepEntersTunnel: null,
            out bool enteredTunnel,
            out float finalStandR);

        Assert.True(hitWall);
        Assert.False(enteredTunnel);
        Assert.True(pos.X < 0.5f, $"Player clipped through cliff wall to x={pos.X:F2}.");
        Assert.InRange(pos.Length() - finalStandR, 0.95f, 1.05f);
    }

    [Fact]
    public void SprintingAtAnAngleIntoACliffWall_SlidesAlongTheWall()
    {
        const float planetR = 10000f;
        float StandAt(V dir) => dir.X * planetR >= 0.5f ? planetR + 15f : planetR;

        var up = V.UnitY;
        var pos = up * (planetR + 1f);
        var diagonal = V.Normalize(new V(1f, 0f, 1f));
        bool hitWall = Game_Engine.Core.Component.RigidbodyPlayer.StepSurfaceHorizontal(
            V.Zero,
            ref pos,
            ref up,
            diagonal,
            moveDist: 1.5f,
            radius: 0.4f,
            capsuleH: 1f,
            stepUp: 0.5f,
            airborne: false,
            StandAt,
            stepEntersTunnel: null,
            out bool enteredTunnel,
            out _);

        Assert.True(hitWall);
        Assert.False(enteredTunnel);
        Assert.True(pos.X < 0.5f, $"Player clipped into wall while sliding: x={pos.X:F2}.");
        Assert.True(pos.Z > 0.6f, $"Expected smooth wall slide along +Z, got z={pos.Z:F2}.");
    }

    [Fact]
    public void SprintingUpASteepMountainSlope_ClimbsSmoothlyWithoutBlocking()
    {
        const float planetR = 10000f;
        // 55 deg mountain slope (tan 55 ≈ 1.43) rising toward +X.
        float StandAt(V dir) => planetR + MathF.Max(0f, dir.X * planetR) * 1.43f;

        var up = V.UnitY;
        var pos = up * (planetR + 1f);
        bool hitWall = Game_Engine.Core.Component.RigidbodyPlayer.StepSurfaceHorizontal(
            V.Zero,
            ref pos,
            ref up,
            V.UnitX,
            moveDist: 1.5f,
            radius: 0.4f,
            capsuleH: 1f,
            stepUp: 0.5f,
            airborne: false,
            StandAt,
            stepEntersTunnel: null,
            out bool enteredTunnel,
            out float finalStandR);

        Assert.False(hitWall);
        Assert.False(enteredTunnel);
        Assert.True(pos.X > 1.4f, $"Mountain slope should stay climbable, got x={pos.X:F2}.");
        Assert.InRange(pos.Length() - finalStandR, 0.95f, 1.05f);
    }

    [Fact]
    public void PlanetSwimTransition_IgnoresShallowDigPuddlesAndExitsCleanlyOntoLand()
    {
        const float seaR = 1000f;

        // 2 m human capsule (halfH = 1.0 m)
        // Ankle/shin-deep water near a dug shoreline (0.25 m deep) must NOT trigger swimming.
        Assert.False(Game_Engine.Core.Component.RigidbodyPlayer.ShouldPlanetSwim(
            wasInWater: false, waterSurfaceR: seaR, crustR: seaR - 0.25f, bodyDist: seaR + 0.75f, capsuleHalfH: 1f));

        // Deep water (3 m deep, body at waterline) enters swim.
        Assert.True(Game_Engine.Core.Component.RigidbodyPlayer.ShouldPlanetSwim(
            wasInWater: false, waterSurfaceR: seaR, crustR: seaR - 3.0f, bodyDist: seaR - 0.2f, capsuleHalfH: 1f));

        // While swimming, reaching shallow beach (0.3 m deep) or dry land (crust above sea) exits swim immediately.
        Assert.False(Game_Engine.Core.Component.RigidbodyPlayer.ShouldPlanetSwim(
            wasInWater: true, waterSurfaceR: seaR, crustR: seaR - 0.30f, bodyDist: seaR, capsuleHalfH: 1f));
        Assert.False(Game_Engine.Core.Component.RigidbodyPlayer.ShouldPlanetSwim(
            wasInWater: true, waterSurfaceR: seaR, crustR: seaR + 1.5f, bodyDist: seaR + 1.0f, capsuleHalfH: 1f));

        // Tall 5 m capsule (halfH = 2.5 m) requires deeper water to enter and exits on shallow banks.
        Assert.False(Game_Engine.Core.Component.RigidbodyPlayer.ShouldPlanetSwim(
            wasInWater: false, waterSurfaceR: seaR, crustR: seaR - 1.0f, bodyDist: seaR + 1.5f, capsuleHalfH: 2.5f));
        Assert.True(Game_Engine.Core.Component.RigidbodyPlayer.ShouldPlanetSwim(
            wasInWater: false, waterSurfaceR: seaR, crustR: seaR - 4.0f, bodyDist: seaR - 0.5f, capsuleHalfH: 2.5f));
        Assert.False(Game_Engine.Core.Component.RigidbodyPlayer.ShouldPlanetSwim(
            wasInWater: true, waterSurfaceR: seaR, crustR: seaR - 0.8f, bodyDist: seaR, capsuleHalfH: 2.5f));
    }
}
