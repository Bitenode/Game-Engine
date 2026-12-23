using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class NavMeshUpgradeTests : IDisposable
{
    readonly string _tempDir;

    public NavMeshUpgradeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NavMeshUpgrade_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        SceneService.Clear();
        NavMesh.Clear();
        Time.Reset();
        ProjectService.SetRuntime(new Project
        {
            Id = Guid.NewGuid(),
            Name = "NavMeshUpgradeTest",
            RootPath = _tempDir
        });
    }

    public void Dispose()
    {
        SceneService.Clear();
        NavMesh.Clear();
        Time.Reset();
        ProjectService.Close();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    static GameObject Floor(string name, float x, float y, float z, float sizeX, float sizeZ)
    {
        var go = new GameObject(name);
        go.Transform.Position = new Vector3(x, y, z);
        go.AddBehavior(new MeshFilter { Mesh = Mesh.CreateQuad(sizeX, sizeZ) });
        SceneService.Add(go);
        return go;
    }

    static GameObject Box(string name, float x, float y, float z, float sx, float sy, float sz)
    {
        var go = new GameObject(name);
        go.Transform.Position = new Vector3(x, y, z);
        go.AddBehavior(new BoxCollider { Size = new Vector3(sx, sy, sz) });
        SceneService.Add(go);
        return go;
    }

    static SN.Vector3 V(float x, float y, float z) => new(x, y, z);

    /// <summary>True when the baked mesh covers the point (within a few centimetres).</summary>
    static bool Covered(float x, float y, float z)
        => NavMesh.SamplePosition(V(x, y, z), out _, 0.05f);

    // ───────────────────────────────────────────── play-enter bake

    [Fact]
    public void PlayBake_IsSkipped_WhenSceneHasNoAgent()
    {
        Floor("Ground", 0f, 0f, 0f, 10f, 10f);
        int builds = NavMesh.AdjacencyBuildCount;
        NavMesh.EnsureBakedForPlay();
        Assert.False(NavMesh.IsBaked);
        Assert.Equal(builds, NavMesh.AdjacencyBuildCount);
    }

    [Fact]
    public void PlayBake_Runs_WhenSceneHasAnInactiveAgent()
    {
        Floor("Ground", 0f, 0f, 0f, 10f, 10f);
        var go = new GameObject("Agent");
        go.Transform.Position = new Vector3(0f, 0f, 0f);
        go.AddBehavior(new NavMeshAgent { Enabled = false });
        SceneService.Add(go);
        NavMesh.EnsureBakedForPlay();
        Assert.True(NavMesh.IsBaked);
    }

    // ───────────────────────────────────────────── welding / adjacency

    [Fact]
    public void Weld_ConnectsSeparatelyMeshedFloorsSharingAnEdge()
    {
        Floor("Left", -2f, 0f, 0f, 4f, 4f);
        Floor("Right", 2f, 0f, 0f, 4f, 4f);
        NavMesh.Bake(2f, 0.25f, 45f);
        Assert.True(NavMesh.IsBaked);

        var path = NavMesh.FindPath(V(-3f, 0f, 0.3f), V(3f, 0f, 0.7f));
        Assert.NotNull(path);
        Assert.Equal(2, path!.Count);
        Assert.InRange(path[^1].X, 2.9f, 3.1f);
    }

    [Fact]
    public void Adjacency_ConnectsTJunctionFloors_AndFunnelTurnsTheCorner()
    {
        // L-shape: long strip along X, short strip along Z touching part of the strip's edge.
        Floor("Strip", 0f, 0f, 0f, 10f, 2f);        // x[-5,5] z[-1,1]
        Floor("Arm", 4f, 0f, 5f, 2f, 8f);           // x[3,5]  z[1,9]
        NavMesh.Bake(2f, 0.25f, 45f);

        var path = NavMesh.FindPath(V(-4f, 0f, 0f), V(4f, 0f, 8f));
        Assert.NotNull(path);
        Assert.True(path!.Count >= 3, $"expected a corner, got {path.Count} points");
        // Corner waypoint sits near the inner corner (3, 1), not inside the void.
        var corner = path[1];
        Assert.InRange(corner.X, 2.5f, 3.6f);
        Assert.InRange(corner.Z, 0.4f, 1.6f);
    }

    [Fact]
    public void Adjacency_IsBuiltAtBakeTime_NotPerFindPath()
    {
        Floor("Floor", 0f, 0f, 0f, 10f, 10f);
        NavMesh.Bake(2f, 0.5f, 45f);
        int builds = NavMesh.AdjacencyBuildCount;

        for (int i = 0; i < 5; i++)
            Assert.NotNull(NavMesh.FindPath(V(-3f, 0f, -3f + i), V(3f, 0f, 3f - i)));

        Assert.Equal(builds, NavMesh.AdjacencyBuildCount);
        NavMesh.Bake(2f, 0.5f, 45f);
        Assert.True(NavMesh.AdjacencyBuildCount > builds);
    }

    // ───────────────────────────────────────────── closest triangle

    [Fact]
    public void ClosestTriangle_PrefersFloorUnderPoint_OverNearerSurfaceAbove()
    {
        Floor("Floor", 0f, 0f, 0f, 10f, 10f);
        Floor("Platform", 0f, 2f, 0f, 2f, 2f);
        NavMesh.Bake(1f, 0.2f, 45f);

        // 1.2 above the floor, 0.8 below the platform: pure 3D distance would pick the platform.
        int tri = NavMesh.FindClosestTriangle(V(0f, 1.2f, 0f));
        Assert.True(tri >= 0);
        Assert.InRange(NavMesh.Data!.Centroids[tri].Y, -0.01f, 0.01f);

        // Standing on the platform still resolves to the platform.
        int top = NavMesh.FindClosestTriangle(V(0f, 2.05f, 0f));
        Assert.InRange(NavMesh.Data!.Centroids[top].Y, 1.99f, 2.01f);
    }

    // ───────────────────────────────────────────── funnel smoothing

    [Fact]
    public void Funnel_OpenArea_YieldsStraightTwoPointPath()
    {
        Floor("Floor", 0f, 0f, 0f, 10f, 10f);
        NavMesh.Bake(2f, 0.5f, 45f);

        var path = NavMesh.FindPath(V(-3f, 0f, -2f), V(3f, 0f, 2.5f));
        Assert.NotNull(path);
        Assert.Equal(2, path!.Count);
        Assert.True(SN.Vector3.Distance(path[0], V(-3f, 0f, -2f)) < 0.01f);
        Assert.True(SN.Vector3.Distance(path[1], V(3f, 0f, 2.5f)) < 0.01f);
    }

    [Fact]
    public void Funnel_CornersAroundColliderWall_AndClearsWallFootprint()
    {
        Floor("Floor", 0f, 0f, 0f, 10f, 10f);
        Box("Wall", 0f, 1f, 1f, 1f, 2f, 8f);        // x[-0.5,0.5] z[-3,5] standing on the floor
        NavMesh.Bake(2f, 0.5f, 45f);

        Assert.False(Covered(0f, 0f, 1f), "floor under the wall should be removed");
        Assert.False(Covered(0.8f, 0f, 1f), "floor within the agent radius of the wall should be eroded");
        Assert.True(Covered(2f, 0f, 1f));

        var path = NavMesh.FindPath(V(-3f, 0f, 2f), V(3f, 0f, 2f));
        Assert.NotNull(path);
        Assert.True(path!.Count >= 3, $"expected detour, got {path.Count} points");
        // Detour passes south of the wall end (z < -3) with roughly the agent radius of clearance.
        float minZ = path.Min(p => p.Z);
        Assert.True(minZ < -3.2f, $"detour too close to the wall end: minZ={minZ}");
        foreach (var p in path)
            Assert.False(MathF.Abs(p.X) < 0.5f && p.Z > -3f, $"waypoint {p} inside the wall");
    }

    // ───────────────────────────────────────────── clearance

    [Fact]
    public void Clearance_LowCeilingRemovesWalkableTriangles_DependingOnAgentHeight()
    {
        Floor("Floor", 0f, 0f, 0f, 10f, 10f);
        Box("Ceiling", 0f, 1.5f, 0f, 4f, 0.2f, 4f);   // underside at y=1.4

        NavMesh.Bake(2f, 0.25f, 45f);
        Assert.False(Covered(0f, 0f, 0f), "tall agent should not fit under a 1.4 m ceiling");
        Assert.False(Covered(1.5f, 0f, -1.5f));
        Assert.True(Covered(-3.5f, 0f, 0f));

        NavMesh.Bake(1f, 0.25f, 45f);
        Assert.True(Covered(0f, 0f, 0f), "short agent fits under the ceiling");
        Assert.True(Covered(1.5f, 0f, -1.5f));
    }

    [Fact]
    public void Erosion_KeepsWalkableAreaAwayFromOpenEdges()
    {
        Floor("Floor", 0f, 0f, 0f, 4f, 4f);
        NavMesh.Bake(2f, 0.5f, 45f);

        var d = NavMesh.Data!;
        Assert.True(d.TriangleCount > 0);
        foreach (var c in d.Centroids)
        {
            Assert.InRange(c.X, -1.75f, 1.75f);
            Assert.InRange(c.Z, -1.75f, 1.75f);
        }
        Assert.True(NavMesh.SamplePosition(V(0f, 0f, 0f), out _));
    }

    // ───────────────────────────────────────────── obstacles

    [Fact]
    public void Obstacle_BlocksCorridor_AndMovingItAwayReopensIt()
    {
        Floor("Corridor", 0f, 0f, 0f, 12f, 2f);      // x[-6,6] z[-1,1]
        NavMesh.Bake(2f, 0.25f, 45f);
        Assert.NotNull(NavMesh.FindPath(V(-5f, 0f, 0f), V(5f, 0f, 0f)));

        var go = new GameObject("Crate");
        go.Transform.Position = new Vector3(0, 0.5, 0);
        var obstacle = new NavMeshObstacle { Size = new Vector3(1, 1, 3) };
        go.AddBehavior(obstacle);
        SceneService.Add(go);

        Assert.Null(NavMesh.FindPath(V(-5f, 0f, 0f), V(5f, 0f, 0f)));
        Assert.True(obstacle.CarvedTriangleCount > 0);
        Assert.True(NavMesh.BlockedTriangleCount > 0);

        go.Transform.Position = new Vector3(0, 0.5, 20);
        Assert.NotNull(NavMesh.FindPath(V(-5f, 0f, 0f), V(5f, 0f, 0f)));
        Assert.Equal(0, NavMesh.BlockedTriangleCount);
    }

    [Fact]
    public void Obstacle_InOpenArea_PathBendsAroundIt()
    {
        Floor("Floor", 0f, 0f, 0f, 10f, 10f);
        NavMesh.Bake(2f, 0.25f, 45f);

        var go = new GameObject("Pillar");
        go.Transform.Position = new Vector3(0, 1, 0);
        go.AddBehavior(new NavMeshObstacle { Shape = NavMeshObstacleShape.Capsule, Radius = 1f, Height = 2f });
        SceneService.Add(go);

        var path = NavMesh.FindPath(V(-4f, 0f, 0f), V(4f, 0f, 0f));
        Assert.NotNull(path);
        Assert.True(path!.Count >= 3);
        foreach (var p in path)
            Assert.True(new SN.Vector2(p.X, p.Z).Length() > 1f, $"waypoint {p} inside the pillar");
    }

    // ───────────────────────────────────────────── off-mesh links

    [Fact]
    public void OffMeshLink_ConnectsGap_RespectingDirection()
    {
        Floor("West", -4f, 0f, 0f, 6f, 4f);          // x[-7,-1]
        Floor("East", 4f, 0f, 0f, 6f, 4f);           // x[1,7]
        NavMesh.Bake(2f, 0.25f, 45f);
        Assert.Null(NavMesh.FindPath(V(-5f, 0f, 0f), V(5f, 0f, 0f)));

        var go = new GameObject("Jump");
        var link = new OffMeshLink
        {
            StartPoint = new Vector3(-1.5, 0, 0),
            EndPoint = new Vector3(1.5, 0, 0),
            Bidirectional = false
        };
        go.AddBehavior(link);
        SceneService.Add(go);

        var path = NavMesh.FindPath(V(-5f, 0f, 0f), V(5f, 0f, 0f));
        Assert.NotNull(path);
        Assert.Contains(path!, p => MathF.Abs(p.X + 1.5f) < 0.1f);
        Assert.Contains(path!, p => MathF.Abs(p.X - 1.5f) < 0.1f);

        Assert.Null(NavMesh.FindPath(V(5f, 0f, 0f), V(-5f, 0f, 0f)));
        link.Bidirectional = true;
        Assert.NotNull(NavMesh.FindPath(V(5f, 0f, 0f), V(-5f, 0f, 0f)));
    }

    // ───────────────────────────────────────────── async bake

    [Fact]
    public async Task BakeAsync_SwapsInDataWhenComplete()
    {
        Floor("Floor", 0f, 0f, 0f, 10f, 10f);
        bool ok = await NavMesh.BakeAsync(2f, 0.5f, 45f);
        Assert.True(ok);
        Assert.True(NavMesh.IsBaked);
        Assert.False(NavMesh.IsBaking);
        Assert.NotNull(NavMesh.FindPath(V(-3f, 0f, 0f), V(3f, 0f, 0f)));
    }

    [Fact]
    public async Task BakeAsync_IsSupersededByClear()
    {
        Floor("Floor", 0f, 0f, 0f, 10f, 10f);
        var task = NavMesh.BakeAsync(2f, 0.5f, 45f);
        NavMesh.Clear();
        Assert.False(await task);
        Assert.False(NavMesh.IsBaked);
    }

    // ───────────────────────────────────────────── agent

    [Fact]
    public void Agent_SetDestination_OnWeldedFloors_FindsPath()
    {
        Floor("Left", -2f, 0f, 0f, 4f, 4f);
        Floor("Right", 2f, 0f, 0f, 4f, 4f);
        NavMesh.Bake(2f, 0.25f, 45f);

        var go = new GameObject("Npc");
        go.Transform.Position = new Vector3(-3, 0, 0);
        var agent = new NavMeshAgent();
        go.AddBehavior(agent);
        SceneService.Add(go);

        Assert.True(agent.SetDestination(V(3f, 0f, 0f)));
        Assert.Equal(NavMeshAgentStatus.Moving, agent.Status);
        Assert.False(agent.IsOnOffMeshLink);
    }
}
