#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Media;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Building;

/// <summary>
/// Procedural 3D mesh, material, collider, and <see cref="Prefab"/> builder for
/// <see cref="PrimitiveDefinition"/> blocks and <see cref="StructureBlueprint"/> buildings.
/// Groups faces by identical <see cref="FacePaint"/> so multi-textured blocks and merged
/// houses render cleanly with minimal draw calls and accurate auto-attached colliders.
/// </summary>
public static class PrimitiveMeshBuilder
{
    sealed class SubMeshAccum
    {
        public FacePaint Paint = new();
        public readonly List<SN.Vector3> Positions = new();
        public readonly List<SN.Vector3> Normals = new();
        public readonly List<SN.Vector2> UVs = new();
        public readonly List<int> Indices = new();

        public void AddQuad(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c, SN.Vector3 d,
            SN.Vector3 normal, float tileU, float tileV, in SN.Matrix4x4 xform)
        {
            var wa = SN.Vector3.Transform(a, xform);
            var wb = SN.Vector3.Transform(b, xform);
            var wc = SN.Vector3.Transform(c, xform);
            var wd = SN.Vector3.Transform(d, xform);
            var wn = SN.Vector3.Normalize(SN.Vector3.TransformNormal(normal, xform));

            int i = Positions.Count;
            Positions.Add(wa); Positions.Add(wb); Positions.Add(wc); Positions.Add(wd);
            Normals.Add(wn); Normals.Add(wn); Normals.Add(wn); Normals.Add(wn);
            UVs.Add(new SN.Vector2(0, tileV));
            UVs.Add(new SN.Vector2(tileU, tileV));
            UVs.Add(new SN.Vector2(tileU, 0));
            UVs.Add(new SN.Vector2(0, 0));
            Indices.Add(i); Indices.Add(i + 1); Indices.Add(i + 2);
            Indices.Add(i); Indices.Add(i + 2); Indices.Add(i + 3);
        }

        public void AddTri(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c,
            SN.Vector2 ua, SN.Vector2 ub, SN.Vector2 uc,
            SN.Vector3 normal, in SN.Matrix4x4 xform)
        {
            var wa = SN.Vector3.Transform(a, xform);
            var wb = SN.Vector3.Transform(b, xform);
            var wc = SN.Vector3.Transform(c, xform);
            var wn = SN.Vector3.Normalize(SN.Vector3.TransformNormal(normal, xform));

            int i = Positions.Count;
            Positions.Add(wa); Positions.Add(wb); Positions.Add(wc);
            Normals.Add(wn); Normals.Add(wn); Normals.Add(wn);
            UVs.Add(ua); UVs.Add(ub); UVs.Add(uc);
            Indices.Add(i); Indices.Add(i + 1); Indices.Add(i + 2);
        }

        public Mesh ToMesh()
        {
            var tris = Indices.ToArray();
            return new Mesh(Positions.ToArray(), Array.Empty<int>(), tris)
            {
                Normals = Normals.ToArray(),
                UVs = UVs.ToArray(),
                Kind = MeshKind.Generic
            };
        }
    }

    /// <summary>Build a ready-to-use <see cref="GameObject"/> for one painted primitive with automatic colliders.</summary>
    public static GameObject BuildPrimitiveGameObject(PrimitiveDefinition def, string? instanceName = null, string? projectRootOverride = null)
    {
        def.EnsureSixFaces();
        string name = string.IsNullOrWhiteSpace(instanceName) ? def.Name : instanceName.Trim();
        if (def.IsPassThrough && !name.Contains("door", StringComparison.OrdinalIgnoreCase))
            name += " (Door)";
        var go = new GameObject(name);

        var buckets = new Dictionary<string, SubMeshAccum>(StringComparer.Ordinal);
        AppendPrimitiveGeometry(buckets, def, SN.Matrix4x4.Identity, gridScale: 1f);

        AttachSubMeshes(go, buckets, projectRootOverride);
        AttachCollider(go, def, gridScale: 1f);
        return go;
    }

