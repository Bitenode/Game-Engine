using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Convenience scripting API for runtime planet digging/building.
/// </summary>
public static class PlanetManipulationApi
{
    public static bool DigSphere(SN.Vector3 worldCenter, float radius, float strength, float falloff = 0.6f, PlanetTerrain? planet = null)
    {
        var target = planet ?? FindNearestPlanet(worldCenter);
        if (target == null) return false;
        target.DigSphere(worldCenter, radius, strength, falloff);
        return true;
    }

    public static bool BuildSphere(SN.Vector3 worldCenter, float radius, float strength, float falloff = 0.6f, PlanetTerrain? planet = null)
    {
        var target = planet ?? FindNearestPlanet(worldCenter);
        if (target == null) return false;
        target.BuildSphere(worldCenter, radius, strength, falloff);
        return true;
    }

    public static PlanetTerrain? FindNearestPlanet(SN.Vector3 worldPos)
    {
        PlanetTerrain? best = null;
        float bestDist = float.MaxValue;
        for (int i = 0; i < PlanetTerrain.ActivePlanets.Count; i++)
        {
            var planet = PlanetTerrain.ActivePlanets[i];
            // World position: moons are parented under their host planet.
            var center = planet.gameObject?.Transform.WorldPosition ?? SN.Vector3.Zero;
            float d = SN.Vector3.DistanceSquared(center, worldPos);
            if (PlanetTerrain.ActivePlanets.Count > 1)
            {
                float r = MathF.Max(1f, (planet.Config?.Radius ?? planet.Radius) * planet.GetWorldRadiusScale());
                d /= r * r;
            }
            if (d < bestDist)
            {
                bestDist = d;
                best = planet;
            }
        }
        return best;
    }
}
