#nullable enable
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Contact info passed to <see cref="Behavior.OnCollisionEnter2D"/> / Stay / Exit.
    /// Always describes the contact from the receiving GameObject's point of view.
    /// </summary>
    public sealed class Collision2D
    {
        /// <summary>The other collider. <c>null</c> when the other side is a <see cref="Tilemap"/> (see <see cref="tilemap"/>).</summary>
        public Collider2D? collider { get; }

        /// <summary>The receiver's own collider involved in the contact.</summary>
        public Collider2D? otherCollider { get; }

        /// <summary>The other GameObject (the tilemap's GameObject for tile contacts).</summary>
        public GameObject? gameObject { get; }

        /// <summary>The other side's <see cref="Rigidbody2D"/>, if it has one.</summary>
        public Rigidbody2D? rigidbody { get; }

        /// <summary>Set when the other side is a tilemap collision tile.</summary>
        public Tilemap? tilemap { get; }

        /// <summary>Approximate world-space contact point.</summary>
        public SN.Vector2 point { get; }

        /// <summary>Contact normal, pointing from the other collider toward the receiver (ground under a body gives +Y).</summary>
        public SN.Vector2 normal { get; }

        /// <summary>Other velocity minus receiver velocity, sampled before the contact was resolved.</summary>
        public SN.Vector2 relativeVelocity { get; }

        public bool IsTilemap => tilemap != null;

        public Collision2D(Collider2D? collider, Collider2D? otherCollider, GameObject? gameObject, Rigidbody2D? rigidbody,
            Tilemap? tilemap, SN.Vector2 point, SN.Vector2 normal, SN.Vector2 relativeVelocity)
        {
            this.collider = collider;
            this.otherCollider = otherCollider;
            this.gameObject = gameObject;
            this.rigidbody = rigidbody;
            this.tilemap = tilemap;
            this.point = point;
            this.normal = normal;
            this.relativeVelocity = relativeVelocity;
        }
    }
}
