#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using SN = System.Numerics;

/// <summary>Keeps local up aligned with the nearest planet radial (props / NPCs on a globe).</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class GravityAlign : Behavior
{
    [Persist] public bool PreserveYaw { get; set; } = true;

    public override void Update()
    {
        if (GameplayPause.IsPaused) return;
        var go = gameObject;
        if (go == null) return;

        var pos = SampleHelpers.WorldPosition(go);
        if (!TryNearestPlanetUp(pos, out var up)) return;
        up = SN.Vector3.Normalize(up);

        if (PreserveYaw)
        {
            // Keep current forward projected onto the tangent plane.
            var w = SceneGraphUtil.AccumulateWorld(go);
            var fwd = SN.Vector3.TransformNormal(new SN.Vector3(0f, 0f, -1f), w);
            fwd -= up * SN.Vector3.Dot(fwd, up);
            if (fwd.LengthSquared() < 1e-8f)
                fwd = SN.Vector3.Cross(up, SN.Vector3.UnitX);
            if (fwd.LengthSquared() < 1e-8f)
                fwd = SN.Vector3.Cross(up, SN.Vector3.UnitZ);
            fwd = SN.Vector3.Normalize(fwd);
            var right = SN.Vector3.Normalize(SN.Vector3.Cross(up, -fwd));
            fwd = SN.Vector3.Normalize(SN.Vector3.Cross(right, up));
            var m = new SN.Matrix4x4(
                right.X, up.X, -fwd.X, 0f,
                right.Y, up.Y, -fwd.Y, 0f,
                right.Z, up.Z, -fwd.Z, 0f,
                0f, 0f, 0f, 1f);
            Transform.SetExplicitRotationMatrix(m);
        }
        else
        {
            float pitch = MathF.Asin(Math.Clamp(-up.Y, -1f, 1f)) * (180f / MathF.PI);
            float yaw = MathF.Atan2(up.X, up.Z) * (180f / MathF.PI);
            Transform.Rotation = new Vector3(pitch, yaw, 0f);
        }
    }

    static bool TryNearestPlanetUp(SN.Vector3 worldPos, out SN.Vector3 up)
    {
        up = SN.Vector3.UnitY;
        PlanetTerrain? best = null;
        float bestD = float.MaxValue;
        foreach (var p in PlanetTerrain.ActivePlanets)
        {
            if (p?.Config == null || !p.IsActiveAndEnabled) continue;
            var c = p.GetWorldCenter();
            float d = SN.Vector3.DistanceSquared(worldPos, c);
            if (d >= bestD) continue;
            bestD = d;
            best = p;
        }
        if (best == null) return false;
        up = worldPos - best.GetWorldCenter();
        return up.LengthSquared() > 1e-8f;
    }
}
