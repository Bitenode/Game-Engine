#nullable enable
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>Spins local Euler rotation at a constant degrees/second.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class RotateConstant : Behavior
{
    [Persist] public float DegreesPerSecondX { get; set; }
    [Persist] public float DegreesPerSecondY { get; set; } = 90f;
    [Persist] public float DegreesPerSecondZ { get; set; }

    public override void Update()
    {
        if (GameplayPause.IsPaused) return;
        var tr = Transform;
        float dt = Time.deltaTime;
        tr.Rotation = new Vector3(
            tr.Rotation.X + DegreesPerSecondX * dt,
            tr.Rotation.Y + DegreesPerSecondY * dt,
            tr.Rotation.Z + DegreesPerSecondZ * dt);
    }
}
