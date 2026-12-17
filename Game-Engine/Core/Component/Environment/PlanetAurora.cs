#nullable enable
using System;

namespace Game_Engine.Core.Component;

/// <summary>
/// Hierarchy locator for polar aurora. Settings live on the parent
/// <see cref="PlanetAtmosphere"/>; this component forwards Inspector edits there.
/// Runtime-generated as child <c>PlanetAurora</c> when atmosphere is present.
/// </summary>
[ComponentCategory("Environment")]
public sealed class PlanetAurora : Behavior
{
    PlanetAtmosphere? ResolveAtmosphere()
    {
        var go = gameObject;
        while (go != null)
        {
            foreach (var b in go.Behaviors)
            {
                if (b is PlanetAtmosphere atmo)
                    return atmo;
            }
            go = go.Parent;
        }
        return null;
    }

    /// <summary>Mirrors <see cref="PlanetAtmosphere.EnableAurora"/>.</summary>
    public bool AuroraEnabled
    {
        get => ResolveAtmosphere()?.EnableAurora ?? false;
        set
        {
            var atmo = ResolveAtmosphere();
            if (atmo == null) return;
            atmo.EnableAurora = value;
            if (gameObject != null)
                gameObject.Enabled = value;
        }
    }

    [Range(0f, 0.98f)]
    public float MinLatitude
    {
        get => ResolveAtmosphere()?.AuroraMinLatitude ?? 0.68f;
        set
        {
            var atmo = ResolveAtmosphere();
            if (atmo != null) atmo.AuroraMinLatitude = Math.Clamp(value, 0f, 0.98f);
        }
    }

    [Range(0f, 2f)]
    public float Intensity
    {
        get => ResolveAtmosphere()?.AuroraIntensity ?? 0.85f;
        set
        {
            var atmo = ResolveAtmosphere();
            if (atmo != null) atmo.AuroraIntensity = Math.Clamp(value, 0f, 2f);
        }
    }

    /// <summary>World units above ground radius for the curtain shell.</summary>
    [Range(10f, 2000f)]
    public float Altitude
    {
        get => ResolveAtmosphere()?.AuroraAltitude ?? 140f;
        set
        {
            var atmo = ResolveAtmosphere();
            if (atmo != null) atmo.AuroraAltitude = MathF.Max(10f, value);
        }
    }

    [Range(0.01f, 5f)]
    public float Speed
    {
        get => ResolveAtmosphere()?.AuroraSpeed ?? 0.35f;
        set
        {
            var atmo = ResolveAtmosphere();
            if (atmo != null) atmo.AuroraSpeed = MathF.Max(0.01f, value);
        }
    }

    [Range(0.5f, 32f)]
    public float CurtainScale
    {
        get => ResolveAtmosphere()?.AuroraCurtainScale ?? 4.5f;
        set
        {
            var atmo = ResolveAtmosphere();
            if (atmo != null) atmo.AuroraCurtainScale = MathF.Max(0.5f, value);
        }
    }

    public float ColorAR
    {
        get => ResolveAtmosphere()?.AuroraColorAR ?? 0.15f;
        set { var a = ResolveAtmosphere(); if (a != null) a.AuroraColorAR = value; }
    }
    public float ColorAG
    {
        get => ResolveAtmosphere()?.AuroraColorAG ?? 0.95f;
        set { var a = ResolveAtmosphere(); if (a != null) a.AuroraColorAG = value; }
    }
    public float ColorAB
    {
        get => ResolveAtmosphere()?.AuroraColorAB ?? 0.55f;
        set { var a = ResolveAtmosphere(); if (a != null) a.AuroraColorAB = value; }
    }
    public float ColorBR
    {
        get => ResolveAtmosphere()?.AuroraColorBR ?? 0.45f;
        set { var a = ResolveAtmosphere(); if (a != null) a.AuroraColorBR = value; }
    }
    public float ColorBG
    {
        get => ResolveAtmosphere()?.AuroraColorBG ?? 0.25f;
        set { var a = ResolveAtmosphere(); if (a != null) a.AuroraColorBG = value; }
    }
    public float ColorBB
    {
        get => ResolveAtmosphere()?.AuroraColorBB ?? 0.95f;
        set { var a = ResolveAtmosphere(); if (a != null) a.AuroraColorBB = value; }
    }

    public string HostHint
    {
        get
        {
            var atmo = ResolveAtmosphere();
            if (atmo?.gameObject == null)
                return "No PlanetAtmosphere on parent — add PlanetAtmosphere to the planet root.";
            return $"Edits PlanetAtmosphere on '{atmo.gameObject.Name}'. Curtains draw at GroundRadius + Altitude.";
        }
    }
}
