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

/// <summary>Snap socket categories for modular block snapping.</summary>
public enum PrimitiveSocketKind
{
    Generic,
    WallEdge,
    FloorEdge,
    RoofEdge,
    DoorFrame,
    WindowFrame,
    StairConnect,
    PillarTop,
    PillarBottom
}

/// <summary>Local-space snap anchor on a <see cref="PrimitiveDefinition"/>.</summary>
public sealed class PrimitiveSocket
{
    public string Name { get; set; } = "";
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public PrimitiveSocketKind Kind { get; set; } = PrimitiveSocketKind.Generic;

    public float PosX { get; set; }
    public float PosY { get; set; }
    public float PosZ { get; set; }

    public float NormX { get; set; }
    public float NormY { get; set; } = 1f;
    public float NormZ { get; set; }

    public float SnapRadius { get; set; } = 0.65f;

    [JsonIgnore]
    public SN.Vector3 LocalPosition
    {
        get => new(PosX, PosY, PosZ);
        set { PosX = value.X; PosY = value.Y; PosZ = value.Z; }
    }

    [JsonIgnore]
    public SN.Vector3 LocalNormal
    {
        get => new(NormX, NormY, NormZ);
        set { NormX = value.X; NormY = value.Y; NormZ = value.Z; }
    }

    public PrimitiveSocket() { }

    public PrimitiveSocket(string name, PrimitiveSocketKind kind, SN.Vector3 localPosition, SN.Vector3 localNormal, float snapRadius = 0.65f)
    {
        Name = name;
        Kind = kind;
        LocalPosition = localPosition;
        LocalNormal = localNormal.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(localNormal) : SN.Vector3.UnitY;
        SnapRadius = snapRadius;
    }

    public PrimitiveSocket Clone() => new()
    {
        Name = Name,
        Kind = Kind,
        PosX = PosX,
        PosY = PosY,
        PosZ = PosZ,
        NormX = NormX,
        NormY = NormY,
        NormZ = NormZ,
        SnapRadius = SnapRadius
    };

    /// <summary>Returns true when two socket kinds are allowed to snap face-to-face.</summary>
    public static bool AreKindsCompatible(PrimitiveSocketKind a, PrimitiveSocketKind b)
    {
        if (a == PrimitiveSocketKind.Generic || b == PrimitiveSocketKind.Generic)
            return true;
        if (a == b)
            return a is not (PrimitiveSocketKind.PillarTop or PrimitiveSocketKind.PillarBottom);
        return (int)a < (int)b ? Compatible(a, b) : Compatible(b, a);
    }

    // Ordered by enum value so each pair is listed once.
    static bool Compatible(PrimitiveSocketKind a, PrimitiveSocketKind b) => (a, b) switch
    {
        (PrimitiveSocketKind.WallEdge, PrimitiveSocketKind.FloorEdge or PrimitiveSocketKind.RoofEdge
            or PrimitiveSocketKind.DoorFrame or PrimitiveSocketKind.WindowFrame
            or PrimitiveSocketKind.PillarTop or PrimitiveSocketKind.PillarBottom) => true,
        (PrimitiveSocketKind.FloorEdge, PrimitiveSocketKind.RoofEdge or PrimitiveSocketKind.DoorFrame
            or PrimitiveSocketKind.StairConnect or PrimitiveSocketKind.PillarTop or PrimitiveSocketKind.PillarBottom) => true,
        (PrimitiveSocketKind.RoofEdge, PrimitiveSocketKind.StairConnect or PrimitiveSocketKind.PillarTop) => true,
        (PrimitiveSocketKind.PillarTop, PrimitiveSocketKind.PillarBottom) => true,
        _ => false
    };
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

    // Extended PBR maps & UV controls (backwards-compatible defaults for older library JSON)
    public string NormalPath { get; set; } = "";
    public string RoughnessPath { get; set; } = "";
    public string EmissivePath { get; set; } = "";
    public string EmissiveHex { get; set; } = "#000000";
    public float EmissiveIntensity { get; set; } = 0f;
    public float UvRotationDeg { get; set; } = 0f;
    public float OffsetU { get; set; } = 0f;
    public float OffsetV { get; set; } = 0f;

