using System;
using System.Collections.Generic;
using System.Linq;
using SN = System.Numerics;
using Game_Engine.Core;
using Game_Engine.Core.Planet;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// Unified underwater query for both planar Water and spherical planet oceans.
    /// </summary>
    public readonly struct UnderwaterState
    {
        public float Depth { get; init; }
        public SN.Vector3 Tint { get; init; }
        public float FogDensity { get; init; }
        public float CausticStrength { get; init; }
        public float CausticScale { get; init; }
        public float CausticSpeed { get; init; }
        public float Distortion { get; init; }
        public float Absorption { get; init; }
        public float GodRays { get; init; }
        public float Particles { get; init; }
        public float Vignette { get; init; }
        public float Chromatic { get; init; }
        public float Buoyancy { get; init; }
        public float Drag { get; init; }
    }

    public static class UnderwaterQuery
    {
        static readonly List<RigidbodyPlayer> s_players = new(4);

        public static void RegisterPlayer(RigidbodyPlayer player)
        {
            if (player != null && !s_players.Contains(player))
                s_players.Add(player);
        }

        public static void UnregisterPlayer(RigidbodyPlayer player)
        {
            if (player != null)
                s_players.Remove(player);
        }

        public static UnderwaterState? GetState(SN.Vector3 worldPos)
        {
            UnderwaterState? best = null;
            float bestDepth = 0f;

            var planarWater = Water.GetUnderwaterWater(worldPos);
            if (planarWater != null)
            {
                float surfaceY = planarWater.SampleHeight(worldPos.X, worldPos.Z);
                float depth = surfaceY - worldPos.Y;
                if (depth > bestDepth)
                {
                    bestDepth = depth;
                    best = new UnderwaterState
                    {
                        Depth = depth,
                        Tint = planarWater.UnderwaterTint,
                        FogDensity = planarWater.UnderwaterFogDensity,
                        CausticStrength = planarWater.UnderwaterCausticStrength,
                        CausticScale = planarWater.UnderwaterCausticScale,
                        CausticSpeed = planarWater.UnderwaterCausticSpeed,
                        Distortion = planarWater.UnderwaterDistortion,
                        Absorption = planarWater.UnderwaterAbsorption,
                        GodRays = planarWater.UnderwaterGodRays,
                        Particles = planarWater.UnderwaterParticles,
                        Vignette = planarWater.UnderwaterVignette,
                        Chromatic = planarWater.UnderwaterChromatic,
                        Buoyancy = planarWater.UnderwaterBuoyancy,
                        Drag = planarWater.UnderwaterDrag
                    };
                }
            }

            for (int i = 0; i < PlanetTerrain.ActivePlanets.Count; i++)
            {
                var planet = PlanetTerrain.ActivePlanets[i];
                if (planet?.gameObject == null || !planet.IsActiveAndEnabled || !planet.EnableWater || planet.Config == null)
                    continue;

                if (!PlanetSwimFxActive())
                    continue;

                var center = planet.GetWorldCenter();
                var toPos = worldPos - center;
                float distToCenter = toPos.Length();
                if (distToCenter <= 1e-5f)
                    continue;

                var dir = toPos / distToCenter;
                if (!planet.TryGetWaterColumn(dir, distToCenter, out float waterLevelWorld, out float crustWorld, out var waterSample))
                    continue;
                if (waterSample.Kind == PlanetWaterKind.Lava)
                    continue;

                // Camera vs the water table at the crust — not the seabed and not
                // the swim capsule test (that only went true on the ocean floor).
                float depth = waterLevelWorld - distToCenter;
                if (depth < 0.28f || depth <= bestDepth)
                    continue;
                if (distToCenter < crustWorld - 2.5f)
                {
                    bool floodedCave = planet.Config.UseVoxelWater && planet.Config.VoxelWaterFloodCaves
                        && planet.TrySampleWorldDensity(worldPos, out float camDens) && camDens > 0.05f;
                    if (!floodedCave)
                        continue;
                }

                var tintSource = ResolveWaterTint(planet, waterSample);
                bestDepth = depth;
                best = new UnderwaterState
                {
                    Depth = depth,
                    Tint = planet.CustomizeUnderwater
                        ? planet.UnderwaterTint
                        : new SN.Vector3(tintSource.UnderwaterTintR, tintSource.UnderwaterTintG, tintSource.UnderwaterTintB),
                    FogDensity = planet.CustomizeUnderwater ? planet.UnderwaterFogDensity : tintSource.UnderwaterFogDensity,
                    CausticStrength = planet.CustomizeUnderwater ? planet.UnderwaterCausticStrength : tintSource.UnderwaterCausticStrength,
                    CausticScale = planet.UnderwaterCausticScale,
                    CausticSpeed = planet.UnderwaterCausticSpeed,
                    Distortion = planet.CustomizeUnderwater ? planet.UnderwaterDistortion : tintSource.UnderwaterDistortion,
                    Absorption = planet.UnderwaterAbsorption,
                    GodRays = planet.UnderwaterGodRays,
                    Particles = planet.UnderwaterParticles,
                    Vignette = planet.UnderwaterVignette,
                    Chromatic = planet.UnderwaterChromatic,
                    Buoyancy = tintSource.UnderwaterBuoyancy,
                    Drag = tintSource.UnderwaterDrag
                };
            }

            return best;
        }

        static Biome.BiomeDefinition ResolveWaterTint(PlanetTerrain planet, PlanetWaterSurfaceSample sample)
        {
            var config = planet.Config;
            if (config?.WaterBodies is { Length: > 0 }
                && sample.BodyIndex >= 0
                && sample.BodyIndex < config.WaterBodies.Length
                && sample.Kind is PlanetWaterKind.Ocean or PlanetWaterKind.Lake or PlanetWaterKind.Pond)
            {
                var body = config.WaterBodies[sample.BodyIndex];
                return new Biome.BiomeDefinition
                {
                    UnderwaterTintR = body.DeepR,
                    UnderwaterTintG = body.DeepG,
                    UnderwaterTintB = body.DeepB,
                    UnderwaterFogDensity = planet.OceanBiome.UnderwaterFogDensity,
                    UnderwaterCausticStrength = planet.OceanBiome.UnderwaterCausticStrength,
                    UnderwaterDistortion = planet.OceanBiome.UnderwaterDistortion,
                    UnderwaterBuoyancy = planet.OceanBiome.UnderwaterBuoyancy,
                    UnderwaterDrag = planet.OceanBiome.UnderwaterDrag
                };
            }

            return planet.OceanBiome;
        }

        /// <summary>
        /// Planet underwater post only while a player is actually diving/submerged.
        /// Scene-view cameras with no player still get camera-based water FX.
        /// </summary>
        static int _fxCacheFrame = int.MinValue;
        static bool _fxCache;

        public static bool PlanetSwimFxActive()
        {
            int frame = Time.frameCount;
            if (frame == _fxCacheFrame)
                return _fxCache;

            bool any = false;
            for (int i = 0; i < s_players.Count; i++)
            {
                var p = s_players[i];
                if (p == null || !p.IsActiveAndEnabled)
                    continue;
                any = true;
                if (p.IsPlanetSwimming && p.IsPlanetSubmerged)
                {
                    _fxCacheFrame = frame;
                    _fxCache = true;
                    return true;
                }
            }
            _fxCacheFrame = frame;
            _fxCache = !any;
            return _fxCache;
        }

        /// <summary>True when a live player is under the planet water surface.</summary>
        public static bool AnyPlayerPlanetSubmerged()
        {
            for (int i = 0; i < s_players.Count; i++)
            {
                var p = s_players[i];
                if (p != null && p.IsActiveAndEnabled && p.IsPlanetSubmerged)
                    return true;
            }
            return false;
        }
    }
}
