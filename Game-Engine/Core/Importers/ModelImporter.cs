using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SN = System.Numerics;
using Assimp;
using Game_Engine.Core;
using Game_Engine.Core.Component;

using CoreVec3 = Game_Engine.Core.Vector3;
using Avalonia.Media;

namespace Game_Engine.Core.Importers
{
    public static class ModelImporter
    {
        internal const PostProcessSteps DefaultPostProcessSteps =
            PostProcessSteps.Triangulate
            | PostProcessSteps.JoinIdenticalVertices
            | PostProcessSteps.GenerateSmoothNormals
            | PostProcessSteps.CalculateTangentSpace
            | PostProcessSteps.ImproveCacheLocality
            | PostProcessSteps.RemoveRedundantMaterials
            | PostProcessSteps.LimitBoneWeights;

        internal static readonly string DefaultImportFlagsKey = ((int)DefaultPostProcessSteps).ToString("X");

        /// <summary>
        /// Loads just the ordered mesh parts (DFS order matching <see cref="MeshFilter.ModelPartIndex"/>)
        /// for a model file, using the binary disk cache (<see cref="MeshImportCache"/>) when up to date
        /// so scene reloads skip Assimp completely.
        /// </summary>
        public static List<Mesh> LoadModelMeshParts(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentNullException(nameof(path));
            if (!File.Exists(path)) throw new FileNotFoundException("Model not found", path);

            var absModel = Path.GetFullPath(path);
            if (MeshImportCache.TryLoad(absModel, DefaultImportFlagsKey, out var cached))
                return cached;

            System.Diagnostics.Debug.WriteLine($"[MeshImportCache] MISS '{Path.GetFileName(absModel)}'; importing via Assimp.");
            var root = ImportModel(absModel);
            return CollectMeshesDepthFirst(root);
        }

        static List<Mesh> CollectMeshesDepthFirst(GameObject go)
        {
            var result = new List<Mesh>();
            void Walk(GameObject n)
            {
                foreach (var b in n.Behaviors)
                {
                    if (b is MeshFilter mf && mf.Mesh != null)
                        result.Add(mf.Mesh);
                }
                foreach (var c in n.Children)
                    Walk(c);
            }
            Walk(go);
            return result;
        }

        /// <summary>Holds mesh data for skinned meshes that need to be flattened to root level.</summary>
        private struct PendingSkinnedMesh
        {
            public Assimp.Mesh AiMesh;
            public Node AiNode;
            public Mesh Mesh;
            public bool HadNormals;
            public SN.Matrix4x4 NodeGlobalTransform;
            public Material? Material;
            public bool DoubleSided;
            public int PartIndex;
            public string Name;
        }

