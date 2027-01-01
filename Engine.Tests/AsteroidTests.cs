using System.Collections.Generic;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class AsteroidTests : IDisposable
{
    readonly List<GameObject> _created = new();

    public AsteroidTests() => SceneService.Clear();

    public void Dispose()
    {
        AsteroidField.ClockMs = static () => Environment.TickCount64;
        Asteroid.DeferAppearanceUntilDraw = false;
        Asteroid.AppearanceBudgetMs = 6f;
        for (int i = _created.Count - 1; i >= 0; i--)
            DestroyTree(_created[i]);
        _created.Clear();
        SceneService.Clear();
    }

    GameObject Create(string name)
    {
        var go = new GameObject(name);
        _created.Add(go);
        return go;
    }

    static void DestroyTree(GameObject? go)
    {
        if (go == null) return;
        for (int i = go.Children.Count - 1; i >= 0; i--)
            DestroyTree(go.Children[i]);
        GameObject.Destroy(go);
    }

    [Fact]
    public void Mine_TakesNamedOre_AndReportsWhatTheGameReceives()
    {
        var go = Create("rock");
        var asteroid = go.AddBehavior<Asteroid>();
        asteroid.Ores.Add(new AsteroidOre { OreId = "Iron", Amount = 5, MaxAmount = 5, Coverage = 0.4f });
        asteroid.Ores.Add(new AsteroidOre { OreId = "Gold", Amount = 2, MaxAmount = 2, Coverage = 0.2f });

        AsteroidMineResult seen = default;
        asteroid.Mined += (_, result) => seen = result;

        Assert.Equal(3, asteroid.TryMine("iron", 3));
        Assert.Equal(2, asteroid.GetAmount("Iron"));
        Assert.Equal("Iron", seen.OreId);
        Assert.Equal(3, seen.Amount);
        Assert.Equal(2, seen.Remaining);
        Assert.False(seen.AsteroidDepleted);

        var last = asteroid.Mine(10);
        Assert.True(last.MinedAnything);
        Assert.Equal(0, asteroid.GetAmount(last.OreId));
        Assert.Equal(2, asteroid.TryMine("Gold", 2));
        Assert.True(asteroid.IsDepleted);
        Assert.Equal(0, asteroid.TryMine("Iron", 1));
    }

    [Fact]
    public void Composite_PaintsOreOntoTheBase_AndShrinksWhenMined()
    {
        var ores = new[]
        {
            new AsteroidOre { OreId = "Copper", Amount = 4, MaxAmount = 4, Coverage = 0.85f },
        };
        var full = AsteroidSurface.Composite(null, ores, new Texture2D?[] { null }, seed: 3);
        ores[0].Amount = 0;
        var bare = AsteroidSurface.Composite(null, ores, new Texture2D?[] { null }, seed: 3);

        Assert.Equal(AsteroidSurface.TextureSize, full.Width);
        Assert.NotEqual(full.Rgba, bare.Rgba);

        int changed = 0;
        for (int i = 0; i < full.Rgba.Length; i++)
            if (full.Rgba[i] != bare.Rgba[i]) changed++;
        Assert.True(changed > 100);
    }

    [Fact]
    public void Mesh_IsAClosedLumpyRock()
    {
        var mesh = AsteroidSurface.CreateMesh(2f, seed: 7);
        Assert.True(mesh.Vertices.Length > 20);
        Assert.True(mesh.TriIndices.Length >= 36);
        Assert.NotNull(mesh.UVs);
        Assert.Equal(mesh.Vertices.Length, mesh.UVs!.Length);

        float min = float.MaxValue, max = 0f;
        foreach (var v in mesh.Vertices)
        {
            float r = v.Length();
            if (r < min) min = r;
            if (r > max) max = r;
        }
        Assert.True(max > min + 0.15f);
        Assert.InRange(max, 0.35f, 8f);
        Assert.True(min > 0.05f);
    }

    [Fact]
    public void Seeds_MakeDifferentSilhouettesAndSurfaces()
    {
        var aspects = new HashSet<int>();
        var shapes = new HashSet<int>();
        for (int seed = 1; seed <= 18; seed++)
        {
            var mesh = AsteroidSurface.CreateMesh(2f, seed);
            float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
            int shape = 17;
            foreach (var v in mesh.Vertices)
            {
                minX = Math.Min(minX, v.X); maxX = Math.Max(maxX, v.X);
                minY = Math.Min(minY, v.Y); maxY = Math.Max(maxY, v.Y);
                minZ = Math.Min(minZ, v.Z); maxZ = Math.Max(maxZ, v.Z);
                shape = shape * 31 + (int)(v.Length() * 20f);
            }
            float longest = Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ));
            float shortest = Math.Min(maxX - minX, Math.Min(maxY - minY, maxZ - minZ));
            aspects.Add((int)(longest / Math.Max(0.01f, shortest) * 10f));
            shapes.Add(shape);
        }
        Assert.True(shapes.Count >= 12);
        Assert.True(aspects.Count >= 4);

        var a = AsteroidSurface.Composite(null, Array.Empty<AsteroidOre>(), Array.Empty<Texture2D?>(), seed: 2);
        var b = AsteroidSurface.Composite(null, Array.Empty<AsteroidOre>(), Array.Empty<Texture2D?>(), seed: 9);
        Assert.NotEqual(a.Rgba, b.Rgba);
    }

    [Fact]
    public void TryMineAt_UsesTheOreUnderTheHit()
    {
        var go = Create("rock");
        var asteroid = go.AddBehavior<Asteroid>();
        asteroid.Seed = 11;
        asteroid.Ores.Add(new AsteroidOre { OreId = "Ice", Amount = 3, MaxAmount = 3, Coverage = 1f });

        AsteroidSurface.DirectionToUv(SN.Vector3.UnitX, out float u, out float v);
        Assert.True(AsteroidSurface.OreMask(u, v, asteroid.Seed, 0, 1f) > 0.08f);

        var hit = asteroid.TryMineAt(SN.Vector3.UnitX, 1);
        Assert.Equal("Ice", hit.OreId);
        Assert.Equal(1, hit.Amount);
        Assert.Equal(2, hit.Remaining);

        asteroid.gameObject!.Transform.Position = new Game_Engine.Core.Vector3(10, 0, 0);
        var world = asteroid.TryMineWorld(new SN.Vector3(11, 0, 0), 1);
        Assert.Equal("Ice", world.OreId);
        Assert.Equal(1, world.Amount);
    }

    [Fact]
    public void Field_SpawnsRuntimeRocks_WithClonedOres()
    {
        var go = Create("field");
        var field = go.AddBehavior<AsteroidField>();
        field.Count = 3;
        field.Ores.Add(new AsteroidOre { OreId = "Nickel", Amount = 4, MaxAmount = 4 });
        field.Respawn();

        Assert.Equal(3, go.Children.Count);
        foreach (var child in go.Children)
        {
            Assert.True(child.IsRuntimeGenerated);
            var rock = child.GetComponent<Asteroid>();
            Assert.NotNull(rock);
            Assert.Equal(4, rock!.GetAmount("Nickel"));
            rock.TryMine("Nickel", 1);
        }
        Assert.Equal(4, field.Ores[0].Amount);
    }

    [Fact]
    public void Collider_FitsTheMesh_AndRefitsWhenTheShapeChanges()
    {
        var go = Create("rock");
        var asteroid = go.AddBehavior<Asteroid>();
        asteroid.Radius = 6f;
        asteroid.Seed = 11;
        asteroid.EnsureAppearance();

        var mesh = go.GetComponent<MeshFilter>()?.Mesh;
        var sphere = go.GetComponent<SphereCollider>();
        Assert.NotNull(mesh);
        Assert.NotNull(sphere);
        float extent = MeshExtent(mesh!, asteroid.Radius);
        Assert.Equal(extent, sphere!.Radius, 3);

        asteroid.EnsureAppearance();
        Assert.Equal(extent, sphere.Radius, 3);

        asteroid.Radius = 9f;
        asteroid.EnsureAppearance();
        var grown = go.GetComponent<MeshFilter>()?.Mesh;
        Assert.NotNull(grown);
        Assert.NotSame(mesh, grown);
        Assert.Equal(MeshExtent(grown!, asteroid.Radius), sphere.Radius, 3);
    }

    static float MeshExtent(Mesh mesh, float radius)
    {
        float extent = MathF.Max(0.05f, radius);
        foreach (var v in mesh.Vertices)
            extent = MathF.Max(extent, v.Length());
        return extent;
    }

    [Fact]
    public void Field_MixesSmallAndLargeRocks()
    {
        var go = Create("field");
        var field = go.AddBehavior<AsteroidField>();
        field.Count = 24;
        field.MinRadius = 0.4f;
        field.MaxRadius = 12f;
        field.FieldRadius = 90f;
        field.Seed = 4;
        field.Respawn();

        float smallest = float.MaxValue, largest = 0f;
        foreach (var child in go.Children)
        {
            var rock = child.GetComponent<Asteroid>();
            Assert.NotNull(rock);
            smallest = Math.Min(smallest, rock!.Radius);
            largest = Math.Max(largest, rock.Radius);
            Assert.NotNull(child.GetComponent<MeshFilter>()?.Mesh);
        }
        Assert.Equal(24, go.Children.Count);
        Assert.True(smallest < 2.2f);
        Assert.True(largest > 7f);
        Assert.True(largest > smallest * 3f);
    }

    [Fact]
    public void Field_WaitsAfterInspectorEdit_BeforeRemeshing()
    {
        long now = 1_000;
        var previous = AsteroidField.ClockMs;
        AsteroidField.ClockMs = () => now;
        try
        {
            var go = Create("field");
            var field = go.AddBehavior<AsteroidField>();
            field.Count = 2;
            field.FieldRadius = 40f;
            field.Respawn();
            var first = go.Children[0];

            field.FieldRadius = 80f;
            field.EnsureSpawned();
            Assert.Same(first, go.Children[0]);

            now += AsteroidField.RebuildDelayMs - 1;
            field.EnsureSpawned();
            Assert.Same(first, go.Children[0]);

            now += 1;
            field.EnsureSpawned();
            Assert.Equal(2, go.Children.Count);
            Assert.NotSame(first, go.Children[0]);
        }
        finally
        {
            AsteroidField.ClockMs = previous;
        }
    }

    [Fact]
    public void Field_WaitsToSpawnUntilRefreshWhenAppearanceIsDeferred()
    {
        Asteroid.DeferAppearanceUntilDraw = true;
        var go = Create("field");
        var field = go.AddBehavior<AsteroidField>();
        field.Count = 3;
        field.FieldRadius = 40f;
        Assert.Empty(go.Children);

        AsteroidField.RefreshAll();
        Assert.Equal(3, go.Children.Count);
    }

    [Fact]
    public void Field_DefersAppearanceUntilRefreshAll()
    {
        Asteroid.DeferAppearanceUntilDraw = true;
        Asteroid.AppearanceBudgetMs = 30_000f;
        var go = Create("field");
        var field = go.AddBehavior<AsteroidField>();
        field.Count = 8;
        field.FieldRadius = 40f;
        field.Respawn();

        Assert.Equal(8, go.Children.Count);
        var before = new Mesh?[8];
        for (int i = 0; i < go.Children.Count; i++)
        {
            var child = go.Children[i];
            var sphere = child.GetComponent<SphereCollider>();
            var rock = child.GetComponent<Asteroid>();
            Assert.NotNull(sphere);
            Assert.NotNull(rock);
            Assert.True(sphere!.Radius >= rock!.Radius);
            before[i] = child.GetComponent<MeshFilter>()?.Mesh;
        }

        Asteroid.RefreshAll();
        for (int i = 0; i < go.Children.Count; i++)
        {
            var child = go.Children[i];
            var mesh = child.GetComponent<MeshFilter>()?.Mesh;
            var rock = child.GetComponent<Asteroid>();
            Assert.NotNull(mesh);
            Assert.NotSame(before[i], mesh);
            Assert.True(mesh!.Vertices.Length > 20);
            Assert.Equal(MeshExtent(mesh, rock!.Radius), child.GetComponent<SphereCollider>()!.Radius, 3);
        }
    }

    [Fact]
    public void RefreshAll_RespectsAppearanceBudget()
    {
        Asteroid.DeferAppearanceUntilDraw = true;
        var first = Create("a");
        var second = Create("b");
        first.AddBehavior<Asteroid>().Seed = 3;
        second.AddBehavior<Asteroid>().Seed = 9;
        Asteroid.AppearanceBudgetMs = 0f;
        Asteroid.RefreshAll();
        int ready = 0;
        if (first.GetComponent<MeshRenderer>()?.Material?.Textures.Count > 0) ready++;
        if (second.GetComponent<MeshRenderer>()?.Material?.Textures.Count > 0) ready++;
        Assert.Equal(1, ready);
        Asteroid.AppearanceBudgetMs = 30_000f;
        Asteroid.RefreshAll();
        Assert.True(first.GetComponent<MeshRenderer>()?.Material?.Textures.Count > 0);
        Assert.True(second.GetComponent<MeshRenderer>()?.Material?.Textures.Count > 0);
    }

    [Fact]
    public void ReplacePixels_BumpsRevision()
    {
        var tex = new Texture2D(1, 1, new byte[] { 1, 2, 3, 4 });
        tex.ReplacePixels(new byte[] { 9, 8, 7, 6 });
        Assert.Equal(1, tex.Revision);
        Assert.Equal(9, tex.Rgba[0]);
    }
}
