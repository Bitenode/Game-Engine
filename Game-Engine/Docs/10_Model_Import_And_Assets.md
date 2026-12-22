# Game Engine — Model Import and Asset Pipeline

## 3D Model Import

The engine uses **AssimpNet** (the .NET binding for the Open Asset Import Library) to load 3D models from a wide variety of formats, including support for skeletal meshes, bone animations, and multi-material objects.

### Supported Formats
| Format | Extensions        | Notes                                |
|--------|-------------------|--------------------------------------|
| FBX    | `.fbx`            | Autodesk FBX (most common, best skeletal support) |
| OBJ    | `.obj`            | Wavefront OBJ (with `.mtl` material file)        |
| glTF   | `.gltf`, `.glb`   | glTF 2 via AssimpNet 5. FBX and DAE remain the best path for skinned clips |
| DAE    | `.dae`            | Collada (recommended for shipped Standard Assets such as **StarterCharacter**) |

AssimpNet supports additional formats beyond these — any format that the Assimp library can read will work. For skinned characters with baked clips, **FBX** or **Collada (`.dae`)** are still the most tested paths. glTF 2 imports through AssimpNet 5.

### How to Import
1. **Right-click** in the Hierarchy Panel
2. Select **Import Model**
3. Choose a 3D model file from the file dialog
4. The model is imported as a GameObject hierarchy with meshes, materials, and optionally skeleton/animations

---

## Import Process

```
Model File (.fbx, .obj, .gltf, .glb, .dae)
    │
    ▼
AssimpNet Library (Post-Processing)
    │
    ├─► Triangulate all faces (quads → triangles)
    ├─► Join identical vertices (deduplication)
    ├─► Generate smooth normals (if missing)
    ├─► Improve cache locality (vertex reordering)
    ├─► Remove redundant materials
    ├─► Limit bone weights (max 4 per vertex)
    │
    ▼
ModelImporter
    │
    ├─► Extract meshes (vertices, normals, UVs, indices)
    ├─► Extract materials (colors, textures, PBR values)
    ├─► Build skeleton (bone hierarchy from node tree)
    ├─► Extract bone animations (save as .boneanim files)
    ├─► Create GameObject per node
    ├─► Assign MeshFilter + MeshRenderer + MeshCollider per mesh
    ├─► Create SkinnedMeshRenderer for skeletal meshes
    ├─► Create Animator with imported animation states
    ├─► Normalize scale (static meshes: ~1 unit radius; skinned: bind-pose bake + fit)
    ├─► Resolve and save material files
    └─► Convert texture paths to project-relative
    │
    ▼
Scene Graph (ready to use)
```

### Runtime / gameplay import

`ModelImporter.ImportModel(path)` runs the **full** Assimp pipeline (material sidecars, skeleton/animation extraction when present). It is safe to call from a **background thread** (`Task.Run`); the editor’s Hierarchy **Import Model** path already schedules heavy imports off the UI thread. Attach the returned `GameObject` to the scene from the game thread after import completes. For repeated draws of the same file, prefer `LoadModelMeshParts` / the `Library/Cache/Meshes/` cache described below.

### Assimp Post-Processing Flags
| Flag | Purpose |
|------|---------|
| `Triangulate` | Convert all polygon faces to triangles |
| `JoinIdenticalVertices` | Merge duplicate vertices |
| `GenerateSmoothNormals` | Compute smooth normals if none exist |
| `ImproveCacheLocality` | Reorder vertices for GPU cache efficiency |
| `RemoveRedundantMaterials` | Eliminate unused materials |
| `LimitBoneWeights` | Clamp to 4 bones per vertex (GPU skinning limit) |

### Binary Mesh Import Cache (`MeshImportCache`)
To make scene reloads fast without re-running Assimp on every launch, `ModelImporter.LoadModelMeshParts()` checks a versioned binary cache (`GEMC` v1) stored in `<ProjectRoot>/Library/Cache/Meshes/` (or `%LOCALAPPDATA%/GameEngine/MeshCache/` when no project is open). Each cache entry is keyed by a SHA-256 hash of the normalized model path, file size, UTC last-write timestamp, Assimp post-processing flags, and cache format version, and stores all mesh geometry buffers (vertices, normals, UV0/UV2, triangle/line indices, bone weights/indices, and optional shared skeleton). Corrupt or stale cache files are automatically deleted and regenerated from Assimp.

