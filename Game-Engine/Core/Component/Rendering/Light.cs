using System;
using System.Collections.Generic;
using Avalonia.Media;

namespace Game_Engine.Core.Component
{
    public enum LightType { Directional, Point, Spot }

    /// <summary>Distance falloff of point/spot lights.</summary>
    public enum LightFalloff
    {
        /// <summary>Inverse-square in Linear projects (or with physical units), the legacy window in Gamma.</summary>
        Auto,
        /// <summary>Smooth (1 - (d/range)²)² window, full brightness at the light.</summary>
        Legacy,
        /// <summary>Physical 1/d² falloff, windowed to reach zero at the range.</summary>
        InverseSquare,
    }

    /// <summary>Directional shadow filtering.</summary>
    public enum ShadowFilterMode
    {
        /// <summary>Hard (legacy 3×3 compare) in Gamma projects, PCF in Linear.</summary>
        Auto,
        /// <summary>Legacy 3×3 nearest-texel compare.</summary>
        Hard,
        /// <summary>Hardware bilinear PCF, 3×3 taps (smooth 4×4-texel kernel).</summary>
        PCF,
        /// <summary>Rotated Vogel-disk PCF with <see cref="Light.ShadowSoftness"/> radius (fewer taps on GLES/Xbox).</summary>
        Soft,
    }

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

        /// <summary>Main directional light shadow filter (also used for point/spot atlas shadows). Auto keeps the legacy look in Gamma projects.</summary>
        [Persist] public ShadowFilterMode ShadowFilter { get; set; } = ShadowFilterMode.Auto;

        /// <summary>Soft shadow radius in shadow-map texels of the first cascade (Soft filter only, 0.5–8).</summary>
        [Persist, Range(0.5f, 8f)] public float ShadowSoftness { get; set; } = 2f;

        /// <summary>Screen-space contact shadows for the main directional light (deferred path, desktop GL only).</summary>
        [Persist] public bool ContactShadows { get; set; }

        /// <summary>Contact shadow ray length in world units.</summary>
        [Persist, Range(0.01f, 2f)] public float ContactShadowLength { get; set; } = 0.35f;

        // ── Physical light model ──
        /// <summary>Point/spot distance falloff. Auto = inverse-square in Linear projects, legacy window in Gamma.</summary>
        [Persist] public LightFalloff Falloff { get; set; } = LightFalloff.Auto;

        /// <summary>
        /// Interpret <see cref="Intensity"/> in physical units: lux for directional lights, lumens for point/spot lights.
        /// Pair with exposure (EV100) on the post-process volume.
        /// </summary>
        [Persist] public bool PhysicalUnits { get; set; }

        /// <summary>Filter <see cref="Color"/> by a black-body color temperature.</summary>
        [Persist] public bool UseColorTemperature { get; set; }

        /// <summary>Black-body temperature in Kelvin (1000–20000; 6500 ≈ daylight white).</summary>
        [Persist, Range(1000f, 20000f)] public float ColorTemperature { get; set; } = 6500f;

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

        /// <summary>
        /// Authored-space (sRGB 0..1) color with the color temperature filter applied. Pass through
        /// <c>ProjectQualitySettings.ColorToShader</c> like <see cref="Color"/>.
        /// </summary>
        public System.Numerics.Vector3 GetFilteredColor01()
            => Game_Engine.Core.Rendering.LightModel.FilteredColor(new(Color.R / 255f, Color.G / 255f, Color.B / 255f), UseColorTemperature, ColorTemperature);

        /// <summary><see cref="Intensity"/> converted for the shaders' radiance term (see <c>LightModel.ShaderIntensity</c>).</summary>
        public float GetShaderIntensity() => Game_Engine.Core.Rendering.LightModel.ShaderIntensity(Type, Intensity, PhysicalUnits);

        /// <summary>Shader falloff mode for this light in the active color space.</summary>
        public int GetFalloffMode(bool linear) => Game_Engine.Core.Rendering.LightModel.ResolveFalloff(Falloff, PhysicalUnits, linear);
    }
}
