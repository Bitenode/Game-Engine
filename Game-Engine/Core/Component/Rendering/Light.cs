using System;
using System.Collections.Generic;
using Avalonia.Media;

namespace Game_Engine.Core.Component
{
    public enum LightType { Directional, Point, Spot }

    [ComponentCategory("Rendering")]
    public sealed class Light : Behavior
    {
        // Directional uses the GameObject's Transform forward for direction
        [Persist] public LightType Type { get; set; } = LightType.Directional;

        // Multiplies the diffuse strength (1 = default)
        [Persist] public float Intensity { get; set; } = 1.0f;

        // For Point lights (simple falloff)
        [Persist] public float Range { get; set; } = 10f;

        // For Spot lights
        [Persist] public float InnerAngle { get; set; } = 25f;   // degrees
        [Persist] public float OuterAngle { get; set; } = 35f;   // degrees

        // Color tint (used by the renderer for light color)
        [Persist] public Color Color { get; set; } = Colors.White;

        /// <summary>
        /// When false on the main light, the shadow pass is skipped and every surface is fully lit.
        /// Point and spot lights cast shadows through the local shadow atlas, limited by the project's
        /// Quality Settings (closest/brightest lights win).
        /// </summary>
        [Persist] public bool CastShadows { get; set; } = true;

        /// <summary>Point/spot shadow depth bias in world units (raise to remove acne, lower to reduce peter-panning).</summary>
        [Persist] public float ShadowBias { get; set; } = 0.05f;

        /// <summary>Point/spot shadow darkness (0 = no shadow, 1 = fully occluded).</summary>
        [Persist] public float ShadowStrength { get; set; } = 1f;

        // Cascaded Shadow Maps
        /// <summary>Number of shadow map cascades (1-4). Higher = better quality at distance, more draw calls. Capped by the project's Quality Settings.</summary>
        [Persist] public int CascadeCount { get; set; } = 4;
        /// <summary>Shadow map resolution per cascade (256-4096). Capped by the project's Quality Settings.</summary>
        [Persist] public int ShadowResolution { get; set; } = 2048;
        /// <summary>Split distribution: 0 = uniform, 1 = logarithmic. 0.75 is a good default.</summary>
        [Persist] public float CascadeSplitLambda { get; set; } = 0.75f;

        // ── Multi-light registry ──
        private static readonly List<Light> _allLights = new(16);
        public static IReadOnlyList<Light> AllLights => _allLights;

        public override void OnEnable()
        {
            base.OnEnable();
            if (!_allLights.Contains(this)) _allLights.Add(this);
        }

        public override void OnDisable()
        {
            _allLights.Remove(this);
            base.OnDisable();
        }

        /// <summary>Clear all registered lights. Call during scene teardown to prevent stale entries.</summary>
        public static void ClearAll() => _allLights.Clear();

        /// <summary>First enabled directional light in the registry, else the first enabled light.</summary>
        public static Light? FindMainLight()
        {
            Light? firstEnabled = null;
            for (int i = 0; i < _allLights.Count; i++)
            {
                var l = _allLights[i];
                if (l == null || !l.IsActiveAndEnabled || l.gameObject == null) continue;
                firstEnabled ??= l;
                if (l.Type == LightType.Directional) return l;
            }
            return firstEnabled;
        }

        /// <summary>
        /// Get the world-space direction this light points (for directional and spot). Positive pitch (X) aims down;
        /// a parent's world rotation is applied on top, so lights parented to rotating objects follow them.
        /// </summary>
        public System.Numerics.Vector3 GetWorldDirection()
        {
            float yaw = (float)Transform.Rotation.Y * MathF.PI / 180f;
            float pitch = (float)Transform.Rotation.X * MathF.PI / 180f;
            var local = new System.Numerics.Vector3(
                -MathF.Sin(yaw) * MathF.Cos(pitch),
                -MathF.Sin(pitch),
                -MathF.Cos(yaw) * MathF.Cos(pitch));
            var parent = gameObject?.Parent;
            return parent != null ? parent.Transform.TransformDirection(local) : local;
        }

        /// <summary>Get world-space position. Child lights follow the parent, not the local offset.</summary>
        public System.Numerics.Vector3 GetWorldPosition() => Transform.WorldPosition;

        /// <summary>Get light color as a normalized RGB vector.</summary>
        public System.Numerics.Vector3 GetColorRGB()
            => new(Color.R / 255f * Intensity, Color.G / 255f * Intensity, Color.B / 255f * Intensity);
    }
}