        /// <summary>
        /// Load a model (fbx/obj/gltf/dae/…) and return a root GameObject that mirrors the file’s node tree.
        /// Meshes are triangulated; normals are generated if missing; UV0 is imported when available.
        /// Diffuse/baseColor/other useful textures are imported and each MaterialTexture gets a project-relative SourcePath.
        /// MeshFilter exposes a string ModelPath, it is populated (project-relative) for later mesh rebuilds.
        /// </summary>
        public static GameObject ImportModel(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentNullException(nameof(path));
            if (!File.Exists(path)) throw new FileNotFoundException("Model not found", path);
            Game_Engine.Core.Rendering.FrameProfile.CountModelImport();

            // Keep the original abs path and compute project-relative once
            var absModel = Path.GetFullPath(path);
            var relModel = MakeProjectRelative(absModel);
            var modelDir = Path.GetDirectoryName(absModel)!;

            var ctx = new AssimpContext();

            var scene = ctx.ImportFile(absModel, DefaultPostProcessSteps);
            if (scene is null || !scene.HasMeshes)
            {
                var ext = Path.GetExtension(absModel);
                if (ext.Equals(".gltf", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".glb", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        "No meshes in file, or import failed. glTF/GLB import uses AssimpNet 5. If this file still fails, use FBX, OBJ, or DAE — for Starter Character use StarterCharacter.dae.");
                }
                throw new InvalidDataException("No meshes in file, or import failed.");
            }

            // Build materials first (index -> engine Material)
            string? assetsSearchRoot = ProjectService.Current?.AssetsPath;
            if (string.IsNullOrEmpty(assetsSearchRoot) || !Directory.Exists(assetsSearchRoot))
                assetsSearchRoot = null;
            var materials = BuildMaterials(scene, modelDir, assetsSearchRoot);

            // Normalize scale — ALL meshes (including skinned) get vertex-scaled
            // so the model fits into ~1 unit radius. This is backward-compatible
            // with old scene saves that have Transform.Scale = (1,1,1).
            float maxScale = 0f;
            foreach (var m in scene.Meshes)
            {
                var (radius, _) = ApproxRadialAndHeight(m);
                maxScale = Math.Max(maxScale, radius);
            }
            float scaleFactor = maxScale > 0 ? 1f / maxScale : 1f;

            // Build skeleton from bone data (if model has skinned meshes)
            Skeleton? skeleton = null;
            var boneNameSet = CollectBoneNames(scene);
            bool hasSkin = boneNameSet.Count > 0;
            if (hasSkin)
                skeleton = BuildSkeleton(scene, boneNameSet);

            // Convert nodes recursively with a running part index.
            // For skinned models, mesh components are collected into a flat list
            // and added as direct children of root — this avoids bone hierarchy
            // transforms being baked into uModel, which would double-position
            // skinned vertices (once by the GO hierarchy, once by bone matrices).
            // Skinned vertices stay in file space here; NormalizeSkinnedBind fits them.
            int partIndex = 0;
            List<PendingSkinnedMesh>? pendingMeshes = hasSkin ? new List<PendingSkinnedMesh>() : null;
            float convertScale = hasSkin ? 1f : scaleFactor;
            var root = ConvertNode(scene, scene.RootNode, materials, convertScale, relModel, ref partIndex, skeleton, pendingMeshes, (SN.Matrix4x4?)SN.Matrix4x4.Identity);

            root.Name = Path.GetFileNameWithoutExtension(absModel);

            // Add collected skinned meshes as direct children of root with identity transform
            if (pendingMeshes != null)
            {
                if (skeleton != null && pendingMeshes.Count > 0)
                    scaleFactor = NormalizeSkinnedBind(skeleton, pendingMeshes);

                foreach (var pm in pendingMeshes)
                {
                    var mesh = pm.Mesh;

                    // Meshes without bone data were baked into model space above.
                    // Pin them to the nearest bone so they follow the skeleton.
                    if (!mesh.HasBones && skeleton != null)
                    {

                        // Find nearest bone from the Assimp parent node chain
                        int boneIdx = FindNearestBone(pm.AiNode, skeleton);
                        if (boneIdx < 0) boneIdx = 0; // fallback to first bone

                        // Assign all vertices to that bone with weight 1.0
                        int vc = mesh.Vertices.Length;
                        mesh.BoneWeights = new SN.Vector4[vc];
                        mesh.BoneIndices = new int[vc * 4];
                        for (int vi = 0; vi < vc; vi++)
                        {
                            mesh.BoneWeights[vi] = new SN.Vector4(1, 0, 0, 0);
                            mesh.BoneIndices[vi * 4] = boneIdx;
                        }
                        mesh.Skeleton = skeleton;
                    }

                    // Create child GO at root level with identity transform
                    var meshGO = new GameObject(pm.Name);
                    // Identity transform — bone matrices handle all positioning

                    var mf = new MeshFilter { Mesh = mesh };
                    var smr = new SkinnedMeshRenderer();
                    smr.Skeleton = skeleton;

                    // Set model path/part index for scene reload
                    try
                    {
                        var mpProp = typeof(MeshFilter).GetProperty("ModelPath",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                        if (mpProp != null && mpProp.CanWrite)
                            mpProp.SetValue(mf, relModel);
                    }
                    catch { }
                    try
                    {
                        var mpiProp = typeof(MeshFilter).GetProperty("ModelPartIndex",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                        if (mpiProp != null && mpiProp.CanWrite)
                        {
                            if (mpiProp.PropertyType == typeof(int)) mpiProp.SetValue(mf, pm.PartIndex);
                            else if (mpiProp.PropertyType == typeof(string)) mpiProp.SetValue(mf, pm.PartIndex.ToString());
                        }
                    }
                    catch { }

                    // Attach material and save as .material asset for persistence
                    if (pm.Material != null)
                    {
                        smr.Material = pm.Material;
                        // Use white tint — the texture provides color; MR.Color is a user tint multiplier
                        smr.Color = Avalonia.Media.Colors.White;
                        smr.MaterialIsFromImporter = true;

                        // Save material to disk and record path for serialization/reload
                        var matPath = SaveMaterialForImport(pm.Material, relModel, pm.PartIndex, pm.Name);
                        if (!string.IsNullOrWhiteSpace(matPath))
                            smr.MaterialPaths.Add(matPath);
                    }

                    if (!pm.HadNormals) mesh.RecalculateNormalsSmooth();
                    smr.DoubleSided = pm.DoubleSided;

                    meshGO.AddBehavior(mf);
                    meshGO.AddBehavior(smr);
                    root.AddChild(meshGO);
                }
            }

            // Import bone animations baked into this file, then loose clips
            // that live beside it (a sibling Animations folder, named Stem_Idle.fbx and so on).
            if (skeleton != null)
            {
                var animPaths = new List<string>();
                if (scene.HasAnimations)
                    animPaths.AddRange(ImportAnimations(scene, skeleton, relModel, scaleFactor));
                animPaths.AddRange(ImportLooseAnimations(absModel, skeleton, relModel, scaleFactor, animPaths));

                if (animPaths.Count > 0)
                {
                    animPaths.Sort((a, b) => ClipSortKey(a).CompareTo(ClipSortKey(b)));
                    var animator = new Animator { PlayOnAwake = true, Speed = 1f };
                    string defaultStateName = null;

                    for (int i = 0; i < animPaths.Count; i++)
                    {
                        var clipPath = animPaths[i];
                        var clipName = Path.GetFileNameWithoutExtension(clipPath);

                        if (string.IsNullOrWhiteSpace(clipName))
                            clipName = $"State_{i}";

                        animator.StateList.Add(new Animator.AnimStateDTO
                        {
                            Name = clipName,
                            BoneClipPath = clipPath,
                            ClipPath = "",
                            Speed = 1f,
                            EditorX = i * 200f,
                            EditorY = 0f
                        });

                        if (defaultStateName == null && IsLocomotionClip(clipName))
                            defaultStateName = clipName;
                    }

                    if (defaultStateName == null)
                        defaultStateName = Path.GetFileNameWithoutExtension(animPaths[0]);

                    animator.DefaultStateName = defaultStateName ?? "";
                    root.AddBehavior(animator);
                    Log.Info($"[ModelImporter] Auto-created Animator with {animPaths.Count} animation state(s), default='{defaultStateName}'");
                }
            }

            // Warm the binary mesh cache on Assimp import so subsequent scene loads skip Assimp.
            try
            {
                if (!MeshImportCache.HasValidCache(absModel, DefaultImportFlagsKey))
                {
                    var parts = CollectMeshesDepthFirst(root);
                    if (parts.Count > 0)
                        MeshImportCache.Save(absModel, DefaultImportFlagsKey, parts);
                }
            }
            catch { /* best-effort cache population */ }

            return root;
        }


        // -------- project-relative helpers (kept local to avoid SceneSerialization dependency) --------
        static string? MakeProjectRelative(string? fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return null;
            try
            {
                var abs = Path.GetFullPath(fullPath);
                var proj = ProjectService.Current;
                if (proj != null)
                {
                    var root = Path.GetFullPath(proj.RootPath);
                    if (abs.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        return Path.GetRelativePath(root, abs);
                }
                return abs; // fallback
            }
            catch { return fullPath; }
        }

        static string? ResolveProjectRelative(string? stored)
        {
            if (string.IsNullOrWhiteSpace(stored)) return null;
            try
            {
                if (Path.IsPathRooted(stored))
                {
#if PLAYER
                    if (!File.Exists(stored))
                        return AssetPathRemap.FindExisting(stored) ?? stored;
#endif
                    return stored;
                }
                var proj = ProjectService.Current;
                if (proj == null) return stored;
                return Path.Combine(proj.RootPath, stored);
            }
            catch { return stored; }
        }

        // ---------------------------------------------------------------------------------------------

        static Dictionary<int, Material> BuildMaterials(Scene sc, string modelDir, string? projectAssetsRoot)
        {
            var dict = new Dictionary<int, Material>();

            for (int i = 0; i < sc.MaterialCount; i++)
            {
                var aimat = sc.Materials[i];
                var m = new Material();

                // Optional tint from diffuse color (including alpha)
                if (aimat.HasColorDiffuse)
                {
                    var c = aimat.ColorDiffuse;
                    byte ca = (byte)Math.Clamp((int)(c.A * 255f), 0, 255);
                    m.BaseColor = Avalonia.Media.Color.FromArgb(ca,
                        (byte)Math.Clamp((int)(c.R * 255f), 0, 255),
                        (byte)Math.Clamp((int)(c.G * 255f), 0, 255),
                        (byte)Math.Clamp((int)(c.B * 255f), 0, 255));
                    if (ca < 255) m.Transparent = true;
                }

                // Detect opacity from Assimp material
                if (aimat.HasOpacity && aimat.Opacity < 0.999f)
                {
                    m.Transparent = true;
                    // Bake opacity into base color alpha if not already low
                    if (m.BaseColor.A == 255)
                    {
                        byte opA = (byte)Math.Clamp((int)(aimat.Opacity * 255f), 0, 255);
                        m.BaseColor = Avalonia.Media.Color.FromArgb(opA,
                            m.BaseColor.R, m.BaseColor.G, m.BaseColor.B);
                    }
                }

                // Set material name from Assimp so .material files use the real name
                m.Name = !string.IsNullOrWhiteSpace(aimat.Name) ? aimat.Name : $"Material_{i}";

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Classic
                AddAllTexturesOfType(aimat, TextureType.Diffuse, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.Albedo, seen);
                AddAllTexturesOfType(aimat, TextureType.Specular, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.Specular, seen);
                AddAllTexturesOfType(aimat, TextureType.Emissive, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.Emissive, seen);
                AddAllTexturesOfType(aimat, TextureType.Normals, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.Normal, seen);
                AddAllTexturesOfType(aimat, TextureType.Height, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.Normal, seen);
                AddAllTexturesOfType(aimat, TextureType.Opacity, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.Opacity, seen);
                AddAllTexturesOfType(aimat, TextureType.Ambient, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.AmbientOcclusion, seen);
                AddAllTexturesOfType(aimat, TextureType.Lightmap, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.AmbientOcclusion, seen);

                // Some builds use extra enums
                if (Enum.TryParse("BaseColor", out TextureType baseColorT))
                    AddAllTexturesOfType(aimat, baseColorT, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.Albedo, seen);
                if (Enum.TryParse("NormalCamera", out TextureType normalCamT))
                    AddAllTexturesOfType(aimat, normalCamT, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.Normal, seen);
                if (Enum.TryParse("Metalness", out TextureType metalT))
                    AddAllTexturesOfType(aimat, metalT, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.Metallic, seen);
                if (Enum.TryParse("DiffuseRoughness", out TextureType roughT))
                    AddAllTexturesOfType(aimat, roughT, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.Roughness, seen);
                if (Enum.TryParse("Roughness", out TextureType roughT2))
                    AddAllTexturesOfType(aimat, roughT2, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.Roughness, seen);
                if (Enum.TryParse("AmbientOcclusion", out TextureType aoT))
                    AddAllTexturesOfType(aimat, aoT, m, sc, modelDir, projectAssetsRoot, MaterialTexture.TexUsage.AmbientOcclusion, seen);

                // Fallback sweep over all types
                foreach (TextureType t in Enum.GetValues(typeof(TextureType)))
                {
                    int cnt = aimat.GetMaterialTextureCount(t);
                    for (int k = 0; k < cnt; k++)
                    {
                        if (!aimat.GetMaterialTexture(t, k, out var slot)) continue;
                        var guess = GuessUsageFromTypeOrName(t, slot.FilePath);
                        AddTextureFromSlot(m, slot, sc, modelDir, projectAssetsRoot, guess, seen);
                    }
                }

                // Many FBX exporters (especially Unity) set diffuse color to black when
                // textures provide the actual color. Detect this: if we have an albedo
                // texture but the base color is very dark, override to white so the
                // texture is actually visible (the base color acts as a tint multiplier).
                bool hasAlbedoTex = false;
                foreach (var texSlot in m.Textures)
                {
                    if (texSlot is RuntimeTexSlot rts)
                    {
                        var u = rts.Usage?.ToLowerInvariant() ?? "";
                        if (u.Contains("albedo") || u.Contains("diffuse") || u.Contains("base") || u == "")
                        { hasAlbedoTex = true; break; }
                    }
                }
                if (hasAlbedoTex)
                {
                    // If RGB channels are near-black, the texture provides all color
                    float maxChannel = Math.Max(m.BaseColor.R, Math.Max(m.BaseColor.G, m.BaseColor.B));
                    if (maxChannel < 10) // near-black threshold
                    {
                        m.BaseColor = Avalonia.Media.Color.FromArgb(255, 255, 255, 255);
                        Log.Info($"[ModelImporter] Overrode near-black BaseColor to white for material '{m.Name}' (has albedo texture)");
                    }
                    // Also ensure alpha is opaque when not explicitly transparent
                    if (m.BaseColor.A < 10 && !m.Transparent)
                        m.BaseColor = Avalonia.Media.Color.FromArgb(255, m.BaseColor.R, m.BaseColor.G, m.BaseColor.B);
                }

                var guessDirs = new List<string>();
                string t0 = Path.GetFullPath(Path.Combine(modelDir, "textures"));
                if (Directory.Exists(t0)) guessDirs.Add(t0);
                string t1 = Path.GetFullPath(Path.Combine(modelDir, "..", "textures"));
                if (Directory.Exists(t1)) guessDirs.Add(t1);
                var projRoot = ProjectService.Current?.RootPath;
                if (!string.IsNullOrEmpty(projRoot))
                    MaterialUtil.TryGuessMissingMapsByMaterialName(m, m.Name, guessDirs, projRoot);

                if (!string.IsNullOrEmpty(projRoot))
                    MaterialUtil.TryBindColAlphaSiblingMaps(m, projRoot);
                MaterialUtil.EnsureOpaqueFoliageCutout(m);

                dict[i] = m;
            }

            return dict;
        }

        static void AddAllTexturesOfType(Assimp.Material aimat, TextureType type,
                                 Material m, Scene sc, string dir, string? projectAssetsRoot,
                                 MaterialTexture.TexUsage usage,
                                 HashSet<string> seen)
        {
            int n = aimat.GetMaterialTextureCount(type);
            for (int i = 0; i < n; i++)
            {
                if (aimat.GetMaterialTexture(type, i, out var slot))
                    AddTextureFromSlot(m, slot, sc, dir, projectAssetsRoot, usage, seen);
            }
        }

        static void AddTextureFromSlot(Material m, TextureSlot slot, Scene sc, string dir, string? projectAssetsRoot,
                                       MaterialTexture.TexUsage usage, HashSet<string> seen)
        {
            // Normalize a dedupe key (embedded textures have "*N")
            string key = slot.FilePath ?? string.Empty;
            if (!seen.Add(key)) return;

            var (tex, resolvedAbsPath) = TryLoadTexture(slot, sc, dir, projectAssetsRoot);
            if (tex == null) return;

            // Map enum to string for RuntimeTexSlot
            string usageStr = usage switch
            {
                MaterialTexture.TexUsage.Albedo => "Albedo",
                MaterialTexture.TexUsage.Normal => "Normal",
                MaterialTexture.TexUsage.Metallic => "Metallic",
                MaterialTexture.TexUsage.Roughness => "Roughness",
                MaterialTexture.TexUsage.Specular => "Specular",
                MaterialTexture.TexUsage.Emissive => "Emissive",
                MaterialTexture.TexUsage.AmbientOcclusion => "AmbientOcclusion",
                MaterialTexture.TexUsage.Opacity => "Opacity",
                MaterialTexture.TexUsage.Detail => "Detail",
                _ => "Albedo"
            };

            m.Textures.Add(new RuntimeTexSlot
            {
                Texture = tex,
                Usage = usageStr,
                FaceMask = -1,
                SourcePath = !string.IsNullOrWhiteSpace(resolvedAbsPath)
                    ? MakeProjectRelative(resolvedAbsPath)
                    : null
            });
        }

        // Try to choose a good usage from an Assimp type and/or the filename
        static MaterialTexture.TexUsage GuessUsageFromTypeOrName(TextureType t, string? path)
        {
            switch (t)
            {
                case TextureType.Diffuse: return MaterialTexture.TexUsage.Albedo;
                case TextureType.Emissive: return MaterialTexture.TexUsage.Emissive;
                case TextureType.Normals: return MaterialTexture.TexUsage.Normal;
                case TextureType.Height: return MaterialTexture.TexUsage.Normal;  // often used as normal map
                case TextureType.Lightmap: return MaterialTexture.TexUsage.AmbientOcclusion;
                case TextureType.Specular: return MaterialTexture.TexUsage.Specular;
                case TextureType.Shininess: return MaterialTexture.TexUsage.Roughness;
                case TextureType.Opacity: return MaterialTexture.TexUsage.Opacity;
                case TextureType.Reflection: return MaterialTexture.TexUsage.Metallic;
                case TextureType.Ambient: return MaterialTexture.TexUsage.AmbientOcclusion;
            }

            // Use filename only (no directory noise)
            var n = Path.GetFileNameWithoutExtension(path ?? "").ToLowerInvariant();

            // Albedo / diffuse / color — check first since "color_map" should be Albedo
            if (n.Contains("albedo") || n.Contains("basecolor") || n.Contains("base_color") ||
                n.Contains("diffuse") || n.Contains("color") ||
                n.EndsWith("_col") || n.EndsWith("_c") || n.EndsWith("_d"))
                return MaterialTexture.TexUsage.Albedo;

            // Normal map
            if (n.Contains("normal") || n.Contains("_nrm") || n.Contains("-nrm") ||
                n.EndsWith("_n") || n.EndsWith("_nor"))
                return MaterialTexture.TexUsage.Normal;

            // Roughness
            if (n.Contains("rough") || n.EndsWith("_r"))
                return MaterialTexture.TexUsage.Roughness;

            // Metallic
            if (n.Contains("metal") || n.EndsWith("_m"))
                return MaterialTexture.TexUsage.Metallic;

            // Specular
            if (n.Contains("specular") || n.Contains("_spec") || n.EndsWith("_s"))
                return MaterialTexture.TexUsage.Specular;

            // Ambient occlusion
            if (n.Contains("ao") || n.Contains("occl") || n.Contains("ambientocclusion"))
                return MaterialTexture.TexUsage.AmbientOcclusion;

            // Emissive
            if (n.Contains("emit") || n.Contains("emiss"))
                return MaterialTexture.TexUsage.Emissive;

            return MaterialTexture.TexUsage.Albedo;
        }

        /// <summary>
        /// Load texture data; return (Texture2D, absoluteResolvedPathOnDisk).
        /// Embedded textures are saved to disk next to the model so they can be referenced by material files.
        /// </summary>
        static (Texture2D? tex, string? absPath) TryLoadTexture(TextureSlot slot, Scene sc, string dir, string? projectAssetsRoot)
        {
            // Embedded texture (FilePath like "*0", "*1", …)
            if (!string.IsNullOrEmpty(slot.FilePath) && slot.FilePath.StartsWith("*"))
            {
                int idx;
                if (int.TryParse(slot.FilePath.AsSpan(1), out idx))
                {
                    if (idx >= 0 && idx < sc.TextureCount)
                    {
                        var emb = sc.Textures[idx];
                        if (emb is not null)
                        {
                            byte[] bytes = emb.HasCompressedData
                                ? emb.CompressedData
                                : FlattenRawEmbedded(emb);

                            try
                            {
                                var tex = Texture2D.FromBytes(bytes);

                                // Save the embedded texture to disk so material files can reference it
                                string ext = emb.HasCompressedData ? GuessImageExtension(emb.CompressedFormatHint) : ".png";
                                string fileName = $"embedded_tex_{idx}{ext}";

                                var savePath = Path.Combine(dir, fileName);
                                if (!File.Exists(savePath))
                                {
                                    try
                                    {
                                        File.WriteAllBytes(savePath, bytes);
                                        Log.Info($"[ModelImporter] Saved embedded texture to: {savePath}");
                                    }
                                    catch { /* best effort */ }
                                }

                                return (tex, File.Exists(savePath) ? Path.GetFullPath(savePath) : null);
                            }
                            catch (Exception ex)
                            {
                                Log.Warning($"[ModelImporter] Failed to decode embedded texture '{slot.FilePath}': {ex.Message}");
                            }
                        }
                    }
                }
                return (null, null);
            }

            // External file path — FBX often stores absolute paths from another machine or paths relative to wrong folder
            if (!string.IsNullOrEmpty(slot.FilePath))
            {
                var resolved = ResolveExternalTexturePath(slot.FilePath, dir, projectAssetsRoot);
                if (resolved != null)
                {
                    try { return (Texture2D.FromFile(resolved), resolved); }
                    catch (Exception ex)
                    {
                        Log.Warning($"[ModelImporter] Failed to load texture '{resolved}': {ex.Message}");
                    }
                }

                Log.Warning($"[ModelImporter] External texture not found: '{slot.FilePath}' (model dir: {dir})");
            }

            return (null, null);
        }

        static int ComparePathDepthShallowFirst(string a, string b)
        {
            int da = a.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Length;
            int db = b.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Length;
            int c = da.CompareTo(db);
            return c != 0 ? c : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Resolve an Assimp texture path to an existing file on disk (model folder, subfolders, then project Assets).</summary>
        static string? ResolveExternalTexturePath(string rawPath, string modelDir, string? projectAssetsRoot)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return null;

            string p = rawPath.Trim().Trim('"');
            if (p.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    p = new Uri(p, UriKind.Absolute).LocalPath;
                }
                catch
                {
                    p = p.Substring("file://".Length).TrimStart('/');
                    if (p.Length >= 3 && p[0] == '/' && char.IsLetter(p[1]) && p[2] == ':')
                        p = p.Substring(1);
                    p = p.Replace('/', Path.DirectorySeparatorChar);
                }
            }

            p = p.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            string fileName = Path.GetFileName(p);
            if (string.IsNullOrEmpty(fileName)) return null;

            static string? TryExistingFile(string path)
            {
                try
                {
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                        return Path.GetFullPath(path);
                }
                catch { }
                return null;
            }

            var ordered = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void TryAddCandidate(string? combined)
            {
                if (string.IsNullOrEmpty(combined)) return;
                try
                {
                    string full = Path.GetFullPath(combined);
                    if (seen.Add(full))
                        ordered.Add(full);
                }
                catch { }
            }

            // 1) Absolute path as stored in FBX (often wrong machine — still try)
            var absHit = Path.IsPathRooted(p) ? TryExistingFile(p) : null;
            if (absHit != null) return absHit;

            string rel = p;
            while (rel.StartsWith("." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                   rel.StartsWith("." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            {
                rel = rel.Length > 2 ? rel.Substring(2) : string.Empty;
            }

            TryAddCandidate(Path.Combine(modelDir, rel));
            TryAddCandidate(Path.Combine(modelDir, fileName));
            try
            {
                string parent = Path.GetFullPath(Path.Combine(modelDir, ".."));
                TryAddCandidate(Path.Combine(parent, rel));
                TryAddCandidate(Path.Combine(parent, fileName));
            }
            catch { }

            foreach (var sub in new[] { "textures", "Textures", "maps", "Maps", "tex", "Tex", "materials", "Materials", "images", "Images" })
            {
                TryAddCandidate(Path.Combine(modelDir, sub, rel));
                TryAddCandidate(Path.Combine(modelDir, sub, fileName));
            }

            foreach (var c in ordered)
            {
                var hit = TryExistingFile(c);
                if (hit != null) return hit;
            }

            if (Directory.Exists(modelDir))
            {
                try
                {
                    var hits = Directory.EnumerateFiles(modelDir, fileName, SearchOption.AllDirectories).ToList();
                    if (hits.Count > 0)
                    {
                        hits.Sort(ComparePathDepthShallowFirst);
                        var picked = hits.FirstOrDefault(h => !IsUiIconPath(h)) ?? hits[0];
                        return Path.GetFullPath(picked);
                    }
                }
                catch { }
            }

            if (!string.IsNullOrEmpty(projectAssetsRoot) && Directory.Exists(projectAssetsRoot))
            {
                try
                {
                    var hits = Directory.EnumerateFiles(projectAssetsRoot, fileName, SearchOption.AllDirectories).ToList();
                    if (hits.Count > 0)
                    {
                        hits.Sort(ComparePathDepthShallowFirst);
                        var picked = hits.FirstOrDefault(h => !IsUiIconPath(h)) ?? hits[0];
                        return Path.GetFullPath(picked);
                    }
                }
                catch { }
            }

            // Exporters append a suffix (name_unity.tga) while the FBX still points at name.tga.
            return FindTextureByStem(Path.GetFileNameWithoutExtension(fileName), modelDir, projectAssetsRoot);
        }

        /// <summary>File whose name is <paramref name="stem"/> plus a separator and extra text, shallowest path first.</summary>
        static string? FindTextureByStem(string stem, string modelDir, string? projectAssetsRoot)
        {
            if (string.IsNullOrEmpty(stem) || stem.Length < 3) return null;
            var roots = new List<string>();
            if (Directory.Exists(modelDir)) roots.Add(modelDir);
            try
            {
                string parent = Path.GetFullPath(Path.Combine(modelDir, ".."));
                if (Directory.Exists(parent)) roots.Add(parent);
            }
            catch { }
            if (!string.IsNullOrEmpty(projectAssetsRoot) && Directory.Exists(projectAssetsRoot))
                roots.Add(projectAssetsRoot);

            string? best = null;
            int bestDepth = int.MaxValue;
            foreach (var root in roots)
            {
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(root, stem + "*", SearchOption.AllDirectories); }
                catch { continue; }
                foreach (var file in files)
                {
                    var n = Path.GetFileNameWithoutExtension(file);
                    if (!TextureStemMatches(n, stem)) continue;
                    // Inventory icons share the model name and have a transparent
                    // background. Using one as albedo punches the tool mesh away.
                    if (IsUiIconPath(file)) continue;
                    int depth = file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length;
                    if (best == null || depth < bestDepth)
                    {
                        best = file;
                        bestDepth = depth;
                    }
                }
                if (best != null) break;
            }
            return best == null ? null : Path.GetFullPath(best);
        }

        static bool IsUiIconPath(string path)
        {
            var norm = path.Replace('/', '\\');
            return norm.Contains("\\Icons\\", StringComparison.OrdinalIgnoreCase)
                || norm.Contains("\\Icon\\", StringComparison.OrdinalIgnoreCase);
        }

        static bool TextureStemMatches(string candidate, string stem)
        {
            if (!candidate.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) return false;
            if (candidate.Length == stem.Length) return true;
            char c = candidate[stem.Length];
            return c == '_' || c == '-' || c == '.';
        }

        static string GuessImageExtension(string? formatHint)
        {
            if (string.IsNullOrWhiteSpace(formatHint)) return ".png";
            var h = formatHint.Trim().ToLowerInvariant();
            if (h.Contains("png")) return ".png";
            if (h.Contains("jpg") || h.Contains("jpeg")) return ".jpg";
            if (h.Contains("tga")) return ".tga";
            if (h.Contains("bmp")) return ".bmp";
            if (h.Contains("dds")) return ".dds";
            return ".png";
        }

        static byte[] FlattenRawEmbedded(EmbeddedTexture t)
        {
            int w = t.Width;
            int h = t.Height;

            var src = t.NonCompressedData; // BGRA texels
            if (src is null || src.Length < w * h) return Array.Empty<byte>();

            var rgba = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++)
            {
                var texel = src[i];
                rgba[i * 4 + 0] = texel.R;
                rgba[i * 4 + 1] = texel.G;
                rgba[i * 4 + 2] = texel.B;
                rgba[i * 4 + 3] = texel.A;
            }
            return rgba;
        }

        static GameObject ConvertNode(Scene sc, Node node, Dictionary<int, Material> materials,
            float scaleFactor, string relModelPathForNode, ref int partIndex, Skeleton? skeleton,
            List<PendingSkinnedMesh>? pendingMeshes = null, SN.Matrix4x4? parentGlobalOpt = null)
        {
            var parentGlobal = parentGlobalOpt ?? SN.Matrix4x4.Identity;

            var go = new GameObject(node.Name);
            ApplyTransform(node.Transform, go.Transform);

            // Accumulate Assimp node globals using the same multiply order as scene hierarchy (local * parent).
            var nodeGlobal = AiToSN(node.Transform) * parentGlobal;

            // Mesh instances on this node
            foreach (var idx in node.MeshIndices)
            {
                var aim = sc.Meshes[idx];
                var (mesh, hasNormals) = ConvertMesh(aim, scaleFactor, skeleton);

                // For skinned models, collect meshes for root-level attachment later.
                // This prevents bone hierarchy transforms from accumulating into uModel,
                // which would double-position skinned vertices.
                if (pendingMeshes != null)
                {
                    // Detect double-sided
                    bool twoSided = false;
                    if (aim.MaterialIndex >= 0 && aim.MaterialIndex < sc.MaterialCount)
                    {
                        var aiMat = sc.Materials[aim.MaterialIndex];
                        var t = aiMat.GetType();
                        var pTwo = t.GetProperty("TwoSided");
                        if (pTwo != null) twoSided = Convert.ToBoolean(pTwo.GetValue(aiMat));
                        else { var pIs = t.GetProperty("IsTwoSided"); if (pIs != null) twoSided = Convert.ToBoolean(pIs.GetValue(aiMat)); }
                    }

                    Material? clonedMat = null;
                    if (aim.MaterialIndex >= 0 && materials.TryGetValue(aim.MaterialIndex, out var mat))
                        clonedMat = mat.Clone();

                    pendingMeshes.Add(new PendingSkinnedMesh
                    {
                        AiMesh = aim,
                        AiNode = node,
                        Mesh = mesh,
                        HadNormals = hasNormals,
                        NodeGlobalTransform = nodeGlobal,
                        Material = clonedMat,
                        DoubleSided = twoSided,
                        PartIndex = partIndex,
                        Name = !string.IsNullOrWhiteSpace(aim.Name) ? aim.Name : node.Name
                    });
                    partIndex++;
                    continue;
                }

                // Non-skinned path (static models) — add directly to this GO
                var mf = new MeshFilter { Mesh = mesh };
                MeshRenderer mr = new MeshRenderer();

                try
                {
                    var mpProp = typeof(MeshFilter).GetProperty("ModelPath",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (mpProp != null && mpProp.PropertyType == typeof(string) && mpProp.CanWrite)
                        mpProp.SetValue(mf, relModelPathForNode);
                }
                catch { }

                try
                {
                    var mpiProp = typeof(MeshFilter).GetProperty("ModelPartIndex",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (mpiProp != null && mpiProp.CanWrite)
                    {
                        if (mpiProp.PropertyType == typeof(int)) mpiProp.SetValue(mf, partIndex);
                        else if (mpiProp.PropertyType == typeof(string)) mpiProp.SetValue(mf, partIndex.ToString());
                    }
                }
                catch { }
                finally { partIndex++; }

                if (aim.MaterialIndex >= 0 && materials.TryGetValue(aim.MaterialIndex, out var staticMat))
                {
                    mr.Material = staticMat.Clone();
                    // Use white tint — the texture provides color; MR.Color is a user tint multiplier
                    mr.Color = Avalonia.Media.Colors.White;

                    // Save material to disk for persistence
                    var meshName = !string.IsNullOrWhiteSpace(aim.Name) ? aim.Name : node.Name;
                    var matPath = SaveMaterialForImport(mr.Material, relModelPathForNode, partIndex, meshName);
                    if (!string.IsNullOrWhiteSpace(matPath))
                        mr.MaterialPaths.Add(matPath);
                }

                if (!hasNormals) mesh.RecalculateNormalsSmooth();

                bool twoSidedStatic = false;
                bool glassMat = false;
                if (aim.MaterialIndex >= 0 && aim.MaterialIndex < sc.MaterialCount)
                {
                    var aiMat = sc.Materials[aim.MaterialIndex];
                    string matName = aiMat.Name ?? "";
                    glassMat = matName.Contains("glas", StringComparison.OrdinalIgnoreCase)
                        || matName.Contains("window", StringComparison.OrdinalIgnoreCase);
                    var t = aiMat.GetType();
                    var pTwo = t.GetProperty("TwoSided");
                    if (pTwo != null) twoSidedStatic = Convert.ToBoolean(pTwo.GetValue(aiMat));
                    else { var pIs = t.GetProperty("IsTwoSided"); if (pIs != null) twoSidedStatic = Convert.ToBoolean(pIs.GetValue(aiMat)); }
                }
                // Opaque shells draw from both sides so a wall hides the glass behind it.
                if (!glassMat && mr.Material is { Transparent: false })
                {
                    var c = mr.Material.BaseColor;
                    mr.Material.BaseColor = Avalonia.Media.Color.FromArgb(255, c.R, c.G, c.B);
                    mr.Material.AlphaCutoff = 0f;
                    twoSidedStatic = true;
                }
                // Window panes may be authored as a single face; they must show from
                // inside as well as outside when the model is streamed directly from FBX.
                if (glassMat && mr.Material is { Transparent: true })
                    twoSidedStatic = true;
                mr.DoubleSided = twoSidedStatic;

                go.AddBehavior(mf);
                go.AddBehavior(mr);
            }

            // Children
            foreach (var child in node.Children)
                go.AddChild(ConvertNode(sc, child, materials, scaleFactor, relModelPathForNode, ref partIndex, skeleton, pendingMeshes, (SN.Matrix4x4?)nodeGlobal));

            return go;
        }

        /// <summary>
        /// Bake every skinned mesh into its bind-pose model position, then fit the
        /// whole character to about a 1 unit horizontal radius. FBX mesh-node scale
        /// often lives only in the inverse-bind, so a rig whose bones are scale 1
        /// still draws tens of times too big and separate eye or teeth meshes land
        /// off the body. After this, bind pose is identity skinning and loose clips
        /// use the same translation scale.
        /// </summary>
        static float NormalizeSkinnedBind(Skeleton skeleton, List<PendingSkinnedMesh> meshes)
        {
            int boneCount = skeleton.BoneCount;
            var world = new SN.Matrix4x4[boneCount];
            ComputeBindWorlds(skeleton, world);

            var palette = new SN.Matrix4x4[boneCount];
            for (int i = 0; i < boneCount; i++)
                palette[i] = skeleton.Bones[i].OffsetMatrix * world[i];

            foreach (var pm in meshes)
            {
                var mesh = pm.Mesh;
                if (mesh.Vertices == null || mesh.Vertices.Length == 0) continue;
                if (mesh.HasBones && mesh.BoneIndices != null && mesh.BoneWeights != null)
                    BakeSkinnedBind(mesh, palette);
                else if (pm.NodeGlobalTransform != SN.Matrix4x4.Identity)
                    BakeNodeTransform(mesh, pm.NodeGlobalTransform);
            }

            float radius = 0f;
            foreach (var pm in meshes)
            {
                var verts = pm.Mesh.Vertices;
                if (verts == null) continue;
                for (int i = 0; i < verts.Length; i++)
                {
                    float rr = verts[i].Length();
                    if (rr > radius) radius = rr;
                }
            }

            float s = radius > 1e-5f ? 1f / radius : 1f;
            if (Math.Abs(s - 1f) > 1e-5f)
            {
                foreach (var pm in meshes)
                {
                    var verts = pm.Mesh.Vertices;
                    if (verts == null) continue;
                    for (int i = 0; i < verts.Length; i++)
                        verts[i] *= s;
                }
            }

            for (int i = 0; i < boneCount; i++)
            {
                var w = world[i];
                w.M41 *= s;
                w.M42 *= s;
                w.M43 *= s;
                world[i] = w;
            }

            for (int i = 0; i < boneCount; i++)
            {
                var bone = skeleton.Bones[i];
                SN.Matrix4x4 local;
                if (bone.ParentIndex >= 0
                    && bone.ParentIndex < boneCount
                    && SN.Matrix4x4.Invert(world[bone.ParentIndex], out var invParent))
                    local = world[i] * invParent;
                else
                    local = world[i];
                bone.LocalBindTransform = local;
                if (SN.Matrix4x4.Invert(world[i], out var invWorld))
                    bone.OffsetMatrix = invWorld;
            }

            Log.Info($"[ModelImporter] Skinned bind fit scale {s:F6} (radius {radius:F3})");
            return s;
        }

        /// <summary>Bind-pose world matrix per bone. Parent is resolved first. Same multiply as the skinning shader.</summary>
        static void ComputeBindWorlds(Skeleton skeleton, SN.Matrix4x4[] world)
        {
            var done = new bool[skeleton.BoneCount];
            void Walk(int i)
            {
                if (done[i]) return;
                var bone = skeleton.Bones[i];
                if (bone.ParentIndex >= 0 && bone.ParentIndex < skeleton.BoneCount)
                {
                    Walk(bone.ParentIndex);
                    world[i] = bone.LocalBindTransform * world[bone.ParentIndex];
                }
                else
                    world[i] = bone.LocalBindTransform;
                done[i] = true;
            }
            for (int i = 0; i < skeleton.BoneCount; i++)
                Walk(i);
        }

        /// <summary>Replace skinned vertices with their bind-pose model positions so every material slot shares one space.</summary>
        static void BakeSkinnedBind(Mesh mesh, SN.Matrix4x4[] palette)
        {
            var verts = mesh.Vertices;
            var indices = mesh.BoneIndices!;
            var weights = mesh.BoneWeights!;
            var normals = mesh.Normals;
            var tangents = mesh.Tangents;
            int vc = verts.Length;
            for (int vi = 0; vi < vc; vi++)
            {
                int b = vi * 4;
                var w = weights[vi];
                var pos = SN.Vector3.Zero;
                float wsum = 0f;
                AccumulateSkin(verts[vi], indices, b, 0, w.X, palette, ref pos, ref wsum);
                AccumulateSkin(verts[vi], indices, b, 1, w.Y, palette, ref pos, ref wsum);
                AccumulateSkin(verts[vi], indices, b, 2, w.Z, palette, ref pos, ref wsum);
                AccumulateSkin(verts[vi], indices, b, 3, w.W, palette, ref pos, ref wsum);
                if (wsum > 1e-6f)
                    verts[vi] = pos;

                if (normals == null || vi >= normals.Length) continue;
                int bestSlot = 0;
                float bestW = w.X;
                if (w.Y > bestW) { bestW = w.Y; bestSlot = 1; }
                if (w.Z > bestW) { bestW = w.Z; bestSlot = 2; }
                if (w.W > bestW) { bestW = w.W; bestSlot = 3; }
                int bone = indices[b + bestSlot];
                if (bone < 0 || bone >= palette.Length) continue;
                var n = SN.Vector3.TransformNormal(normals[vi], palette[bone]);
                float len = n.Length();
                if (len > 1e-8f)
                    normals[vi] = n / len;
                if (tangents != null && vi < tangents.Length)
                    tangents[vi] = MeshTangents.Transform(tangents[vi], palette[bone], MeshTangents.Determinant3x3(palette[bone]) < 0f);
            }
        }

        static void AccumulateSkin(SN.Vector3 v, int[] indices, int baseI, int slot, float weight, SN.Matrix4x4[] palette, ref SN.Vector3 pos, ref float wsum)
        {
            if (weight <= 0f) return;
            int bone = indices[baseI + slot];
            if (bone < 0 || bone >= palette.Length) return;
            pos += SN.Vector3.Transform(v, palette[bone]) * weight;
            wsum += weight;
        }

        /// <summary>Move a rigid mesh from node-local space into model space.</summary>
        static void BakeNodeTransform(Mesh mesh, SN.Matrix4x4 nodeGlobal)
        {
            var verts = mesh.Vertices;
            for (int vi = 0; vi < verts.Length; vi++)
                verts[vi] = SN.Vector3.Transform(verts[vi], nodeGlobal);
            var tangents = mesh.Tangents;
            if (tangents != null)
                MeshTangents.Transform(tangents, nodeGlobal);
            if (mesh.Normals == null) return;
            var normalMat = nodeGlobal;
            if (SN.Matrix4x4.Invert(normalMat, out var inv))
                normalMat = SN.Matrix4x4.Transpose(inv);
            for (int ni = 0; ni < mesh.Normals.Length; ni++)
            {
                var n = SN.Vector3.TransformNormal(mesh.Normals[ni], normalMat);
                float len = n.Length();
                if (len > 1e-8f)
                    mesh.Normals[ni] = n / len;
            }
        }

        /// <summary>Walk up the Assimp node chain from a mesh node to find the nearest bone.</summary>
        static int FindNearestBone(Node meshNode, Skeleton skeleton)
        {
            // Check the node itself and its parents
            var cur = meshNode;
            while (cur != null)
            {
                int idx = skeleton.FindBone(cur.Name);
                if (idx >= 0) return idx;
                cur = cur.Parent;
            }
            // Fallback: return first root bone
            return skeleton.RootBoneIndices.Length > 0 ? skeleton.RootBoneIndices[0] : 0;
        }


        static (Mesh mesh, bool hadNormals) ConvertMesh(Assimp.Mesh m, float scale = 1f, Skeleton? skeleton = null)
        {
            // Vertices
            var v = new SN.Vector3[m.VertexCount];
            for (int i = 0; i < v.Length; i++)
            {
                var p = m.Vertices[i];
                v[i] = new SN.Vector3(p.X * scale, p.Y * scale, p.Z * scale);
            }

            // Indices (triangulated already)
            var tris = new List<int>(m.FaceCount * 3);
            foreach (var f in m.Faces)
            {
                if (f.IndexCount == 3) { tris.Add(f.Indices[0]); tris.Add(f.Indices[1]); tris.Add(f.Indices[2]); }
            }

            var mesh = new Mesh(v, Array.Empty<int>(), tris.ToArray())
            {
                Kind = MeshKind.Generic
            };

            // Normals
            bool hadNormals = m.HasNormals;
            if (m.HasNormals)
            {
                mesh.Normals = new SN.Vector3[m.Normals.Count];
                for (int i = 0; i < m.Normals.Count; i++)
                {
                    var n = m.Normals[i];
                    mesh.Normals[i] = new SN.Vector3(n.X, n.Y, n.Z);
                }
            }

            // UV0
            if (m.HasTextureCoords(0))
            {
                mesh.UVs = new SN.Vector2[m.TextureCoordinateChannels[0].Count];
                for (int i = 0; i < mesh.UVs.Length; i++)
                {
                    var t = m.TextureCoordinateChannels[0][i]; // Assimp uses 3D UVs; ignore Z
                    mesh.UVs[i] = new SN.Vector2(t.X, t.Y);
                }
            }
            if (mesh.Normals != null && mesh.UVs != null)
                mesh.Tangents = ConvertTangents(m, mesh);

            // UV1 -> UV2 (for wind weight/phase)
            if (m.HasTextureCoords(1))
            {
                var ch = m.TextureCoordinateChannels[1];
                var uv2 = new SN.Vector2[ch.Count];
                for (int i = 0; i < uv2.Length; i++)
                {
                    var t = ch[i]; // Assimp stores 3D UVs; ignore Z
                    uv2[i] = new SN.Vector2(t.X, t.Y);
                }
                mesh.UV2 = uv2;
            }

            // ── Bone weights & indices ──
            if (m.HasBones && skeleton != null)
            {
                int vc = m.VertexCount;
                var weights = new SN.Vector4[vc];   // x,y,z,w = weights for bones 0..3
                var indices = new int[vc * 4];      // 4 bone indices per vertex

                // Initialize weights to 0 and indices to 0
                for (int i = 0; i < vc; i++)
                    weights[i] = SN.Vector4.Zero;

                foreach (var bone in m.Bones)
                {
                    int boneIdx = skeleton.FindBone(bone.Name);
                    if (boneIdx < 0) continue;

                    foreach (var vw in bone.VertexWeights)
                    {
                        int vi = vw.VertexID;
                        if (vi < 0 || vi >= vc) continue;

                        // Find the first empty slot (weight == 0)
                        int baseI = vi * 4;
                        ref var w = ref weights[vi];
                        if (w.X == 0f)      { indices[baseI + 0] = boneIdx; w.X = vw.Weight; }
                        else if (w.Y == 0f) { indices[baseI + 1] = boneIdx; w.Y = vw.Weight; }
                        else if (w.Z == 0f) { indices[baseI + 2] = boneIdx; w.Z = vw.Weight; }
                        else if (w.W == 0f) { indices[baseI + 3] = boneIdx; w.W = vw.Weight; }
                        // If all 4 slots are taken, skip (LimitBoneWeights should prevent this)
                    }
                }

                // Normalize weights so they sum to 1
                for (int i = 0; i < vc; i++)
                {
                    ref var w = ref weights[i];
                    float sum = w.X + w.Y + w.Z + w.W;
                    if (sum > 0f)
                        weights[i] = w / sum;
                    else
                        weights[i] = new SN.Vector4(1, 0, 0, 0); // bind to bone 0 with full weight
                }

                mesh.BoneWeights = weights;
                mesh.BoneIndices = indices;
                mesh.Skeleton = skeleton;
            }

            return (mesh, hadNormals);
        }

        /// <summary>
        /// Assimp tangent/bitangent pairs (CalculateTangentSpace) as engine tangents with a bitangent sign.
        /// Vertices Assimp left without a usable basis take the generated tangent; null when Assimp had none.
        /// </summary>
        /// <remarks>
        /// Assimp's CalculateTangentSpace emits bitangents along -V while file-provided bases (glTF) are +V,
        /// so the bitangent sign is reconciled per mesh against the UV layout.
        /// </remarks>
        internal static SN.Vector4[]? ConvertTangents(Assimp.Mesh m, Mesh mesh)
        {
            int vc = mesh.Vertices.Length;
            var normals = mesh.Normals;
            if (!m.HasTangentBasis || normals == null || normals.Length != vc
                || m.Tangents.Count != vc || m.BiTangents.Count != vc)
                return null;

            var result = new SN.Vector4[vc];
            var generated = MeshTangents.Generate(mesh.Vertices, normals, mesh.UVs, mesh.TriIndices);
            var fromAssimp = new bool[vc];
            int signAgreement = 0;
            for (int i = 0; i < vc; i++)
            {
                var t = m.Tangents[i];
                var b = m.BiTangents[i];
                if (MeshTangents.TryFromTangentBitangent(normals[i], new SN.Vector3(t.X, t.Y, t.Z), new SN.Vector3(b.X, b.Y, b.Z), out var tan))
                {
                    result[i] = tan;
                    fromAssimp[i] = true;
                    signAgreement += tan.W == generated[i].W ? 1 : -1;
                    continue;
                }
                result[i] = generated[i];
            }
            if (signAgreement < 0)
            {
                for (int i = 0; i < vc; i++)
                    if (fromAssimp[i]) result[i].W = -result[i].W;
            }
            return result;
        }

        static void ApplyTransform(Matrix4x4 ai, Component.Transform t)
        {
            ai.Decompose(out var s, out var r, out var p);

            // Position
            t.Position = new Vector3(p.X, p.Y, p.Z);

            // Euler is inspector-only. YawPitchRoll from those angles does not match Assimp's
            // quaternion (Unity vegetation nodes are often Rx(-90)). Keep the true rotation so
            // planet bake + surface-align see the same local +Y as trees.
            ToEulerYXZ(r, out double rx, out double ry, out double rz);
            t.Rotation = new Vector3(rx, ry, rz);
            t.Scale = new Vector3(s.X, s.Y, s.Z);
            var q = new SN.Quaternion(r.X, r.Y, r.Z, r.W);
            if (q.LengthSquared() > 1e-12f)
                t.SetRotationQuaternion(SN.Quaternion.Normalize(q));
        }

        static void ToEulerYXZ(Assimp.Quaternion q, out double rx, out double ry, out double rz)
        {
            var nq = new SN.Quaternion(q.X, q.Y, q.Z, q.W);
            var m = SN.Matrix4x4.CreateFromQuaternion(nq);

            ry = Math.Atan2(m.M13, m.M33);
            rx = Math.Asin(Math.Clamp(-m.M23, -1f, 1f));
            rz = Math.Atan2(m.M21, m.M22);

            const double Rad2Deg = 180.0 / Math.PI;
            rx *= Rad2Deg; ry *= Rad2Deg; rz *= Rad2Deg;
        }

        static (float radius, float height) ApproxRadialAndHeight(Assimp.Mesh m)
        {
            float minY = float.PositiveInfinity, maxY = float.NegativeInfinity, r = 0f;
            foreach (var p in m.Vertices)
            {
                if (p.Y < minY) minY = p.Y;
                if (p.Y > maxY) maxY = p.Y;
                // Full distance, not the ground footprint. A tool that stands on Y
                // is thin in XZ, and sizing from that footprint stretches it into spikes.
                float rr = (float)Math.Sqrt(p.X * p.X + p.Y * p.Y + p.Z * p.Z);
                if (rr > r) r = rr;
            }
            return (r, maxY - minY);
        }

        // ── Skeleton / Bone import ─────────────────────────────────────────────

        /// <summary>Collect all bone names referenced by any mesh in the scene.</summary>
        static HashSet<string> CollectBoneNames(Scene sc)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in sc.Meshes)
            {
                if (!m.HasBones) continue;
                foreach (var b in m.Bones)
                    names.Add(b.Name);
            }
            return names;
        }

        /// <summary>Build a Skeleton from the Assimp scene node tree, using the bone names found in meshes.</summary>
        static Skeleton BuildSkeleton(Scene sc, HashSet<string> boneNames)
        {
            // Collect all bone nodes from the Assimp node tree.
            var boneList = new List<Bone>();
            var nameToIdx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            // Build the offset matrices from mesh bones
            var offsetMatrices = new Dictionary<string, SN.Matrix4x4>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in sc.Meshes)
            {
                if (!m.HasBones) continue;
                foreach (var b in m.Bones)
                {
                    if (!offsetMatrices.ContainsKey(b.Name))
                        offsetMatrices[b.Name] = AiToSN(b.OffsetMatrix);
                }
            }

            // Step 1: Compute full model-space global transform for every node in the Assimp tree.
            // This is needed because there may be intermediate non-bone nodes (like "Armature")
            // between bone nodes whose transforms must be included.
            // MUST match <see cref="ConvertNode"/> and SceneRenderer: world = local * parentWorld
            // (System.Numerics row-vector style — same order as TransformUtil.WorldFromTransform * parentWorld).
            var nodeGlobals = new Dictionary<string, SN.Matrix4x4>(StringComparer.OrdinalIgnoreCase);
            void ComputeGlobals(Node node, SN.Matrix4x4 parentGlobal)
            {
                var global = AiToSN(node.Transform) * parentGlobal;
                nodeGlobals[node.Name] = global;
                foreach (var child in node.Children)
                    ComputeGlobals(child, global);
            }
            ComputeGlobals(sc.RootNode, SN.Matrix4x4.Identity);

            // Step 2: Walk and pick out bone nodes (same DFS order as before)
            void WalkNodes(Node node)
            {
                if (boneNames.Contains(node.Name) && !nameToIdx.ContainsKey(node.Name))
                {
                    int idx = boneList.Count;
                    nameToIdx[node.Name] = idx;

                    var bone = new Bone
                    {
                        Name = node.Name,
                        Index = idx,
                        ParentIndex = -1, // resolved in step 3
                        OffsetMatrix = offsetMatrices.TryGetValue(node.Name, out var om) ? om : SN.Matrix4x4.Identity,
                        LocalBindTransform = SN.Matrix4x4.Identity // computed in step 4
                    };
                    boneList.Add(bone);
                }
                foreach (var child in node.Children)
                    WalkNodes(child);
            }
            WalkNodes(sc.RootNode);

            if (boneList.Count == 0)
                return new Skeleton(Array.Empty<Bone>(), Array.Empty<int>());

            // Step 3: Resolve parent indices (nearest bone ancestor, skipping non-bone nodes)
            void ResolveParents(Node node, int parentBoneIdx)
            {
                int myIdx = -1;
                if (nameToIdx.TryGetValue(node.Name, out var idx))
                {
                    boneList[idx].ParentIndex = parentBoneIdx;
                    myIdx = idx;
                }
                foreach (var child in node.Children)
                    ResolveParents(child, myIdx >= 0 ? myIdx : parentBoneIdx);
            }
            ResolveParents(sc.RootNode, -1);

            // Step 4: Local bind pose relative to parent bone (paired with SkinnedMeshRenderer accumulation).
            // Root: full global. Child: thisBoneGlobal * Inverse(parentBoneGlobal) so local * parentGlobal == childGlobal.
            for (int i = 0; i < boneList.Count; i++)
            {
                var bone = boneList[i];
                if (!nodeGlobals.TryGetValue(bone.Name, out var myGlobal))
                    myGlobal = SN.Matrix4x4.Identity;

                if (bone.ParentIndex < 0)
                {
                    // Root bone: local = full global (from scene root to this bone)
                    bone.LocalBindTransform = myGlobal;
                }
                else
                {
                    var parentBone = boneList[bone.ParentIndex];
                    if (nodeGlobals.TryGetValue(parentBone.Name, out var parentGlobal)
                        && SN.Matrix4x4.Invert(parentGlobal, out var invParent))
                    {
                        // Paired with SkinnedMeshRenderer: globalChild = local * globalParent
                        bone.LocalBindTransform = myGlobal * invParent;
                    }
                    else
                    {
                        // Fallback: use just the node's own local transform
                        bone.LocalBindTransform = AiToSN(FindNodeByName(sc.RootNode, bone.Name)?.Transform ?? new Matrix4x4());
                    }
                }
                boneList[i] = bone;
            }

            // Build children arrays
            var childrenMap = new Dictionary<int, List<int>>();
            foreach (var b in boneList)
            {
                if (b.ParentIndex >= 0)
                {
                    if (!childrenMap.TryGetValue(b.ParentIndex, out var list))
                    {
                        list = new List<int>();
                        childrenMap[b.ParentIndex] = list;
                    }
                    list.Add(b.Index);
                }
            }
            foreach (var b in boneList)
                b.Children = childrenMap.TryGetValue(b.Index, out var c) ? c.ToArray() : Array.Empty<int>();

            // Root bones = those with ParentIndex == -1
            var roots = boneList.Where(b => b.ParentIndex == -1).Select(b => b.Index).ToArray();

            var skeleton = new Skeleton(boneList.ToArray(), roots);
            Log.Info($"[ModelImporter] Built skeleton with {skeleton.BoneCount} bones, {roots.Length} roots");
            return skeleton;
        }

        /// <summary>Find a node by name in the Assimp node tree.</summary>
        static Node? FindNodeByName(Node root, string name)
        {
            if (string.Equals(root.Name, name, StringComparison.OrdinalIgnoreCase)) return root;
            foreach (var child in root.Children)
            {
                var found = FindNodeByName(child, name);
                if (found != null) return found;
            }
            return null;
        }

        /// <summary>Convert Assimp Matrix4x4 to System.Numerics Matrix4x4.</summary>
        static SN.Matrix4x4 AiToSN(Matrix4x4 m)
        {
            return new SN.Matrix4x4(
                m.A1, m.B1, m.C1, m.D1,
                m.A2, m.B2, m.C2, m.D2,
                m.A3, m.B3, m.C3, m.D3,
                m.A4, m.B4, m.C4, m.D4
            );
        }

        // ── Material saving helpers ──────────────────────────────────────────────

        /// <summary>
        /// Save a runtime Material as a simple .material JSON file.
        /// Returns the project-relative path to the saved file.
        /// </summary>
        static string? SaveMaterialForImport(Material mat, string relModelPath, int partIndex, string meshName)
        {
            try
            {
                var matDir = Path.ChangeExtension(relModelPath, null) + "_Materials";
                var safeName = string.IsNullOrWhiteSpace(meshName) ? $"Material_{partIndex}" : SanitizeFileName(meshName);
                var relPath = Path.Combine(matDir, $"{safeName}.material");

                var absPath = ResolveProjectRelative(relPath);
                if (absPath == null) return null;

#if PLAYER
                // A built player only reads assets. Use the material the editor saved for this part
                // when it was packed, and never write into the (read-only) package.
                {
                    var suffixedRel = Path.Combine(matDir, $"{safeName}_{partIndex}.material");
                    var suffixedAbs = ResolveProjectRelative(suffixedRel);
                    if (suffixedAbs != null && File.Exists(suffixedAbs)) return suffixedRel;
                    return File.Exists(absPath) ? relPath : null;
                }
#else
                // Reuse an already-saved material that has textures rather than overwriting and spamming logs
                // on repeated runtime model loads (e.g. planet vegetation / coral templates).
                // A second mesh part with the same name gets a _partIndex suffix; an existing file that
                // never received textures is rewritten in place once maps are found.
                if (File.Exists(absPath) && !MaterialFileTexturesEmpty(absPath))
                {
                    if (partIndex <= 0)
                        return relPath;

                    relPath = Path.Combine(matDir, $"{safeName}_{partIndex}.material");
                    absPath = ResolveProjectRelative(relPath);
                    if (absPath == null) return null;
                    if (File.Exists(absPath) && !MaterialFileTexturesEmpty(absPath))
                        return relPath;
                }

                var dir = Path.GetDirectoryName(absPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                // Build a simple JSON material file compatible with ProjectService.MaterialsLoad
                var texDict = new Dictionary<string, string>();
                if (mat.Textures != null)
                {
                    foreach (var slot in mat.Textures)
                    {
                        if (slot is RuntimeTexSlot rts && !string.IsNullOrWhiteSpace(rts.SourcePath))
                        {
                            var usage = rts.Usage ?? "Albedo";
                            if (!texDict.ContainsKey(usage))
                                texDict[usage] = rts.SourcePath;
                        }
                    }
                }

                var jsonObj = new Dictionary<string, object>
                {
                    ["name"] = mat.Name ?? safeName,
                    ["type"] = "Material",
                    ["version"] = 1,
                    ["shader"] = mat.ShaderAssetPath ?? "",
                    ["parameters"] = new Dictionary<string, object>
                    {
                        ["Tint"] = new float[] { mat.BaseColor.R / 255f, mat.BaseColor.G / 255f, mat.BaseColor.B / 255f, mat.BaseColor.A / 255f },
                        ["Metallic"] = mat.Metallic,
                        ["Roughness"] = mat.Roughness,
                        ["Transparent"] = mat.Transparent,
                        ["AlphaCutoff"] = mat.AlphaCutoff,
                        ["LumaClip"] = mat.LumaClip
                    },
                    ["textures"] = texDict
                };

                var json = System.Text.Json.JsonSerializer.Serialize(jsonObj, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                if (File.Exists(absPath))
                {
                    try
                    {
                        if (string.Equals(File.ReadAllText(absPath), json, StringComparison.Ordinal))
                            return relPath;
                    }
                    catch { }
                }
                Game_Engine.Core.IO.AtomicFile.WriteAllTextAtomic(absPath, json, keepBackup: false);

                Log.Info($"[ModelImporter] Saved material asset → {relPath}");
                return relPath;
#endif
            }
            catch (Exception ex)
            {
                Log.Warning($"[ModelImporter] Failed to save material: {ex.Message}");
                return null;
            }
        }

        static bool MaterialFileTexturesEmpty(string absPath)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(absPath));
                if (!doc.RootElement.TryGetProperty("textures", out var tx)) return true;
                if (tx.ValueKind == System.Text.Json.JsonValueKind.Object)
                    return !tx.EnumerateObject().Any();
                if (tx.ValueKind == System.Text.Json.JsonValueKind.Array)
                    return tx.GetArrayLength() == 0;
            }
            catch { }
            return true;
        }

        static string SanitizeFileName(string name)
        {
            var chars = name.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char ch = chars[i];
                if (!(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == ' '))
                    chars[i] = '_';
            }
            return new string(chars).Trim();
        }

