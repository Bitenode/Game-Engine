#nullable enable
using System;
using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using SN = System.Numerics;

/// <summary>Demo: scales active PostProcess fog density by height above nearest planet crust.</summary>
[ComponentCategory("Samples/Gameplay")]
public sealed class AltitudeFogHint : Behavior
{
    [Persist] public float LowAltitudeFog { get; set; } = 0.04f;
    [Persist] public float HighAltitudeFog { get; set; } = 0.005f;
    [Persist] public float FullFogBelowMeters { get; set; } = 20f;
    [Persist] public float ClearAboveMeters { get; set; } = 400f;

    public override void Update()
    {
        if (GameplayPause.IsPaused) return;
        var cam = CameraService.MainOrFirst()?.gameObject ?? gameObject;
        if (cam == null) return;
        var pos = SampleHelpers.WorldPosition(cam);

        float altitude = EstimateAltitude(pos);
        float t = 0f;
        if (ClearAboveMeters > FullFogBelowMeters)
            t = Math.Clamp((altitude - FullFogBelowMeters) / (ClearAboveMeters - FullFogBelowMeters), 0f, 1f);

        float density = LowAltitudeFog + (HighAltitudeFog - LowAltitudeFog) * t;
        var vol = PostProcessVolume.GetActive()
                  ?? SceneService.Root.SelectMany(Flatten).SelectMany(g => g.Behaviors.OfType<PostProcessVolume>()).FirstOrDefault();
        if (vol == null) return;
        vol.FogEnabled = density > 0.0005f;
        vol.FogDensity = density;
    }

    static float EstimateAltitude(SN.Vector3 worldPos)
    {
        PlanetTerrain? best = null;
        float bestD = float.MaxValue;
        foreach (var p in PlanetTerrain.ActivePlanets)
        {
            if (p?.Config == null || !p.IsActiveAndEnabled) continue;
            float d = SN.Vector3.DistanceSquared(worldPos, p.GetWorldCenter());
            if (d >= bestD) continue;
            bestD = d;
            best = p;
        }
        if (best?.Config == null) return worldPos.Y;
        float radius = best.Config.EffectiveWorldRadius;
        float dist = SN.Vector3.Distance(worldPos, best.GetWorldCenter());
        return dist - radius;
    }

    static System.Collections.Generic.IEnumerable<GameObject> Flatten(GameObject root)
    {
        yield return root;
        foreach (var c in root.Children)
            foreach (var n in Flatten(c))
                yield return n;
    }
}
