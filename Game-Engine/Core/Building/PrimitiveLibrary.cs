#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using SN = System.Numerics;

namespace Game_Engine.Core.Building;

/// <summary>Built-in procedural primitive shapes available in the Project Primitive Library.</summary>
public enum PrimitiveShape
{
    Cube,
    Slab,
    Wall,
    Pillar,
    Slope,
    Stairs,
    Archway,
    Cylinder,
    Sphere,
    Cone
}

/// <summary>Automatic collider added when a primitive or structure is instantiated.</summary>
public enum PrimitiveColliderKind
{
    Box,
    Mesh,
    Trigger,
    None
}

/// <summary>Discrete face indices for 6-sided cube-family primitives.</summary>
public enum PrimitiveFace
{
    Top = 0,    // +Y
    Bottom = 1, // -Y
    Front = 2,  // -Z
    Back = 3,   // +Z
    Left = 4,   // -X
    Right = 5   // +X
}

/// <summary>Material paint assigned to a face (or all faces) of a primitive.</summary>
public sealed class FacePaint
{
    /// <summary>Project-relative texture path (empty = solid tint color only).</summary>
    public string TexturePath { get; set; } = "";
    public string TintHex { get; set; } = "#FFFFFFFF";
    public float TileU { get; set; } = 1f;
    public float TileV { get; set; } = 1f;
    public float Roughness { get; set; } = 0.72f;
    public float Metallic { get; set; } = 0.0f;
    public bool Transparent { get; set; } = false;

    public FacePaint Clone() => new()
    {
        TexturePath = TexturePath,
        TintHex = TintHex,
        TileU = TileU,
        TileV = TileV,
        Roughness = Roughness,
        Metallic = Metallic,
        Transparent = Transparent
    };

    /// <summary>Canonical key used to batch/merge faces that share the exact same material appearance.</summary>
    public string MaterialKey()
        => $"{(TexturePath ?? "").Trim().ToLowerInvariant()}|{(TintHex ?? "#FFFFFFFF").Trim().ToUpperInvariant()}|{Roughness:F2}|{Metallic:F2}|{(Transparent ? 1 : 0)}";
}

/// <summary>One reusable named &amp; painted primitive block stored in the project-wide library.</summary>
public sealed class PrimitiveDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "New Block";
    public string Category { get; set; } = "Custom";
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public PrimitiveShape Shape { get; set; } = PrimitiveShape.Cube;
    public float SizeX { get; set; } = 1f;
    public float SizeY { get; set; } = 1f;
    public float SizeZ { get; set; } = 1f;
    public bool AllSidesSame { get; set; } = true;
    /// <summary>Six faces in <see cref="PrimitiveFace"/> order (Top, Bottom, Front, Back, Left, Right).</summary>
    public FacePaint[] Faces { get; set; } = CreateDefaultFaces("#C8D2E2");
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public PrimitiveColliderKind Collider { get; set; } = PrimitiveColliderKind.Box;
    /// <summary>When true, marks pass-through doorways/frames so LandmarkPOI &amp; player collision allow walking through.</summary>
    public bool IsPassThrough { get; set; } = false;

    public static FacePaint[] CreateDefaultFaces(string tintHex = "#C8D2E2", string texPath = "")
    {
        var arr = new FacePaint[6];
        for (int i = 0; i < 6; i++)
            arr[i] = new FacePaint { TintHex = tintHex, TexturePath = texPath };
        return arr;
    }

    public FacePaint GetFace(PrimitiveFace face)
    {
        EnsureSixFaces();
        return AllSidesSame ? Faces[0] : Faces[(int)face];
    }

    public void EnsureSixFaces()
    {
        if (Faces == null || Faces.Length != 6)
        {
            var next = CreateDefaultFaces();
            if (Faces != null)
            {
                for (int i = 0; i < Math.Min(Faces.Length, 6); i++)
                    if (Faces[i] != null) next[i] = Faces[i];
            }
            Faces = next;
        }
        for (int i = 0; i < 6; i++)
            Faces[i] ??= new FacePaint();
    }

    public PrimitiveDefinition Clone(string? newName = null)
    {
        EnsureSixFaces();
        var copy = new PrimitiveDefinition
        {
            Id = Guid.NewGuid().ToString("N")[..10],
            Name = newName ?? (Name + " Copy"),
            Category = Category,
            Shape = Shape,
            SizeX = SizeX,
            SizeY = SizeY,
            SizeZ = SizeZ,
            AllSidesSame = AllSidesSame,
            Collider = Collider,
            IsPassThrough = IsPassThrough,
            Faces = new FacePaint[6]
        };
        for (int i = 0; i < 6; i++)
            copy.Faces[i] = Faces[i].Clone();
        return copy;
    }
}