    /// <summary>
    /// Build a complete <see cref="GameObject"/> hierarchy for a <see cref="StructureBlueprint"/>.
    /// In merged mode, blocks sharing the same paint merge into single draw-call meshes while
    /// keeping solid colliders (and separate pass-through nodes for doorways).
    /// </summary>
    public static GameObject BuildStructureGameObject(
        StructureBlueprint bp,
        PrimitiveLibrary library,
        bool? mergeOverride = null,
        string? projectRootOverride = null)
    {
        bool merge = mergeOverride ?? bp.MergeByMaterial;
        float gs = MathF.Max(0.1f, bp.GridSize);
        string rootName = string.IsNullOrWhiteSpace(bp.Name) ? "Structure" : bp.Name.Trim();
        var root = new GameObject(rootName);

        if (bp.Blocks.Count == 0)
            return root;

        // Center horizontally around X/Z centroid and keep base sitting cleanly on Y = 0!
        int minX = bp.Blocks.Min(b => b.X);
        int maxX = bp.Blocks.Max(b => b.X);
        int minY = bp.Blocks.Min(b => b.Y);
        int minZ = bp.Blocks.Min(b => b.Z);
        int maxZ = bp.Blocks.Max(b => b.Z);
        float centerX = (minX + maxX) * 0.5f;
        float centerZ = (minZ + maxZ) * 0.5f;

        if (!merge)
        {
            for (int i = 0; i < bp.Blocks.Count; i++)
            {
                var blk = bp.Blocks[i];
                var def = library.FindById(blk.PrimitiveId);
                if (def == null) continue;
                var child = BuildPrimitiveGameObject(def, $"{def.Name}_{i}", projectRootOverride);
                float lx = (blk.X - centerX) * gs;
                float ly = (blk.Y - minY + 0.5f) * gs;
                float lz = (blk.Z - centerZ) * gs;
                child.Transform.Position = new Vector3(lx, ly, lz);
                child.Transform.Rotation = new Vector3(0, (blk.YawSteps & 3) * 90f, 0);
                child.Transform.Scale = new Vector3(gs, gs, gs);
                root.AddChild(child);
            }
            return root;
        }

        // Merged mode: separate solid geometry from pass-through ("Door") geometry so colliders stay exact.
        var solidBuckets = new Dictionary<string, SubMeshAccum>(StringComparer.Ordinal);
        var passThroughBuckets = new Dictionary<string, SubMeshAccum>(StringComparer.Ordinal);
        var triggerBlocks = new List<(PrimitiveDefinition Def, SN.Vector3 Pos, float YawDeg)>();

        for (int i = 0; i < bp.Blocks.Count; i++)
        {
            var blk = bp.Blocks[i];
            var def = library.FindById(blk.PrimitiveId);
            if (def == null) continue;

            float lx = (blk.X - centerX) * gs;
            float ly = (blk.Y - minY + 0.5f) * gs;
            float lz = (blk.Z - centerZ) * gs;
            float yawDeg = (blk.YawSteps & 3) * 90f;
            float yawRad = yawDeg * (MathF.PI / 180f);
            var xform = SN.Matrix4x4.CreateRotationY(yawRad) * SN.Matrix4x4.CreateTranslation(lx, ly, lz);

            bool passThrough = def.IsPassThrough || def.Collider == PrimitiveColliderKind.None || def.Collider == PrimitiveColliderKind.Trigger;
            AppendPrimitiveGeometry(passThrough ? passThroughBuckets : solidBuckets, def, xform, gs);

            if (def.Collider == PrimitiveColliderKind.Trigger)
                triggerBlocks.Add((def, new SN.Vector3(lx, ly, lz), yawDeg));
        }

        if (solidBuckets.Count > 0)
        {
            AttachSubMeshes(root, solidBuckets, projectRootOverride);
            root.AddBehavior<MeshCollider>();
        }

        if (passThroughBuckets.Count > 0)
        {
            var doorNode = new GameObject("Door_PassThrough");
            AttachSubMeshes(doorNode, passThroughBuckets, projectRootOverride);
            root.AddChild(doorNode);
        }

        for (int i = 0; i < triggerBlocks.Count; i++)
        {
            var tb = triggerBlocks[i];
            var trigGo = new GameObject($"Trigger_{tb.Def.Name}_{i}");
            trigGo.Transform.Position = new Vector3(tb.Pos.X, tb.Pos.Y, tb.Pos.Z);
            trigGo.Transform.Rotation = new Vector3(0, tb.YawDeg, 0);
            trigGo.AddBehavior(new BoxCollider
            {
                Size = new Vector3(tb.Def.SizeX * gs, tb.Def.SizeY * gs, tb.Def.SizeZ * gs),
                IsTrigger = true
            });
            root.AddChild(trigGo);
        }

        return root;
    }

