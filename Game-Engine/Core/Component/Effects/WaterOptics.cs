#nullable enable
using System;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>Water shading model. Auto = physically based in Linear projects, legacy in Gamma.</summary>
    public enum WaterShading { Auto, Legacy, PhysicallyBased }

    /// <summary>Water optics shared with <c>Effects/Water.frag.glsl</c> (physically based path).</summary>
    public static class WaterOptics
    {
        /// <summary>Normal-incidence reflectance of water (IOR 1.33).</summary>
        public const float F0 = 0.02f;

        public static bool ResolvePhysicallyBased(WaterShading shading, bool linearColorSpace)
            => shading == WaterShading.PhysicallyBased || (shading == WaterShading.Auto && linearColorSpace);

        /// <summary>Fresnel-Schlick reflectance for the view angle cosine <paramref name="cosTheta"/>.</summary>
        public static float FresnelSchlick(float cosTheta, float f0 = F0)
        {
            float m = 1f - Math.Clamp(cosTheta, 0f, 1f);
            float m2 = m * m;
            return f0 + (1f - f0) * m2 * m2 * m;
        }

        /// <summary>Beer–Lambert transmittance through <paramref name="distance"/> meters of water.</summary>
        public static SN.Vector3 Transmittance(SN.Vector3 absorptionPerMeter, float distance)
        {
            float d = MathF.Max(distance, 0f);
            return new SN.Vector3(
                MathF.Exp(-MathF.Max(absorptionPerMeter.X, 0f) * d),
                MathF.Exp(-MathF.Max(absorptionPerMeter.Y, 0f) * d),
                MathF.Exp(-MathF.Max(absorptionPerMeter.Z, 0f) * d));
        }

        /// <summary>
        /// Color seen through the water body: the refracted scene attenuated by the transmittance plus
        /// in-scattered light filling in what was absorbed.
        /// </summary>
        public static SN.Vector3 WaterBody(SN.Vector3 refracted, SN.Vector3 scatterRadiance, SN.Vector3 absorptionPerMeter, float distance)
        {
            var t = Transmittance(absorptionPerMeter, distance);
            return refracted * t + scatterRadiance * (SN.Vector3.One - t);
        }

        /// <summary>Opacity ramp at the shoreline: 0 where the water is <paramref name="thickness"/> = 0 thick.</summary>
        public static float ShoreFade(float thickness, float fadeDistance)
            => fadeDistance <= 0f ? 1f : Math.Clamp(thickness / fadeDistance, 0f, 1f);

        /// <summary>GGX / Trowbridge-Reitz normal distribution (alpha = roughness²).</summary>
        public static float GgxDistribution(float nDotH, float roughness)
        {
            float a = MathF.Max(roughness * roughness, 1e-4f);
            float a2 = a * a;
            float nh = Math.Clamp(nDotH, 0f, 1f);
            float d = nh * nh * (a2 - 1f) + 1f;
            return a2 / (MathF.PI * d * d);
        }
    }
}
