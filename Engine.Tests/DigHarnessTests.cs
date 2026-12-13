using System.Diagnostics;
using System.Numerics;
using Game_Engine.Core.Biome;
using Game_Engine.Core.Planet;
using Xunit;
using Xunit.Abstractions;

namespace Engine.Tests;

/// <summary>
/// Headless dig harness: pickaxe stroke → immediate shell preview → remesh →
/// save/reload. Mirrors the play-mode height path in PlanetTerrain.ApplyRoutedSphereEdit.
/// </summary>
public class DigHarnessTests
{
    readonly ITestOutputHelper _out;
    public DigHarnessTests(ITestOutputHelper output) => _out = output;

    const float PlanetRadius = 1000f;
    const int ChunkSize = 32;

    static PlanetConfig MakeConfig()
    {
        var biomes = new[]
        {
            new BiomeDefinition
            {
                Name = "Plains",
                BiomeIndex = 0,
                CavesEnabled = true,
                CaveDensity = 0.5f,
                CaveDepth = 120f,
                HeightAmplitude = 18f,
                MinTemperature = 0f, MaxTemperature = 1f,
                MinMoisture = 0f, MaxMoisture = 1f,
                MinAltitude = 0f, MaxAltitude = 1f,
            }
        };
        return new PlanetConfig
        {
            Radius = PlanetRadius,
            Seed = 7,
            EnableCaves = true,
            Biomes = biomes,
            ChunkSize = ChunkSize,
            MaxLodDepth = 5,
            VolumetricMaxCellSize = 3.5f,
        };
    }

    /// <summary> pickaxe stroke as SurvivalCharacter.TickMine Not public at moment + PlanetTerrain play path compute it.</summary>
    static (float brushR, float step, float falloff) PickaxeHeightBrush(PlanetSurfaceCubemap cube, float surfaceR)
    {
        float dmg = 8f;
        float radius = Math.Clamp(3.4f + dmg * 0.04f, 0.5f, 6f);
        float strength = 1.6f + dmg * 0.04f;
        float cap = MathF.Min(2.75f, MathF.Max(1.1f, radius * 1.6f));
        float densityDelta = Math.Clamp(strength, -cap, cap);
        float texel = cube.TexelMeters(surfaceR);
        float brushR = MathF.Max(radius, texel * 1.5f);
        brushR = MathF.Max(brushR, 3.6f);
        float stepMag = MathF.Min(1.6f, MathF.Max(densityDelta, 1.15f));
        return (brushR, stepMag, 0.25f);
    }

    static (float u0, float v0, float u1, float v1) LeafAt(int depth, float uc, float vc)
    {
        float w = 1f / (1 << depth);
        float u0 = MathF.Floor(uc / w) * w;
        float v0 = MathF.Floor(vc / w) * w;
        return (u0, v0, u0 + w, v0 + w);
    }