        // ── Bone name matching helpers ──────────────────────────────────────────

        /// <summary>Common bone name prefixes found in FBX/GLTF models (e.g. Mixamo).</summary>
        private static readonly string[] s_boneNamePrefixes = new[]
        {
            "mixamorig:", "mixamorig_", "Armature|", "Armature_",
            "Bip001_", "Bip01_", "Bip001 ", "Bip01 ",
            "CC_Base_", "Genesis8_", "Genesis3_"
        };

        /// <summary>
        /// Try to find a bone index by name, stripping common prefixes/suffixes if direct lookup fails.
        /// </summary>
        static int FindBoneFlexible(Skeleton skeleton, string channelName)
        {
            // Direct match first
            int idx = skeleton.FindBone(channelName);
            if (idx >= 0) return idx;

            // Strip common prefixes from channel name and try again
            foreach (var prefix in s_boneNamePrefixes)
            {
                if (channelName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    string stripped = channelName.Substring(prefix.Length);
                    idx = skeleton.FindBone(stripped);
                    if (idx >= 0) return idx;
                }
            }

            // Try stripping common prefixes from bone names to match the channel name
            for (int i = 0; i < skeleton.BoneCount; i++)
            {
                var boneName = skeleton.Bones[i].Name;
                foreach (var prefix in s_boneNamePrefixes)
                {
                    if (boneName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        string stripped = boneName.Substring(prefix.Length);
                        if (string.Equals(stripped, channelName, StringComparison.OrdinalIgnoreCase))
                            return i;
                    }
                }
            }

            // Last resort: case-insensitive contains match
            string lower = channelName.ToLowerInvariant();
            for (int i = 0; i < skeleton.BoneCount; i++)
            {
                if (skeleton.Bones[i].Name.ToLowerInvariant().Contains(lower) ||
                    lower.Contains(skeleton.Bones[i].Name.ToLowerInvariant()))
                    return i;
            }

            return -1;
        }

