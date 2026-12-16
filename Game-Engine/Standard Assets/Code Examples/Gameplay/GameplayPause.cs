#nullable enable
using Game_Engine.Core.Events;

/// <summary>Shared pause flag for sample scripts (publish <see cref="GamePausedEvent"/> on change).</summary>
public static class GameplayPause
{
    public static bool IsPaused { get; private set; }

    public static void SetPaused(bool paused)
    {
        if (IsPaused == paused) return;
        IsPaused = paused;
        EventBus.Publish(new GamePausedEvent { IsPaused = paused });
    }

    public static void Toggle() => SetPaused(!IsPaused);
}