/// <summary>One block placed on the 3D Structure Builder grid.</summary>
public sealed class PlacedBlock
{
    public string PrimitiveId { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
    public int Z { get; set; }
    /// <summary>90-degree Y rotation steps (0, 1, 2, 3 → 0°, 90°, 180°, 270°).</summary>
    public int YawSteps { get; set; }

    public PlacedBlock Clone() => new()
    {
        PrimitiveId = PrimitiveId,
        X = X,
        Y = Y,
        Z = Z,
        YawSteps = YawSteps & 3
    };
}

/// <summary>Editable 3D structure blueprint built out of project primitives (saved as .structure.json).</summary>
public sealed class StructureBlueprint
{
    public int Version { get; set; } = 1;
    public string Name { get; set; } = "NewStructure";
    public float GridSize { get; set; } = 1f;
    public bool MergeByMaterial { get; set; } = true;
    public List<PlacedBlock> Blocks { get; set; } = new();

    static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public void SaveToFile(string absPath)
    {
        string? dir = Path.GetDirectoryName(absPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string json = JsonSerializer.Serialize(this, s_json);
        Game_Engine.Core.IO.AtomicFile.WriteAllTextAtomic(absPath, json, keepBackup: false);
    }

    public static StructureBlueprint LoadFromFile(string absPath)
    {
        string json = File.ReadAllText(absPath);
        return JsonSerializer.Deserialize<StructureBlueprint>(json, s_json) ?? new StructureBlueprint();
    }

    public StructureBlueprint Clone() => new()
    {
        Version = Version,
        Name = Name,
        GridSize = GridSize,
        MergeByMaterial = MergeByMaterial,
        Blocks = Blocks.Select(b => b.Clone()).ToList()
    };
}

/// <summary>
/// Project-wide registry of custom painted primitives and shared paint textures.
/// Persisted at <c>ProjectSettings/primitives.library.json</c> so every scene and
/// the 3D Structure Builder share the same reusable block catalog.
/// </summary>
public sealed class PrimitiveLibrary
{
    public const string RelativeLibraryPath = "ProjectSettings/primitives.library.json";

    public int Version { get; set; } = 1;
    public List<PrimitiveDefinition> Primitives { get; set; } = new();
    /// <summary>Shared project-wide list of texture paths available in the Primitive Painter palette.</summary>
    public List<string> TexturePaths { get; set; } = new();

    static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    static readonly string[] s_imageExtensions = { ".png", ".jpg", ".jpeg", ".tga", ".bmp", ".webp", ".psd" };

    public static string? GetLibraryFilePath(string? projectRootOverride = null)
    {
        string? root = projectRootOverride ?? ProjectService.Current?.RootPath;
        if (string.IsNullOrWhiteSpace(root)) return null;
        return Path.Combine(root, RelativeLibraryPath.Replace('/', Path.DirectorySeparatorChar));
    }