        // ── Animation import ───────────────────────────────────────────────────

        static int ClipSortKey(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path) ?? "";
            if (name.Equals("Idle", StringComparison.OrdinalIgnoreCase)) return 0;
            if (name.Equals("Walk", StringComparison.OrdinalIgnoreCase)) return 1;
            if (name.Equals("Run", StringComparison.OrdinalIgnoreCase)) return 2;
            if (name.Equals("Die", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Death", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Eat", StringComparison.OrdinalIgnoreCase))
                return 20;
            return 10;
        }

        static bool IsLocomotionClip(string name)
            => name.Equals("Idle", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Walk", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Run", StringComparison.OrdinalIgnoreCase);

        static bool IsOneShotState(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            return HasWord(name.ToLowerInvariant(), "die")
                || HasWord(name.ToLowerInvariant(), "death")
                || HasWord(name.ToLowerInvariant(), "attack")
                || HasWord(name.ToLowerInvariant(), "bite");
        }

        static readonly string[] s_looseAnimSuffixes =
        {
            "Idle", "Walk", "Run", "Die", "Eat", "Attack", "Bite", "Death", "Jump", "Swim", "Sleep"
        };

        /// <summary>
        /// Rig file name with animation suffixes removed, so <c>Name_Rig</c> and
        /// <c>name_rig_exp</c> both match clips that start with that stem.
        /// </summary>
        static string AnimationStem(string absModel)
        {
            var stem = Path.GetFileNameWithoutExtension(absModel);
            string[] suffixes = { "_rig_exp", "_rig", "_mesh", "_model", "_skin", "_exp" };
            bool trimmed = true;
            while (trimmed)
            {
                trimmed = false;
                foreach (var suffix in suffixes)
                {
                    if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && stem.Length > suffix.Length)
                    {
                        stem = stem.Substring(0, stem.Length - suffix.Length);
                        trimmed = true;
                        break;
                    }
                }
            }
            return stem;
        }

        /// <summary>
        /// Map a loose clip file name onto Idle, Walk, or Run.
        /// Accepts <c>Name_Idle</c>, <c>Name_IdleA</c>, <c>name_idle_anim</c>, and swim/fly names.
        /// </summary>
        /// <summary>True when <paramref name="word"/> is its own token, so "butterfly" does not count as "fly".</summary>
        static bool HasWord(string lower, string word)
        {
            int i = 0;
            while ((i = lower.IndexOf(word, i, StringComparison.Ordinal)) >= 0)
            {
                bool left = i == 0 || !char.IsLetter(lower[i - 1]);
                int end = i + word.Length;
                bool right = end >= lower.Length || !char.IsLetter(lower[end]);
                if (left && right) return true;
                i = end;
            }
            return false;
        }

        static string StateNameFromFile(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path) ?? "";
            var lower = name.ToLowerInvariant();
            if (HasWord(lower, "fastswim") || HasWord(lower, "fastglide"))
                return "Run";
            if (HasWord(lower, "idle"))
                return "Idle";
            if (HasWord(lower, "walk") || HasWord(lower, "swim") || HasWord(lower, "glide"))
                return "Walk";
            if (HasWord(lower, "run") || HasWord(lower, "fly"))
                return "Run";
            if (HasWord(lower, "attack"))
                return "Attack";
            if (HasWord(lower, "bite"))
                return "Bite";
            if (HasWord(lower, "die") || HasWord(lower, "death"))
                return "Die";
            foreach (var suffix in s_looseAnimSuffixes)
            {
                if (name.EndsWith("_" + suffix, StringComparison.OrdinalIgnoreCase)
                    || name.Equals(suffix, StringComparison.OrdinalIgnoreCase))
                    return suffix;
            }
            return name;
        }
        /// <summary>
        /// Clips shipped as their own FBX (not baked into the rig). Same
        /// <see cref="ImportAnimations"/> path, mapped onto the rig skeleton
        /// and scaled with the rig so the bones stay in the mesh's space.
        /// </summary>
        static List<string> ImportLooseAnimations(string absModel, Skeleton skeleton, string relModel, float vertexScale, List<string> already)
        {
            var saved = new List<string>();
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in already)
            {
                var n = Path.GetFileNameWithoutExtension(path);
                if (!string.IsNullOrEmpty(n)) taken.Add(n);
            }

            foreach (var file in FindLooseAnimationFiles(absModel))
            {
                var state = StateNameFromFile(file);
                if (!taken.Add(state)) continue;
                try
                {
                    using var ctx = new AssimpContext();
                    var pp = PostProcessSteps.Triangulate
                           | PostProcessSteps.JoinIdenticalVertices
                           | PostProcessSteps.LimitBoneWeights;
                    var scene = ctx.ImportFile(file, pp);
                    if (scene == null || !scene.HasAnimations) continue;
                    var paths = ImportAnimations(scene, skeleton, relModel, vertexScale, state);
                    saved.AddRange(paths);
                    if (paths.Count > 0)
                        Log.Info($"[ModelImporter] Loose clip '{state}' from {Path.GetFileName(file)}");
                }
                catch (Exception ex)
                {
                    Log.Warning($"[ModelImporter] Animation '{Path.GetFileName(file)}' failed: {ex.Message}");
                }
            }
            return saved;
        }

        /// <summary>
        /// Loose animation FBX files next to the model or in the sibling Animations folder,
        /// whose names start with <see cref="AnimationStem"/>.
        /// </summary>
        static IEnumerable<string> FindLooseAnimationFiles(string absModel)
        {
            var modelDir = Path.GetDirectoryName(absModel);
            if (string.IsNullOrEmpty(modelDir)) yield break;
            string stem = AnimationStem(absModel);
            if (stem.Length == 0) yield break;

            var dirs = new[]
            {
                Path.Combine(modelDir, "Animations"),
                Path.GetFullPath(Path.Combine(modelDir, "..", "Animations"))
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in dirs)
            {
                if (!Directory.Exists(dir)) continue;
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir, "*.fbx"); }
                catch { continue; }
                foreach (var file in files)
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (!name.StartsWith(stem + "_", StringComparison.OrdinalIgnoreCase)) continue;
                    if (seen.Add(Path.GetFullPath(file)))
                        yield return file;
                }
            }
        }

        /// <summary>Import all animations from the Assimp scene and save as .boneanim files.
        /// Returns a list of project-relative paths to saved .boneanim files.</summary>
        static List<string> ImportAnimations(Scene sc, Skeleton skeleton, string relModelPath, float vertexScale = 1f, string? clipNameOverride = null)
        {
            var savedPaths = new List<string>();
            if (!sc.HasAnimations) return savedPaths;

            var animDir = Path.ChangeExtension(relModelPath, null) + "_Animations";

            for (int ai = 0; ai < sc.AnimationCount; ai++)
            {
                var anim = sc.Animations[ai];
                float ticksPerSec = (float)(anim.TicksPerSecond > 0 ? anim.TicksPerSecond : 24.0);
                float duration = (float)(anim.DurationInTicks / ticksPerSec);

                string clipName;
                if (!string.IsNullOrWhiteSpace(clipNameOverride))
                    clipName = sc.AnimationCount == 1 ? clipNameOverride : $"{clipNameOverride}_{ai}";
                else if (!string.IsNullOrEmpty(anim.Name))
                    clipName = anim.Name;
                else
                    clipName = $"Anim_{ai}";

                var clip = new BoneAnimationClip
                {
                    Name = clipName,
                    Duration = duration,
                    // One-shots should not loop — fauna death / attack hold the last frame.
                    Loop = !IsOneShotState(clipName)
                };

                // FBX joints are split into $AssimpFbx$ Translation / Rotation / Scaling
                // nodes. Those are not extra copies of the bone — the rotation that
                // holds the mesh together lives on the Rotation node, and the offset
                // lives on the Translation node. Sample the whole node tree and fold
                // the chain into one local pose per skeleton bone, same as bind pose.
                var channels = new Dictionary<string, NodeAnimationChannel>(StringComparer.OrdinalIgnoreCase);
                foreach (var channel in anim.NodeAnimationChannels)
                {
                    if (!channels.ContainsKey(channel.NodeName))
                        channels[channel.NodeName] = channel;
                }

                var times = new SortedSet<float>();
                foreach (var channel in channels.Values)
                {
                    foreach (var k in channel.PositionKeys) times.Add((float)(k.Time / ticksPerSec));
                    foreach (var k in channel.RotationKeys) times.Add((float)(k.Time / ticksPerSec));
                    foreach (var k in channel.ScalingKeys) times.Add((float)(k.Time / ticksPerSec));
                }
                if (times.Count == 0) continue;

                var tracks = new BoneTrack?[skeleton.BoneCount];
                float lastTime = times.Max;
                foreach (var t in times)
                {
                    float tTicks = t * ticksPerSec;
                    var globals = new Dictionary<string, SN.Matrix4x4>(StringComparer.OrdinalIgnoreCase);
                    EvalAnimatedGlobals(sc.RootNode, SN.Matrix4x4.Identity, channels, tTicks, globals);

                    for (int bi = 0; bi < skeleton.BoneCount; bi++)
                    {
                        var bone = skeleton.Bones[bi];
                        if (!TryGetAnimatedGlobal(globals, bone.Name, out var mine)) continue;

                        // Same fit as NormalizeSkinnedBind: scale world translations, then
                        // rebuild the local. Scaling the local translation after decompose
                        // leaves rotated joints in a different space than the mesh.
                        if (Math.Abs(vertexScale - 1f) > 0.0001f)
                            ScaleWorldTranslation(ref mine, vertexScale);

                        SN.Matrix4x4 local;
                        int parent = bone.ParentIndex;
                        if (parent >= 0 && TryGetAnimatedGlobal(globals, skeleton.Bones[parent].Name, out var parentGlobal))
                        {
                            if (Math.Abs(vertexScale - 1f) > 0.0001f)
                                ScaleWorldTranslation(ref parentGlobal, vertexScale);
                            if (!SN.Matrix4x4.Invert(parentGlobal, out var invParent))
                                continue;
                            local = mine * invParent;
                        }
                        else if (parent < 0)
                            local = mine;
                        else
                            continue;

                        if (!SN.Matrix4x4.Decompose(local, out var scl, out var rot, out var pos))
                            continue;

                        var track = tracks[bi];
                        if (track == null)
                        {
                            track = new BoneTrack { BoneName = bone.Name, BoneIndex = bi };
                            tracks[bi] = track;
                        }
                        else if (track.Keyframes.Count > 0)
                        {
                            var prev = track.Keyframes[track.Keyframes.Count - 1];
                            if (SN.Quaternion.Dot(prev.Rotation, rot) < 0f)
                                rot = new SN.Quaternion(-rot.X, -rot.Y, -rot.Z, -rot.W);
                            bool held = (prev.Position - pos).LengthSquared() < 1e-8f
                                     && (prev.Scale - scl).LengthSquared() < 1e-8f
                                     && MathF.Abs(SN.Quaternion.Dot(prev.Rotation, rot)) > 0.99999f;
                            if (held && t < lastTime - 1e-5f) continue;
                        }

                        track.Keyframes.Add(new BoneKeyframe(t, pos, rot, scl));
                    }
                }

                for (int bi = 0; bi < tracks.Length; bi++)
                {
                    if (tracks[bi] != null && tracks[bi]!.Keyframes.Count > 0)
                        clip.Tracks.Add(tracks[bi]!);
                }

                if (clip.Tracks.Count > 0)
                {
                    var relPath = Path.Combine(animDir, $"{clip.Name}.boneanim");
                    if (File.Exists(relPath))
                    {
                        savedPaths.Add(relPath);
                    }
                    else
                    {
                        try
                        {
                            BoneAnimationClipAsset.Save(clip, relPath);
                            savedPaths.Add(relPath);
                            Log.Info($"[ModelImporter] Saved bone animation '{clip.Name}' ({clip.Tracks.Count} tracks, {duration:F2}s) → {relPath}");
                        }
                        catch (Exception ex)
                        {
                            Log.Warning($"[ModelImporter] Failed to save animation '{clip.Name}': {ex.Message}");
                        }
                    }
                }
            }

            return savedPaths;
        }

        /// <summary>Scale the translation of a world matrix. Rotation and scale stay so the bind and the clip share one space.</summary>
        static void ScaleWorldTranslation(ref SN.Matrix4x4 m, float s)
        {
            m.M41 *= s;
            m.M42 *= s;
            m.M43 *= s;
        }

        /// <summary>
        /// Bone lookup that also accepts a namespace prefix (<c>Armature|Name</c> or <c>mixamorig:Name</c>).
        /// </summary>
        static bool TryGetAnimatedGlobal(Dictionary<string, SN.Matrix4x4> globals, string boneName, out SN.Matrix4x4 global)
        {
            if (globals.TryGetValue(boneName, out global)) return true;
            foreach (var kv in globals)
            {
                if (BoneNamesMatch(kv.Key, boneName))
                {
                    global = kv.Value;
                    return true;
                }
            }
            global = default;
            return false;
        }

        static bool BoneNamesMatch(string a, string b)
        {
            if (a.Equals(b, StringComparison.OrdinalIgnoreCase)) return true;
            return StripBonePrefix(a).Equals(StripBonePrefix(b), StringComparison.OrdinalIgnoreCase);
        }

        static string StripBonePrefix(string name)
        {
            int cut = Math.Max(name.LastIndexOf(':'), name.LastIndexOf('|'));
            return cut >= 0 && cut < name.Length - 1 ? name.Substring(cut + 1) : name;
        }

        /// <summary>
        /// World-from-root for every node, with animation channels replacing the node
        /// transform. Pivot nodes stay in the chain so a joint's rotation and translation
        /// both reach the skeleton bone.
        /// </summary>
        static void EvalAnimatedGlobals(
            Node node,
            SN.Matrix4x4 parentGlobal,
            Dictionary<string, NodeAnimationChannel> channels,
            float ticks,
            Dictionary<string, SN.Matrix4x4> globals)
        {
            SN.Matrix4x4 local;
            if (channels.TryGetValue(node.Name, out var channel))
            {
                var pos = SamplePosition(channel, ticks);
                var rot = SampleRotation(channel, ticks);
                var scl = SampleScale(channel, ticks);
                local = SN.Matrix4x4.CreateScale(scl)
                      * SN.Matrix4x4.CreateFromQuaternion(rot)
                      * SN.Matrix4x4.CreateTranslation(pos);
            }
            else
                local = AiToSN(node.Transform);

            var global = local * parentGlobal;
            globals[node.Name] = global;
            foreach (var child in node.Children)
                EvalAnimatedGlobals(child, global, channels, ticks, globals);
        }

        static SN.Vector3 SamplePosition(NodeAnimationChannel ch, float ticks)
        {
            if (ch.PositionKeyCount == 0) return SN.Vector3.Zero;
            if (ch.PositionKeyCount == 1 || ticks <= ch.PositionKeys[0].Time)
            {
                var k = ch.PositionKeys[0].Value;
                return new SN.Vector3(k.X, k.Y, k.Z);
            }
            if (ticks >= ch.PositionKeys[^1].Time)
            {
                var k = ch.PositionKeys[^1].Value;
                return new SN.Vector3(k.X, k.Y, k.Z);
            }

            for (int i = 0; i < ch.PositionKeyCount - 1; i++)
            {
                if (ch.PositionKeys[i + 1].Time >= ticks)
                {
                    var k0 = ch.PositionKeys[i];
                    var k1 = ch.PositionKeys[i + 1];
                    float seg = (float)(k1.Time - k0.Time);
                    float t = seg > 0 ? (float)((ticks - k0.Time) / seg) : 0f;
                    var a = new SN.Vector3(k0.Value.X, k0.Value.Y, k0.Value.Z);
                    var b = new SN.Vector3(k1.Value.X, k1.Value.Y, k1.Value.Z);
                    return SN.Vector3.Lerp(a, b, t);
                }
            }

            var last = ch.PositionKeys[^1].Value;
            return new SN.Vector3(last.X, last.Y, last.Z);
        }

        static SN.Quaternion SampleRotation(NodeAnimationChannel ch, float ticks)
        {
            if (ch.RotationKeyCount == 0) return SN.Quaternion.Identity;
            if (ch.RotationKeyCount == 1 || ticks <= ch.RotationKeys[0].Time)
            {
                var k = ch.RotationKeys[0].Value;
                return new SN.Quaternion(k.X, k.Y, k.Z, k.W);
            }
            if (ticks >= ch.RotationKeys[^1].Time)
            {
                var k = ch.RotationKeys[^1].Value;
                return new SN.Quaternion(k.X, k.Y, k.Z, k.W);
            }

            for (int i = 0; i < ch.RotationKeyCount - 1; i++)
            {
                if (ch.RotationKeys[i + 1].Time >= ticks)
                {
                    var k0 = ch.RotationKeys[i];
                    var k1 = ch.RotationKeys[i + 1];
                    float seg = (float)(k1.Time - k0.Time);
                    float t = seg > 0 ? (float)((ticks - k0.Time) / seg) : 0f;
                    var a = new SN.Quaternion(k0.Value.X, k0.Value.Y, k0.Value.Z, k0.Value.W);
                    var b = new SN.Quaternion(k1.Value.X, k1.Value.Y, k1.Value.Z, k1.Value.W);
                    return SN.Quaternion.Slerp(a, b, t);
                }
            }

            var last = ch.RotationKeys[^1].Value;
            return new SN.Quaternion(last.X, last.Y, last.Z, last.W);
        }

        static SN.Vector3 SampleScale(NodeAnimationChannel ch, float ticks)
        {
            if (ch.ScalingKeyCount == 0) return SN.Vector3.One;
            if (ch.ScalingKeyCount == 1 || ticks <= ch.ScalingKeys[0].Time)
            {
                var k = ch.ScalingKeys[0].Value;
                return new SN.Vector3(k.X, k.Y, k.Z);
            }
            if (ticks >= ch.ScalingKeys[^1].Time)
            {
                var k = ch.ScalingKeys[^1].Value;
                return new SN.Vector3(k.X, k.Y, k.Z);
            }

            for (int i = 0; i < ch.ScalingKeyCount - 1; i++)
            {
                if (ch.ScalingKeys[i + 1].Time >= ticks)
                {
                    var k0 = ch.ScalingKeys[i];
                    var k1 = ch.ScalingKeys[i + 1];
                    float seg = (float)(k1.Time - k0.Time);
                    float t = seg > 0 ? (float)((ticks - k0.Time) / seg) : 0f;
                    var a = new SN.Vector3(k0.Value.X, k0.Value.Y, k0.Value.Z);
                    var b = new SN.Vector3(k1.Value.X, k1.Value.Y, k1.Value.Z);
                    return SN.Vector3.Lerp(a, b, t);
                }
            }

            var last = ch.ScalingKeys[^1].Value;
            return new SN.Vector3(last.X, last.Y, last.Z);
        }
    }
}
