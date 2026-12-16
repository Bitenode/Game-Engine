#nullable enable
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Input;

/// <summary>Press Escape to quit the player (or log in DEBUG editor play).</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class QuitOnEscape : Behavior
{
    [Persist] public bool AlsoAcceptAction { get; set; }
    [Persist] public string QuitAction { get; set; } = "Quit";

    public override void Update()
    {
        bool hit = Input.GetKeyDown(KeyCode.Escape);
        if (!hit && AlsoAcceptAction && !string.IsNullOrWhiteSpace(QuitAction))
            hit = Input.GetActionDown(QuitAction);
        if (!hit) return;

        Log.Info("[QuitOnEscape] Quit requested.");
#if !DEBUG
        System.Environment.Exit(0);
#endif
    }
}
