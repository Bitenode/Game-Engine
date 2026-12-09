#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Planet;
using Game_Engine.Core.Rendering.GPU;
using SN = System.Numerics;

namespace Game_Engine.Core.Component;

/// <summary>
/// One waterfall: white water draped down the rock it runs over, and the mist where it lands.
/// Geometry comes from <see cref="PlanetWaterfallGeometry"/>. It is built when the fall is
/// placed, and again when the rock under it is redrawn at another level of detail; never
/// per frame. Drawn by <c>SceneRenderer.RenderPlanetWaterfalls</c> with the
/// <c>PlanetWaterfall</c> shader.
/// </summary>
[ComponentCategory("Environment")]
public sealed class PlanetWaterfallSheet : Behavior
{
    static readonly List<PlanetWaterfallSheet> s_active = new();
    public static IReadOnlyList<PlanetWaterfallSheet> Active => s_active;

    /// <summary>How fast the streaks travel, as a multiple of the water's real speed.</summary>
    [Persist] public float FlowSpeed { get; set; } = 0.85f;
    [Persist] public float Opacity { get; set; } = 0.97f;
    /// <summary>Calm water above the fall and in the run-off below it.</summary>
    [Persist] public SN.Vector4 WaterColor { get; set; } = new(0.10f, 0.27f, 0.30f, 1f);
    /// <summary>Lit white water.</summary>
    [Persist] public SN.Vector4 FoamColor { get; set; } = new(0.95f, 0.97f, 1.0f, 1f);

    /// <summary>Metres of water drawn, stream to pool.</summary>
    public float Length { get; private set; }
    /// <summary>Drop of the tallest single fall, metres.</summary>
    public float FallDrop { get; private set; }
    public int MistPuffs { get; private set; }

    public Mesh? Mesh { get; private set; }
    public Mesh? MistMesh { get; private set; }

    public override void OnEnable()
    {
        base.OnEnable();
        if (!s_active.Contains(this))
            s_active.Add(this);
    }

    public override void OnDisable()
    {
        s_active.Remove(this);
        base.OnDisable();
    }

    public override void OnDestroy()
    {
        s_active.Remove(this);
        ReleaseMeshes();
        base.OnDestroy();
    }

    public void SetGeometry(PlanetWaterfallGeometry.Ribbon ribbon, PlanetWaterfallGeometry.Mist? mist)
    {
        ReleaseMeshes();

        // The two extra vec4 streams ride in the planet-mesh vertex layout (locations 3 and 4).
        Mesh = new Mesh(ribbon.Positions, Array.Empty<int>(), ribbon.Indices)
        {
            Normals = ribbon.Normals,
            UVs = ribbon.UVs,
            PlanetBlendIndices = ribbon.Data0,
            PlanetBlendWeights = ribbon.Data1
        };
        MistMesh = mist == null
            ? null
            : new Mesh(mist.Positions, Array.Empty<int>(), mist.Indices)
            {
                Normals = mist.Normals,
                UVs = mist.UVs,
                PlanetBlendIndices = mist.Data0,
                PlanetBlendWeights = mist.Data1
            };

        Length = ribbon.Length;
        FallDrop = ribbon.FallDrop;
        MistPuffs = mist == null ? 0 : mist.Positions.Length / 4;
    }

    void ReleaseMeshes()
    {
        // Every view keeps its own GPU copy; the queue tells each of them to drop it.
        if (Mesh != null) GpuMeshReleaseQueue.Enqueue(Mesh);
        if (MistMesh != null) GpuMeshReleaseQueue.Enqueue(MistMesh);
        Mesh = null;
        MistMesh = null;
    }
}
