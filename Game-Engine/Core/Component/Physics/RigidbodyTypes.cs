namespace Game_Engine.Core.Component
{
    /// <summary>How <see cref="Rigidbody"/> is shown between fixed steps.</summary>
    public enum RigidbodyInterpolation
    {
        /// <summary>The transform jumps to each new physics pose.</summary>
        None,
        /// <summary>The transform is blended between the previous and current physics pose.</summary>
        Interpolate,
    }

    /// <summary>How <see cref="Rigidbody.AddForce(System.Numerics.Vector3, ForceMode)"/> interprets its argument.</summary>
    public enum ForceMode
    {
        /// <summary>Continuous force in newtons (uses mass and fixedDeltaTime).</summary>
        Force,
        /// <summary>Continuous acceleration in m/s² (ignores mass).</summary>
        Acceleration,
        /// <summary>Instant impulse in N·s (divided by mass).</summary>
        Impulse,
        /// <summary>Instant velocity change in m/s (ignores mass).</summary>
        VelocityChange,
    }
}