    /// <summary>Export a built <see cref="StructureBlueprint"/> as a reusable <c>.prefab</c> file on disk.</summary>
    public static (Prefab Prefab, string RelPath, string AbsPath) ExportStructureToPrefab(
        StructureBlueprint bp,
        PrimitiveLibrary library,
        string? customRelPath = null,
        bool? mergeOverride = null,
        string? projectRootOverride = null)
    {
        var go = BuildStructureGameObject(bp, library, mergeOverride, projectRootOverride);
        return SaveGameObjectAsPrefab(go, customRelPath, projectRootOverride);
    }

    /// <summary>Export a single painted <see cref="PrimitiveDefinition"/> as a reusable <c>.prefab</c> file on disk.</summary>
    public static (Prefab Prefab, string RelPath, string AbsPath) ExportPrimitiveToPrefab(
        PrimitiveDefinition def,
        string? customRelPath = null,
        string? projectRootOverride = null)
    {
        var go = BuildPrimitiveGameObject(def, def.Name, projectRootOverride);
        return SaveGameObjectAsPrefab(go, customRelPath, projectRootOverride);
    }

    static (Prefab Prefab, string RelPath, string AbsPath) SaveGameObjectAsPrefab(
        GameObject go, string? customRelPath, string? projectRootOverride)
    {
        string root = projectRootOverride ?? ProjectService.Current?.RootPath ?? Directory.GetCurrentDirectory();
        string safeName = SanitizeName(go.Name);
        string relPath = string.IsNullOrWhiteSpace(customRelPath)
            ? $"Assets/Prefabs/{safeName}.prefab"
            : customRelPath.Trim().Replace('\\', '/');
        if (!relPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            relPath += ".prefab";

        string absPath = Path.IsPathRooted(relPath)
            ? relPath
            : Path.GetFullPath(Path.Combine(root, relPath));
        string? dir = Path.GetDirectoryName(absPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (Path.IsPathRooted(relPath))
        {
            try
            {
                string r = Path.GetRelativePath(root, absPath);
                if (!r.StartsWith("..", StringComparison.Ordinal))
                    relPath = r.Replace('\\', '/');
            }
            catch { }
        }

        // Write directly to absPath so tests with custom projectRootOverride work even when ProjectService.Current is null.
        var prefab = Prefab.CreateFrom(go, projectRootOverride != null ? absPath : relPath);
        prefab.Save();
        // Tear down temporary detached build GO so its colliders never remain in static Collider registries.
        if (go.Parent == null && !SceneService.Root.Contains(go))
            SceneService.DestroyDetached(go);
        return (prefab, relPath, absPath);
    }

    static void AttachSubMeshes(GameObject go, Dictionary<string, SubMeshAccum> buckets, string? projectRootOverride)
    {
        foreach (var accum in buckets.Values)
        {
            if (accum.Positions.Count == 0 || accum.Indices.Count == 0) continue;
            go.AddBehavior(new MeshFilter { Mesh = accum.ToMesh() });
            go.AddBehavior(new MeshRenderer { Material = CreateMaterialForPaint(accum.Paint, projectRootOverride) });
        }
    }

    static void AttachCollider(GameObject go, PrimitiveDefinition def, float gridScale)
    {
        if (def.IsPassThrough || def.Collider == PrimitiveColliderKind.None)
            return;

        float sx = MathF.Max(0.05f, def.SizeX) * gridScale;
        float sy = MathF.Max(0.05f, def.SizeY) * gridScale;
        float sz = MathF.Max(0.05f, def.SizeZ) * gridScale;

        switch (def.Collider)
        {
            case PrimitiveColliderKind.Box:
            case PrimitiveColliderKind.Trigger:
                go.AddBehavior(new BoxCollider
                {
                    Center = new Vector3(0, (sy - gridScale) * 0.5f, 0),
                    Size = new Vector3(sx, sy, sz),
                    IsTrigger = def.Collider == PrimitiveColliderKind.Trigger
                });
                break;
            case PrimitiveColliderKind.Mesh:
                go.AddBehavior<MeshCollider>();
                break;
        }
    }

    static Material CreateMaterialForPaint(FacePaint paint, string? projectRootOverride)
    {
        Color col = Colors.White;
        if (!string.IsNullOrWhiteSpace(paint.TintHex) && Color.TryParse(paint.TintHex, out var parsed))
            col = parsed;

        var mat = new Material
        {
            Name = string.IsNullOrWhiteSpace(paint.TexturePath)
                ? $"Prim_{paint.TintHex}"
                : Path.GetFileNameWithoutExtension(paint.TexturePath),
            BaseColor = col,
            Roughness = Math.Clamp(paint.Roughness, 0.02f, 1f),
            Metallic = Math.Clamp(paint.Metallic, 0f, 1f),
            Transparent = paint.Transparent
        };

        if (!string.IsNullOrWhiteSpace(paint.TexturePath))
        {
            string abs = PrimitiveLibrary.ResolveAbsolutePath(paint.TexturePath, projectRootOverride);
            if (File.Exists(abs))
            {
                try
                {
                    var tex = Texture2D.FromFile(abs);
                    string rel = PrimitiveLibrary.NormalizeToProjectRelative(paint.TexturePath, projectRootOverride);
                    mat.Textures.Add(new RuntimeTexSlot
                    {
                        Texture = tex,
                        Usage = "Albedo",
                        FaceMask = -1,
                        SourcePath = rel
                    });
                }
                catch { /* keep tint color fallback */ }
            }
        }
        return mat;
    }

    static SubMeshAccum Bucket(Dictionary<string, SubMeshAccum> map, FacePaint paint)
    {
        string key = paint.MaterialKey();
        if (!map.TryGetValue(key, out var acc))
        {
            acc = new SubMeshAccum { Paint = paint.Clone() };
            map[key] = acc;
        }
        return acc;
    }

    static void AppendPrimitiveGeometry(
        Dictionary<string, SubMeshAccum> buckets,
        PrimitiveDefinition def,
        in SN.Matrix4x4 xform,
        float gridScale)
    {
        def.EnsureSixFaces();
        float sx = MathF.Max(0.05f, def.SizeX) * gridScale;
        float sy = MathF.Max(0.05f, def.SizeY) * gridScale;
        float sz = MathF.Max(0.05f, def.SizeZ) * gridScale;
        // Anchor bottom of every shape to y = -0.5 * gridScale (flush with block floor!).
        float yMin = -0.5f * gridScale;
        float yMax = yMin + sy;

        switch (def.Shape)
        {
            case PrimitiveShape.Slope:
                AppendSlope(buckets, def, sx, yMin, yMax, sz, in xform);
                break;
            case PrimitiveShape.Stairs:
                AppendStairs(buckets, def, sx, yMin, yMax, sz, in xform);
                break;
            case PrimitiveShape.Archway:
                AppendArchway(buckets, def, sx, yMin, yMax, sz, in xform);
                break;
            case PrimitiveShape.Cylinder:
                AppendEngineMesh(buckets, def.GetFace(PrimitiveFace.Top),
                    Mesh.CreateCylinder(20, MathF.Min(sx, sz) * 0.5f, sy, caps: true),
                    SN.Matrix4x4.CreateTranslation(0, (yMin + yMax) * 0.5f, 0) * xform);
                break;
            case PrimitiveShape.Sphere:
                AppendEngineMesh(buckets, def.GetFace(PrimitiveFace.Top),
                    Mesh.CreateUvSphere(20, 14, MathF.Min(sx, MathF.Min(sy, sz)) * 0.5f),
                    SN.Matrix4x4.CreateTranslation(0, (yMin + yMax) * 0.5f, 0) * xform);
                break;
            case PrimitiveShape.Cone:
                AppendEngineMesh(buckets, def.GetFace(PrimitiveFace.Top),
                    Mesh.CreateCone(20, MathF.Min(sx, sz) * 0.5f, sy, cap: true),
                    SN.Matrix4x4.CreateTranslation(0, (yMin + yMax) * 0.5f, 0) * xform);
                break;
            default:
                // Cube, Slab, Wall, Pillar all share 6-face box geometry with exact SizeX/Y/Z
                AppendBox(buckets, def, -sx * 0.5f, sx * 0.5f, yMin, yMax, -sz * 0.5f, sz * 0.5f, in xform);
                break;
        }
    }

    static void AppendBox(
        Dictionary<string, SubMeshAccum> buckets,
        PrimitiveDefinition def,
        float x0, float x1, float y0, float y1, float z0, float z1,
        in SN.Matrix4x4 xform)
    {
        // Top (+Y)
        var fTop = def.GetFace(PrimitiveFace.Top);
        Bucket(buckets, fTop).AddQuad(
            new(x0, y1, z0), new(x1, y1, z0), new(x1, y1, z1), new(x0, y1, z1),
            SN.Vector3.UnitY, fTop.TileU, fTop.TileV, in xform);

        // Bottom (-Y)
        var fBot = def.GetFace(PrimitiveFace.Bottom);
        Bucket(buckets, fBot).AddQuad(
            new(x0, y0, z1), new(x1, y0, z1), new(x1, y0, z0), new(x0, y0, z0),
            -SN.Vector3.UnitY, fBot.TileU, fBot.TileV, in xform);

        // Front (-Z)
        var fFront = def.GetFace(PrimitiveFace.Front);
        Bucket(buckets, fFront).AddQuad(
            new(x1, y0, z0), new(x0, y0, z0), new(x0, y1, z0), new(x1, y1, z0),
            -SN.Vector3.UnitZ, fFront.TileU, fFront.TileV, in xform);

        // Back (+Z)
        var fBack = def.GetFace(PrimitiveFace.Back);
        Bucket(buckets, fBack).AddQuad(
            new(x0, y0, z1), new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1),
            SN.Vector3.UnitZ, fBack.TileU, fBack.TileV, in xform);

        // Left (-X)
        var fLeft = def.GetFace(PrimitiveFace.Left);
        Bucket(buckets, fLeft).AddQuad(
            new(x0, y0, z0), new(x0, y0, z1), new(x0, y1, z1), new(x0, y1, z0),
            -SN.Vector3.UnitX, fLeft.TileU, fLeft.TileV, in xform);

        // Right (+X)
        var fRight = def.GetFace(PrimitiveFace.Right);
        Bucket(buckets, fRight).AddQuad(
            new(x1, y0, z1), new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1),
            SN.Vector3.UnitX, fRight.TileU, fRight.TileV, in xform);
    }