**Cooked meshes in builds.** With **Pre-import meshes and compress textures** on in Build Settings, every model in the build is imported once in the editor and shipped in this format under `Data/Cooked/Meshes/`, listed in `Data/Cooked/manifest.json` by project-relative path with the source's SHA-256 hash, size and import flags (`Core/Importers/CookedAssets.cs`). The player checks the manifest before its local cache: a matching entry is loaded without running Assimp, and anything that does not match (different size or flags, unreadable cooked file, newer manifest version) falls back to importing the source. See [12 — Build Settings](12_Build_Settings.md#asset-cooking).

**Import failures in the editor** are logged once per model file as a Console warning (`[Import] Model '<path>' could not be loaded for the scene; its mesh stays empty. ...`), instead of the model silently appearing empty.

---

## Resulting Hierarchy

### Static Model (No Skeleton)
A multi-part model creates a tree of GameObjects:
```
ModelName (root — Transform only)
├── Part_0 (MeshFilter + MeshRenderer + MeshCollider)
│   └── Material: resolved from model or saved as .material file
├── Part_1 (MeshFilter + MeshRenderer + MeshCollider)
│   └── Material: resolved from model or saved as .material file
└── Part_2 (MeshFilter + MeshRenderer + MeshCollider)
    └── Material: resolved from model or saved as .material file
```

### Skeletal Model (With Bones)
Models with skeletons create a flattened hierarchy to avoid double-transformation:
```
ModelName (root — Transform only)
├── SkinnedMesh_0 (MeshFilter + SkinnedMeshRenderer)
│   └── Bone data embedded in Mesh
├── Animator (animation state machine)
└── (Bone hierarchy is stored internally, not as GameObjects)
```

**Flattening:** Skinned meshes are moved to the root level to prevent the parent transform from being applied twice (once by the hierarchy and once by the bone matrices).

### Per-Part Data
Each mesh part's `MeshFilter` stores:
| Property | Description |
|----------|-------------|
| `ModelPath` | Project-relative path to the source model file |
| `ModelPartIndex` | Which mesh from the model (0, 1, 2, ...) |
| `Mesh` | The loaded vertex/triangle data |

---

## Material Import

For each material in the model file, the importer extracts and converts properties:

### Property Extraction
| Source (Assimp) | Target (Engine) | Notes |
|-----------------|-----------------|-------|
| Diffuse color | `BaseColor` | Near-black colors overridden to white (common FBX issue) |
| Opacity/transparency | `Transparent` | Detected from opacity maps or alpha channels |
| Diffuse texture | `Albedo` slot | Primary color texture |
| Normal map | `Normal` slot | Bump/normal map |
| Specular map | `Specular` slot | Specular highlights |
| Opacity map | `Opacity` slot | Per-pixel transparency |

### Texture Resolution
The importer tries multiple paths to find texture files:

1. **Relative to model** — path as stored in the model file
2. **Filename search** — search the model folder (and parent) for an exact filename match
3. **Stem fallback** — if the FBX points at `name.tga` but disk has `name_col_unity.tga`, match files that start with the same stem plus `_`, `-`, or `.`
4. **Assets folder** — search in the project's `Assets/` directory (paths under `Icons/` or `Icon/` are deprioritized so UI inventory art is not bound as 3D albedo)
5. **Embedded textures** — extract from the model file and save to disk as separate images

### Multi-part buildings and glass (FBX landmarks)

Architectural FBX files often split **opaque shells** (walls, floors) and **transparent panes** (glass) across sibling mesh nodes. Hierarchy import keeps one `MeshFilter` + `MeshRenderer` per Assimp mesh; biome **LandmarkPOI** streaming adds a `MeshCollider` on each mesh node (except nodes whose name contains `door`).

During static import, `ModelImporter` applies extra render rules:

| Material / mesh | Import behavior |
|-----------------|-----------------|
| Opaque shell | `AlphaCutoff` cleared; **`DoubleSided` enabled** so thin interior faces still occlude glass behind a wall |
| Glass / window (`glas`, `window` in material name) | Transparent materials stay in the **transparent** queue; **`DoubleSided`** so panes read from inside and outside |
| Assimp `TwoSided` flag | Honored when present on the source material |

Streamed landmarks call `ModelImporter.ImportModel` at runtime — the same rules apply without requiring a manual prefab pass.

### Filename Pattern Guessing
When Assimp metadata doesn't specify texture usage, the importer guesses from filename patterns:

| Pattern | Assigned Usage |
|---------|---------------|
| `_col`, `_color`, `_albedo`, `_diffuse`, `_base` | Albedo |
| `_nrm`, `_normal`, `_norm`, `_bump` | Normal |
| `_rough`, `_roughness` | Roughness |
| `_met`, `_metallic`, `_metal` | Metallic |
| `_ao`, `_occlusion`, `_ambient` | Occlusion |
| `_emissive`, `_emission`, `_glow` | Emission |
| `_spec`, `_specular` | Specular |
| `_opacity`, `_alpha`, `_trans` | Opacity |

### Material Saving
Imported materials are saved as `.material` files next to the model in the project, enabling re-editing through the Inspector. If a `.material` file already exists but its texture list is empty, the importer **rewrites it in place** once matching maps are found (a second mesh with the same material name still gets a `_partIndex` suffix).

**Pack albedo fallback:** when no `_Col` / `_Albedo` pattern matches, `MaterialUtil` searches the project for a texture whose filename equals the material name (common in animal asset packs).

---

## Skeletal Mesh Import

### Skeleton Building
When a model contains bones, the importer builds a skeleton:

1. **Node tree traversal** — Assimp provides a node hierarchy representing the skeleton
2. **Bone identification** — nodes referenced by mesh bone data are marked as bones
3. **Intermediate nodes** — non-bone nodes between bone nodes are preserved in the hierarchy
4. **Offset matrices** — each bone stores an inverse bind pose matrix for skinning

### Bone Weight Handling
| Aspect | Detail |
|--------|--------|
| **Max bones per vertex** | 4 (limited by GPU skinning layout) |
| **Weight normalization** | Weights are normalized so they sum to 1.0 |
| **Bind-pose bake** | Skinned vertices are transformed through the bind-pose palette so body, eyes, and other sub-meshes share one model space before fit |
| **Rigid sub-meshes** | Meshes without bone weights are baked with their node global transform, then pinned to the nearest bone |
| **Vertex layout** | Skinned: 64 bytes (Position3 + Normal3 + UV2 + BoneIdx4 + BoneWeight4) |

### Flexible Bone Name Matching
The importer handles cross-format bone naming inconsistencies:
- Strips common prefixes (e.g., `mixamorig:`, `Armature|`)
- Case-insensitive matching
- Handles naming differences between FBX, glTF, and Collada exports

---

## Bone Animation Import

### Animation Extraction
When a model contains animations, each animation clip is extracted:

1. **Clip discovery** — Assimp provides named animation clips with duration and keyframes
2. **Channel extraction** — the full FBX node tree is sampled (including `$AssimpFbx$` Translation / Rotation / Scaling pivot nodes), then folded into one local pose per skeleton bone
3. **Loose clips** — additional FBX files beside the rig (`Animations/{Stem}_Idle.fbx`, `{Stem}_Walk.fbx`, `{Stem}_idle_anim.fbx`, etc. or sibling `../Animations/`) are imported onto the same skeleton and merged into the auto-Animator. Clip names are mapped to **Idle**, **Walk**, or **Run** using whole-word tokens (so names like `butterfly` are not treated as `fly`).
4. **Clip / bind alignment** — loose clips use the same fit scale as the rig: animation world translations are scaled before local pose is rebuilt, matching `NormalizeSkinnedBind`.
5. **File saving** — clips are saved as `.boneanim` files alongside the model
6. **Animator creation** — an `Animator` component is auto-created with states for each clip (Idle / Walk / Run sorted first; default state prefers locomotion clips)

### .boneanim Format
Each animation clip is stored as a separate file containing:
- Animation name and duration
- Per-bone keyframe data (position, rotation, scale at specific timestamps)
- Ticks per second (for time conversion)

