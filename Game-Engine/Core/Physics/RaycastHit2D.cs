#nullable enable
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics
{
    /// <summary>
    /// Result of <see cref="Physics2D.Raycast"/>. Converts to <c>bool</c> (true on hit), like Unity.
    /// For tilemap hits <see cref="collider"/> is <c>null</c> and <see cref="tilemap"/> is set.
    /// </summary>
    public readonly struct RaycastHit2D
    {
        public Collider2D? collider { get; init; }
        public Tilemap? tilemap { get; init; }
        public GameObject? gameObject { get; init; }
        public SN.Vector2 point { get; init; }
        /// <summary>Surface normal at the hit (faces back toward the ray origin). <c>-direction</c> when the ray starts inside.</summary>
        public SN.Vector2 normal { get; init; }
        public float distance { get; init; }
        /// <summary><see cref="distance"/> divided by the query distance (0 when the query distance is infinite).</summary>
        public float fraction { get; init; }
        public bool Hit { get; init; }

        public static implicit operator bool(RaycastHit2D hit) => hit.Hit;
    }
}
