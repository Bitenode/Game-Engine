using System.Collections.Generic;
using Avalonia.Media;

namespace Game_Engine.Core.Component
{
    /// <summary>What the sky pass draws.</summary>
    public enum SkyMode
    {
        /// <summary>Top/bottom gradient with the optional LDR panorama <see cref="Skybox.Texture"/> (legacy).</summary>
        Gradient,
        /// <summary>HDR equirectangular panorama (<c>.hdr</c>, Radiance RGBE) from <see cref="Skybox.HdriPath"/>.</summary>
        Hdri,
        /// <summary>Procedural Rayleigh/Mie single-scattering sky with a sun disc (not used on planets).</summary>
        Physical,
    }

    /// <summary>Source of ambient diffuse and default reflections.</summary>
    public enum EnvironmentLightingMode
    {
        /// <summary>Sky probe + SH ambient in Linear projects, legacy hemisphere ambient in Gamma.</summary>
        Auto,
        /// <summary>Legacy hemisphere tint × <see cref="Skybox.Ambient"/> and procedural sky reflections.</summary>
        Legacy,
        /// <summary>The sky is captured into a GGX-filtered cubemap (reflections) and an L2 SH (diffuse ambient).</summary>
        SkyProbe,
    }

    [ComponentCategory("Rendering")]
    public sealed class Skybox : Behavior
    {
        [Persist] public Color Top { get; set; } = Color.Parse("#1f1f1f");
        [Persist] public Color Bottom { get; set; } = Color.Parse("#0a0a0a");
        [Persist] public float Ambient { get; set; } = 0.90f;

        [Persist] public Texture2D? Texture { get; set; } = null;   // optional sky texture
        [Persist] public string? TexturePath { get; set; } = null;  // project-relative path
        [Persist] public float TextureBlend { get; set; } = 1.0f;

        [Persist] public float Yaw { get; set; } = 0f;
        /// <summary>Sun elevation in degrees: 0 = horizon (deep shadows through windows),
        /// 90 = overhead (minimal window penetration). Default 45.</summary>
        [Persist] public float SunElevation { get; set; } = 45f;
      //  [Persist] public float SeamFeather { get; set; } = 0.01f;
      //  [Persist] public bool KeyOutNearBlack { get; set; } = false;
      //  [Persist] public float KeyLuma { get; set; } = 0.08f;

        /// <summary>Sky rendering mode. Gradient is the legacy sky; planets always use the gradient.</summary>
        [Persist] public SkyMode Mode { get; set; } = SkyMode.Gradient;

        /// <summary>Project-relative path of a Radiance <c>.hdr</c> equirectangular panorama (Hdri mode). Rotated by <see cref="Yaw"/>.</summary>
        [Persist]
        [AssetPath(".hdr", ".pic", DialogTitle = "Import HDR Panorama", FilterName = "Radiance HDR")]
        public string? HdriPath { get; set; }

        /// <summary>HDRI exposure in stops (EV): radiance × 2^exposure.</summary>
        [Persist] public float HdriExposure { get; set; } = 0f;

        /// <summary>Physical sky: sun radiance scale (the sky and sun disc are proportional to it).</summary>
        [Persist] public float SunIntensity { get; set; } = 20f;

        /// <summary>Physical sky: angular size of the sun disc relative to the real sun (0.53°).</summary>
        [Persist] public float SunSize { get; set; } = 1f;

        /// <summary>Physical sky: Rayleigh (air) scattering scale — bluer, brighter sky when higher.</summary>
        [Persist] public float RayleighScale { get; set; } = 1f;

        /// <summary>Physical sky: Mie (haze) scattering scale — whiter horizon and sun halo when higher.</summary>
        [Persist] public float MieScale { get; set; } = 1f;

        /// <summary>Physical sky: Mie phase anisotropy (0 = uniform, 0.76 = typical haze forward scattering).</summary>
        [Persist] public float MieAnisotropy { get; set; } = 0.76f;

        /// <summary>Physical sky: color below the horizon.</summary>
        [Persist] public Color GroundColor { get; set; } = Color.Parse("#3a3631");

        /// <summary>Ambient diffuse and default reflection source. Auto keeps the legacy look in Gamma projects.</summary>
        [Persist] public EnvironmentLightingMode EnvironmentLighting { get; set; } = EnvironmentLightingMode.Auto;

        /// <summary>Multiplier on the sky-probe SH diffuse ambient (SkyProbe environment lighting).</summary>
        [Persist] public float AmbientIntensity { get; set; } = 1f;

        /// <summary>Multiplier on sky-probe reflections where no ReflectionProbe covers the surface.</summary>
        [Persist] public float ReflectionIntensity { get; set; } = 1f;

        private static readonly List<Skybox> s_active = new(2);

        /// <summary>First enabled skybox (the one the views render), or null.</summary>
        public static Skybox? Active
        {
            get
            {
                for (int i = 0; i < s_active.Count; i++)
                    if (s_active[i] is { IsActiveAndEnabled: true, gameObject: not null } s) return s;
                return null;
            }
        }

        public override void OnEnable()
        {
            base.OnEnable();
            if (!s_active.Contains(this)) s_active.Add(this);
        }

        public override void OnDisable()
        {
            s_active.Remove(this);
            base.OnDisable();
        }

        /// <summary>Sky probe + SH ambient enabled for the given color space.</summary>
        public static bool SkyProbeEnabled(Skybox? sky, bool linear)
        {
            var mode = sky?.EnvironmentLighting ?? EnvironmentLightingMode.Auto;
            return mode == EnvironmentLightingMode.SkyProbe || (mode == EnvironmentLightingMode.Auto && linear);
        }
    }
}
