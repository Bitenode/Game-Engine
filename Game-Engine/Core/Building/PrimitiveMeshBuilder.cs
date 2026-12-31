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
/// Lightweight metadata tag attached to instantiated primitives and structures so
/// live library edits can sync meshes/materials in-place and runtime builds can identify blocks.
/// </summary>
[ComponentCategory("Building")]
public sealed class PrimitiveInstanceTag : Behavior
{
    [Persist] public string PrimitiveId { get; set; } = "";
    [Persist] public string StructureBlueprintPath { get; set; } = "";
    [Persist] public string PlacementId { get; set; } = "";
    /// <summary>Embedded blueprint used to rebuild merged structures that have no <c>.structure.json</c> on disk.</summary>
    [Persist, HideInInspector] public string StructureBlueprintJson { get; set; } = "";
    [HideInInspector] public int LibraryRevision { get; set; }
}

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
            SN.Vector3 normal, FacePaint paint, in SN.Matrix4x4 xform)
        {
            var wa = SN.Vector3.Transform(a, xform);
            var wb = SN.Vector3.Transform(b, xform);
            var wc = SN.Vector3.Transform(c, xform);
            var wd = SN.Vector3.Transform(d, xform);
            var wn = SN.Vector3.Normalize(SN.Vector3.TransformNormal(normal, xform));

            int i = Positions.Count;
            Positions.Add(wa); Positions.Add(wb); Positions.Add(wc); Positions.Add(wd);
            Normals.Add(wn); Normals.Add(wn); Normals.Add(wn); Normals.Add(wn);
            UVs.Add(TransformFaceUv(0f, 1f, paint));
            UVs.Add(TransformFaceUv(1f, 1f, paint));
            UVs.Add(TransformFaceUv(1f, 0f, paint));
            UVs.Add(TransformFaceUv(0f, 0f, paint));
            Indices.Add(i); Indices.Add(i + 1); Indices.Add(i + 2);
            Indices.Add(i); Indices.Add(i + 2); Indices.Add(i + 3);
        }

        public void AddTri(SN.Vector3 a, SN.Vector3 b, SN.Vector3 c,
            SN.Vector2 ua, SN.Vector2 ub, SN.Vector2 uc,
            SN.Vector3 normal, FacePaint paint, in SN.Matrix4x4 xform)
        {
            var wa = SN.Vector3.Transform(a, xform);
            var wb = SN.Vector3.Transform(b, xform);
            var wc = SN.Vector3.Transform(c, xform);
            var wn = SN.Vector3.Normalize(SN.Vector3.TransformNormal(normal, xform));

            int i = Positions.Count;
            Positions.Add(wa); Positions.Add(wb); Positions.Add(wc);
            Normals.Add(wn); Normals.Add(wn); Normals.Add(wn);
            UVs.Add(TransformFaceUv(ua.X, ua.Y, paint));
            UVs.Add(TransformFaceUv(ub.X, ub.Y, paint));
            UVs.Add(TransformFaceUv(uc.X, uc.Y, paint));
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

    /// <summary>Transform normalized [0..1] face UV by rotation around (0.5, 0.5), then tiling and offset.</summary>
    public static SN.Vector2 TransformFaceUv(float u, float v, FacePaint paint)
    {
        float du = u - 0.5f;
        float dv = v - 0.5f;
        if (MathF.Abs(paint.UvRotationDeg) > 1e-4f)
        {
            float rad = paint.UvRotationDeg * (MathF.PI / 180f);
            float cos = MathF.Cos(rad);
            float sin = MathF.Sin(rad);
            float ru = du * cos - dv * sin;
            float rv = du * sin + dv * cos;
            du = ru;
            dv = rv;
        }
        float tu = (du + 0.5f) * paint.TileU + paint.OffsetU;
        float tv = (dv + 0.5f) * paint.TileV + paint.OffsetV;
        return new SN.Vector2(tu, tv);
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
        go.AddBehavior(new PrimitiveInstanceTag { PrimitiveId = def.Id });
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
        string? projectRootOverride = null,
        string? structureBlueprintPath = null)
    {
        bool merge = mergeOverride ?? bp.MergeByMaterial;
        float gs = MathF.Max(0.1f, bp.GridSize);
        string rootName = string.IsNullOrWhiteSpace(bp.Name) ? "Structure" : bp.Name.Trim();
        var root = new GameObject(rootName);
        var tag = new PrimitiveInstanceTag
        {
            StructureBlueprintPath = structureBlueprintPath?.Trim() ?? "",
            LibraryRevision = library.Revision
        };
        if (merge && bp.Blocks.Count > 0)
        {
            var snapshot = bp.Clone();
            snapshot.MergeByMaterial = true;
            tag.StructureBlueprintJson = System.Text.Json.JsonSerializer.Serialize(snapshot);
        }
        root.AddBehavior(tag);

        PopulateStructure(root, bp, library, merge, gs, projectRootOverride);
        return root;
    }

    static void PopulateStructure(GameObject root, StructureBlueprint bp, PrimitiveLibrary library, bool merge, float gs, string? projectRootOverride)
    {
        if (bp.Blocks.Count == 0)
            return;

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
            return;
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
        try
        {
            return WritePrefab(go, customRelPath, projectRootOverride);
        }
        finally
        {
            // Tear down temporary detached build GO so its colliders never remain in static Collider registries.
            if (go.Parent == null && !SceneService.Root.Contains(go))
                SceneService.DestroyDetached(go);
        }
    }

    static (Prefab Prefab, string RelPath, string AbsPath) WritePrefab(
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

    /// <summary>
    /// Computes a clean socket-to-socket snap transform between a block being placed and an existing block,
    /// supporting arbitrary 3D / planet-aligned orientations.
    /// </summary>
    public static bool TryComputeSocketSnap(
        PrimitiveDefinition placingDef,
        int yawQuarterTurns,
        SN.Vector3 targetPos,
        SN.Quaternion targetRot,
        PrimitiveDefinition existingDef,
        SN.Vector3 existingPos,
        SN.Quaternion existingRot,
        float maxSnapDistance,
        out SN.Vector3 snappedPos,
        out SN.Quaternion snappedRot)
        => TryComputeSocketSnap(placingDef, yawQuarterTurns, targetPos, targetRot, existingDef, existingPos, existingRot,
            maxSnapDistance, null, out snappedPos, out snappedRot);

    /// <param name="accept">Optional filter on candidate positions (e.g. reject occupied cells).</param>
    internal static bool TryComputeSocketSnap(
        PrimitiveDefinition placingDef,
        int yawQuarterTurns,
        SN.Vector3 targetPos,
        SN.Quaternion targetRot,
        PrimitiveDefinition existingDef,
        SN.Vector3 existingPos,
        SN.Quaternion existingRot,
        float maxSnapDistance,
        Func<SN.Vector3, SN.Quaternion, bool>? accept,
        out SN.Vector3 snappedPos,
        out SN.Quaternion snappedRot)
    {
        snappedPos = targetPos;
        snappedRot = targetRot;
        if (placingDef == null || existingDef == null || maxSnapDistance <= 0f)
            return false;

        var existingSockets = existingDef.GetEffectiveSockets();
        var placingSockets = placingDef.GetEffectiveSockets();
        if (existingSockets.Count == 0 || placingSockets.Count == 0)
            return false;

        var eRot = existingRot.LengthSquared() > 1e-12f ? SN.Quaternion.Normalize(existingRot) : SN.Quaternion.Identity;
        float yawRad = (yawQuarterTurns & 3) * (MathF.PI * 0.5f);
        var localYaw = SN.Quaternion.CreateFromAxisAngle(SN.Vector3.UnitY, yawRad);
        // Apply local yaw first, then align to existing block's world/planet frame.
        var candRot = SN.Quaternion.Normalize(SN.Quaternion.Concatenate(localYaw, eRot));

        bool found = false;
        float bestDistSq = maxSnapDistance * maxSnapDistance;
        SN.Vector3 bestPos = targetPos;

        var pOffsets = new SN.Vector3[placingSockets.Count];
        var pNorms = new SN.Vector3[placingSockets.Count];
        for (int pi = 0; pi < placingSockets.Count; pi++)
        {
            var ps = placingSockets[pi];
            if (ps == null) continue;
            pOffsets[pi] = SN.Vector3.Transform(ps.LocalPosition, candRot);
            pNorms[pi] = PlanetSurfaceFrame.NormalizeOr(SN.Vector3.Transform(ps.LocalNormal, candRot), SN.Vector3.Zero);
        }

        for (int ei = 0; ei < existingSockets.Count; ei++)
        {
            var es = existingSockets[ei];
            if (es == null) continue;
            var esWorldPos = existingPos + SN.Vector3.Transform(es.LocalPosition, eRot);
            var esNormRaw = SN.Vector3.Transform(es.LocalNormal, eRot);
            if (esNormRaw.LengthSquared() <= 1e-8f) continue;
            var esWorldNorm = SN.Vector3.Normalize(esNormRaw);

            for (int pi = 0; pi < placingSockets.Count; pi++)
            {
                var ps = placingSockets[pi];
                if (ps == null || !PrimitiveSocket.AreKindsCompatible(es.Kind, ps.Kind))
                    continue;

                // Mating sockets must face directly opposite each other.
                if (SN.Vector3.Dot(esWorldNorm, pNorms[pi]) > -0.85f)
                    continue;

                var candPos = esWorldPos - pOffsets[pi];
                float distSq = SN.Vector3.DistanceSquared(targetPos, candPos);
                if (distSq <= bestDistSq && (accept == null || accept(candPos, candRot)))
                {
                    bestDistSq = distSq;
                    bestPos = candPos;
                    found = true;
                }
            }
        }

        if (!found)
            return false;

        snappedPos = bestPos;
        snappedRot = candRot;
        return true;
    }

    /// <summary>
    /// Rebuilds meshes, materials, and colliders in-place for every active scene <see cref="GameObject"/>
    /// tagged with a <see cref="PrimitiveInstanceTag"/> whose <see cref="PrimitiveInstanceTag.PrimitiveId"/>
    /// exists in <paramref name="library"/>. Returns the number of updated objects.
    /// </summary>
    public static int SyncLibraryToScene(PrimitiveLibrary library, string? projectRootOverride = null)
    {
        if (library == null) return 0;
        int updated = 0;
        var roots = SceneService.Root.ToArray();
        for (int i = 0; i < roots.Length; i++)
            SyncSubtreeRecursive(roots[i], library, projectRootOverride, ref updated);

        if (updated > 0)
            SceneService.NotifyChanged();
        return updated;
    }

    static void SyncSubtreeRecursive(GameObject go, PrimitiveLibrary library, string? projectRootOverride, ref int updated)
    {
        var tag = go.GetComponent<PrimitiveInstanceTag>();
        if (tag != null && !string.IsNullOrWhiteSpace(tag.PrimitiveId))
        {
            var def = library.FindById(tag.PrimitiveId);
            if (def != null)
            {
                RebuildPrimitiveInPlace(go, def, tag, library.Revision, projectRootOverride);
                updated++;
            }
        }
        else if (tag != null && RebuildStructureInPlace(go, tag, library, projectRootOverride))
        {
            updated++;
            return;
        }

        var children = go.Children.ToArray();
        for (int i = 0; i < children.Length; i++)
            SyncSubtreeRecursive(children[i], library, projectRootOverride, ref updated);
    }

    static bool RebuildStructureInPlace(GameObject go, PrimitiveInstanceTag tag, PrimitiveLibrary library, string? projectRootOverride)
    {
        StructureBlueprint? bp = null;
        bool embedded = !string.IsNullOrWhiteSpace(tag.StructureBlueprintJson);
        try
        {
            if (!string.IsNullOrWhiteSpace(tag.StructureBlueprintPath))
            {
                string abs = PrimitiveLibrary.ResolveAbsolutePath(tag.StructureBlueprintPath, projectRootOverride);
                if (File.Exists(abs)) bp = StructureBlueprint.LoadFromFile(abs);
            }
            if (bp == null && embedded)
                bp = System.Text.Json.JsonSerializer.Deserialize<StructureBlueprint>(tag.StructureBlueprintJson);
        }
        catch (Exception ex)
        {
            Log.Warning($"[PrimitiveMeshBuilder] Could not read blueprint for '{go.Name}': {ex.Message}");
            return false;
        }
        if (bp?.Blocks == null || bp.Blocks.Count == 0) return false;

        // Unmerged structures keep individually tagged children, which sync on their own.
        bool hasTaggedChildren = go.Children.Any(c => c.GetComponent<PrimitiveInstanceTag>() != null);
        if (hasTaggedChildren && (string.IsNullOrWhiteSpace(tag.StructureBlueprintPath) || !bp.MergeByMaterial))
            return false;
        if (!bp.Blocks.Any(b => library.FindById(b.PrimitiveId) != null))
            return false;

        StripGeneratedComponents(go);
        foreach (var child in go.Children.ToArray())
        {
            string n = child.Name ?? "";
            if (n == "Door_PassThrough" || n.StartsWith("Trigger_", StringComparison.Ordinal)
                || child.GetComponent<PrimitiveInstanceTag>() != null)
            {
                child.RemoveFromParent();
                SceneService.DestroyDetached(child);
            }
        }
        PopulateStructure(go, bp, library, embedded || bp.MergeByMaterial, MathF.Max(0.1f, bp.GridSize), projectRootOverride);
        tag.LibraryRevision = library.Revision;
        return true;
    }

    static void StripGeneratedComponents(GameObject go)
    {
        var toRemove = new List<Behavior>();
        for (int i = 0; i < go.Behaviors.Count; i++)
        {
            var b = go.Behaviors[i];
            if (b is MeshFilter or MeshRenderer or Collider)
                toRemove.Add(b);
        }
        for (int i = 0; i < toRemove.Count; i++)
            go.RemoveBehavior(toRemove[i]);
    }

    static void RebuildPrimitiveInPlace(GameObject go, PrimitiveDefinition def, PrimitiveInstanceTag tag, int revision, string? projectRootOverride)
    {
        def.EnsureSixFaces();
        StripGeneratedComponents(go);

        var buckets = new Dictionary<string, SubMeshAccum>(StringComparer.Ordinal);
        AppendPrimitiveGeometry(buckets, def, SN.Matrix4x4.Identity, gridScale: 1f);
        AttachSubMeshes(go, buckets, projectRootOverride);
        AttachCollider(go, def, gridScale: 1f);
        tag.LibraryRevision = revision;
    }

    static Material CreateMaterialForPaint(FacePaint paint, string? projectRootOverride)
    {
        Color col = Colors.White;
        if (!string.IsNullOrWhiteSpace(paint.TintHex) && Color.TryParse(paint.TintHex, out var parsed))
            col = parsed;

        Color emCol = Colors.Black;
        if (!string.IsNullOrWhiteSpace(paint.EmissiveHex) && Color.TryParse(paint.EmissiveHex, out var parsedEm))
            emCol = parsedEm;

        var mat = new Material
        {
            Name = string.IsNullOrWhiteSpace(paint.TexturePath)
                ? $"Prim_{paint.TintHex}"
                : Path.GetFileNameWithoutExtension(paint.TexturePath),
            BaseColor = col,
            Roughness = Math.Clamp(paint.Roughness, 0.02f, 1f),
            Metallic = Math.Clamp(paint.Metallic, 0f, 1f),
            Transparent = paint.Transparent,
            EmissiveColor = emCol,
            EmissiveIntensity = MathF.Max(0f, paint.EmissiveIntensity),
            NormalStrength = 1f
        };

        TryAttachTextureSlot(mat, paint.TexturePath, "Albedo", projectRootOverride);
        TryAttachTextureSlot(mat, paint.NormalPath, "Normal", projectRootOverride);
        TryAttachTextureSlot(mat, paint.RoughnessPath, "Roughness", projectRootOverride);
        bool hasEmissiveTex = TryAttachTextureSlot(mat, paint.EmissivePath, "Emissive", projectRootOverride);

        // Emissive color multiplies the glow: with the default black, fall back to white for a map
        // or to the face tint when only the intensity was raised.
        if (mat.EmissiveColor.R == 0 && mat.EmissiveColor.G == 0 && mat.EmissiveColor.B == 0)
        {
            if (hasEmissiveTex) mat.EmissiveColor = Colors.White;
            else if (mat.EmissiveIntensity > 0f) mat.EmissiveColor = Color.FromRgb(col.R, col.G, col.B);
        }

        return mat;
    }

    static bool TryAttachTextureSlot(Material mat, string? path, string usage, string? projectRootOverride)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string abs = PrimitiveLibrary.ResolveAbsolutePath(path, projectRootOverride);
        if (!File.Exists(abs)) return false;
        try
        {
            var tex = Texture2D.FromFile(abs);
            string rel = PrimitiveLibrary.NormalizeToProjectRelative(path, projectRootOverride);
            mat.Textures.Add(new RuntimeTexSlot
            {
                Texture = tex,
                Usage = usage,
                FaceMask = -1,
                SourcePath = rel
            });
            return true;
        }
        catch
        {
            return false;
        }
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
            SN.Vector3.UnitY, fTop, in xform);

        // Bottom (-Y)
        var fBot = def.GetFace(PrimitiveFace.Bottom);
        Bucket(buckets, fBot).AddQuad(
            new(x0, y0, z1), new(x1, y0, z1), new(x1, y0, z0), new(x0, y0, z0),
            -SN.Vector3.UnitY, fBot, in xform);

        // Front (-Z)
        var fFront = def.GetFace(PrimitiveFace.Front);
        Bucket(buckets, fFront).AddQuad(
            new(x1, y0, z0), new(x0, y0, z0), new(x0, y1, z0), new(x1, y1, z0),
            -SN.Vector3.UnitZ, fFront, in xform);

        // Back (+Z)
        var fBack = def.GetFace(PrimitiveFace.Back);
        Bucket(buckets, fBack).AddQuad(
            new(x0, y0, z1), new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1),
            SN.Vector3.UnitZ, fBack, in xform);

        // Left (-X)
        var fLeft = def.GetFace(PrimitiveFace.Left);
        Bucket(buckets, fLeft).AddQuad(
            new(x0, y0, z0), new(x0, y0, z1), new(x0, y1, z1), new(x0, y1, z0),
            -SN.Vector3.UnitX, fLeft, in xform);

        // Right (+X)
        var fRight = def.GetFace(PrimitiveFace.Right);
        Bucket(buckets, fRight).AddQuad(
            new(x1, y0, z1), new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1),
            SN.Vector3.UnitX, fRight, in xform);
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
            slopeN, fTop, in xform);

        // Bottom (-Y)
        var fBot = def.GetFace(PrimitiveFace.Bottom);
        Bucket(buckets, fBot).AddQuad(
            new(x0, y0, z1), new(x1, y0, z1), new(x1, y0, z0), new(x0, y0, z0),
            -SN.Vector3.UnitY, fBot, in xform);

        // Back vertical wall (+Z)
        var fBack = def.GetFace(PrimitiveFace.Back);
        Bucket(buckets, fBack).AddQuad(
            new(x0, y0, z1), new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1),
            SN.Vector3.UnitZ, fBack, in xform);

        // Left triangle (-X)
        var fLeft = def.GetFace(PrimitiveFace.Left);
        Bucket(buckets, fLeft).AddTri(
            new(x0, y0, z0), new(x0, y0, z1), new(x0, y1, z1),
            new(0f, 1f), new(1f, 1f), new(1f, 0f),
            -SN.Vector3.UnitX, fLeft, in xform);

        // Right triangle (+X)
        var fRight = def.GetFace(PrimitiveFace.Right);
        Bucket(buckets, fRight).AddTri(
            new(x1, y0, z1), new(x1, y0, z0), new(x1, y1, z1),
            new(0f, 1f), new(1f, 1f), new(0f, 0f),
            SN.Vector3.UnitX, fRight, in xform);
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
            acc.UVs.Add(TransformFaceUv(uv.X, uv.Y, paint));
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