    [Fact]
    public void PickaxeDigIsVisibleImmediatelyAndSurvivesRemeshAndReload()
    {
        var cfg = MakeConfig();
        var map = new BiomeMap(cfg.Seed, cfg.Biomes);
        var store = new PlanetVoxelEditStore();
        var gen = new PlanetMeshGenerator(cfg, map, store);
        var cube = new PlanetSurfaceCubemap(PlanetSurfaceCubemap.DefaultResolution, cfg.RecipeHash);
        gen.SetSurfaceCubemap(cube);
        var sampler = gen.Sampler;

        const int face = 0;
        var (u0, v0, u1, v1) = LeafAt(5, 0.513f, 0.487f);
        var centerDir = CubeSphereMath.FaceUVToDirection(face, (u0 + u1) * 0.5f, (v0 + v1) * 0.5f);
        int n = ChunkSize + 1;

        // Pre-dig shell, as the chunk manager would hold it on screen.
        var before = gen.Generate(face, u0, v0, u1, v1, ChunkSize, 0, 5, 0);
        var mesh = before.Mesh.ToEngineMesh();
        int trisBefore = mesh.TriIndices.Length / 3;
        Assert.Equal(n * n + 4 * n, mesh.Vertices.Length);

        float surfaceR = sampler.SampleEditedSurfaceRadius(centerDir);
        float baseline = MaxStandOverMesh(face, u0, v0, u1, v1, mesh, sampler, n);
        _out.WriteLine($"pre-dig: surfaceR={surfaceR:F2} tris={trisBefore} stand-over-mesh={baseline:F3}");

        // --- stroke -------------------------------------------------------
        var (brushR, step, falloff) = PickaxeHeightBrush(cube, surfaceR);
        var topCenter = centerDir * surfaceR;
        var sw = Stopwatch.StartNew();
        cube.ApplyHeightBrush(topCenter, brushR, step, falloff);
        long brushMs = sw.ElapsedMilliseconds;

        float dugR = sampler.SampleMeshSurfaceRadius(centerDir);
        _out.WriteLine($"brush r={brushR:F2} step={step:F2} → centre {surfaceR:F2} → {dugR:F2} in {brushMs} ms");
        Assert.InRange(surfaceR - dugR, step * 0.9f, step * 1.05f);

        // --- immediate preview (what the player sees this frame) -----------
        float spacing = EstimateSpacing(face, u0, v0, u1, v1);
        float invalidateR = cube.EffectiveBrushRadius(brushR, surfaceR) + MathF.Max(2f, step);
        sw.Restart();
        bool deformed = PlanetShellDeformer.TryDeformMesh(mesh, sampler, topCenter, invalidateR, spacing, n, 0, 0);
        long deformMs = sw.ElapsedMilliseconds;
        Assert.True(deformed, "preview deform did nothing");

        int ci = NearestGridVertex(mesh.Vertices, n, topCenter);
        float previewDrop = surfaceR - mesh.Vertices[ci].Length();
        _out.WriteLine($"preview: centre vertex dropped {previewDrop:F2} m in {deformMs} ms");
        Assert.InRange(previewDrop, step * 0.85f, step * 1.1f);

        // Every grid vertex equals the collider source → no head-through-ground.
        float worst = 0f;
        for (int i = 0; i < n * n; i++)
        {
            var p = mesh.Vertices[i];
            float want = sampler.SampleMeshSurfaceRadius(Vector3.Normalize(p));
            worst = MathF.Max(worst, MathF.Abs(p.Length() - want));
        }
        _out.WriteLine($"preview: worst vertex vs sampler {worst:F4}");
        Assert.True(worst < 0.01f, $"preview verts off sampler by {worst}");

        float afterPreview = MaxStandOverMesh(face, u0, v0, u1, v1, mesh, sampler, n);
        _out.WriteLine($"preview: stand-over-mesh={afterPreview:F3}");
        Assert.True(afterPreview <= baseline + 0.05f, $"collider sits {afterPreview:F2} m above/below preview mesh");

        // Skirts still hang below their edge (not pulled up onto the surface).
        for (int i = 0; i < n; i++)
        {
            float edgeR = mesh.Vertices[i * n].Length();
            float skirtR = mesh.Vertices[n * n + 4 * i].Length();
            Assert.True(edgeR - skirtR > 4f, $"skirt {i} collapsed: edge {edgeR:F2} skirt {skirtR:F2}");
        }

        // --- async remesh lands -------------------------------------------
        sw.Restart();
        var after = gen.Generate(face, u0, v0, u1, v1, ChunkSize, 0, 5, 0);
        long remeshMs = sw.ElapsedMilliseconds;
        var remeshed = after.Mesh.ToEngineMesh();
        _out.WriteLine($"remesh: {remeshMs} ms tris={remeshed.TriIndices.Length / 3}");
        Assert.Equal(trisBefore, remeshed.TriIndices.Length / 3); // height digs never open holes
        float previewVsRemesh = 0f;
        for (int i = 0; i < n * n; i++)
            previewVsRemesh = MathF.Max(previewVsRemesh, Vector3.Distance(mesh.Vertices[i], remeshed.Vertices[i]));
        _out.WriteLine($"remesh: preview vs remesh max {previewVsRemesh:F4}");
        Assert.True(previewVsRemesh < 0.01f, "remesh pops away from preview");

        // --- save + reload ------------------------------------------------
        var asset = store.ExportAsset(bakeIfOverThreshold: true);
        asset.HeightDeltaResolution = cube.Resolution;
        asset.HeightDeltaSparse = cube.ExportSparseHeightDeltas();
        _out.WriteLine($"save: {asset.HeightDeltaSparse.Length} texels, {asset.Strokes?.Length ?? 0} strokes");
        Assert.True(asset.HeightDeltaSparse.Length > 0);

        var store2 = new PlanetVoxelEditStore();
        store2.LoadFromAsset(asset);
        var gen2 = new PlanetMeshGenerator(cfg, map, store2);
        var cube2 = new PlanetSurfaceCubemap(asset.HeightDeltaResolution, cfg.RecipeHash);
        cube2.ImportSparseHeightDeltas(asset.HeightDeltaSparse, asset.HeightDeltaResolution);
        gen2.SetSurfaceCubemap(cube2);
        var reloaded = gen2.Generate(face, u0, v0, u1, v1, ChunkSize, 0, 5, 0).Mesh.ToEngineMesh();
        Assert.Equal(trisBefore, reloaded.TriIndices.Length / 3);
        float reloadDiff = 0f;
        for (int i = 0; i < n * n; i++)
            reloadDiff = MathF.Max(reloadDiff, Vector3.Distance(reloaded.Vertices[i], remeshed.Vertices[i]));
        _out.WriteLine($"reload: max diff vs remesh {reloadDiff:F4}");
        Assert.True(reloadDiff < 0.01f, "reloaded dig differs from live dig");
    }