    public FacePaint Clone() => new()
    {
        TexturePath = TexturePath,
        TintHex = TintHex,
        TileU = TileU,
        TileV = TileV,
        Roughness = Roughness,
        Metallic = Metallic,
        Transparent = Transparent,
        NormalPath = NormalPath,
        RoughnessPath = RoughnessPath,
        EmissivePath = EmissivePath,
        EmissiveHex = EmissiveHex,
        EmissiveIntensity = EmissiveIntensity,
        UvRotationDeg = UvRotationDeg,
        OffsetU = OffsetU,
        OffsetV = OffsetV
    };

    /// <summary>Canonical key used to batch/merge faces that share the exact same material appearance.</summary>
    public string MaterialKey()
        => $"{(TexturePath ?? "").Trim().ToLowerInvariant()}"
         + $"|{(TintHex ?? "#FFFFFFFF").Trim().ToUpperInvariant()}"
         + $"|{Roughness:F2}|{Metallic:F2}|{(Transparent ? 1 : 0)}"
         + $"|{(NormalPath ?? "").Trim().ToLowerInvariant()}"
         + $"|{(RoughnessPath ?? "").Trim().ToLowerInvariant()}"
         + $"|{(EmissivePath ?? "").Trim().ToLowerInvariant()}"
         + $"|{(EmissiveHex ?? "#000000").Trim().ToUpperInvariant()}"
         + $"|{EmissiveIntensity:F2}"
         + $"|{UvRotationDeg:F1}|{OffsetU:F3}|{OffsetV:F3}";

    /// <summary>Alias for <see cref="MaterialKey"/>.</summary>
    public string Key() => MaterialKey();

    public bool ValueEquals(FacePaint? other)
        => other != null
           && string.Equals(MaterialKey(), other.MaterialKey(), StringComparison.Ordinal)
           && MathF.Abs(TileU - other.TileU) < 1e-4f
           && MathF.Abs(TileV - other.TileV) < 1e-4f;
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
    /// <summary>Optional custom snap sockets; when empty, <see cref="DefaultSocketsFor"/> provides shape-appropriate sockets.</summary>
    public List<PrimitiveSocket> Sockets { get; set; } = new();

    public static FacePaint[] CreateDefaultFaces(string tintHex = "#C8D2E2", string texPath = "")
    {
        var arr = new FacePaint[6];
        for (int i = 0; i < 6; i++)
            arr[i] = new FacePaint { TintHex = tintHex, TexturePath = texPath };
        return arr;
    }

    /// <summary>
    /// Returns explicit <see cref="Sockets"/> if configured, otherwise generated defaults for this shape and size
    /// (implicit defaults follow later shape/size edits).
    /// </summary>
    public IReadOnlyList<PrimitiveSocket> GetEffectiveSockets()
    {
        if (Sockets != null && Sockets.Count > 0)
            return Sockets;
        return DefaultSocketsFor(Shape, SizeX, SizeY, SizeZ);
    }

