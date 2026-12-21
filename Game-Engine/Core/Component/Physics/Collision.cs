#nullable enable
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Contact info passed to <see cref="Behavior.OnCollisionEnter"/> / Stay / Exit and the
    /// <see cref="Rigidbody.CollisionEntered"/> family of events. Always describes the contact
    /// from the receiving GameObject's point of view. Never null.
    /// </summary>
    public sealed class Collision
    {
        /// <summary>The other collider; <c>null</c> for terrain heightfields, planets and the Y=0 fallback ground.</summary>
        public Collider? collider { get; }

        /// <summary>The other GameObject (the Terrain/Planet object for terrain contacts; <c>null</c> for the Y=0 fallback ground).</summary>
        public GameObject? gameObject { get; }

        /// <summary>The other side's <see cref="Rigidbody"/>, if it has one.</summary>
        public Rigidbody? rigidbody { get; }

        /// <summary>Approximate world-space contact point.</summary>
        public SN.Vector3 point { get; }

        /// <summary>Contact normal, pointing from the other side toward the receiver (ground under a body gives +Y).</summary>
        public SN.Vector3 normal { get; }

        /// <summary>Other velocity minus receiver velocity, sampled before the contact was resolved.</summary>
        public SN.Vector3 relativeVelocity { get; }

        /// <summary>True for terrain heightfield / planet / fallback-ground contacts.</summary>
        public bool IsTerrain { get; }

        public Collision(Collider? collider, GameObject? gameObject, Rigidbody? rigidbody,
            SN.Vector3 point, SN.Vector3 normal, SN.Vector3 relativeVelocity, bool isTerrain)
        {
            this.collider = collider;
            this.gameObject = gameObject;
            this.rigidbody = rigidbody;
            this.point = point;
            this.normal = normal;
            this.relativeVelocity = relativeVelocity;
            IsTerrain = isTerrain;
        }
    }

    /// <summary>How a <see cref="Rigidbody"/> detects collisions while moving.</summary>
    public enum CollisionDetectionMode
    {
        /// <summary>Overlap test at the end position only. Fast bodies can pass through thin colliders.</summary>
        Discrete,
        /// <summary>Sweeps the body along its motion each step and stops at the first hit (no tunneling).</summary>
        Continuous,
    }
}
