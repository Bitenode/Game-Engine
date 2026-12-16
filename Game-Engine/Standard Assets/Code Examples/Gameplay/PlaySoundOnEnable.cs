#nullable enable
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>Plays sibling <see cref="AudioSource"/> when this component enables.</summary>
[ComponentCategory("Samples/Gameplay")]
[Require(typeof(AudioSource))]
public sealed class PlaySoundOnEnable : Behavior
{
    [Persist] public bool StopOnDisable { get; set; } = true;

    public override void OnEnable()
    {
        base.OnEnable();
        var src = GetComponent<AudioSource>();
        src?.Play();
    }

    public override void OnDisable()
    {
        if (StopOnDisable)
            GetComponent<AudioSource>()?.Stop();
        base.OnDisable();
    }
}