    static void AppendSlope(
        Dictionary<string, SubMeshAccum> buckets,
        PrimitiveDefinition def,
        float sx, float y0, float y1, float sz,
        in SN.Matrix4x4 xform)
    {
        float x0 = -sx * 0.5f, x1 = sx * 0.5f;
        float z0 = -sz * 0.5f, z1 = sz * 0.5f;

        // Sloped top (rises from front z0 to back z1)
        var fTop = def.GetFace(PrimitiveFace.Top);
        var slopeN = SN.Vector3.Normalize(new SN.Vector3(0, sz, -(y1 - y0)));
        Bucket(buckets, fTop).AddQuad(
            new(x0, y0, z0), new(x1, y0, z0), new(x1, y1, z1), new(x0, y1, z1),
            slopeN, fTop.TileU, fTop.TileV, in xform);

        // Bottom (-Y)
        var fBot = def.GetFace(PrimitiveFace.Bottom);
        Bucket(buckets, fBot).AddQuad(
            new(x0, y0, z1), new(x1, y0, z1), new(x1, y0, z0), new(x0, y0, z0),
            -SN.Vector3.UnitY, fBot.TileU, fBot.TileV, in xform);

        // Back vertical wall (+Z)
        var fBack = def.GetFace(PrimitiveFace.Back);
        Bucket(buckets, fBack).AddQuad(
            new(x0, y0, z1), new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1),
            SN.Vector3.UnitZ, fBack.TileU, fBack.TileV, in xform);

