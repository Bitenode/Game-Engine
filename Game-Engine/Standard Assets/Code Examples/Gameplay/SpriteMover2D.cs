#nullable enable
using System;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Input;
using Game_Engine.Core.Physics;

/// <summary>
/// Moves this object on the XY plane with WASD / arrows. Honors <see cref="Time.deltaTime"/> (pause / timeScale).
/// When a <see cref="Rigidbody2D"/> is present, A/D set horizontal velocity and W/Up jumps if grounded.
/// Otherwise a <see cref="Collider2D"/> (box or circle) uses <see cref="Physics2D.MoveAndSlide"/>.
/// </summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class SpriteMover2D : Behavior
{
    [Persist] public float Speed { get; set; } = 4f;
    [Persist] public float JumpSpeed { get; set; } = 8f;

    public override void Update()
    {
        if (GameplayPause.IsPaused) return;

        var rb = GetComponent<Rigidbody2D>();
        if (rb != null)
        {
            float x = 0f;
            if (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow)) x -= 1f;
            if (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow)) x += 1f;
            rb.VelocityX = x * Speed;
            if ((Input.GetKeyDown(KeyCode.W) || Input.GetKeyDown(KeyCode.UpArrow) || Input.GetKeyDown(KeyCode.Space))
                && rb.IsGrounded)
                rb.VelocityY = JumpSpeed;
            return;
        }

        float dx = 0f, dy = 0f;
        if (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow)) dx -= 1f;
        if (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow)) dx += 1f;
        if (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow)) dy -= 1f;
        if (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow)) dy += 1f;
        if (dx == 0f && dy == 0f) return;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        dx /= len; dy /= len;
        var delta = new System.Numerics.Vector2(dx * Speed * Time.deltaTime, dy * Speed * Time.deltaTime);
        var col = GetComponent<Collider2D>();
        if (col != null)
            Physics2D.MoveAndSlide(col, delta);
        else
        {
            var p = Transform.Position;
            Transform.Position = new Vector3(p.X + delta.X, p.Y + delta.Y, p.Z);
        }
    }
}