    public static PrimitiveLibrary LoadForProject(string? projectRootOverride = null)
    {
        string? path = GetLibraryFilePath(projectRootOverride);
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            try
            {
                string json = File.ReadAllText(path);
                var lib = JsonSerializer.Deserialize<PrimitiveLibrary>(json, s_json);
                if (lib != null)
                {
                    lib.Primitives ??= new();
                    lib.TexturePaths ??= new();
                    foreach (var p in lib.Primitives) p.EnsureSixFaces();
                    if (lib.Primitives.Count == 0)
                        lib.SeedStarterPrimitives();
                    return lib;
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[PrimitiveLibrary] Failed to load '{path}': {ex.Message}");
            }
        }

        var fresh = new PrimitiveLibrary();
        fresh.SeedStarterPrimitives();
        fresh.ScanProjectTextures(projectRootOverride, maxAdd: 64);
        return fresh;
    }

    public void SaveForProject(string? projectRootOverride = null)
    {
        string? path = GetLibraryFilePath(projectRootOverride);
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(this, s_json);
            Game_Engine.Core.IO.AtomicFile.WriteAllTextAtomic(path, json, keepBackup: false);
        }
        catch (Exception ex)
        {
            Log.Warning($"[PrimitiveLibrary] Failed to save '{path}': {ex.Message}");
        }
    }

    public PrimitiveDefinition? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        for (int i = 0; i < Primitives.Count; i++)
            if (string.Equals(Primitives[i].Id, id, StringComparison.OrdinalIgnoreCase))
                return Primitives[i];
        return null;
    }

    /// <summary>Add a texture to the project-wide palette (normalizing project-relative paths, deduplicating).</summary>
    public bool AddTexture(string path, string? projectRootOverride = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string stored = NormalizeToProjectRelative(path, projectRootOverride);
        if (TexturePaths.Any(t => string.Equals(t, stored, StringComparison.OrdinalIgnoreCase)))
            return false;
        TexturePaths.Add(stored);
        return true;
    }

