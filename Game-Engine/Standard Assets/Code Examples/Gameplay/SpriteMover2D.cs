#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Input;

/// <summary>Moves this object on the XY plane with WASD / arrows. Honors <see cref="Time.deltaTime"/> (pause / timeScale).</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class SpriteMover2D : Behavior
{
    [Persist] public float Speed { get; set; } = 4f;

    public override void Update()
    {
        if (GameplayPause.IsPaused) return;
        float x = 0f, y = 0f;
        if (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow)) x -= 1f;
        if (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow)) x += 1f;
        if (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow)) y -= 1f;
        if (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow)) y += 1f;
        if (x == 0f && y == 0f) return;
        float len = MathF.Sqrt(x * x + y * y);
        x /= len; y /= len;
        var p = Transform.Position;
        Transform.Position = new Vector3(p.X + x * Speed * Time.deltaTime, p.Y + y * Speed * Time.deltaTime, p.Z);
    }
}
