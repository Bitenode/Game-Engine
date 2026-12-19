#nullable enable
using Game_Engine.Core;
using Game_Engine.Core.Events;

/// <summary>
/// Shared pause flag for sample scripts. Sets <see cref="Time.paused"/> so scaled
/// clocks freeze and publishes <see cref="GamePausedEvent"/> on change.
/// </summary>
public static class GameplayPause
{
    public static bool IsPaused { get; private set; }

    public static void SetPaused(bool paused)
    {
        if (IsPaused == paused) return;
        IsPaused = paused;
        Time.paused = paused;
        EventBus.Publish(new GamePausedEvent { IsPaused = paused });
    }

    public static void Toggle() => SetPaused(!IsPaused);
}
