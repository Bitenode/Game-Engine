using Game_Engine.Core;
using Game_Engine.Core.Building;
using Game_Engine.Core.Component;
using Xunit;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class PrimitiveBuilderTests : IDisposable
{
    public PrimitiveBuilderTests() => SceneService.Clear();
    public void Dispose() => SceneService.Clear();

    [Fact]
    public void PrimitiveLibrary_SaveAndLoadRoundTrip_PreservesPrimitivesAndTexturePalette()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "ge_primlib_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            var lib = PrimitiveLibrary.LoadForProject(tmp);
            Assert.NotEmpty(lib.Primitives);

            var custom = new PrimitiveDefinition
            {
                Name = "Painted Crate",
                Category = "Prop",
                Shape = PrimitiveShape.Cube,
                SizeX = 1.2f, SizeY = 1.2f, SizeZ = 1.2f,
                AllSidesSame = false,
                Collider = PrimitiveColliderKind.Box,
                Faces = PrimitiveDefinition.CreateDefaultFaces("#B08855")
            };
            custom.Faces[(int)PrimitiveFace.Top].TintHex = "#5A9B47";
            custom.Faces[(int)PrimitiveFace.Top].TexturePath = "Assets/Textures/crate_top.png";
            lib.Primitives.Add(custom);
            Assert.True(lib.AddTexture("Assets/Textures/crate_top.png", tmp));
            Assert.False(lib.AddTexture("Assets/Textures/crate_top.png", tmp)); // deduplicated
            lib.SaveForProject(tmp);

            var reloaded = PrimitiveLibrary.LoadForProject(tmp);
            var loadedCustom = reloaded.FindById(custom.Id);
            Assert.NotNull(loadedCustom);
            Assert.Equal("Painted Crate", loadedCustom!.Name);
            Assert.False(loadedCustom.AllSidesSame);
            Assert.Equal("Assets/Textures/crate_top.png", loadedCustom.Faces[(int)PrimitiveFace.Top].TexturePath);
            Assert.Contains("Assets/Textures/crate_top.png", reloaded.TexturePaths);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void BuildPrimitiveGameObject_GroupsPerFaceMaterialsAndAddsAutoCollider()
    {
        // All-sides-same cube -> 1 MeshFilter + 1 MeshRenderer + 1 BoxCollider
        var sameCube = new PrimitiveDefinition
        {
            Name = "StoneCube",
            Shape = PrimitiveShape.Cube,
            AllSidesSame = true,
            Collider = PrimitiveColliderKind.Box,
            Faces = PrimitiveDefinition.CreateDefaultFaces("#8899AA")
        };
        var goSame = PrimitiveMeshBuilder.BuildPrimitiveGameObject(sameCube);
        SceneService.Add(goSame);
        Assert.Single(goSame.Behaviors.OfType<MeshFilter>());
        Assert.Single(goSame.Behaviors.OfType<MeshRenderer>());
        Assert.Single(goSame.Behaviors.OfType<BoxCollider>());

        // Multi-face cube with 3 distinct paints -> 3 (MeshFilter, MeshRenderer) pairs
        var multi = new PrimitiveDefinition
        {
            Name = "GrassBlock",
            Shape = PrimitiveShape.Cube,
            AllSidesSame = false,
            Collider = PrimitiveColliderKind.Box,
            Faces = PrimitiveDefinition.CreateDefaultFaces("#7C5A3C")
        };
        multi.Faces[(int)PrimitiveFace.Top].TintHex = "#5A9B47";
        multi.Faces[(int)PrimitiveFace.Bottom].TintHex = "#332211";
        var goMulti = PrimitiveMeshBuilder.BuildPrimitiveGameObject(multi);
        SceneService.Add(goMulti);
        Assert.Equal(3, goMulti.Behaviors.OfType<MeshFilter>().Count());
        Assert.Equal(3, goMulti.Behaviors.OfType<MeshRenderer>().Count());
        Assert.Single(goMulti.Behaviors.OfType<BoxCollider>());

        // Slope with Mesh collider -> MeshCollider attached automatically
        var slope = new PrimitiveDefinition
        {
            Name = "RoofSlope",
            Shape = PrimitiveShape.Slope,
            Collider = PrimitiveColliderKind.Mesh,
            AllSidesSame = true
        };
        var goSlope = PrimitiveMeshBuilder.BuildPrimitiveGameObject(slope);
        SceneService.Add(goSlope);
        Assert.Single(goSlope.Behaviors.OfType<MeshCollider>());
    }

    [Fact]
    public void BuildStructureAndExportPrefab_MergesMaterialsAndReinstantiatesCleanly()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "ge_struct_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            var lib = new PrimitiveLibrary();
            lib.SeedStarterPrimitives();
            var bp = new StructureBlueprint { Name = "TestHouse", GridSize = 1f, MergeByMaterial = true };
            bp.Blocks.Add(new PlacedBlock { PrimitiveId = "wood_plank", X = 0, Y = 0, Z = 0 });
            bp.Blocks.Add(new PlacedBlock { PrimitiveId = "wood_plank", X = 1, Y = 0, Z = 0 });
            bp.Blocks.Add(new PlacedBlock { PrimitiveId = "stone_wall", X = 0, Y = 1, Z = 0 });
            bp.Blocks.Add(new PlacedBlock { PrimitiveId = "roof_slope", X = 0, Y = 2, Z = 0, YawSteps = 1 });

            var built = PrimitiveMeshBuilder.BuildStructureGameObject(bp, lib, mergeOverride: true, projectRootOverride: tmp);
            SceneService.Add(built);
            // 3 distinct materials (wood_plank, stone_wall, roof_slope) merged from 4 blocks
            Assert.Equal(3, built.Behaviors.OfType<MeshFilter>().Count());
            Assert.Equal(3, built.Behaviors.OfType<MeshRenderer>().Count());
            Assert.Single(built.Behaviors.OfType<MeshCollider>());

            // Export as .prefab and reload from disk
            var (_, rel, abs) = PrimitiveMeshBuilder.ExportStructureToPrefab(bp, lib, projectRootOverride: tmp);
            Assert.True(File.Exists(abs));
            Assert.EndsWith(".prefab", rel, StringComparison.OrdinalIgnoreCase);

            var loaded = Prefab.Load(abs);
            Assert.NotNull(loaded);
            var inst = loaded!.Instantiate();
            Assert.NotNull(inst);
            SceneService.Add(inst!);
            Assert.Equal("TestHouse", inst!.Name);
            Assert.Equal(3, inst.Behaviors.OfType<MeshFilter>().Count());
            Assert.Single(inst.Behaviors.OfType<MeshCollider>());
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }
}
