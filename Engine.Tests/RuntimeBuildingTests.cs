using Avalonia.Media;
using Game_Engine.Core;
using Game_Engine.Core.Building;
using Game_Engine.Core.Component;
using Game_Engine.Core.Physics;
using Xunit;
using SN = System.Numerics;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class RuntimeBuildingTests : IDisposable
{
    readonly string _tempDir;
    readonly List<GameObject> _detached = new();

    public RuntimeBuildingTests()
    {
        SceneService.Clear();
        _tempDir = Path.Combine(Path.GetTempPath(), "ge_rtbuild_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        for (int i = 0; i < _detached.Count; i++)
            SceneService.DestroyDetached(_detached[i]);
        _detached.Clear();
        SceneService.Clear();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void FacePaint_PbrAndUvRoundTrip_AndLegacyJsonBackwardsCompatibility()
    {
        // 1. Roundtrip all new PBR & UV fields through PrimitiveLibrary save/load
        var lib = new PrimitiveLibrary();
        var def = new PrimitiveDefinition
        {
            Id = "pbr_panel",
            Name = "Sci-Fi Panel",
            Category = "Wall",
            Shape = PrimitiveShape.Wall,
            SizeX = 2f,
            SizeY = 2f,
            SizeZ = 0.25f,
            AllSidesSame = true
        };
        var f = def.Faces[0];
        f.TexturePath = "Assets/Textures/panel_albedo.png";
        f.NormalPath = "Assets/Textures/panel_normal.png";
        f.RoughnessPath = "Assets/Textures/panel_rough.png";
        f.EmissivePath = "Assets/Textures/panel_emissive.png";
        f.EmissiveHex = "#22CCFF";
        f.EmissiveIntensity = 3.5f;
        f.UvRotationDeg = 90f;
        f.OffsetU = 0.25f;
        f.OffsetV = -0.15f;
        f.TileU = 2f;
        f.TileV = 3f;

        // Verify Clone() & Key()/ValueEquals() cover new fields
        var cloned = f.Clone();
        Assert.True(f.ValueEquals(cloned));
        Assert.Equal(f.Key(), cloned.Key());
        cloned.EmissiveIntensity = 1.0f;
        Assert.False(f.ValueEquals(cloned));
        Assert.NotEqual(f.Key(), cloned.Key());

        lib.Primitives.Add(def);
        int revBefore = lib.Revision;
        PrimitiveLibrary? notifiedLib = null;
        void OnChanged(PrimitiveLibrary l) => notifiedLib = l;
        PrimitiveLibrary.LibraryChanged += OnChanged;
        try
        {
            lib.SaveForProject(_tempDir);
            Assert.Equal(revBefore + 1, lib.Revision);
            Assert.Same(lib, notifiedLib);
        }
        finally
        {
            PrimitiveLibrary.LibraryChanged -= OnChanged;
        }

        var reloaded = PrimitiveLibrary.LoadForProject(_tempDir);
        var loadedDef = reloaded.FindById("pbr_panel");
        Assert.NotNull(loadedDef);
        var lf = loadedDef!.GetFace(PrimitiveFace.Top);
        Assert.Equal("Assets/Textures/panel_normal.png", lf.NormalPath);
        Assert.Equal("Assets/Textures/panel_rough.png", lf.RoughnessPath);
        Assert.Equal("Assets/Textures/panel_emissive.png", lf.EmissivePath);
        Assert.Equal("#22CCFF", lf.EmissiveHex);
        Assert.Equal(3.5f, lf.EmissiveIntensity, 3);
        Assert.Equal(90f, lf.UvRotationDeg, 3);
        Assert.Equal(0.25f, lf.OffsetU, 3);
        Assert.Equal(-0.15f, lf.OffsetV, 3);

        // 2. Backwards compatibility: old primitives.library.json lacking new FacePaint fields & Sockets
        string legacyDir = Path.Combine(_tempDir, "legacy_proj");
        string legacyPath = PrimitiveLibrary.GetLibraryFilePath(legacyDir)!;
        Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
        const string legacyJson = """
        {
          "Version": 1,
          "Primitives": [
            {
              "Id": "old_block",
              "Name": "Old Stone",
              "Category": "Wall",
              "Shape": "Cube",
              "SizeX": 1,
              "SizeY": 1,
              "SizeZ": 1,
              "AllSidesSame": true,
              "Collider": "Box",
              "Faces": [
                { "TexturePath": "", "TintHex": "#808080", "TileU": 1, "TileV": 1, "Roughness": 0.7, "Metallic": 0.0, "Transparent": false }
              ]
            }
          ],
          "TexturePaths": []
        }
        """;
        File.WriteAllText(legacyPath, legacyJson);

        var legacyLib = PrimitiveLibrary.LoadForProject(legacyDir);
        var oldBlock = legacyLib.FindById("old_block");
        Assert.NotNull(oldBlock);
        var oldFace = oldBlock!.GetFace(PrimitiveFace.Top);
        Assert.Equal("", oldFace.NormalPath);
        Assert.Equal("", oldFace.RoughnessPath);
        Assert.Equal("", oldFace.EmissivePath);
        Assert.Equal("#000000", oldFace.EmissiveHex);
        Assert.Equal(0f, oldFace.EmissiveIntensity);
        Assert.Equal(0f, oldFace.UvRotationDeg);
        Assert.Equal(0f, oldFace.OffsetU);
        Assert.Equal(0f, oldFace.OffsetV);
        Assert.NotEmpty(oldBlock.GetEffectiveSockets());
    }

    [Fact]
    public void PrimitiveMeshBuilder_AppliesUvRotationOffsetAndPbrEmissiveMaterial()
    {
        var def = new PrimitiveDefinition
        {
            Id = "glow_tile",
            Name = "Glow Tile",
            Shape = PrimitiveShape.Cube,
            AllSidesSame = true,
            Collider = PrimitiveColliderKind.Box
        };
        var face = def.Faces[0];
        face.TintHex = "#334455";
        face.EmissiveHex = "#FF8800";
        face.EmissiveIntensity = 2.75f;
        face.TileU = 2f;
        face.TileV = 2f;
        face.UvRotationDeg = 90f;
        face.OffsetU = 0.5f;
        face.OffsetV = 0.25f;

        // Minimal 1x1 uncompressed 24-bit TGA.
        var tga = new byte[21];
        tga[2] = 2; tga[12] = 1; tga[14] = 1; tga[16] = 24; tga[18] = tga[19] = tga[20] = 128;
        foreach (var n in new[] { "n.tga", "r.tga", "e.tga" })
            File.WriteAllBytes(Path.Combine(_tempDir, n), tga);
        face.NormalPath = "n.tga";
        face.RoughnessPath = "r.tga";
        face.EmissivePath = "e.tga";

        var go = PrimitiveMeshBuilder.BuildPrimitiveGameObject(def, projectRootOverride: _tempDir);
        _detached.Add(go);

        var mf = go.GetComponent<MeshFilter>();
        var mr = go.GetComponent<MeshRenderer>();
        var tag = go.GetComponent<PrimitiveInstanceTag>();
        Assert.NotNull(mf?.Mesh?.UVs);
        Assert.NotNull(mr?.Material);
        Assert.NotNull(tag);
        Assert.Equal("glow_tile", tag!.PrimitiveId);

        // Verify EmissiveColor and EmissiveIntensity wired onto runtime Material
        Assert.Equal(Color.Parse("#FF8800"), mr!.Material!.EmissiveColor);
        Assert.Equal(2.75f, mr.Material.EmissiveIntensity, 3);
        var usages = mr.Material.Textures.OfType<RuntimeTexSlot>().Select(s => s.Usage).ToList();
        Assert.Equal(new[] { "Normal", "Roughness", "Emissive" }, usages);

        // Verify UV (0, 1) rotated 90 deg around (0.5, 0.5) -> (0, 0), scaled by (2, 2) + offset (0.5, 0.25) = (0.5, 0.25)
        var uv0 = mf!.Mesh!.UVs![0];
        Assert.Equal(0.5f, uv0.X, 3);
        Assert.Equal(0.25f, uv0.Y, 3);
    }

    [Fact]
    public void DefaultSocketsAndTryComputeSocketSnap_SnapsWallsEdgeToEdgeOnTiltedPlanetFrame()
    {
        // Check defaults exist for every core shape
        Assert.Contains(PrimitiveDefinition.DefaultSocketsFor(PrimitiveShape.Wall, 1f, 1f, 0.2f), s => s.Kind == PrimitiveSocketKind.WallEdge);
        Assert.Contains(PrimitiveDefinition.DefaultSocketsFor(PrimitiveShape.Slab, 1f, 0.5f, 1f), s => s.Kind == PrimitiveSocketKind.FloorEdge);
        Assert.Contains(PrimitiveDefinition.DefaultSocketsFor(PrimitiveShape.Pillar, 0.36f, 1f, 0.36f), s => s.Kind == PrimitiveSocketKind.PillarTop);
        Assert.Contains(PrimitiveDefinition.DefaultSocketsFor(PrimitiveShape.Pillar, 0.36f, 1f, 0.36f), s => s.Kind == PrimitiveSocketKind.PillarBottom);
        Assert.Contains(PrimitiveDefinition.DefaultSocketsFor(PrimitiveShape.Archway, 1f, 1f, 0.25f), s => s.Kind == PrimitiveSocketKind.DoorFrame);
        Assert.Contains(PrimitiveDefinition.DefaultSocketsFor(PrimitiveShape.Stairs, 1f, 1f, 1f), s => s.Kind == PrimitiveSocketKind.StairConnect);
        Assert.Contains(PrimitiveDefinition.DefaultSocketsFor(PrimitiveShape.Slope, 1f, 1f, 1f), s => s.Kind == PrimitiveSocketKind.RoofEdge);

        var wallDef = new PrimitiveDefinition
        {
            Id = "wall_1m",
            Name = "Wall",
            Shape = PrimitiveShape.Wall,
            SizeX = 1f,
            SizeY = 1f,
            SizeZ = 0.2f
        };

        // Arbitrary planet-tilted orientation (e.g., 53° around normalized (1, 0.4, -0.7))
        var tiltAxis = SN.Vector3.Normalize(new SN.Vector3(1f, 0.4f, -0.7f));
        var existingRot = SN.Quaternion.Normalize(SN.Quaternion.CreateFromAxisAngle(tiltAxis, 53f * (MathF.PI / 180f)));
        var existingPos = new SN.Vector3(120f, -45f, 80f);

        var existingRight = SN.Vector3.Transform(SN.Vector3.UnitX, existingRot);
        var existingUp = SN.Vector3.Transform(SN.Vector3.UnitY, existingRot);

        // Aim slightly off from the exact right-adjacent slot (0.15m tangent jitter + 0.08m vertical jitter)
        var approxTargetPos = existingPos + existingRight * 0.92f + existingUp * 0.08f;

        bool snapped = PrimitiveMeshBuilder.TryComputeSocketSnap(
            wallDef,
            yawQuarterTurns: 0,
            approxTargetPos,
            SN.Quaternion.Identity,
            wallDef,
            existingPos,
            existingRot,
            maxSnapDistance: 0.75f,
            out var snappedPos,
            out var snappedRot);

        Assert.True(snapped);

        // Expected exact snapped position is existingPos + existingRight * 1.0f (Right(+0.5) meets Left(-0.5))
        var expectedPos = existingPos + existingRight * 1.0f;
        Assert.True(SN.Vector3.Distance(expectedPos, snappedPos) < 1e-4f,
            $"Expected {expectedPos}, got {snappedPos}");

        // Snapped local +Y must align cleanly with the planet-tilted existing +Y
        var snappedUp = SN.Vector3.Transform(SN.Vector3.UnitY, snappedRot);
        Assert.True(SN.Vector3.Dot(existingUp, snappedUp) > 0.9999f);

        // Walls stack vertically, and far-away targets do not snap.
        Assert.True(PrimitiveMeshBuilder.TryComputeSocketSnap(wallDef, 2, existingPos + existingUp * 0.9f, existingRot,
            wallDef, existingPos, existingRot, 0.75f, out var stacked, out _));
        Assert.True(SN.Vector3.Distance(existingPos + existingUp, stacked) < 1e-3f);
        Assert.False(PrimitiveMeshBuilder.TryComputeSocketSnap(wallDef, 0, existingPos + existingRight * 10f, existingRot,
            wallDef, existingPos, existingRot, 0.75f, out _, out _));
    }

    [Fact]
    public void SyncLibraryToScene_RebuildsMergedStructuresWithoutLeakingColliders()
    {
        var lib = new PrimitiveLibrary();
        lib.SeedStarterPrimitives();
        var bp = new StructureBlueprint { Name = "Hut", MergeByMaterial = true };
        bp.Blocks.Add(new PlacedBlock { PrimitiveId = "stone_wall" });
        bp.Blocks.Add(new PlacedBlock { PrimitiveId = "stone_wall", X = 1 });
        bp.Blocks.Add(new PlacedBlock { PrimitiveId = "brick_wall", X = 2 });
        lib.FindById("brick_wall")!.Collider = PrimitiveColliderKind.Trigger;

        int before = CollisionWorld.All.Count;
        var go = PrimitiveMeshBuilder.BuildStructureGameObject(bp, lib);
        SceneService.Add(go);
        int placed = CollisionWorld.All.Count;
        Assert.Equal(before + 2, placed);

        lib.FindById("stone_wall")!.Faces[0].TintHex = "#112233";
        Assert.Equal(1, PrimitiveMeshBuilder.SyncLibraryToScene(lib));
        Assert.Equal(Color.Parse("#112233"), go.GetComponent<MeshRenderer>()!.Material!.BaseColor);
        Assert.Equal(2, go.Children.Count);
        Assert.Equal(placed, CollisionWorld.All.Count);
    }

    PlanetTerrain CreatePlanet(SN.Vector3 center)
    {
        // Attach without OnEnable so no cubemap bake or planet asset write happens.
        var go = new GameObject("TestPlanet");
        go.Transform.LocalPosition = center;
        var planet = new PlanetTerrain { Radius = 100f, EnableWater = false };
        go.AddBehaviorForDeserialization(planet);
        SceneService.Add(go);
        return planet;
    }

    [Fact]
    public void StructureBuilderBehavior_FlatGroundGridCycleAndAutoSave()
    {
        var host = new GameObject("Builder");
        var builder = host.AddBehavior<StructureBuilderBehavior>();
        builder.SaveKey = "flat";
        SceneService.Add(host);
        var lib = builder.LoadLibrary(_tempDir);

        Assert.Equal(lib.Primitives[1].Id, builder.CyclePrimitive(1)!.Id);
        Assert.Equal(lib.Primitives[0].Id, builder.CyclePrimitive(-1)!.Id);
        Assert.Equal(1, builder.RotateQuarterTurn());

        var a = builder.PlaceBlock("stone_wall", new SN.Vector3(2.2f, 0f, -3.1f), SN.Vector3.UnitY)!;
        Assert.True(SN.Vector3.Distance(new SN.Vector3(2f, 0.5f, -3f), a.Transform.WorldPosition) < 1e-4f);
        Assert.True(SN.Vector3.Dot(a.Transform.Forward, -SN.Vector3.UnitX) > 0.999f);

        // Hitting the side of a block places the next one beside it, still upright.
        var b = builder.PlaceBlock("stone_wall", new SN.Vector3(2.5f, 0.5f, -3f), SN.Vector3.UnitX)!;
        Assert.True(SN.Vector3.Distance(new SN.Vector3(3f, 0.5f, -3f), b.Transform.WorldPosition) < 1e-4f);
        Assert.True(SN.Vector3.Dot(b.Transform.Up, SN.Vector3.UnitY) > 0.999f);

        string file = StructurePersistence.GetDefaultFilePath("flat", _tempDir);
        var saved = StructurePersistence.Load(file);
        Assert.Equal(2, saved.Count);
        Assert.Equal(1, saved[0].YawQuarterTurns);

        Assert.True(builder.TryDemolishAlongRay(new SN.Vector3(3f, 5f, -3f), -SN.Vector3.UnitY));
        Assert.Single(StructurePersistence.Load(file));
        Assert.Equal(1, builder.RestorePlacements(file));
        Assert.Equal(1, builder.PlacedCount);
        Assert.False(builder.RemoveBlock(host));
    }

    [Fact]
    public void SyncLibraryToScene_UpdatesExistingTaggedInstancesInPlaceAfterEdit()
    {
        var lib = new PrimitiveLibrary();
        lib.SeedStarterPrimitives();
        var def = lib.FindById("stone_wall")!;

        var go = PrimitiveMeshBuilder.BuildPrimitiveGameObject(def);
        SceneService.Add(go);

        Assert.Single(go.Behaviors.OfType<BoxCollider>());
        Assert.Equal(Color.Parse("#9AA4B2"), go.GetComponent<MeshRenderer>()!.Material!.BaseColor);

        // Edit the primitive's tint, shape, and collider in the library
        def.Faces[0].TintHex = "#D94436";
        def.Shape = PrimitiveShape.Slope;
        def.Collider = PrimitiveColliderKind.Mesh;
        lib.NotifyChanged();

        int updated = PrimitiveMeshBuilder.SyncLibraryToScene(lib);
        Assert.Equal(1, updated);

        Assert.Empty(go.Behaviors.OfType<BoxCollider>());
        Assert.Single(go.Behaviors.OfType<MeshCollider>());
        Assert.Equal(Color.Parse("#D94436"), go.GetComponent<MeshRenderer>()!.Material!.BaseColor);
        Assert.Equal(lib.Revision, go.GetComponent<PrimitiveInstanceTag>()!.LibraryRevision);
    }

    [Fact]
    public void StructureBuilderBehavior_PlanetUpAlignment_PlaceRemove_AndPersistenceRoundTrip()
    {
        var planet = CreatePlanet(new SN.Vector3(10, -20, 30));

        var builderGo = new GameObject("PlayerBuilder");
        var builder = builderGo.AddBehavior<StructureBuilderBehavior>();
        builder.AutoSave = false;
        builder.AlignToPlanetUp = true;
        builder.EnableSocketSnapping = true;
        SceneService.Add(builderGo);

        var lib = builder.LoadLibrary(_tempDir);
        var wallDef = new PrimitiveDefinition
        {
            Id = "base_wall",
            Name = "Base Wall",
            Shape = PrimitiveShape.Wall,
            SizeX = 1f,
            SizeY = 1f,
            SizeZ = 0.2f,
            Collider = PrimitiveColliderKind.Box
        };
        lib.Primitives.Add(wallDef);
        lib.SaveForProject(_tempDir);

        var center = planet.GetWorldCenter();

        // 1. Verify planet-up alignment at equator (+X), north pole (+Y), and south pole (-Y)
        var directions = new[] { SN.Vector3.UnitX, SN.Vector3.UnitY, -SN.Vector3.UnitY };
        foreach (var dir in directions)
        {
            var hitPoint = center + dir * 100f;
            var pose = builder.ComputePlacementPose(hitPoint, dir, planet, yawQuarterTurns: 0, wallDef);
            var localUp = SN.Vector3.Transform(SN.Vector3.UnitY, pose.Rotation);
            Assert.True(SN.Vector3.Dot(localUp, dir) > 0.999f,
                $"Local +Y {localUp} did not align with planet radial up {dir}.");
            Assert.True(SN.Vector3.Distance(hitPoint + dir * 0.5f, pose.Position) < 1e-3f);
        }

        // 2. Place two adjacent walls at the equator (+X) — second should socket-snap to first
        var eqHit1 = center + SN.Vector3.UnitX * 100f;
        var b1 = builder.PlaceBlock("base_wall", eqHit1, SN.Vector3.UnitX, planet);
        Assert.NotNull(b1);
        Assert.Equal(1, builder.PlacedCount);
        Assert.True(SN.Vector3.Dot(b1!.Transform.Up, SN.Vector3.UnitX) > 0.999f);

        var b1Right = b1.Transform.Right;
        // Aim near the right side of b1 on the planet surface
        var eqHit2 = eqHit1 + b1Right * 0.93f;
        var b2 = builder.PlaceBlock("base_wall", eqHit2, SN.Vector3.UnitX, planet);
        Assert.NotNull(b2);
        Assert.Equal(2, builder.PlacedCount);

        // Verify socket snap seated b2 exactly 1.0m from b1 along b1's local right axis
        float spacing = SN.Vector3.Distance(b1.Transform.WorldPosition, b2!.Transform.WorldPosition);
        Assert.InRange(spacing, 0.999f, 1.001f);

        // 3. Save placements to JSON
        string saveFile = Path.Combine(_tempDir, "test_planet.builds.json");
        builder.SavePlacements(saveFile);
        Assert.True(File.Exists(saveFile));

        // 4. Remove second block and verify scene + collider cleanup
        var b2Collider = b2.GetComponent<Collider>();
        Assert.NotNull(b2Collider);
        Assert.True(builder.RemoveBlock(b2));
        Assert.Equal(1, builder.PlacedCount);
        Assert.DoesNotContain(b2, SceneService.Root);
        Assert.DoesNotContain(b2Collider!, CollisionWorld.All);

        // 5. Simulate fresh play session: clear scene, recreate planet + builder, restore placements
        SceneService.Clear();

        // The planet moved between sessions; blocks are stored relative to it.
        var movedCenter = new SN.Vector3(50, -20, 30);
        CreatePlanet(movedCenter);

        var builderGo2 = new GameObject("PlayerBuilder");
        var builder2 = builderGo2.AddBehavior<StructureBuilderBehavior>();
        builder2.AutoSave = false;
        SceneService.Add(builderGo2);

        int restored = builder2.RestorePlacements(saveFile, _tempDir);
        Assert.Equal(2, restored);
        Assert.Equal(2, builder2.PlacedCount);

        var restoredBlocks = SceneService.Root
            .Where(g => g.GetComponent<PrimitiveInstanceTag>()?.PrimitiveId == "base_wall")
            .ToList();
        Assert.Equal(2, restoredBlocks.Count);
        Assert.Contains(restoredBlocks, rb => SN.Vector3.Distance(rb.Transform.WorldPosition, movedCenter + SN.Vector3.UnitX * 100.5f) < 1e-3f);
        foreach (var rb in restoredBlocks)
        {
            Assert.True(SN.Vector3.Dot(rb.Transform.Up, SN.Vector3.UnitX) > 0.999f);
            Assert.Single(rb.Behaviors.OfType<BoxCollider>());
        }
    }
}
