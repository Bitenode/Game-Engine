#nullable enable
using System;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;

/// <summary>Scrubs <see cref="Skybox.SunElevation"/> over time for a simple day/night demo.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class DayNightDrive : Behavior
{
    [Persist] public float DegreesPerSecond { get; set; } = 4f;
    [Persist] public float MinElevation { get; set; } = 5f;
    [Persist] public float MaxElevation { get; set; } = 85f;
    [Persist] public bool PingPong { get; set; } = true;

    Skybox? _sky;
    int _dir = 1;

    public override void Start() => _sky = FindSky();

    public override void Update()
    {
        if (GameplayPause.IsPaused) return;
        _sky ??= FindSky();
        if (_sky == null) return;

        float e = _sky.SunElevation + DegreesPerSecond * _dir * Time.deltaTime;
        if (PingPong)
        {
            if (e >= MaxElevation) { e = MaxElevation; _dir = -1; }
            if (e <= MinElevation) { e = MinElevation; _dir = 1; }
        }
        else
        {
            if (e > MaxElevation) e = MinElevation;
            if (e < MinElevation) e = MaxElevation;
        }
        _sky.SunElevation = Math.Clamp(e, 1f, 89f);
    }

    static Skybox? FindSky()
    {
        foreach (var root in SceneService.Root)
        {
            var s = FindSky(root);
            if (s != null) return s;
        }
        return null;
    }

    static Skybox? FindSky(GameObject go)
    {
        var s = go.Behaviors.OfType<Skybox>().FirstOrDefault();
        if (s != null) return s;
        foreach (var c in go.Children)
        {
            var r = FindSky(c);
            if (r != null) return r;
        }
        return null;
    }
}