        // Left triangle (-X)
        var fLeft = def.GetFace(PrimitiveFace.Left);
        Bucket(buckets, fLeft).AddTri(
            new(x0, y0, z0), new(x0, y0, z1), new(x0, y1, z1),
            new(0, fLeft.TileV), new(fLeft.TileU, fLeft.TileV), new(fLeft.TileU, 0),
            -SN.Vector3.UnitX, in xform);

        // Right triangle (+X)
        var fRight = def.GetFace(PrimitiveFace.Right);
        Bucket(buckets, fRight).AddTri(
            new(x1, y0, z1), new(x1, y0, z0), new(x1, y1, z1),
            new(0, fRight.TileV), new(fRight.TileU, fRight.TileV), new(0, 0),
            SN.Vector3.UnitX, in xform);
    }

    static void AppendStairs(
        Dictionary<string, SubMeshAccum> buckets,
        PrimitiveDefinition def,
        float sx, float y0, float y1, float sz,
        in SN.Matrix4x4 xform)
    {
        const int steps = 4;
        float x0 = -sx * 0.5f, x1 = sx * 0.5f;
        float z0 = -sz * 0.5f;
        float stepH = (y1 - y0) / steps;
        float stepD = sz / steps;
        for (int s = 0; s < steps; s++)
        {
            float sy0 = y0;
            float sy1 = y0 + stepH * (s + 1);
            float sz0 = z0 + stepD * s;
            float sz1 = sz0 + stepD;
            AppendBox(buckets, def, x0, x1, sy0, sy1, sz0, sz1, in xform);
        }
    }

    static void AppendArchway(
        Dictionary<string, SubMeshAccum> buckets,
        PrimitiveDefinition def,
        float sx, float y0, float y1, float sz,
        in SN.Matrix4x4 xform)
    {
        float x0 = -sx * 0.5f, x1 = sx * 0.5f;
        float z0 = -sz * 0.5f, z1 = sz * 0.5f;
        float postW = sx * 0.22f;
        float lintelH = (y1 - y0) * 0.22f;
        // Left post
        AppendBox(buckets, def, x0, x0 + postW, y0, y1 - lintelH, z0, z1, in xform);
        // Right post
        AppendBox(buckets, def, x1 - postW, x1, y0, y1 - lintelH, z0, z1, in xform);
        // Top lintel
        AppendBox(buckets, def, x0, x1, y1 - lintelH, y1, z0, z1, in xform);
    }

    static void AppendEngineMesh(
        Dictionary<string, SubMeshAccum> buckets,
        FacePaint paint,
        Mesh mesh,
        in SN.Matrix4x4 xform)
    {
        var acc = Bucket(buckets, paint);
        var verts = mesh.Vertices;
        var norms = mesh.Normals;
        var uvs = mesh.UVs;
        var tris = mesh.TriIndices;
        if (verts == null || tris == null) return;

        int baseIdx = acc.Positions.Count;
        for (int i = 0; i < verts.Length; i++)
        {
            acc.Positions.Add(SN.Vector3.Transform(verts[i], xform));
            var n = (norms != null && i < norms.Length) ? norms[i] : SN.Vector3.UnitY;
            var wn = SN.Vector3.TransformNormal(n, xform);
            acc.Normals.Add(wn.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(wn) : SN.Vector3.UnitY);
            var uv = (uvs != null && i < uvs.Length) ? uvs[i] : SN.Vector2.Zero;
            acc.UVs.Add(new SN.Vector2(uv.X * paint.TileU, uv.Y * paint.TileV));
        }
        for (int i = 0; i < tris.Length; i++)
            acc.Indices.Add(baseIdx + tris[i]);
    }

    static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (string.IsNullOrWhiteSpace(name) ? "Structure" : name.Trim()).ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
        return new string(chars);
    }
}
