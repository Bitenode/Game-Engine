#nullable enable
using Game_Engine.Core;
using Game_Engine.Core.Component;
using SN = System.Numerics;

/// <summary>On Start, raycasts toward the nearest planet center and snaps to the crust.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class SurfaceSnapOnce : Behavior
{
    [Persist] public float MaxDistance { get; set; } = 5000f;
    [Persist] public float SurfaceOffset { get; set; } = 0.05f;
    [Persist] public bool AlignToNormal { get; set; } = true;

    public override void Start()
    {
        var go = gameObject;
        if (go == null) return;
        var pos = SampleHelpers.WorldPosition(go);

        PlanetTerrain? best = null;
        float bestD = float.MaxValue;
        foreach (var p in PlanetTerrain.ActivePlanets)
        {
            if (p?.Config == null || !p.IsActiveAndEnabled) continue;
            float d = SN.Vector3.DistanceSquared(pos, p.GetWorldCenter());
            if (d >= bestD) continue;
            bestD = d;
            best = p;
        }
        if (best == null) return;

        var center = best.GetWorldCenter();
        var toCenter = center - pos;
        if (toCenter.LengthSquared() < 1e-8f) return;
        var dir = SN.Vector3.Normalize(toCenter);

        if (!best.RaycastDensityGameplay(pos, dir, MaxDistance, out var hit)
            && !best.RaycastDensityGameplay(pos - dir * 2f, dir, MaxDistance, out hit))
            return;

        var n = hit.Normal.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(hit.Normal) : SN.Vector3.Normalize(hit.Point - center);
        SampleHelpers.SetWorldPosition(go, hit.Point + n * SurfaceOffset);

        if (AlignToNormal)
        {
            var up = n;
            var fwd = SN.Vector3.Cross(up, SN.Vector3.UnitX);
            if (fwd.LengthSquared() < 1e-8f) fwd = SN.Vector3.Cross(up, SN.Vector3.UnitZ);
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
    }
}