### Animator Auto-Setup
When animations are detected during import:
1. An `Animator` component is added to the root GameObject
2. Each imported animation becomes an animation state
3. **Idle**, **Walk**, or **Run** (in that order) becomes the default state when present; otherwise the first clip is used
4. Transitions between states can be configured in the Animation panel
5. `StateList` entries (name + `.boneanim` path) are written when the scene is saved

**Skinning note:** `BonePose.IsSet` marks bones that were actually keyed in a clip. Unset bones keep their bind pose during playback — required for FBX rigs where translation and rotation live on separate pivot nodes.

### Shipped learning character — StarterCharacter
`Standard Assets/Characters/StarterCharacter/` is a CC0 blocky skinned dummy with albedo atlas and four baked clips (**Idle**, **Walk**, **Run**, **Wave**).

| File | Purpose |
|------|---------|
| `StarterCharacter.dae` | **Import this** — mesh, skeleton, material, and matrix-based bone clips. This is the tested path |
| `StarterCharacter.gltf` + `.bin` | Source copy. glTF 2 can load through AssimpNet 5; DAE is still the shipped import |
| `textures/StarterCharacter_albedo.png` | 512×512 albedo atlas |
| `{import folder}/StarterCharacter_Animations/*.boneanim` | Clips written on import |

