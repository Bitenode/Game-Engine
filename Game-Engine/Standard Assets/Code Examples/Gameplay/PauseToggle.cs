#nullable enable
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Component.UI;
using Game_Engine.Core.Input;

/// <summary>
/// Toggles <see cref="GameplayPause"/> which sets <see cref="Time.paused"/>.
/// Also freezes sample player controllers and optionally shows a pause menu object.
/// </summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class PauseToggle : Behavior
{
    [Persist] public string PauseAction { get; set; } = "Pause";
    [Persist] public KeyCode FallbackKey { get; set; } = KeyCode.P;
    [Persist] public string? PauseMenuObjectName { get; set; }

    public override void Update()
    {
        if (UIInputField.AnyFocused) return;
        bool hit = Input.GetKeyDown(FallbackKey);
        if (!hit && !string.IsNullOrWhiteSpace(PauseAction))
            hit = Input.GetActionDown(PauseAction);
        if (!hit && Input.GetKeyDown(KeyCode.Escape))
            hit = true;
        if (!hit) return;

        GameplayPause.Toggle();
        ApplyPlayerLocks(GameplayPause.IsPaused);

        if (!string.IsNullOrWhiteSpace(PauseMenuObjectName))
        {
            var menu = SampleHelpers.FindByName(PauseMenuObjectName);
            if (menu != null) menu.Enabled = GameplayPause.IsPaused;
        }
    }

    static void ApplyPlayerLocks(bool paused)
    {
        foreach (var root in SceneService.Root)
            LockTree(root, paused);
    }

    static void LockTree(GameObject go, bool paused)
    {
        foreach (var b in go.Behaviors)
        {
            if (b is PlayerMovement pm)
            {
                pm.AllowMove = !paused;
                pm.AllowLook = !paused;
                pm.AllowJump = !paused;
            }
            else if (b is RigidbodyPlayer rp)
            {
                rp.AllowMove = !paused;
                rp.AllowLook = !paused;
                rp.AllowJump = !paused;
            }
        }
        foreach (var c in go.Children)
            LockTree(c, paused);
    }
}
