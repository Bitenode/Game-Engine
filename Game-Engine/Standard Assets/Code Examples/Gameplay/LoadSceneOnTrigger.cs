#nullable enable
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>
/// Loads a scene on trigger enter. Prefer <see cref="TriggerVolume"/> SceneLoad preset for production.
/// </summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class LoadSceneOnTrigger : Behavior
{
    [Persist] public string SceneName { get; set; } = "Main Menu";
    [Persist] public string TagFilter { get; set; } = "Player";
    [Persist] public bool OneShot { get; set; } = true;
    [Persist] public bool UseAsync { get; set; } = true;

    bool _fired;

    public override void OnTriggerEnter(Collider? other)
    {
        if (_fired && OneShot) return;
        if (other?.gameObject == null) return;
        if (!SampleHelpers.TagMatches(other.gameObject, TagFilter)) return;
        if (string.IsNullOrWhiteSpace(SceneName)) return;

        _fired = true;
        string name = SceneName.Trim();
        if (UseAsync) SceneManager.LoadSceneAsync(name);
        else SceneManager.LoadScene(name);
    }
}