    [Fact]
    public void RepeatedStrokesKeepDiggingAndNeverHollowTheGround()
    {
        var cfg = MakeConfig();
        var map = new BiomeMap(cfg.Seed, cfg.Biomes);
        var store = new PlanetVoxelEditStore();
        var gen = new PlanetMeshGenerator(cfg, map, store);
        var cube = new PlanetSurfaceCubemap(PlanetSurfaceCubemap.DefaultResolution, cfg.RecipeHash);
        gen.SetSurfaceCubemap(cube);
        var sampler = gen.Sampler;

        const int face = 2;
        var (u0, v0, u1, v1) = LeafAt(5, 0.333f, 0.61f);
        var dir = CubeSphereMath.FaceUVToDirection(face, (u0 + u1) * 0.5f, (v0 + v1) * 0.5f);
        float start = sampler.SampleEditedSurfaceRadius(dir);
        float prev = start;
        for (int s = 0; s < 6; s++)
        {
            float surfaceR = sampler.SampleEditedSurfaceRadius(dir);
            var (brushR, step, falloff) = PickaxeHeightBrush(cube, surfaceR);
            cube.ApplyHeightBrush(dir * surfaceR, brushR, step, falloff);
            float now = sampler.SampleMeshSurfaceRadius(dir);
            _out.WriteLine($"stroke {s}: {prev:F2} → {now:F2}");
            Assert.True(prev - now > step * 0.85f, $"stroke {s} did not bite");
            prev = now;

            // Solid rock right under the new floor (no pocket under the player).
            float under = sampler.SampleDensity(dir * (now - 0.5f));
            Assert.True(under < 0f, $"stroke {s}: air under the floor ({under:F2})");
        }
        Assert.InRange(start - prev, 8f, 11f);
    }

    [Fact]
    public void TunnelMouthDoesNotOpenCoarseShellsFromOrbit()
    {
        var cfg = MakeConfig();
        var map = new BiomeMap(cfg.Seed, cfg.Biomes);
        var store = new PlanetVoxelEditStore();
        var gen = new PlanetMeshGenerator(cfg, map, store);
        var cube = new PlanetSurfaceCubemap(PlanetSurfaceCubemap.DefaultResolution, cfg.RecipeHash);
        gen.SetSurfaceCubemap(cube);
        var sampler = gen.Sampler;

        const int face = 4;
        float uc = 0.41f, vc = 0.57f;
        var dir = CubeSphereMath.FaceUVToDirection(face, uc, vc);
        float surfaceR = sampler.SampleEditedSurfaceRadius(dir);
        // One sideways tunnel stroke into a cliff.
        store.AddSphere(dir * (surfaceR - 1.5f), 2.4f, 2.75f, 0.25f, opensShell: true);

        for (int depth = 0; depth <= 5; depth++)
        {
            var (u0, v0, u1, v1) = LeafAt(depth, uc, vc);
            var built = gen.Generate(face, u0, v0, u1, v1, ChunkSize, 0, depth, 0);
            int quads = ChunkSize * ChunkSize;
            int shellTris = CountGridTris(built.Mesh, ChunkSize + 1);
            int dropped = quads - shellTris / 2;
            float cell = EstimateSpacing(face, u0, v0, u1, v1);
            _out.WriteLine($"depth {depth}: cell={cell:F1} m dropped quads={dropped}");
            if (cell > 6f)
                Assert.Equal(0, dropped);
            else
                Assert.InRange(dropped, 1, 16);
        }
    }

    // ----------------------------------------------------------------------

    static int CountGridTris(Game_Engine.Core.Voxel.TransvoxelMeshData data, int n)
    {
        int limit = n * n;
        int count = 0;
        var idx = data.Indices;
        for (int i = 0; i + 2 < idx.Count; i += 3)
        {
            if (idx[i] < limit && idx[i + 1] < limit && idx[i + 2] < limit)
                count++;
        }
        return count;
    }

    static float EstimateSpacing(int face, float u0, float v0, float u1, float v1)
    {
        var a = CubeSphereMath.FaceUVToDirection(face, u0, v0) * PlanetRadius;
        var b = CubeSphereMath.FaceUVToDirection(face, u1, v0) * PlanetRadius;
        return Vector3.Distance(a, b) / ChunkSize;
    }

    static int NearestGridVertex(Vector3[] verts, int n, Vector3 p)
    {
        int best = 0;
        float bestD = float.MaxValue;
        var dir = Vector3.Normalize(p);
        for (int i = 0; i < n * n; i++)
        {
            float d = Vector3.DistanceSquared(Vector3.Normalize(verts[i]), dir);
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    /// <summary>
    /// Largest amount the collider stand (sampler) sits ABOVE the visible mesh over
    /// the leaf. Positive = player floats; negative = player sinks into the mesh.
    /// Returns max |difference| across the leaf.
    /// </summary>
    static float MaxStandOverMesh(int face, float u0, float v0, float u1, float v1,
        Game_Engine.Core.Mesh mesh, PlanetDensitySampler sampler, int n)
    {
        float worst = 0f;
        for (int iy = 0; iy < n; iy++)
        {
            for (int ix = 0; ix < n; ix++)
            {
                var p = mesh.Vertices[iy * n + ix];
                var d = Vector3.Normalize(p);
                float stand = sampler.SampleEditedSurfaceRadius(d);
                worst = MathF.Max(worst, MathF.Abs(stand - p.Length()));
            }
        }
        return worst;
    }
}
