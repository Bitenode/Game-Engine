#nullable enable
using System;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Rendering;

/// <summary>
/// Light falloff, intensity units and color temperature shared by the renderer and the shaders
/// (<c>LocalLightAttenuation</c> in <c>Common/PBR.glsl</c>). GL-free for unit tests.
/// </summary>
public static class LightModel
{
    public const int FalloffLegacy = 0;
    public const int FalloffInverseSquare = 1;

    public const float MinTemperature = 1000f;
    public const float MaxTemperature = 20000f;

    /// <summary>Mirror of <c>LocalLightAttenuation</c>: legacy window, or inverse-square with a smooth range window.</summary>
    public static float Attenuation(float dist, float range, int mode)
    {
        float t = dist / MathF.Max(range, 0.001f);
        if (mode == FalloffLegacy)
        {
            float a = Math.Clamp(1f - t * t, 0f, 1f);
            return a * a;
        }
        float t2 = t * t;
        float w = Math.Clamp(1f - t2 * t2, 0f, 1f);
        return w * w / MathF.Max(dist * dist, 1e-4f);
    }

    /// <summary>Shader falloff mode. Auto: inverse-square in Linear or with physical units, legacy window otherwise.</summary>
    public static int ResolveFalloff(LightFalloff falloff, bool physicalUnits, bool linear) => falloff switch
    {
        LightFalloff.Legacy => FalloffLegacy,
        LightFalloff.InverseSquare => FalloffInverseSquare,
        _ => linear || physicalUnits ? FalloffInverseSquare : FalloffLegacy,
    };

    /// <summary>
    /// Value fed to the shaders' radiance term. Legacy intensities are passed through (the shaders' <c>* PI</c>
    /// gives them a Lambert-scale response). Physical units cancel that factor: directional lights are in lux,
    /// point/spot lights in lumens (isotropic: cd = lm / 4π).
    /// </summary>
    public static float ShaderIntensity(LightType type, float intensity, bool physicalUnits)
    {
        if (!physicalUnits) return intensity;
        if (type == LightType.Directional) return intensity / MathF.PI;
        float candela = intensity / (4f * MathF.PI);
        return candela / MathF.PI;
    }

    /// <summary>
    /// Normalized (max channel = 1) linear-sRGB color of a black body at <paramref name="kelvin"/>,
    /// from the Planckian locus approximation of Krystek (1985).
    /// </summary>
    public static SN.Vector3 KelvinToLinearRgb(float kelvin)
    {
        double t = Math.Clamp(float.IsFinite(kelvin) ? kelvin : 6500f, MinTemperature, MaxTemperature);
        double u = (0.860117757 + 1.54118254e-4 * t + 1.28641212e-7 * t * t)
                 / (1.0 + 8.42420235e-4 * t + 7.08145163e-7 * t * t);
        double v = (0.317398726 + 4.22806245e-5 * t + 4.20481691e-8 * t * t)
                 / (1.0 - 2.89741816e-5 * t + 1.61456053e-7 * t * t);
        double d = 2.0 * u - 8.0 * v + 4.0;
        double x = 3.0 * u / d;
        double y = 2.0 * v / d;

        double X = x / y, Y = 1.0, Z = (1.0 - x - y) / y;
        double r = 3.2404542 * X - 1.5371385 * Y - 0.4985314 * Z;
        double g = -0.9692660 * X + 1.8760108 * Y + 0.0415560 * Z;
        double b = 0.0556434 * X - 0.2040259 * Y + 1.0572252 * Z;
        r = Math.Max(r, 0.0);
        g = Math.Max(g, 0.0);
        b = Math.Max(b, 0.0);
        double m = Math.Max(r, Math.Max(g, b));
        if (m <= 1e-9) return SN.Vector3.One;
        return new SN.Vector3((float)(r / m), (float)(g / m), (float)(b / m));
    }

    /// <summary>
    /// Light color in authored (sRGB 0..1) space with the optional temperature filter applied in linear,
    /// so <see cref="ProjectQualitySettings.ColorToShader(SN.Vector3)"/> still decodes it correctly.
    /// </summary>
    public static SN.Vector3 FilteredColor(SN.Vector3 srgb, bool useTemperature, float kelvin)
    {
        if (!useTemperature) return srgb;
        var k = KelvinToLinearRgb(kelvin);
        return new SN.Vector3(
            ProjectQualitySettings.LinearToSrgb(ProjectQualitySettings.SrgbToLinear(srgb.X) * k.X),
            ProjectQualitySettings.LinearToSrgb(ProjectQualitySettings.SrgbToLinear(srgb.Y) * k.Y),
            ProjectQualitySettings.LinearToSrgb(ProjectQualitySettings.SrgbToLinear(srgb.Z) * k.Z));
    }
}
