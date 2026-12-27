#nullable enable
using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>What the planet itself hides, and the order its chunks are drawn in.</summary>
public static class PlanetVisibility
{
    /// <summary>
    /// The solid part of the planet, as a fraction of its radius, that is assumed to block the view. Below the
    /// deepest valley or dig that can show a chunk behind it.
    /// </summary>
    public const float OccluderScale = 0.9f;

    /// <summary>
    /// True when a sphere lies completely behind the planet's horizon. <paramref name="cameraLocal"/> and
    /// <paramref name="centerLocal"/> are relative to the planet's center. A camera inside the occluder sees everything.
    /// </summary>
    public static bool BehindHorizon(SN.Vector3 cameraLocal, SN.Vector3 centerLocal, float radius, float occluderRadius)
    {
        float camDist = cameraLocal.Length();
        float dist = centerLocal.Length();
        if (occluderRadius <= 0f || camDist <= occluderRadius || dist <= radius)
            return false;
        float top = dist + radius;
        if (top <= occluderRadius)
            return false; // underground: not this test's business
        float cos = SN.Vector3.Dot(cameraLocal, centerLocal) / (camDist * dist);
        float angle = MathF.Acos(Math.Clamp(cos, -1f, 1f)) - MathF.Asin(Math.Clamp(radius / dist, 0f, 1f));
        // The line of sight that grazes the occluder: camera to tangent point, tangent point to the sphere's top.
        return angle > MathF.Acos(occluderRadius / camDist) + MathF.Acos(occluderRadius / top);
    }

    /// <summary>Sort draw entries nearest first, so hidden terrain fails the depth test before it is shaded.</summary>
    public static void SortNearestFirst(List<(float Distance, int Index)> entries)
    {
        for (int i = 1; i < entries.Count; i++)
        {
            var entry = entries[i];
            int at = i - 1;
            while (at >= 0 && entries[at].Distance > entry.Distance)
            {
                entries[at + 1] = entries[at];
                at--;
            }
            entries[at + 1] = entry;
        }
    }
}