    /// <summary>Generates sensible default local-space snap sockets matching <see cref="PrimitiveMeshBuilder"/> geometry bounds.</summary>
    public static List<PrimitiveSocket> DefaultSocketsFor(PrimitiveShape shape, float sizeX, float sizeY, float sizeZ)
    {
        float sx = MathF.Max(0.05f, sizeX);
        float sy = MathF.Max(0.05f, sizeY);
        float sz = MathF.Max(0.05f, sizeZ);
        float hx = sx * 0.5f;
        float hz = sz * 0.5f;
        // Geometry bottom sits at local y = -0.5, top at y = -0.5 + sy.
        float yMin = -0.5f;
        float yMax = yMin + sy;
        float yMid = (yMin + yMax) * 0.5f;
        float r = MathF.Max(0.35f, MathF.Min(1.25f, MathF.Max(sx, MathF.Max(sy, sz)) * 0.65f));

        // Side sockets sit on the base plane (yMin) so blocks of different heights share a floor.
        // Stairs and slopes rise from front (-Z) to back (+Z): their high edge is at yMax.
        var list = new List<PrimitiveSocket>(8);
        void Add(string name, PrimitiveSocketKind kind, SN.Vector3 pos, SN.Vector3 n)
            => list.Add(new PrimitiveSocket(name, kind, pos, n, r));
        void Sides(PrimitiveSocketKind kind, bool leftRight = true, bool frontBack = true, float frontY = -0.5f, float? backY = null)
        {
            if (leftRight)
            {
                Add("Left", kind, new(-hx, yMin, 0f), -SN.Vector3.UnitX);
                Add("Right", kind, new(hx, yMin, 0f), SN.Vector3.UnitX);
            }
            if (frontBack)
            {
                Add("Front", kind, new(0f, frontY, -hz), -SN.Vector3.UnitZ);
                Add("Back", kind, new(0f, backY ?? yMin, hz), SN.Vector3.UnitZ);
            }
        }
        void Top(PrimitiveSocketKind kind) => Add("Top", kind, new(0f, yMax, 0f), SN.Vector3.UnitY);
        void Bottom(PrimitiveSocketKind kind) => Add("Bottom", kind, new(0f, yMin, 0f), -SN.Vector3.UnitY);

        switch (shape)
        {
            case PrimitiveShape.Wall:
                // Walls run along their longer horizontal axis.
                bool alongX = sx >= sz;
                Sides(PrimitiveSocketKind.WallEdge, leftRight: alongX, frontBack: !alongX);
                Top(PrimitiveSocketKind.WallEdge);
                Bottom(PrimitiveSocketKind.WallEdge);
                break;
            case PrimitiveShape.Slab:
                Sides(PrimitiveSocketKind.FloorEdge);
                Top(PrimitiveSocketKind.FloorEdge);
                Bottom(PrimitiveSocketKind.FloorEdge);
                break;
            case PrimitiveShape.Pillar:
            case PrimitiveShape.Cylinder:
                Top(PrimitiveSocketKind.PillarTop);
                Bottom(PrimitiveSocketKind.PillarBottom);
                break;
            case PrimitiveShape.Archway:
                Sides(PrimitiveSocketKind.WallEdge, frontBack: false);
                Top(PrimitiveSocketKind.WallEdge);
                Bottom(PrimitiveSocketKind.WallEdge);
                Add("DoorFront", PrimitiveSocketKind.DoorFrame, new(0f, yMin, -hz), -SN.Vector3.UnitZ);
                Add("DoorBack", PrimitiveSocketKind.DoorFrame, new(0f, yMin, hz), SN.Vector3.UnitZ);
                break;
            case PrimitiveShape.Stairs:
                Sides(PrimitiveSocketKind.StairConnect, backY: yMax);
                Bottom(PrimitiveSocketKind.FloorEdge);
                break;
            case PrimitiveShape.Slope:
                Sides(PrimitiveSocketKind.RoofEdge, backY: yMax);
                Bottom(PrimitiveSocketKind.RoofEdge);
                break;
            case PrimitiveShape.Sphere:
            {
                float d = MathF.Min(sx, MathF.Min(sy, sz)) * 0.5f;
                hx = hz = d;
                yMax = yMid + d;
                Sides(PrimitiveSocketKind.Generic);
                Top(PrimitiveSocketKind.Generic);
                Add("Bottom", PrimitiveSocketKind.Generic, new(0f, yMid - d, 0f), -SN.Vector3.UnitY);
                break;
            }
            case PrimitiveShape.Cone:
                hx = hz = MathF.Min(hx, hz);
                Sides(PrimitiveSocketKind.Generic);
                Bottom(PrimitiveSocketKind.Generic);
                break;
            default:
                Sides(PrimitiveSocketKind.Generic);
                Top(PrimitiveSocketKind.Generic);
                Bottom(PrimitiveSocketKind.Generic);
                break;
        }
        return list;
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
        Sockets ??= new();
        Sockets.RemoveAll(s => s == null);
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
            Faces = new FacePaint[6],
            Sockets = Sockets.Select(s => s.Clone()).ToList()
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

    /// <summary>Raised whenever a library is saved or <see cref="NotifyChanged"/> is invoked.</summary>
    public static event Action<PrimitiveLibrary>? LibraryChanged;

    public int Version { get; set; } = 1;
    public List<PrimitiveDefinition> Primitives { get; set; } = new();
    /// <summary>Shared project-wide list of texture paths available in the Primitive Painter palette.</summary>
    public List<string> TexturePaths { get; set; } = new();

    /// <summary>Monotonically increasing revision bumped on every save / <see cref="NotifyChanged"/>.</summary>
    [JsonIgnore]
    public int Revision { get; private set; }

    /// <summary>Bump <see cref="Revision"/> and notify open scenes &amp; runtime builders of edits.</summary>
    public void NotifyChanged()
    {
        Revision++;
        LibraryChanged?.Invoke(this);
    }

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
        if (!string.IsNullOrEmpty(path))
        {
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
        NotifyChanged();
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