    /// <summary>Scan <c>Assets/</c> for image files and add them to the shared texture palette.</summary>
    public int ScanProjectTextures(string? projectRootOverride = null, int maxAdd = 256)
    {
        string? root = projectRootOverride ?? ProjectService.Current?.RootPath;
        if (string.IsNullOrWhiteSpace(root)) return 0;
        string assetsDir = Path.Combine(root, "Assets");
        if (!Directory.Exists(assetsDir)) return 0;

        int added = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(assetsDir, "*.*", SearchOption.AllDirectories))
            {
                if (added >= maxAdd) break;
                string ext = Path.GetExtension(file);
                if (!s_imageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    continue;
                if (AddTexture(file, root))
                    added++;
            }
        }
        catch { }
        return added;
    }

    public static string NormalizeToProjectRelative(string path, string? projectRootOverride = null)
    {
        string trimmed = path.Trim();
        string? root = projectRootOverride ?? ProjectService.Current?.RootPath;
        if (!string.IsNullOrWhiteSpace(root) && Path.IsPathRooted(trimmed))
        {
            try
            {
                string rel = Path.GetRelativePath(root, trimmed);
                if (!rel.StartsWith("..", StringComparison.Ordinal))
                    return rel.Replace('\\', '/');
            }
            catch { }
        }
        return trimmed.Replace('\\', '/');
    }

    public static string ResolveAbsolutePath(string storedPath, string? projectRootOverride = null)
    {
        string norm = storedPath.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(norm)) return norm;
        string? root = projectRootOverride ?? ProjectService.Current?.RootPath;
        if (!string.IsNullOrEmpty(root))
        {
            string candidate = Path.Combine(root, norm);
            if (File.Exists(candidate)) return candidate;
        }
        return norm;
    }

    public void SeedStarterPrimitives()
    {
        Primitives.Add(new PrimitiveDefinition
        {
            Id = "stone_wall", Name = "Stone Block", Category = "Wall", Shape = PrimitiveShape.Cube,
            Collider = PrimitiveColliderKind.Box, AllSidesSame = true,
            Faces = PrimitiveDefinition.CreateDefaultFaces("#9AA4B2")
        });
        Primitives.Add(new PrimitiveDefinition
        {
            Id = "wood_plank", Name = "Wood Planks", Category = "Floor", Shape = PrimitiveShape.Cube,
            Collider = PrimitiveColliderKind.Box, AllSidesSame = true,
            Faces = PrimitiveDefinition.CreateDefaultFaces("#A97B50")
        });
        Primitives.Add(new PrimitiveDefinition
        {
            Id = "brick_wall", Name = "Brick Block", Category = "Wall", Shape = PrimitiveShape.Cube,
            Collider = PrimitiveColliderKind.Box, AllSidesSame = true,
            Faces = PrimitiveDefinition.CreateDefaultFaces("#A65346")
        });
        Primitives.Add(new PrimitiveDefinition
        {
            Id = "roof_slope", Name = "Roof Slope", Category = "Roof", Shape = PrimitiveShape.Slope,
            Collider = PrimitiveColliderKind.Mesh, AllSidesSame = true,
            Faces = PrimitiveDefinition.CreateDefaultFaces("#7E493B")
        });
        Primitives.Add(new PrimitiveDefinition
        {
            Id = "wood_slab", Name = "Floor Slab", Category = "Floor", Shape = PrimitiveShape.Slab,
            SizeX = 1f, SizeY = 0.5f, SizeZ = 1f,
            Collider = PrimitiveColliderKind.Box, AllSidesSame = true,
            Faces = PrimitiveDefinition.CreateDefaultFaces("#98724B")
        });
        Primitives.Add(new PrimitiveDefinition
        {
            Id = "wood_stairs", Name = "Wood Stairs", Category = "Floor", Shape = PrimitiveShape.Stairs,
            Collider = PrimitiveColliderKind.Mesh, AllSidesSame = true,
            Faces = PrimitiveDefinition.CreateDefaultFaces("#B38354")
        });
        Primitives.Add(new PrimitiveDefinition
        {
            Id = "stone_pillar", Name = "Stone Pillar", Category = "Wall", Shape = PrimitiveShape.Pillar,
            SizeX = 0.36f, SizeY = 1f, SizeZ = 0.36f,
            Collider = PrimitiveColliderKind.Box, AllSidesSame = true,
            Faces = PrimitiveDefinition.CreateDefaultFaces("#8C94A1")
        });
        Primitives.Add(new PrimitiveDefinition
        {
            Id = "door_arch", Name = "Doorway Arch", Category = "Wall", Shape = PrimitiveShape.Archway,
            Collider = PrimitiveColliderKind.Mesh, AllSidesSame = true, IsPassThrough = false,
            Faces = PrimitiveDefinition.CreateDefaultFaces("#8F7356")
        });
        var glassFaces = PrimitiveDefinition.CreateDefaultFaces("#9AD8FF");
        for (int i = 0; i < 6; i++) { glassFaces[i].Transparent = true; glassFaces[i].Roughness = 0.08f; }
        Primitives.Add(new PrimitiveDefinition
        {
            Id = "glass_pane", Name = "Glass Window", Category = "Wall", Shape = PrimitiveShape.Wall,
            SizeX = 1f, SizeY = 1f, SizeZ = 0.18f,
            Collider = PrimitiveColliderKind.Box, AllSidesSame = true,
            Faces = glassFaces
        });
        var grassBlock = new PrimitiveDefinition
        {
            Id = "grass_block", Name = "Grass Block", Category = "Nature", Shape = PrimitiveShape.Cube,
            Collider = PrimitiveColliderKind.Box, AllSidesSame = false,
            Faces = PrimitiveDefinition.CreateDefaultFaces("#7C5A3C")
        };
        grassBlock.Faces[(int)PrimitiveFace.Top].TintHex = "#5A9B47";
        grassBlock.Faces[(int)PrimitiveFace.Bottom].TintHex = "#63462E";
        Primitives.Add(grassBlock);
    }
}
