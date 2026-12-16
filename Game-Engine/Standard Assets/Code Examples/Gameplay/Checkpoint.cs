#nullable enable
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Gameplay;

/// <summary>
/// Sets <see cref="CheckpointService"/> when the player enters. Prefer TriggerVolume Checkpoint preset if you already use it.
/// </summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class Checkpoint : Behavior
{
    [Persist] public string TagFilter { get; set; } = "Player";
    [Persist] public bool UseTriggerPosition { get; set; } = true;

    public override void OnTriggerEnter(Collider? other)
    {
        if (other?.gameObject == null) return;
        if (!SampleHelpers.TagMatches(other.gameObject, TagFilter)) return;

        var pos = UseTriggerPosition
            ? SampleHelpers.WorldPosition(other.gameObject)
            : SampleHelpers.WorldPosition(gameObject);
        // CheckpointService.Vector3 resolves to Game_Engine.Core.Vector3 (parent namespace).
        CheckpointService.SetLastCheckpoint(new Vector3(pos.X, pos.Y, pos.Z));
    }
}