After import, preview clips in the **Animation** panel (Scene View) or press **Play** in the Game View. See [02 — Editor Guide](02_Editor_Guide.md#animation-panel).

---

## Scale Normalization

### Static meshes (no skeleton)

1. The importer finds the largest **3D** extent (length from origin: √(x²+y²+z²)) across all meshes — not XZ-only — so thin Y-up props (tools, handles) are not stretched into spikes.
2. Vertices are scaled by `1 / maxRadius` so the model fits roughly inside a ~1 unit radius.
3. Materials and colliders use the scaled vertex data.

### Skinned meshes (skeleton present)

Static normalization is **not** applied during vertex conversion. Instead:

1. Meshes stay in file space while the skeleton bind pose is built from the Assimp node tree.
2. **`NormalizeSkinnedBind`** runs once per import:
   - Skinned vertices are baked through `OffsetMatrix × bindWorld` (bind-pose model positions).
   - Rigid sub-meshes (no weights) are baked with their mesh-node transform.
   - The combined bounds are scaled to ~1 unit **3D** radius (same rule as static meshes).
   - Bind-pose `LocalBindTransform` and `OffsetMatrix` are rebuilt in that fitted space.
3. Loose animation clips reuse the same fit factor on **world translations** before local keys are written.

**Why:** Many FBX rigs store huge mesh-node scale only in the inverse bind matrix. Scaling vertices early without rebaking bind data leaves characters tens of times too large at `Transform.Scale = (1,1,1)`. Planet **fauna size** is controlled separately on each **FaunaLayer** node in the biome graph (`Scale`, default `1`), not by hard-coded species tables in the engine.

### Runtime scale

After import, use the GameObject **Transform > Scale** or gameplay systems (e.g. biome graph fauna **Scale**) for art direction. Re-import or delete cached `_Animations` / `.material` sidecars if you change the rig and need a fresh bind bake.

---

## Built-In Primitive Meshes

The engine can create procedural meshes without importing any files:

| Primitive    | Method                    | Parameters                     |
|--------------|---------------------------|--------------------------------|
| **Cube**     | `Mesh.CreateCube()`       | Size                           |
| **Sphere**   | `Mesh.CreateUvSphere()`   | Radius, segments, rings        |
| **Cylinder** | `Mesh.CreateCylinder()`   | Radius, height, segments       |
| **Cone**     | `Mesh.CreateCone()`       | Radius, height, segments       |
| **Quad**     | `Mesh.CreateQuad()`       | Size (single face)             |
| **Plane**    | `Mesh.CreatePlane()`      | Size, subdivisions             |

### Creating Primitives
**In the Editor:**
- Hierarchy Panel > Right-click > Create > (Cube, Sphere, Cylinder, Cone, Quad, Plane)

**In Code:**
```csharp
var mesh = Mesh.CreateUvSphere(1.0f, 32, 16);  // radius, segments, rings
var mesh = Mesh.CreateCylinder(0.5f, 2.0f, 16); // radius, height, segments
var mesh = Mesh.CreateCone(1.0f, 2.0f, 16);     // radius, height, segments
```

### Mesh Data Structure
Each `Mesh` contains:

| Field | Type | Description |
|-------|------|-------------|
| `Vertices` | `Vector3[]` | Vertex positions |
| `Normals` | `Vector3[]` | Surface normals (per-vertex) |
| `UVs` | `Vector2[]` | Texture coordinates |
| `TriIndices` | `int[]` | Triangle index buffer (groups of 3) |
| `LineIndices` | `int[]` | Wireframe line index buffer (groups of 2) |
| `BoneIndices` | `int[]` | Bone indices per vertex (skinned meshes, 4 per vertex) |
| `BoneWeights` | `float[]` | Bone weights per vertex (skinned meshes, 4 per vertex) |
| `MeshKind` | `enum` | Shape type identifier (for LOD) |
| `TessA` / `TessB` | `int` | Tessellation parameters (for LOD) |

### Normal Recalculation
`RecalculateNormalsSmooth()` computes area-weighted smooth normals:
1. For each triangle, compute the **face normal** (cross product of edges)
2. Weight the normal by the **triangle area** (larger triangles contribute more)
3. Accumulate weighted normals per vertex (shared vertices average their face normals)
4. Normalize the result to unit length

This produces smooth shading across shared vertices, avoiding hard edges.

### Viewport LOD for Primitives
Procedural meshes support dynamic tessellation based on screen-space size:

| Mesh Kind | LOD Method | Behavior |
|-----------|------------|----------|
| Sphere | `SuggestSphereTesselation()` | Returns (longitude, latitude) segment counts based on projected radius |
| Cylinder | `SuggestRadialTessellation()` | Returns side count based on projected radius |
| Cone | `SuggestRadialTessellation()` | Returns side count based on projected radius |

**How it works:**
1. `Projection.EstimateProjectedRadiusPx()` computes the on-screen pixel radius of the mesh
2. Based on the pixel size, appropriate tessellation parameters are chosen
3. If the current mesh has fewer segments than needed, `MeshFilter.Mesh` is replaced with a higher-detail version
4. Default projection surface: 1920 × 1080 pixels

---

## Asset File Types

| Extension        | Type         | Description                          |
|------------------|--------------|--------------------------------------|
| `.scene`         | Scene        | Scene hierarchy and component data   |
| `.material`      | Material     | Material properties and texture references |
| `.cs`            | Script       | C# source code (game logic, extensions) |
| `.fbx`           | Model        | 3D model (Autodesk FBX)             |
| `.obj`           | Model        | 3D model (Wavefront OBJ)            |
| `.gltf` / `.glb` | Model       | 3D model (Khronos glTF 2.0)         |
| `.dae`           | Model        | 3D model (Collada)                   |
| `.png`           | Texture      | Image (lossless compression)         |
| `.jpg` / `.jpeg` | Texture      | Image (lossy compression)            |
| `.bmp`           | Texture      | Image (uncompressed bitmap)          |
| `.psd` / `.psb`  | Texture      | Photoshop (decoded via Magick at runtime; preview in Inspector) |
| `.tga`           | Texture      | Targa image                          |
| `.dds`           | Texture      | Compressed texture (decoded for preview) |
| `.terrain.json`  | Terrain      | Terrain heightmap, layers, and splatmap data |
| `.boneanim`      | Animation    | Bone animation clip data             |
| `.dll`           | Assembly     | Compiled script assembly (auto-generated) |
| `.shader`        | Shader       | Custom GLSL shader (Cook-Torrance PBR, etc.) |
| `.shadergraph`   | Shader Graph | Visual shader node graph (JSON format) |
| `.biomegraph`    | Planet       | Biome graph for `PlanetTerrain`      |
| `.blueprint`     | Scripting    | Visual Blueprint graph               |
| `input.bindings.json` | Config  | Input axis and action bindings            |
| `.asset`         | Data         | `DataAsset` JSON (`$type` + fields); ships in builds |
| `.strings.csv` / `.strings.json` | Localization | String table (`key,en,fr,…`) |
| `<image>.import.json` | Sidecar | Texture import settings (hidden in the Project panel; moves with the image) |
| `ProjectSettings/AssetDatabase.json` | Config | File identity database used to detect moves made outside the editor |

### Renames and moves
Renaming or moving assets in the Project panel rewrites all references to them (scenes, prefabs, materials, data assets, other JSON, the open scene) and carries `.import.json` / `.meta` sidecars along, as one undo step. Moves made in Explorer are detected on project open or **Refresh** (name + size + content hash). When a missing path matches several same-named files, `AssetPathRemap` picks the candidate with the longest matching folder suffix and logs a warning listing all candidates. See [Editor Guide — Rename-safe asset references](02_Editor_Guide.md#rename-safe-asset-references).

`AssetDatabase` keeps path and GUID indexes in memory, so lookups do not scan the database. The scan on project open runs on a worker thread (`AssetDatabase.RefreshInBackground`); references to files moved outside the editor are rewritten afterwards on the engine thread, including the open scene.

---

## Project Panel File Operations

Single-click **materials**, **prefabs**, **models**, and **images** previews them in the Inspector. **Double-click** (or context **Open**, or **Ctrl+O** Quick open) dispatches to the correct editor tab or Inspector mode. See [Editor Guide — Selecting vs opening assets](02_Editor_Guide.md#selecting-vs-opening-assets).

| Action                    | How                                      | Opens With |
|---------------------------|------------------------------------------|------------|
| **Preview asset**         | Single-click material / prefab / model / image | Inspector asset mode |
| **Open script**           | Double-click / Open `.cs`                | Script Editor |
| **Load scene**            | Double-click / Open `.scene`             | Editor (replaces current scene; unsaved prompt) |
| **Shader / graphs**       | Double-click / Open `.shader`, `.shadergraph`, `.biomegraph`, `.blueprint`, `.boneanim` | Shader Editor, Biome Graph, Blueprint, or Animation tab |
| **Create script**         | **+** flyout > New C# Script              | Creates template `.cs` file |
| **Create scene**          | **Empty Scene** toolbar, or **+** > New Scene | Creates empty `.scene` file |
| **Create material**       | **+** flyout > New Material               | Creates default `.material` file |
| **Create folder**         | **+** flyout > New Folder                 | Creates subdirectory |
| **Import files**          | **+** flyout > Import Files               | Opens file dialog |
| **Reveal in Explorer**    | Right-click > Reveal in Explorer          | OS file manager |
| **Refresh**               | Right-click > Refresh                    | Reloads file tree |
| **Drag into scene**       | Drag model or `.prefab` to Scene / Hierarchy | Import or instantiate (see Editor Guide) |

---

## TextureBridge

`TextureBridge` handles conversion between engine `Texture2D` objects and Avalonia `Bitmap` objects for display in the UI. This is used for:
- Texture thumbnails in the Inspector's material editor and **Texture Asset** preview (including PSD/PSB)
- Terrain layer texture previews
- Tree asset preview images

Uses SkiaSharp for image decoding and format conversion between GPU textures and UI bitmaps.

---

## ImageUtil

`ImageUtil` provides helpers for image processing:
- Loading images from disk paths
- Converting between color formats (BGRA ↔ RGBA)
- Resizing and sampling operations
- Image format detection

---

## Resource Caching

The `ResourceCache` system prevents duplicate GPU uploads and manages GPU resource lifetimes:

| Step | Description |
|------|-------------|
| 1. **First render** | When a `Mesh` or `Texture2D` is first needed, it's uploaded to the GPU |
| 2. **Caching** | The GPU handle (`GPUMesh` or `GPUTexture`) is cached by object reference |
| 3. **Reuse** | Subsequent renders reuse the cached GPU resource (zero upload cost) |
| 4. **Dirty tracking** | When a mesh is modified (e.g., terrain editing), `MarkMeshDirty()` triggers re-upload |
| 5. **Fallback** | Missing textures use a 1x1 white fallback texture |
| 6. **Per-context** | Each GL context (SceneView, GameView) has its own cache to avoid cross-context issues |
| 7. **Eviction** | Orphaned resources (no longer referenced) are periodically cleaned up |
