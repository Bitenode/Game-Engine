# Engine 1.0.3 Orrery — Planet System

## Overview

The planet system provides a cube-sphere world whose **outer crust is a height cubemap** (six faces) with a **biome-baked splatmap**. Caves and underground dig live only in a **crust band** under that heightfield (`CaveDepth`), not as solid rock to the core.

On graph apply, `PlanetCubemapBaker` builds:
- **Height cubemap** — meters above `Radius` (mesh-driving source of truth)
- **Height dig deltas** — separate 6-face float maps so rebaking biomes does not wipe sculpt
- **Splat cubemap** — 8 layer weights (two RGBA faces per cube face), baked from biome blends
- Companion **`PlanetClimateAtlas`** — temp/moist/biome LUTs for climate helpers (not mesh-driving)

Each face quadtree leaf generates a **heightfield shell** from the cubemap. Fine leaves near the camera may also generate a **Transvoxel crust-cave mesh** (`GeneratedCaveMesh`) in the band `[surfaceR − CaveDepth, surfaceR]`, with hole punching where caves open to sky.

Core goals:
- Stream chunks around the camera with bounded runtime cost and parent-hold LOD
- Author biome rules visually with the Biome Graph editor
- Query **heightfield + crust-band occupancy** for meshing, picking, and cave-aware contact
- **Play digs** route to height lowerings, pit **terraces**, or roofed **tunnels** with same-frame shell preview and `.planetvox` persistence
- Keep movement and camera behavior stable on curved surfaces (gravity still radial)

---

## Main Runtime Pieces

| Type | Role |
|------|------|
| `PlanetTerrain` | User-facing component: config, biome map, chunk manager, height/cave queries, dig routing, water |
| `PlanetSurfaceCubemap` | Height + HeightDelta + Splat0/1 faces; CPU sample APIs. `HasBaseHeights` marks a fully baked cubemap vs a scratch map that stores dig deltas only |
| `PlanetCubemapBaker` | Bakes surface cubemap (+ climate atlas) from biome graph / noise |
| `PlanetChunkManager` | Six face quadtrees, prefetch/split, parent-hold apply, shell + cave remesh |
| `PlanetSpace` | World ↔ planet-local unscaled conversion |
| `PlanetNoiseCache` | Shared fractal-noise instances per planet |
| `PlanetDensitySampler` | Heightfield radius + crust-band cave occupancy + cave dig overlay |
| `CrustCaveSampler` | Worm/cavern noise scoped to `CaveDepth` under the edited surface |
| `PlanetDensityRaycast` | Sphere-marches that field; fills `PlanetDensityHit` |
| `BiomeMap` | Resolves biome blends per sphere direction |
| `BiomeGraph` / `PlanetRecipe` | Node graph compiles into recipe + LUTs |
| `PlanetClimateAtlas` | Companion climate/height/biome LUTs (+ optional flow-river mask) |
| `PlanetChunkMeshCache` | In-memory mesh cache keyed by face/lod/uv/seed/`RecipeHash`/editStamp |
| `PlanetAssetIO` | `.planet` JSON plus `.planetvox` sidecar load/save |
| `PlanetCollider` | Broad-phase AABB and gizmo shell (not triangle contact) |
| `Rigidbody` / `CharacterController` | Radial gravity; surface mode uses StandRadiusGrid on crust |
| `RigidbodyPlayer` | FixedUpdate planet motor + SurfaceMode latch |
| `PlanetPlayerSpawner` | Play-mode spawner on the crust |
| `Camera` | Supports custom `WorldUp` so horizon follows local surface normal |
| `PlanetVegetationSystem` | Streaming spawn/despawn for grass patches, near-ring trees, bushes, scatter tokens, underwater props; drives GPU batch registration |
| `PlanetGpuGrass` | Instanced grass blades (`PlanetGpuGrass.vert/frag.glsl`), batched by texture + blades-per-patch |
| `PlanetGpuTrees` | Near-ring imported tree meshes instanced via `Standard.vert` (`uInstanced = 1`) |
| `PlanetWholePlanetForest` | Far-field stylized canopy impostors (`PlanetForestCanopy.vert/frag.glsl`), one draw per planet |
| `PlanetScatterRenderer` | GPU-instanced scatter rocks/debris from scatter-layer recipes (same instancing layout as near trees) |

---

## PlanetTerrain Component

`PlanetTerrain` is the entry point for planet worlds and should be attached to the planet root GameObject.

### Persisted properties

| Property | Default | Description |
|----------|---------|-------------|
| `Radius` | `1000` | Base planet radius. Worlds can use 10× (10000); layout noise is capped at the 1000 reference so continents and ranges stay planet-scale |
| `SeaLevelFraction` | `0.55` | Fraction of terrain min/max range used when no graph ocean body overrides sea level (see **Planet water**) |
| `MaxLodDepth` | `6` | Max quadtree depth |
| `ChunkSize` | `32` | Mesh chunk resolution |
| `LodDistanceMultiplier` | `5.0` | LOD split distance tuning |
| `Seed` | `42` | Planet seed |
| `EnableCaves` | `true` | Enables crust-band cave carving / cave meshing |
| `EnableWater` | `true` | Enables planet water rendering (orbit shell + per-chunk patches) |
| `MaxActiveChunks` | `120` | Hard cap for active runtime chunk meshes |
| `PlanetAssetPath` | `""` | Project-relative or absolute `.planet` path |
| `BiomeGraphPath` | `""` | Project-relative or absolute `.biomegraph` path |

### Runtime behavior highlights

- Registers itself in `PlanetTerrain.ActivePlanets` for global planet queries
- Loads `.planet` data first (if `PlanetAssetPath` is set), then loads/compiles `BiomeGraphPath`
- Rebuilds biome map, **surface cubemap**, noise caches, chunk manager, and water after graph apply
- On **editor scene load**, every planet’s surface cubemap bake or cache load runs **async** on a background thread (`ScheduleSurfaceBakeAsync` claims a shared `PlanetSurfaceBakeJob`) so the UI stays responsive; the top-bar bake pill shows the work. `SurfaceBakePending` is true until the bake finishes and remeshes apply. Until then, chunk shells and brushes use **live graph heights** (`PlanetSurfaceUtility.SampleHeight`) — not zero-height placeholder data. **Play** still defers a far planet’s missing bake until the camera approaches it; a saved bake loads immediately
- If you sculpt while the bake is still pending, a **scratch** `PlanetSurfaceCubemap` may be created with `HasBaseHeights = false`. It stores **HeightDelta only**; meshing and shading keep using live graph heights plus those deltas until the real bake lands
- When the async bake completes, `ApplySurfaceBakeResult` copies **current** dig deltas from the live/scratch cubemap into the baked result before swapping, then invalidates stale remesh jobs and requests a full shell rebuild
- **Progress and resuming:** the editor top bar shows the running bake, percent done and time left. A bake belongs to the settings, not to the terrain, so the scene reload on Stop rejoins it; it stops when the settings change or nothing has claimed it for 30 s. The ground around the camera is baked first and chunks read finished texels. Finished faces are saved as `*.surfbake.face0`-`face5`, so a bake cut short by closing the editor resumes from them
- **Bake cache:** completed cubemap + climate atlas bakes can be loaded from `Library/Cache/PlanetBake/*.surfbake` (`PlanetBakeCacheIO`, keyed by recipe hash / seed / radius / resolution). Dig overlays are **not** in the cache — they still load from `.planetvox`
- Scene load sets `SceneService.DeferPlanetVegetationImport` so heavy vegetation import waits until after the scene replace
- **Editor project open:** `DeferPlanetHeavyInit` + `EditorRevealPending` defer `Initialize()` until after the Hierarchy paints. `EnsureInitializedForEditor()` turns on `PreferAsyncSurfaceBake` so missing cache files schedule `ScheduleSurfaceBakeAsync` instead of `BakeSurfaceCubemapSync` on the UI thread. `ApplyGraphResultInternal` does not call `SavePlanetAsset()` while reveal or vegetation deferral is active. `EnsureSurfaceCubemap()` in edit mode schedules async bakes (scratch cubemap for digs) rather than syncing a 2048 bake
- Updates chunk streaming on interval and movement threshold (not every frame)
- Tracks effective world radius from transform scale so LOD, water, and physics stay in sync on scaled planets
- Converts world brushes/queries through `WorldToLocal` / `LocalToWorld` (`PlanetSpace`)

### Heightfield vs crust-cave queries

| API | What it is |
|-----|------------|
| `SampleSurfaceRadius(dir)` | Edited height cubemap (+ water carve) × world scale — **no density iso march** |
| `SampleHeightfieldRadius(dir)` | Same as `SampleSurfaceRadius` |
| `SampleCollisionRadius(dir)` | Prefer StandRadiusGrid on the visible shell; fallback to heightfield |
| `RaycastDensity(...)` / `Spherecast(...)` | Marches the volumetric field (crust-band occupancy + edits). **Gameplay** quality: 32 steps / 4 refine |
| `RaycastHeightfield(...)` | Radial march against edited height cubemap — fast outer-crust pick |
| `RaycastDigTarget(...)` / `RaycastPaintSurface(...)` | **Play dig pick:** in pits uses density gameplay first (pit walls); elsewhere heightfield first, then crust projection. Heightfield hits on **tunnel mouths** are skipped when dig air sits just behind the hit (`ShellHitIsTunnelled`) |
| `Raycast(...)` | Heightfield first unless the hit is a tunnelled mouth; then density |
| `DigSphere` / `BuildSphere` | Routed in `ApplyRoutedSphereEdit`: dig **down** / top crust → height deltas; shallow **pit walls** → terrace height brush; tall faces → occupancy **tunnels**; deep build → occupancy (see **Dig edits**) |
| `LastDigTiming` | Read-only diagnostic string from the last play stroke (brush / terrace / tunnel timings) |
| `SampleStandWorldRadius` / fast player stand | Height cubemap + dig deltas; when a leaf shell mesh exists (including stale meshes waiting on rebuild), prefers that visible radius so drawn peaks have matching stand contact and LOD swaps do not lift the body off hills |
| `HasWaterMeshAt(dir)` | True when the visible chunk under `dir` generated a water patch (unknown = wet) |
| `TrySampleBiomeBlend(dir)` | Biome indices/weights from the visible chunk shell vertex nearest `dir` |

### Dig edits and `.planetvox`

**Density convention:** negative = rock/solid, positive = air. Edits **add** into the sampled field (`PlanetVoxelEditStore` spheres; height brush lowers/raises the cubemap).

**Persistence**

- Sidecar **version 3**: preferred sparse **`HeightDeltaSparse`** texel list for surface sculpt; optional legacy `HeightDeltaFaces[6]`; cave **strokes** and baked cells unchanged
- v2 dig sign is inverted on load (`Version < 3`)
- `SaveVoxelEdits()` / `LoadVoxelEdits()` use atomic writes with a rotated **`.bak`** fallback (`AtomicFile`; loader reads main or `.bak` if the primary file is missing)
- `LoadVoxelEdits()` before the surface cubemap exists: height deltas park on a scratch cubemap and reapply in `ApplySurfaceBakeResult`
- Legacy v1 sidecars (strokes only): near-surface strokes project onto height deltas; deep strokes outside `CaveDepth` are dropped
- Network clients skip persist when the server owns the asset

`PlanetDensityHit` fields: `Point`, `Normal`, `Distance`, `StartedInside`.

`ClearVoxelEdits(rebuildNow)` clears cave strokes and height dig deltas; the sidecar updates on the next save.

#### Play-mode dig routing (`ApplyRoutedSphereEdit`)

`DigSphere(worldCenter, radius, strength, falloff, digDirection, surfaceNormal)` and **PlanetTool** pass the **camera look** and **hit normal** so sideways strokes route correctly.

| Route | When | What happens |
|-------|------|----------------|
| **Height dig** | Dig air (`densityDelta > 0`), looking **down** or on the top crust (`nearTop`), not classified as a wall | `PlanetSurfaceCubemap.ApplyHeightBrush` on the column top (play step capped ~**1.6 m**/stroke, wide brush ~**3.6 m+**). `ApplyPlayDigPreview` deforms visible shell + stand grid immediately — no underground air sphere (that dropped the body through the floor). Optional **cave mouth** stroke if the new floor sits on **natural** cave air |
| **Terrace** | Wall dig, rock **roof &lt; ~9 m** above the pick (pit side / hillside) | Height brush **ahead** of the pick, stepped down to the floor behind the player (widens the pit, does not trench to the sky) |
| **Tunnel** | Wall dig, **≥ ~9 m** roof above the pick | Two occupancy **bore** stamps along `digDirection` with radius ~**2.2–5 m** (play). Stamp delta is sized from local **rock depth** with **flat falloff** so the full bore becomes air while rock outside the sphere stays solid. First stamp may set `opensShell: true` (shell quad drop + live mouth punch up to ~**4 m**) |
| **Build / fill** | `densityDelta ≤ 0` | Single occupancy sphere + `ApplyPlayModeEditVisual` |

**Wall vs surface:** a stroke is a **wall dig** when digging air, not aiming down, and the hit normal is tangent-ish (`normalRadial < 0.7`) or a density gradient ahead is wall-like — otherwise a shallow pit rim still lowers height instead of carving a pocket behind the wall.

**Tunnel entrance density:** samples within ~**2 m** above the edited shell add positive dig delta so the old wall skin (which would otherwise read density **0**) counts as air for spherecasts, capsule grounding, and gameplay picks.

**Tools should call** `NotifyEdited(eye)` and `RigidbodyPlayer.InvalidateCollisionCache()` after strokes so stand radius and collision caches refresh (**PlanetTool** does both). Custom pickaxes should use `RaycastDigTarget` (not bare `RaycastHeightfield`) inside pits.

#### Visual feedback (play)

- **Down / terrace:** `ApplyPlayDigPreview` — invalidate stale jobs, optional shell deform from cubemap, refresh stand grids, schedule nearby remesh
- **Tunnel:** `ApplyPlayWallDig` — mouth punch on coarse shell triangles + leaf dirty/remesh around the bore
- Remesh keys include **height-delta version** + cave edit stamp; per-stroke full mesh-cache clears are avoided

---

## Planet Asset Workflow (`.planet`)

Planet state is stored in a dedicated `.planet` file plus an optional voxel sidecar:

- `.planet`: `PlanetConfig`, `SeaLevelFraction`, `EnableWater`, `BiomeGraphPath`, vegetation placements, `VoxelEditsPath`
- `.planetvox`: sphere strokes and optional baked cell deltas in planet-local unscaled space
- Project-relative or absolute paths; `PlanetAssetIO` normalizes load/save

Recommended order:
1. Save/load `.planet` for structural planet settings
2. Save/load `.biomegraph` for biome style authoring
3. Apply/compile graph to rebuild runtime terrain and water
4. Keep `.planetvox` next to the asset so painted caves survive reload

---

## Biome Graph Workflow

The Biome Graph editor (`BiomeGraphPanel`) is a node-based authoring tool that writes `.biomegraph` files and applies compiled results to all `PlanetTerrain` instances in the scene.

### Authoring flow

1. Open/create a graph in the Biome Graph panel
2. Add/connect nodes (Noise, Height, Layer, Cave, River, Output, etc.)
3. Save graph (`.biomegraph`)
4. Compile graph
5. Compiled `BiomeGraphResult` is pushed into all scene planets via `PlanetTerrain.ApplyGraphResult(...)`

### What compile output controls

- Global terrain controls: height amplitude/frequency, cave frequency/threshold
- Climate controls: latitude/noise weighting and moisture scale
- Climate coupling (runtime + climate LUT bake):
  - `AltitudeLapseRate` — temperature falls with normalized height so peaks become tundra/snow
  - `WaterMoistureBoost` — moisture rises near compiled ocean/river/lake (`PlanetWaterSampler`)
  - `RainShadowStrength` (+ `RidgeStrength`) — moisture drops on the lee side of ridges
  - `ShoreClimateBias` — `ApplyShoreSand` scales sand bands by local moisture
  - Optional `UseFlowAccumulationRivers` (default **false**) — one-shot D8 flow bake on the height LUT; noise rivers stay the default
- `RecipeHash` from compile keys the in-memory chunk mesh cache (`PlanetChunkMeshCache`)
- Up to **16** biome layers (`Layer0`...`Layer15`) in the graph. The crust shader packs **8** top albedo layers into `uBiomeTexArray` (unit 0) and **4** under/cliff layers into `uUnderTexArray` (unit 1) via `GL_TEXTURE_2D_ARRAY`; extra layers share layer 7 for splat. Each layer has:
  - Albedo/normal paths
  - Base color
  - Tiling
  - Per-layer noise mode/octaves
  - Erosion strength/frequency
  - Optional **climate box** overrides (`Min/Max` temperature, moisture, altitude) so custom names like Savanna / Wetlands classify correctly
  - Optional water color overrides
  - Vegetation defaults:
    - `VegetationProfileId`
    - `VegetationDensity` / `TreeDensity`
    - `VegetationPatchiness`
    - `SeasonalGrowthMultiplier`
  - Weather defaults:
    - `WeatherProfileId`
    - `RainChance` / `SnowChance` / `StormChance`
    - `WindBias` / `CloudCoverageBias` / `FogDensityBias`

Built-in presets include Ocean, Beach, Grassland, Forest, Desert, Tundra, Mountains, Volcanic, **Savanna**, **Wetlands**, **Alpine**, **Boreal**, and **Ice**.

### Shipped graph and textures (Standard Assets)

The editor ships a starter graph and ground textures for new projects:

| Asset | Path |
|-------|------|
| Starter biome graph | `Standard Assets/BiomeGraph/PlanetBiomes.biomegraph` |
| Ground albedo/normal packs | `Standard Assets/Planet Textures/` (Landscape Ground Pack, rock, and volcanic sets copied from the engine install) |

Layer `albedoPath` / `normalPath` / `underTexPath` values in `PlanetBiomes.biomegraph` use project-relative paths such as:

`Assets/Standard Assets/Planet Textures/GroundTexture_03_Grass_albedo.tga`

When **Include standard assets in new projects** is checked at project creation, the installer copies the whole `Standard Assets` tree (including `Planet Textures/` and `BiomeGraph/`) into `Assets/Standard Assets/`. Custom graphs should follow the same convention — keep biome textures under the project’s `Assets/Standard Assets/` (or another project-relative folder), not absolute paths to another machine’s project.

When applied, planet runtime state is rebuilt so generated chunks immediately reflect new biome graph data.

Water output notes:
- **Output.Water** port accepts `WaterBody`, `WaterPath`, `Shore`, `WaterMerge`, or legacy `River` nodes (compiled up to 8 bodies / 8 paths).
- `WaterBody` kinds: `Ocean`, `Lake`, `Pond` at independent `FillFraction` levels (0–1 of terrain min–max radius). Oceans skip continent land and mid-altitude columns; lakes/ponds fill the local hole, not global sea level. Volcano calderas can emit `PlanetWaterKind.Lava`.
- `WaterPath` / `River` carve channel depth into the heightfield and contribute sand banks via `SandBiome` (e.g. Beach). `MinAltitude` / `MaxAltitude` (normalized) keep highland streams above sea. Carved highland and mountain paths follow downhill so streams and waterfall feeders run downhill. `FlowToOcean` blends a fraction of the remaining hole by river mask — it does not snap highland channels to ocean fill.
- `Shore` overrides shore biome/width on upstream bodies; `WaterMerge` combines branches.
- Layer `SpawnWater` still marks ocean biomes for masks when no graph bodies are present.
- Compiled `WaterBodies` / `WaterPaths` are stored on `PlanetConfig` and persisted in `.planet` JSON via `PlanetAssetIO`.
- When an ocean `WaterBody` is present, `SeaLevelFraction` on `PlanetTerrain` is synced from that body's `FillFraction` on compile.

See **Planet water** below for mesh generation, rendering, and underwater rules.

- Shoreline tinting blends water color toward nearby shore biome colors; per-body shallow/deep/deepest tints are passed to the water shader.
- River settings (`RiverWidth`, `RiverDepth`, `Frequency`, `Meander`, `AllowedBiomes`) remain on `PlanetConfig` as fallbacks when graph water is unconnected.
- Terrain sand bands near rivers/shores bias blend weights toward the configured shore biome index (`PlanetMeshGenerator.ApplyShoreSand`) **only above** the waterline (scaled by climate moisture).
- Vegetation profiles are authored per biome layer in the Biome Graph properties panel:
  - profile selector + `New/Save/Delete/Reload`
  - editable grass/tree type lists with per-item mesh path, weight, density multiplier, and min/max scale

### Node Palette & Runtime-Wired Recipe Tables

The Biome Graph palette (`BiomeNodeRegistry`) provides **73 addable node types** (74 total including `Output`), searchable by name, category, or tags in the **+ Add Node** picker. Scalar subgraphs compile into `CompiledScalarGraph` (with per-node `Mask` slots evaluated at runtime via `PlanetSurfaceUtility.SampleNodeMask`).

| Category | Nodes | Runtime / Compiled Tables |
|----------|-------|---------------------------|
| Math & Shaping | `Blend`, `Math`, `Remap`, `Curve`, `Clamp`, `Invert`, `Smoothstep` | Compiled into `CompiledScalarGraph` for per-node masks and height shaping |
| Noise & Masks | `Noise`, `CellularNoise` (3D Voronoi/Worley), `ValueNoise`, `PerlinNoise`, `WhiteNoise`, `PeriodicNoise`, `CurlNoise`, `DomainWarp`, `Mask`, `HeightBand`, `SlopeCurvature` | Compiled into `CompiledScalarGraph` (`GeologyCellular` + `SimplexNoise`; new noise nodes are optional and unused by existing graphs) |
| Landforms & Geology | `Continent`, `MountainRange`, `Canyon`, `Plateau`, `Terrace`, `Archipelago`, `SandDunes`, `Glacier`, `TectonicPlates`, `Crater`, `Volcano`, `Cliff`, `Erosion`, `Cave`, `CaveBiome`, `SnowDrift` | `Continents`, `MountainRanges` (also feeds rain shadow), `Canyons`, `Plateaus`, `Terraces`, `Archipelagos` (raises ocean land), `SandDunes`, `Glaciers`, `TectonicPlates`, `Craters`, `Volcanoes`, `Cliffs`, `CaveBiomes` (depth-band cave modulation in `CrustCaveSampler` & `PlanetDensitySampler`), `SnowDrifts` |
| Water & Hydrology | `WaterBody`, `WaterPath`, `River`, `Shore`, `WaterMerge`, `IceSheet`, `Wetland`, `WaterfallSpring`, `Geyser`, `LavaRiver`, `CoralReef` | `WaterBodies`, `WaterPaths` (`MinAltitude`/`MaxAltitude` band; highland streams follow downhill), `IceSheets`, `Wetlands`, `WaterfallSprings` (traces drop under gravity after the lip, keep longer tails, and do not start a second fall on an active path; river water ends only after the face finishes dropping; needs a `WaterPath` with `MinAltitude` ≥ 0.18), `Geysers` (mineral bowls + travertine rims + steam plumes), `LavaRivers` (`PlanetWaterKind.Lava` + charred banks + vegetation clearing; mesh/carve exemptions keep lava rivers in the mesh on water paths), `CoralReefs` (shallow coastal shelves + tropical tint + coral/fish boost) |
| Climate | `Temperature`, `Moisture`, `Climate`, `RainShadow`, `Season`, `LatitudeBand`, `Ecotone` | `ClimateNodes`, `RainShadows`, `Seasons`, `LatitudeBands`, `Ecotones` (edge noise & blend sharpness overrides in `BiomeMap.GetBiomes`) |
| Life & Ecosystems | `FloraLayer`, `ScatterLayer`, `FaunaLayer`, `UnderwaterLife`, `ResourceVein`, `LandmarkPOI`, `Clearing`, `AmbientSoundscape` | `FloraLayers`, `ScatterLayers`, `FaunaLayers`, `UnderwaterLife`, `ResourceVeins`, `LandmarkPois` (deterministic pad flattening + `.prefab`/`.fbx` streaming), `Clearings` (tree suppression with optional `KeepGrass`), `AmbientSoundscapes` (`PlanetAmbientAudio` biome/day/night/underwater crossfader) |
| Atmosphere & Physics | `Atmosphere`, `WeatherProfile`, `CloudLayer`, `PlanetaryRings`, `Aurora`, `PlanetPhysics` | `AtmosphereNodes`, `WeatherProfiles`, `CloudLayers`, `PlanetaryRings` (`PlanetRings.vert/frag.glsl` annular bands + planet shadow), `Auroras` (polar nightside curtain ribbons in `PlanetAtmosphere.frag.glsl`), `PlanetPhysics` (`SampleSurfaceGravity` / `SampleAirDragMultiplier` / `SampleJumpHeightScale` read by `Rigidbody`, `CharacterController`, `ParticleEmitter`) |
| Utilities | `GraphMerge` | 4-input merge (`A`–`D`) across `Life`, `Scatter`, `Climate`, `Atmosphere`, or `Height` channels |

`BiomeLayer` remains the ground material. Flora/Scatter attach via **Output.Life** / **Output.Scatter** / **Output.Atmosphere** (float hooks on the Output node, typically wired from constants or math nodes). When connected, compile stores multipliers on `PlanetConfig`:

| Output hook | Runtime field | Effect |
|-------------|---------------|--------|
| **Life** | `LifeScale` | Scales flora layer densities (vegetation/trees/bushes) and fauna **density** (not per-species **Scale**) |
| **Scatter** | `ScatterScale` | Scales scatter-layer rock/debris densities |
| **Atmosphere** | `AtmosphereScale` | Scales atmosphere rayleigh/mie/cloud coverage on `PlanetAtmosphere` |

`FloraLayer` can push profile id, densities, **Bush Density**, patchiness, grass min/max scale, and growth/treeline ranges onto matching layers by `TargetBiome`. **Season** nodes write `SeasonPhase` (weather sine offset) and snow/growth fields. **Weather profile** ids on biome layers select compiled weather tables. **Cloud layer** nodes push cloud detail/softness/speed onto matching atmosphere layers. **Wetland** nodes apply a shallow flood dip via crust editing.

Runtime companions (optional on the planet GameObject; some auto-added on compile):
- `PlanetLifeStreaming` — face/UV cell keys + fauna/underwater/vein/**landmark POI** recipe bind. Streams deterministic prefab/FBX landmarks with smoothed terrain pads. Fauna keeps one animal of each species per cell and drops animals that leave the camera cell ring.
- `PlanetScatterRenderer` — scatter-layer recipes + GPU-instanced model rocks ([GPU scatter rocks](#gpu-scatter-rocks-planetscatterrenderer)); prefab scatters still use GameObjects.
- `PlanetFloraSpawner` — unique imported-mesh cap for trees
- `PlanetAmbientAudio` — **auto-added** when `AmbientSoundscape` nodes compile; crossfades biome/day/night/underwater loops

`PlanetVegetationSystem` keeps streaming plants; `UseUniversalLandVegetation` defaults to **false** so per-biome `VegetationProfileId` matters. It honors `VegetationPatchiness`, growth temperature/moisture, and tree slope/altitude reject.

On `ApplyGraphResult`, `PlanetTerrain` binds compiled tables onto companions when they exist: `PlanetFloraSpawner.ApplyRecipes`, `PlanetScatterRenderer.ApplyRecipes`, `PlanetFaunaTableBehavior.Bind`, and `PlanetLifeStreaming.BindRecipe`. If the graph defines **FaunaLayer** recipes but no `PlanetFaunaTableBehavior` is attached yet, one is **auto-added** to the planet root. **LandmarkPOI** recipes attach `PlanetLifeStreaming` when needed; **AmbientSoundscape** recipes add **`PlanetAmbientAudio`** and call `ApplyRecipes`. **Clearing** masks feed `PlanetConfig.Clearings` (tree suppression in `PlanetVegetationSystem` / `PlanetWholePlanetForest`). **PlanetaryRings** / **Aurora** push ring and aurora params onto `PlanetAtmosphere`. **PlanetPhysics** lands on `PlanetConfig` for gravity/drag/jump sampling. Atmosphere / CloudLayer recipes also push onto `PlanetAtmosphere` when present.

### Fauna runtime (`PlanetFaunaTableBehavior`)

When play mode is active and the biome graph compiled fauna layers, `PlanetFaunaTableBehavior` spawns skinned animals around the player:

- **Species resolution** — `SpeciesId` maps to `Assets/Animals/Models/{Species}_Rig.fbx` (with filename fallbacks under `Assets/Animals/Models/`). `ModelImporter` loads loose clips (`Animations/{stem}_*.fbx`) and builds **Idle** / **Walk** / **Run** states on an `Animator`. Optional maps under `Assets/Animals/Textures/` are applied when the imported `.material` has no albedo (species name matching ignores underscores).
- **Placement** — land species use dry crust above sea level and biome mask / dominance. Aquatic species require **submerged** water (crust below the water surface by a minimum depth), not merely a biome named Ocean. Spots are picked in a ring around the player / camera anchor on the stand surface. Each species occupies at most one animal per streaming cell, and animals outside the camera cell ring are removed.
- **Fish density** — `UnderwaterLife.FishDensity` scales how many aquatic fauna spawn (`0` skips swimmers, `1` keeps the fauna-layer count). It does not add a built-in fish list. With no underwater recipe, aquatic fauna layers are unchanged.
- **Locomotion** — idle / walk / graze; feet are planted from mesh bounds so rigs sit on slopes instead of floating at the bone pivot.
- **Landmark avoidance** — before each wander or chase step, `PlanetFaunaTableBehavior` runs a short capsule cast against colliders on objects marked **`LandmarkSolid`** only (streamed buildings). Hits block the move and set a brief turn-away timer (`AvoidTime` / `AvoidSign`). Door **sills** and lintels count as solid for animals (they do not path through doorways into building interiors).
- **Scaling** — each **FaunaLayer** exposes **Scale** (default `1`). Only this uniform multiplier is applied at spawn (`Transform.Scale` on the imported model). The engine does not ship per-species size tables; tune sizes in the biome graph after import normalization (~1 unit wide rigs).
- **Performance** — empty rig pivot nodes with no renderers are pruned after import to cut hierarchy walk cost per animal.
- **Duplicate guard** — if graph apply adds a second copy on the same planet, the earliest component wins.

### Underwater vegetation (profiles + `UnderwaterLife`)

- Vegetation profiles whose id is **Ocean** (or paths containing `/coral` / `coral_`) are excluded from the land tree carpet.
- **`UnderwaterLife`** recipes drive kelp (bush items) and coral (tree items) through `PlanetVegetationSystem` with `requireDryLand: false`.
- Imported reef meshes use **`scaleToTreeHeight: false`** so they are not inflated to tree height; placement respects depth and slope limits near the camera.
- **`PlanetVegetationSystem`** also spawns bushes, scatter rocks, underwater props, and vein markers from compiled flora/scatter/underwater/vein recipes. Each vein marker gets a `PlanetVeinDeposit` (`ResourceId`, `Amount`, `TryHarvest`). Harvest does not dig the crust. Model scatter rocks use `PlanetVegetationSystem.TrySpawnGpuInstancedScatterRock` → `PlanetScatterRenderer.TryAddGpuInstance` (GPU instance list, no per-rock `GameObject`); non-model prefab scatters fall back to `RegisterScatterRock` with a scene `GameObject`.

### Vegetation clear zones (`VegetationClearZone`)

Attach to campfires, buildings, or placed props to keep grass and streamed trees out of a configurable radius:

| Property | Default | Description |
|----------|---------|-------------|
| `Radius` | `3` | World-space clear radius (0.25–100 m) along the ground from this object's origin |

`PlanetVegetationSystem` tracks active zones via `VegetationClearZone.Active` and skips spawning inside each disc. Existing vegetation inside a zone is removed when the zone is enabled or resized (`Version` bump).

**Tree trunks vs planet mesh skip:** imported/streamed trees stamp a trunk `MeshCollider` (inflated copy of the trunk mesh) and a `TreeTrunk` marker on the tree root so `RigidbodyPlayer` capsule sweeps hit bark. Planet `MeshCollider` broadphase otherwise ignores meshes under the planet (heightfield owns the shell). **`LandmarkSolid`** on streamed landmark roots opts building mesh colliders back **in** (walls, floors, and glass panes). Foliage leaf cards disable shadow casting so cutout needles do not self-shadow into black blocks.

### Landmark POI streaming (`LandmarkPOI`)

Biome Graph **LandmarkPOI** nodes compile into `PlanetConfig.LandmarkPois` (prefab/`.fbx` path, scale, biome filters, deterministic `FeatureDirs` anchors). On graph apply, **`PlanetLifeStreaming`** is attached when needed and `BindRecipe` receives the table.

Near the camera, `PlanetLifeStreaming.UpdateLandmarkPois`:

| Step | Behavior |
|------|----------|
| **Site validation** | Spawns only on anchors the height bake already **pad-flattened** (`TryValidateLandmarkSite`) so the building sits on the leveled disc, not buried in hills |
| **Placement** | Radial up from `AlignLandmarkUp`, deterministic yaw from recipe seed, **`SeatLandmarkOnCrust`** lifts the hierarchy so the lowest mesh vertex meets the pad |
| **Vegetation** | Auto **`VegetationClearZone`** from horizontal footprint radius (grass, streamed trees, GPU patches) |
| **Weather** | **`RegisterRoofShelter`** registers an indoor column so biome precipitation skips rain/snow under the roof volume |
| **Physics** | **`EnsureLandmarkColliders`** — one **`MeshCollider` per mesh node** (multi-part FBX: separate wall and glass layers each collide; nodes named with `door` are skipped for colliders). Root gets **`LandmarkSolid`** so `PhysicsCache` / `CollisionWorld` keep the building in the static BVH despite planet parenting |

**Player (`RigidbodyPlayer` on the crust):** `MoveGroundedOnPlanet` grounds against landmark floors with landmark-only foot probes, then **`SweepAgainstWorld`** with tighter clearance on landmark hits. **`TryStepOntoLandmark`** (~`StepUpMax` door-sill step) raises the capsule over entrance thresholds without requiring a jump (flat Test scenes and planet crust use the same motor path). Walking out across a building floor can hold elevation until the exit drops back to the heightfield.

**Tests:** headless checks in `Engine.Tests/PlanetLandmarkWalkingTests.cs` (walls/glass block the player capsule, doorway step, fauna vs landmark silhouette).

### Flora grass scale (Biome Graph)

`FloraLayer` nodes expose **Grass Min Scale** and **Grass Max Scale** (0 = keep biome preset). Compile writes `GrassMinScale` / `GrassMaxScale` onto target biome layers; `PlanetVegetationSystem` and GPU grass use them for clump height variation.

### GPU vegetation draw path

`SceneRenderer.RenderPlanetVegetationAfterTerrain` runs **after** planet terrain (and optional terrain G-buffer) and draws, in order: GameObject trees (dedicated vegetation pass only) → **whole-planet forest canopy** → **near-ring 3D trees** → **scatter rocks** → **grass patches**. All four keep **separate VAO/VBO state per `ResourceCache`** (Scene View vs Game View) and release GPU memory in `ResourceCache.FlushAll()` / `Dispose()`.

`PlanetVegetationSystem.TickStreaming` (and saved-placement warmup) decides *what* exists near the camera; the GPU layers only *draw* registered instances. Streaming uses fixed face/UV cell keys (see [Streaming stability](#streaming-stability-lod-safe-keys)), not quadtree leaf IDs.

### GPU grass (`PlanetGpuGrass`)

Planet grass is drawn as GPU instances (built-in cross-card mesh, batched by albedo texture + `GrassBladesPerPatch`):

| Topic | Behavior |
|-------|----------|
| **Shaders** | `PlanetGpuGrass.vert/frag.glsl` — wind sway, alpha cutout, snow mix (`uSnow`), altitude fade |
| **Slots** | Each streamed patch owns a fixed slot in its batch; sparse CPU↔GPU upload when ≤32 slots change per batch, otherwise one contiguous range |
| **Stream upload** | Before each `BufferSubData`, non-growing buffers call `glBufferData(..., null, StreamDraw)` so the driver need not wait for last frame's draw (same pattern on trees/scatter). Compiled out on Xbox UWP |
| **LOD** | Distant patches may draw a single quad of the cross (`singleCard`) to cut overdraw |
| **Altitude blend** | `ShouldDrawGpuGrass` extends to `r + 550 m` with `uAltitudeFade` from 550 m down to 300 m so orbit/scene zoom blends into terrain splat |
| **Clear zones** | Patches inside `VegetationClearZone` are not submitted |
| **Pause / Scene View** | Streaming ticks use monotonic `_streamTick` + wall time, not `Time.frameCount`, so vegetation keeps updating in Scene View while Game View is paused |

Grass registration comes from `PlanetVegetationSystem` (procedural carpet + profile items + saved `.planet` placements). Default texture/model fallbacks: `Simple Grass_01.psd` and `Meadow_Grass_01_Var4.FBX`.

### GPU near-ring trees (`PlanetGpuTrees`)

When `PlanetVegetationSystem.UseGpuInstancedTrees` is true (default), imported tree meshes within the near ring (~**240 m**, up to **480–640** instances desktop / **48** on `XBOX_UWP`) are instanced instead of spawning a `GameObject` per tree:

- **Batching** — `(PlanetVegetationSystem owner, Mesh, Material, DoubleSided)`; packed **48 bytes/instance** (`posScale`, `upYaw`, `tint`) at attributes **5–7**, `Standard.vert` `uInstanced = 1`
- **ObjectGlobals UBO** — each instanced batch calls `ObjectDraw.Upload` into binding **5** so `uInstanced`, weather tint, and model state are not left over from the previous non-instanced draw (e.g. the player body)
- **Slots** — O(1) swap-remove; visible instances are frustum-culled on CPU, then uploaded each frame
- **Templates** — spawn waits until `GetOrLoadTreeTemplate` has a visual (`ImportedTreeTemplate.Source` hierarchy kept live so pine needle UVs are not lost in JSON bake); see [Imported models & template cache](#imported-models--template-cache)
- **Play collision** — up to **20** invisible trunk `MeshCollider` + `TreeTrunk` proxies follow the closest instances for chop/collision without one GO per tree
- **Dig / fell** — `NotifySurfaceEdit` / `RememberFelledDir` remove instances in a cone (whole-planet layer uses the same cone API)

### Whole-planet forest canopy (`PlanetWholePlanetForest`)

**Tier 2** fills the horizon when `PlanetTerrain.HasBakedStandSurface` is true:

- Background job samples height + splat cubemaps and biome tree density on all six faces; up to **48,000** instances ( **16,000** on `XBOX_UWP`), **48 bytes/instance**, built-in 22-triangle canopy mesh
- **One draw call** per planet via `PlanetForestCanopy.vert/frag.glsl` (chunked draws on `XBOX_UWP`), with wind, snow, and smooth crossfade against near-ring 3D trees (`uCrossfadeRange`; crossfade off in orbit)
- Static instance VBO per `ResourceCache`; cone removals patch scales in-place with `BufferSubData`

Built-in vegetation profiles: `Default`, `Universal`, `Forest`, `Grassland`, `Desert`, `Alpine`, `Tundra`, `Volcanic`, `Ocean` (with `TreeItems` / `BushItems` / `RockItems` stubs).

### GPU scatter rocks (`PlanetScatterRenderer`)

Scatter-layer recipes compiled from **ScatterLayer** nodes populate `PlanetScatterRenderer` on graph apply. Model-based rocks avoid per-rock `GameObject` cost:

| Topic | Behavior |
|-------|----------|
| **Spawn path** | `PlanetVegetationSystem.TrySpawnGpuInstancedScatterRock` → `TryAddGpuInstance` (token + part index for swap-remove) |
| **Fallback** | Prefab/non-FBX scatters still use `RegisterScatterRock` with a scene `GameObject` |
| **Instancing** | Same packed layout as near trees (**12 floats** / 48 bytes): `PosScale`, `UpYaw`, `Tint`; `Standard.vert` `uInstanced = 1` |
| **Limits** | `MaxInstances` default **1024** desktop; **`512`** cap on `XBOX_UWP`; CPU frustum culling before upload |
| **Draw** | `GPUMesh.DrawInstanced`; Xbox draws chunk instances in groups of **64** |
| **GPU keys** | `ScatterGpu` + per-batch VBO dictionaries keyed by `ResourceCache` |

Non-model debris remains on the vegetation system's GameObject scatter list; only FBX/model scatter items hit the GPU path.

---

## Chunk Streaming and Budgets

`PlanetChunkManager` controls chunk lifecycle and keeps work bounded each update.

Key limits from `PlanetConfig`:
- `MaxLeafNodes` - total quadtree leaf budget across 6 faces
- `MaxActiveChunks` - loaded chunk cap near camera
- `MaxMeshAppliesPerUpdate` - completed mesh apply budget per tick
- `MaxGenerationSchedulesPerUpdate` - new generation schedules per tick
- `SplitDistanceScale` / `MergeDistanceScale` - split/merge hysteresis controls to reduce LOD churn
- Internal `MaxConcurrentJobs` - async mesh worker limit

High-level update sequence:
1. Update all face quadtrees (prefetch children before committing a split; the three extra leaves are reserved when prefetch starts, nearest patches first)
2. Enforce leaf budget (merges far leaves first)
3. Apply completed meshes (bounded)
4. Sort leaves by camera distance
5. Unload far leaves beyond active cap
6. Schedule new mesh generation for nearest dirty leaves (bounded)

**Parent-hold LOD:** a node stays a visible leaf (`IsLeaf`) until `TryCommitSplit` succeeds — all four children already have `GeneratedMesh`. Prefetch allocates children and generates their meshes while the parent mesh still renders (`CollectRenderable` keeps the parent if children are incomplete). On merge, **any parent that had visible child meshes must rebuild** — the pre-split parent mesh is stale and is never reused after a budget merge. This avoids missing-face holes while LOD refines and prevents standing on coarse geometry after fine chunks are destroyed.

**Play-mode LOD ownership:** while Play is active, **Game View owns planet split/merge**. Scene View still renders the runtime world for inspection but does **not** drive quadtree LOD updates. `PlanetTerrain.Update()` in play only applies completed async mesh jobs (lightweight path) or runs a full refresh after voxel edits. Game View throttles planet LOD (~**0.40 s** / **18 m** camera move outside crust) and clamps render delta time so unfocus/refocus (screenshot, alt-tab) does not batch destructive LOD work on the first frame back.

**Play-mode merge safety:** budget merges skip any parent quad whose children touch within **~150 m** of the play camera. Merge hysteresis tolerates up to **~6** chunks over the leaf cap before merging, reducing churn when hovering near the budget (e.g. 63/64 leaves). Never merge a sibling leaf’s parent if you are standing on another child of that parent — that was a common cause of pits and broken shards while idle.

**Transition / stitch remesh in play:** `UpdateTransitionMasks` still records new seam masks when neighbor LOD changes, but in **Play mode it does not force an immediate live remesh** of existing leaves. Stitch parameters apply on the next natural rebuild (split commit, merge rebuild, edit, or first generation). This stops slope/peak T-junction snaps from rewriting the mesh under a stationary player. Editor Scene View still remeshes on mask change.

### Height cubemap shell + crust-band caves

`PlanetMeshGenerator` **always** builds the outer crust as a heightfield shell sampled from `PlanetSurfaceCubemap` (Height + HeightDelta + water carve). The old full-planet volumetric surface path is retired.

| Leaf tangential cell | Extra geometry |
|----------------------|----------------|
| `> VolumetricMaxCellSize` | Shell only (orbit / coarse) |
| `≤ VolumetricMaxCellSize` | Shell + optional **crust cave** Transvoxel mesh |

`DensityGenerator.ComputeInteriorBounds` now spans only the crust band: `radialMin ≈ Radius − CaveDepth` to `radialMax` (surface + amplitude/brush padding). Transvoxel is used **only** for that band.

`VolumetricMaxCellSize` defaults to **3.5** at orbit. When **`CameraBelowCrust`** is latched true, `PlanetTerrain.ApplyChunkBudgets` raises it to **11** and boosts leaf/job budgets so cave walls refine.

### Multi-scale cave carving (crust band)

When `EnableCaves` is on, `CrustCaveSampler` carves only biomes with `CavesEnabled`:

- Lives in `[surfaceR − CaveDepth, surfaceR]` (global `CaveDepth` / per-biome cave depth)
- Thin solid roof (~2–14 m) so mouths open only where worms break through
- Below the band floor → solid (no core fill)
- Blends small/medium worm tunnels and larger caverns within the band

Shell hole punching drops shell triangles where `IsSurfaceMouth` is true so cave openings show through.

### Interior LOD and rendering

When the camera is inside or just under the crust:

- `QuadNode.CameraPriorityDistance` samples the patch at the camera radius
- `SceneRenderer` disables backface culling in the crust band (`camRadial < 1.08 × radius`)
- Draws `GeneratedMesh` (shell) and `GeneratedCaveMesh` (crust caves)
- Planet terrain shader samples **splat atlases** (`uPlanetSplat0/1`, units 2–3, 3×2 face layout) by world direction and blends up to 8 layer albedos (triplanar detail) from `uBiomeTexArray` (unit 0, 8 layers) and `uUnderTexArray` (unit 1, 4 layers), plus `uPlanetDigAtlas` (unit 4) and **4-cascade CSM shadows** (`uShadowMap`, `uShadowMapC1..C3`, units 7–10) — **9 texture units total** (down from 16/16). Extra graph layers beyond 8 share layer 7.
- **Form shadows:** `RenderPlanetLeafShadows` draws shell + cave meshes into the depth pass

### Transvoxel LOD seams

Crust-cave leaves set `TransitionMask` on edges that border a coarser neighbor. Heightfield shells run `SnapLodTJunctions` so odd edge verts align to coarser neighbors.

### In-memory chunk mesh cache

`PlanetChunkManager` keeps a `PlanetChunkMeshCache` (256 entries). The key includes face / LOD / UV / seed / `RecipeHash` / edit stamp (cave strokes + **height-delta version**). Graph compile writes a new `RecipeHash` and rebakes the cubemap (preserving height deltas).

### Surface sculpting (editor + play)

Surface brushes write `PlanetSurfaceCubemap.HeightDelta` and call `ApplyPlayModeEditVisual`:

1. **Invalidate** overlapping in-flight remesh jobs (`InvalidateGenerationsNear`) so stale graph meshes cannot overwrite a live crater after the preview
2. **Preview** — `PlanetShellDeformer` may deform visible shell verts in place for one frame (`SampleMeshSurfaceRadius`: cubemap + digs, no live river carve)
3. **Remesh** — dirty overlapping leaves and schedule async generation with a play budget (**4–8** nodes)

Sideways play digs on **shallow** walls use the **terrace** height path; **tall** faces use occupancy **tunnels** (`PlanetVoxelEditStore`) with shell mouth punching. Editor underground brushes still use occupancy spheres directly.

After each edit, `NotifyVegetationSurfaceEdit` forwards to `PlanetVegetationSystem.NotifySurfaceEdit` so grass/trees in the brush cone are removed (streaming refills dry land later).

**Stability notes:**
- Remesh jobs are keyed by `editStamp` (cave strokes + **height-delta version**). Per-stroke `ClearMeshCache()` is **not** used — that was a major PlanetTool spike
- `NotifyEdited` only resets the play LOD cooldown; it does **not** force a full LOD refresh every stroke
- Completed shell meshes sample **`SampleMeshSurfaceRadius`** (cubemap + digs) so remesh agrees with the preview and dig atlas

Hierarchy/runtime note:
- Runtime chunk meshes are cached on quadtree leaves (`GeneratedMesh`, `GeneratedWaterMesh`, `GeneratedCaveMesh`)
- Rendering reads `PlanetChunkManager.GetRenderableLeaves()`

---

## Graph geology and climate (runtime)

Compile tables are not decoration — `PlanetSurfaceUtility` and `BiomeMap` apply them while meshing and classifying.

### Geology (`PlanetSurfaceUtility.ApplyGraphGeology`)

When `PlanetConfig.Continents` is non-empty:
- `SampleContinentLand` builds a 0–1 land mask from continent frequency / threshold / strength.
- Ocean floor sits ~**10 m** below radius; a **narrow coastal band** (`Smooth01(0.50, 0.57, land)`) lifts land instead of a 200 m ramp that LOD would flatten into two triangles.
- Extra range noise (~42 m) applies only on land (`land > 0.42`).
- **Mountain ranges** are lifted (`PlanetConfig.MountainHeightBoost` 3.5×, scaled with radius) so peaks read as mountains. Collision and density use `MaxSurfaceRelief` so tall peaks and volcanoes are not clipped; biome altitude uses `BiomeAltitudeRelief`, which leaves volcanoes out. A 10× planet grows those heights with its continents.

Other compiled features:
- **Volcanoes** — stratovolcano cones on **inland** land only. Candidate centers are filtered with `TryNearestInlandVolcanoFeature`: center land ≥ **0.72**, caldera ring samples must stay above the coastal shelf (land ≥ **0.58**). Cones fade before the cliff band (`VolcanoColumnFade` on land **0.50–0.68**). **Cliffs never carve through a volcano column** (`insideVolcanoCone` skips cliff drop/lip). `Height` is authored for a 1000-radius planet: with an angular `Radius` (1.5 or less) the cone, its level base and the lava lake grow with the planet, so a 10× planet keeps the slope. A `Radius` in meters keeps the authored height.
- **Lava lakes** — flat pool inside the caldera only (`TryGetLavaLake`). Lake height is reconstructed from the volcano center (`terrain − volcanoAdd + lakeAdd`), not draped on local crust, so cliffs cannot park lava on a rim shelf. Requires column land ≥ **0.55**. Lava is **not** swim water.
- **Craters** — bowl subtract + rim add; fade under volcano influence so impact bowls cannot replace calderas.
- **Cliffs** — ocean-side drop + land-side lip on the coastal land band (**0.35–0.78** land), with fade near volcano influence.

Biome amplitude is compressed in `SampleHeight` so Ocean(5) next to Mountains(85) cannot build a one-triangle pyramid. Height is accumulated, then **reclassified with altitude** (`biomeMap.GetBiomes(dir, altitude)`) and accumulated again.

### Climate atlas + surface cubemap

On graph apply, `PlanetCubemapBaker.Bake` produces:
- `PlanetSurfaceCubemap` height, dig deltas, and splat weights. Desktop bake is **1024²** per face through radius **1500**, and **2048²** above that. **Xbox** stays **256²**. (`DefaultResolution` 512 is the baker fallback when a caller omits resolution; `BakeResolutionForRadius` is what scene load uses.)
- Companion `PlanetClimateAtlas` at **256²**: temperature, moisture, height, top-two biomes, optional flow-river mask

`SampleSurfaceRadius` / shell meshing read the **surface cubemap**. Climate atlas remains for moisture/temp helpers and flow rivers.

`BiomeMap` climate coupling:
- Temperature falls with normalized altitude (`AltitudeLapseRate`).
- Moisture rises near compiled ocean / river / lake (`WaterMoistureBoost`).
- Moisture drops on the lee of ridges (`RainShadowStrength` × `RidgeStrength`).
- `SampleShoreClimateWeight` scales beach sand by local moisture (`ShoreClimateBias`).
- `UseSelectClassifier` (from `BiomeSelect` compile) uses climate-box rules instead of the default blend.

Optional `UseFlowAccumulationRivers` (default **false**) bakes a one-shot D8 flow channel on the height LUT. Noise rivers stay the default. When enabled, `PlanetWaterSampler.ApplyWaterCarving` subtracts `FlowRiverDepth` where the atlas flow mask is high.

---

## Planet Water

Planet water is a **two-tier** system: a low-resolution **orbit shell** for distant silhouettes and **per-chunk water patches** that follow terrain LOD. Chunk patches are the shoreline you walk on.

### Water table sampling (`PlanetWaterSampler`)

| API | Role |
|-----|------|
| `SampleWaterSurface(sphereDir, config, biomeMap, terrainRadius, …)` | Returns local water radius, mask, shore biome index, kind (`Ocean` / `Lake` / `Pond` / `River` / `Lava`), and body index |
| `GetOceanFillRadius(config)` | Resolves ocean fill from graph bodies; clamps so sea level covers the ocean biome floor (not below `Radius + ocean HeightAmplitude`) |
| `ResolveSeaLevel(config, seaLevelFraction)` | Authoritative sea level for legacy or multi-level setups |
| `ApplyWaterCarving(...)` | Lowers heightfield for rivers, optional flow-accumulation channels, and pond/lake basins |
| `SampleSandWeight(...)` | Dry shoreline / river-bank sand blend (never paints Beach under the water mesh) |

**Lava** is evaluated first: if `TryGetLavaLake` reports magma above threshold and the pool sits clearly above terrain (`lavaR > terrainRadius + 0.06`), the sample is `PlanetWaterKind.Lava` (body index **6**). Mesh generation classifies lava against **visible** edited crust height. Lava is **not** swim water.

**Ocean basin guard:** `IsOceanBasinColumn` (continent land ≤ **0.38**) prevents ocean fill on cliff-carved continent columns. Without it, columns below sea level after a cliff drop were treated as ocean and the sea sheet walked up the cliff face. Ocean seal grow and shore-edge verts respect this guard.

**Multi-level water** (when `PlanetConfig.WaterBodies` is non-empty):
- Classification uses **altitude** (`NormalizeAltitude`). Ignoring it marked wet midland as Ocean and flooded hillsides around deep basins.
- **Ocean** — flood only where the column is actually a basin. Skip when continent land `> 0.38` or altitude `> 0.11`. Continents stay dry even if the classifier still says Ocean.
- **Lake / Pond** — sit **in the hole**, not at global sea level. Require a hole deeper than `MinBasinDepth`; fill radius is `terrainRadius + min(4.5, hole × 0.22)`. A grassland valley is not a second ocean.
- **Scoring** picks the body that **fits this column** (`match × (1 + basinDepth × 0.05)`, ocean +0.5). Highest water table always won before and put lakes at mountain mid-height.
- **River** — noise-line mask × allowed biomes; water sits at carved bed + 0.35 m. `FlowToOcean` no longer snaps the whole channel to ocean fill — it blends a fraction of the remaining hole by river mask.

**Legacy fallback** (no compiled bodies): uses `SpawnWater` biome weight + optional `HasRiver`; single `SeaLevel` shell.

**Shore sand:** only **above** the waterline (`terrainRadius >= fillR − 0.25`). Submerged columns stay the underwater mesh — painting Beach there was the tan “fake water.” Weight is then scaled by `SampleShoreClimateWeight`.

### Mesh generation

| Mesh | Source | When used |
|------|--------|-----------|
| **Orbit shell** | `PlanetWater` — uniform cube-sphere at `GetOceanFillRadius`, 56 subdivisions per face | Far-orbit silhouette only |
| **Chunk patches** | `PlanetMeshGenerator.GenerateWaterPatch` — same UV grid as the terrain leaf (or 3D Transvoxel via `PlanetVoxelWaterGenerator` when `UseVoxelWater` is enabled in the Biome Graph Output node) | **Always preferred** whenever a renderable leaf has `GeneratedWaterMesh` |

Chunk water rules:
- Built asynchronously with terrain in `PlanetChunkManager` → stored on `QuadNode.GeneratedWaterMesh`.
- Vertices sample `SampleWaterSurface` at each grid point; dry verts are omitted from the index buffer.
- Ocean/lake/pond triangles use the water-table radius; rivers use bed + offset; lava uses the caldera pool radius from `TryGetLavaLake`.
- **Lava seed pass:** after the primary grid loop, a second pass seeds caldera lava from the visible bowl (coarse LOD can skip the caldera center on the first pass). Flood-fill then expands lava inside `SampleMagmaBowl` cells below the lake surface.
- Shore verts are placed on the **visible** terrain-edge / sea-sphere intersection so the waterline matches the LOD you stand on (not a planet-wide 48-subdiv mesh). Tall cliff edges clamp shore interpolation to the foot of the wall so water does not climb the face.
- Triangles spanning more than ~1.75× the leaf cell size are dropped to avoid sky-spike shards.

`PlanetTerrain.SetupWater()` creates the orbit shell child `PlanetWater` with a `MeshFilter` / `MeshRenderer`. `RebuildWater()` runs after biome graph apply and on init when `EnableWater` is true.

### Rendering (`SceneRenderer.RenderPlanetWater`)

Draw order (Game View deferred path **and** standalone `PlayerView`, after planet terrain):
1. Planar `Water` components (legacy flat water)
2. **Planet atmosphere** shell
3. **Planet clouds**
4. **Planet water** — drawn **after** atmosphere/clouds so haze does not cover the surface

Water pass state: double-sided (`CullFace` off), `DepthFunc.Lequal`, **depth write off**, alpha blend.

`RenderPlanetWater` draws the renderable leaf water meshes that are inside the frustum and not behind the planet's horizon (`PlanetVisibility`). A culled patch still counts as present, so culling never brings in the orbit shell. The uniform `PlanetWater` GameObject is drawn only when:
- the camera is **not** inside crust density,
- the camera is **not** near-surface,
- **no** chunk patches were drawn, and
- camera distance `> 1.6 ×` planet radius (far-orbit silhouette).

Near the surface, wave amplitude in the vertex shader is reduced (~0.08 vs 0.4 orbit) to limit mesh swimming artifacts.

**Vertex shader (`PlanetWater.vert.glsl`):** three Gerstner swells with crest factor for foam; sphere-seamless detail driven by `PlanetTerrain` **`WaterWaveScale`** / **`WaterWaveSpeed`**. Lava uses gentle upward **`planetLavaHeave`** (thermal heave) instead of ocean swells. **Flat varyings** `vBodyIdx` and `vShoreBiomeIdx` (not interpolated packed UV) so triangles spanning river→lake/ocean seams never classify as lava (body index **6**) mid-blend.

**Fragment shader (`PlanetWater.frag.glsl`):**
- **Open water** — procedural ripples (`evalWaterDetailNormal`), dual-lobe GGX sun glint, Schlick Fresnel, atmosphere reflection, turquoise subsurface scatter, organic crest foam (`evalWaterFoam`). Inspector-tunable via **`WaterRippleStrength/Scale`**, **`WaterRoughness`**, **`WaterFresnelPower`**, **`WaterReflectivity`**, **`WaterTransparency`**, **`WaterScatterStrength`**, **`WaterFoam*`** on `PlanetTerrain`.
- **Lava (slot 6)** — 3D Voronoi basalt crust cells, domain-warped noise, blackbody heat color (`lavaBlackbody`: dark rock → cherry → molten orange → HDR core), rocky perturbed normals, glassy specular. **Rivers** use body index **7** on compiled `LavaRiver` paths; caldera pools share the lava shading path.
- Per-body shallow/deep/deepest color arrays (`uBodyShallow/Deep/Deepest[8]`), shore biome tint from `vShoreBiomeIdx`, mask discard when `waterMask < 0.02`. The renderer always binds **8** biome albedo slots (white texture + default tiling when a layer is missing) so unused indices do not sample garbage.

### Underwater (`UnderwaterQuery`)

Used by post-processing, `Rigidbody`, and `RigidbodyPlayer`. Swim **physics** and the **underwater post pass** are separate.

**Enter swim (`RigidbodyPlayer` + `PlanetTerrain.TryGetWaterColumn`):** the body is in an ocean / lake / pond column (lava bowls are not swim water). The player lies on the waterline (`IsPlanetSwimming`). Dry banks, caves under the crust, and standing on land above the table do not start swim.

**Surface swim (working default):**
- Chest on the water table; WASD is tangent (along the surface).
- **Space** rises / returns to the waterline.
- **Ctrl** (crouch) dives toward the planet center. Look-down + W is **not** dive.
- Releasing Ctrl **hovers at the current depth** — it does not auto-surface. Only Space pulls you up.
- Head and camera stay **above** the water mesh. Land `_surfaceMode` eye snap (crust + eye height) is skipped so the camera is not pulled to the seabed.
- Underwater post is **off**.

**Submerged (`IsPlanetSubmerged`):** the first-person `LookEye` (or eye stand) is ≥ **0.30 m** under the water table (clears at ≤ **0.10 m**). Holding Ctrl on the surface is not enough.

**Underwater post (`GetState` + `PostProcess.frag.glsl`):**
1. Sample `SampleWaterSurface` along the camera radial; require `Mask ≥ 0.04`. Skip lava.
2. Camera must be ≥ **0.28 m** under that table (not merely “in the swim volume”).
3. Skip deep cave air (`camera < crust − 2.5 m`).
4. If a live `RigidbodyPlayer` exists, require `IsPlanetSwimming && IsPlanetSubmerged`. Scene View with no player still uses the camera vs the water table.
5. Weather wetness / snow / land fog do **not** run in this pass. **`PlanetWeatherController`** also suppresses rain/snow emission and overlay draws while submerged.

**Post pass effects:** dual-layer Voronoi caustics, volumetric god rays toward the sun, marine snow / micro-bubbles, Beer-Lambert depth absorption, vertical tint gradient, dual-frequency liquid refraction wobble, edge chromatic dispersion, vignette.

**Customization (`PlanetTerrain` + planar `Water`):**

| When | Fields |
|------|--------|
| Biome defaults | Ocean/lake/pond `PlanetWaterBody` deep colors + `OceanBiome` underwater tables |
| `PlanetTerrain.CustomizeUnderwater` = **true** | Overrides tint, fog density, caustic strength, distortion |
| Always on planet | `UnderwaterCausticScale/Speed`, `UnderwaterAbsorption`, `UnderwaterGodRays`, `UnderwaterParticles`, `UnderwaterVignette`, `UnderwaterChromatic` |
| Planar `Water` | Full set including caustic scale/speed and absorption (no separate customize toggle) |

Per-body underwater tint comes from the matching `PlanetWaterBody` deep colors when kind is ocean/lake/pond; rivers use the planet `OceanBiome` preset unless **`CustomizeUnderwater`** overrides.

**Game View note:** Paused play mode still renders the last frame; only **Stopped** clears to the dark editor backdrop.

---

## File Map

### Planet folder (`Core/Planet/`)

| File | Purpose |
|------|---------|
| `PlanetConfig.cs` | Planet generation settings and runtime chunk/job budgets (`VolumetricMaxCellSize`, cave globals, vegetation caps) |
| `PlanetSpace.cs` | World ↔ planet-local unscaled transforms |
| `PlanetNoiseCache.cs` | Shared per-planet noise instances (biome, erosion, cave worm/cavern/detail) |
| `PlanetChunkManager.cs` | Face quadtree updates, job scheduling, parent-hold apply, mesh cache, `FindRenderableAtDirection`, play merge safe zone, sphere edits, `ApplyCompletedMeshJobs()` |
| `FaceQuadtree.cs` | Per-face split/merge/prefetch, neighbor lookup, `CommitReadySplits`, transition masks |
| `QuadNode.cs` | Leaf/`VoxelChunk`/`GeneratedMesh`, `TransitionMask`, interior-aware camera priority, `ReleaseHiddenShell` on split commit |
| `CubeSphereMath.cs` | Cube-face UV <-> sphere direction conversions |
| `DensityGenerator.cs` | Crust-band `VoxelChunk` fill; `ComputeInteriorBounds` (CaveDepth) |
| `PlanetSurfaceCubemap.cs` | Height / HeightDelta / splat faces + sample APIs |
| `PlanetCubemapBaker.cs` | Bake cubemap + climate atlas from biome graph |
| `CrustCaveSampler.cs` | Crust-band cave occupancy; dig air through shell skin at tunnel mouths |
| `PlanetSurfaceBakeJob.cs` | Shared background bake: joined by reloaded terrains, resumable, reports progress |
| `PlanetBakeProgress.cs` | Row batches nearest the camera first, fraction done, finished texel lookup |
| `PlanetBakeCacheIO.cs` | On-disk surface/climate bake cache (`Library/Cache/PlanetBake`) |
| `PlanetShellDeformer.cs` | In-place shell preview deform + dig mouth triangle punch |
| `PlanetMeshGenerator.cs` | Height cubemap shell + optional crust-cave Transvoxel |
| `PlanetClimateAtlas.cs` | Companion climate LUTs; optional flow-accumulation river bake |
| `PlanetDensitySampler.cs` | Heightfield + crust-band caves + cave dig overlay |
| `PlanetDensityRaycast.cs` | `Raycast` / `Spherecast` / local isosurface / penetration |
| `PlanetVoxelEditStore.cs` / `PlanetVoxelEditAsset.cs` | Cave strokes + sidecar DTO (v3 sparse height deltas) |
| `PlanetManipulationApi.cs` | Static `DigSphere` / `BuildSphere` helpers |
| `PlanetSurfaceUtility.cs` | Height accumulation, geology/water/hydrology masks, clearing/landmark helpers, `CompiledScalarGraph` per-node `SampleNodeMask` |
| `PlanetChunkMeshCache.cs` | RecipeHash-keyed in-memory mesh cache |
| `PlanetWater.cs` | Orbit-only uniform sea-level shell (atmosphere proxy mesh) |
| `PlanetWaterTypes.cs` | `PlanetWaterBody` / `PlanetWaterPath` / `PlanetWaterSurfaceSample` (`Lava = 5`) |
| `PlanetWaterSampler.cs` | Water table, river/flow carve, dry-only shore sand, ocean/continent/lava rules |
| `PlanetAssetIO.cs` | `.planet` DTO + `.planetvox` sidecar (atomic save, `.bak` load fallback) + path normalization |
| `PlanetWaterSimulation.cs` | Runtime water simulation state for planet rendering integration |
| `PlanetWaterVoxelGenerator.cs` | *(replaced by `PlanetVoxelWaterGenerator.cs`)* |
| `PlanetVoxelWaterGenerator.cs` | 3D volumetric Transvoxel water chunk mesher (`UseVoxelWater`, `VoxelWaterResolution`, `VoxelWaterFloodCaves`) — meshes oceans/lakes/rivers/lava plus flooded dug trenches and subterranean caves |
| `SolarSystemBuilder.cs` | Scene-side builder for the Solar System Creator: preset systems, planet/moon/star/belt creation, non-overlapping orbit placement, 3D envelope overlap detection/resolution (`FindOverlappingBodies` / `ResolveAllOverlaps`), biome graph creation/assignment, and lat/lon surface object placement |

### Noise folder (`Core/Noise/`)

| File | Purpose |
|------|---------|
| `SimplexNoise.cs` | Deterministic seeded 2D/3D simplex noise source |
| `FractalNoise.cs` | FBM/ridged/billow fractal wrapper with octaves/lacunarity/persistence/domain warp |
| `CellularNoise.cs` | 3D Voronoi / Worley (F1, F2−F1, cell id) for `CellularNoise` graph nodes |
| `NoiseHash.cs` | Shared deterministic 2D/3D integer hashes and [0, 1] / [-1, 1] maps |
| `ValueNoise.cs` | Seeded 2D/3D value noise (quintic blend, ≈ [-1, 1]) |
| `PerlinNoise.cs` | Seeded 2D/3D improved Perlin gradient noise (≈ [-1, 1]) |
| `WhiteNoise.cs` | Seeded discontinuous per-cell hash noise for scatter IDs and dither |
| `PeriodicNoise.cs` | Tileable 2D/3D value noise with integer wrap periods |
| `CurlNoise.cs` | Divergence-free 2D/3D curl of simplex noise for flow fields |

### Voxel folder (`Core/Voxel/`)

| File | Purpose |
|------|---------|
| `VoxelChunk.cs` | Density/material grid + oriented basis/world mapping |
| `TransvoxelMesher.cs` | Regular + transition-cell meshing; `TransvoxelMeshData.Append` merges radial shells |
| `MarchingCubesTables.cs` | Lookup tables for marching cubes/transvoxel topology, including full 512-case `TransitionVertexData` and 56-class `TransitionCellData` |

### Biome graph (`Core/Biome/` and `Core/Biome/Graph/`)

| File | Purpose |
|------|---------|
| `BiomeMap.cs` | Altitude-aware blends, lapse / moisture / rain shadow, shore climate weight, optional `UseSelectClassifier` |
| `BiomeGraph.cs` | Compile to `BiomeGraphResult` + `PlanetRecipe` + `RecipeHash` |
| `BiomeNodeRegistry.cs` | Searchable palette metadata (73 addable types + `Output`) |
| `CompiledScalarGraph.cs` | Runtime scalar program (height bands, noise, merges) for masks and shaping |
| `BiomeGraphEvaluator.cs` | Compile-time float walk (`BiomeEvalContext`) plus scalar-port preview evaluation |
| `BiomeGraphSmokeChecks.cs` | Dev validation: registry counts, compile round-trip, runtime mask/physics samples |
| `PlanetRecipe.cs` | Climate / geology / classifier / cave / life-scatter-atmosphere / rings / physics tables |
| `BiomeNode.cs` | All biome graph node types (landforms, hydrology, life, atmosphere, utilities) |

---

## Planet-Aware Physics

### Rigidbody

`Rigidbody` now supports curved-world behavior:

- Finds nearest active planet each fixed tick (`FindNearestPlanetCached` — rebind after **~48 m** move or planet-count change)
- Computes `LocalUp` from planet center to body position
- Applies gravity along `-LocalUp` when on a planet (fallback: world `-Y`). Compiled **`PlanetPhysics`** nodes set zone-weighted `SampleSurfaceGravity` / `SampleAirDragMultiplier` (also used by `CharacterController` jump scale and `ParticleEmitter` drag)
- **Surface mode** (`RefreshPlanetSurfaceMode`): walk the outer crust stand radius when radial ≥ crust − **6 m**; leave when radial < crust − **10 m** or `CameraBelowCrust`. Surface mode snaps to `SampleStandWorldRadius`. Interior / cave motion uses density probes
- Grounds with `SpherecastGameplay` / `RaycastDensityGameplay` along `-LocalUp` and `ResolveDensityPenetration` (cave floors, walls, ceilings)
- Keeps tangent velocity when grounded (removes into-surface component)
- Preserves existing non-planet collision paths (terrain, mesh, AABB, triggers)
- Resolves underwater state via `UnderwaterQuery` (local water table; post FX only while the head is under — see **Planet water**)

Additional runtime state:
- `LocalUp`
- `IsGrounded`, `GroundNormal`
- `IsUnderwater`, `UnderwaterDepth`

### PlanetCollider

`PlanetCollider` complements `PlanetTerrain` for broad-phase and tooling:

- Computes planet world AABB from max radius (`base radius + biome max amplitude`) with world-scale awareness
- Exposes `BaseRadius`, `MaxRadius`, and optional `RadiusOverride`
- Provides debug shell bounds for collider visualization (gizmos still sample `SampleSurfaceRadius` for the outer shell)
- Exact player/body contact on the outer crust uses `SampleStandWorldRadius` (height cubemap + dig deltas); caves use gameplay density ray/spherecast — not the AABB shell

### RigidbodyPlayer

`RigidbodyPlayer` is planet-aware and uses `Rigidbody.LocalUp`:

- **Tangent transport** — `_surfaceForward` is parallel-transported on the cube-sphere (`PlanetSurfaceFrame.Transport` / `RotateYaw`) instead of a fixed world-XZ yaw vector, so WASD and camera facing stay stable far from the spawn pole
- Builds move axes from a tangent basis derived from `LocalUp`
- Applies acceleration and drag in tangent space on planets
- Jumps along `LocalUp` (not always world +Y)
- **High-speed crust movement** — `StepSurfaceHorizontal` sub-steps horizontal displacement (~**0.25 m**, up to **16** steps) with slope gating (~**68°** max climb) and stand-gradient wall sliding; `PlanetTerrain.StepEntersTunnel` rejects steps that would cross solid rock into cave air
- **Density grounding:** after tangent move, `ResolveDensityPenetration` then a short `SpherecastGameplay` / `RaycastDensityGameplay` probe along `-LocalUp` (capsule height + step-up + ground snap). On the outer crust, **surface mode** stands on `SampleStandWorldRadius` (height cubemap + dig deltas). **`MoveGroundedOnPlanet`** + **`TryStepOntoLandmark`** walk across streamed building floors and door sills on **`LandmarkSolid`** colliders (see [Landmark POI streaming](#landmark-poi-streaming-landmarkpoi)). **Stand easing** — when chunk LOD swaps or an unstitched seam moves the shell underfoot, `EaseStandHeight` folds the jump into a decaying radial offset instead of snapping every frame. **Smooth hills** are fitted with a local gradient — only samples that stick up above the fitted slope are pushed, so natural uphill terrain does not trigger dig-wall hops. **Dig depression** uses edited cubemap height vs undug baseline (valley shell below the cubemap is treated as terrain, not a pit). **`ResolveDigWallCapsule`** still clears steep dig walls and crater rims by lateral push using **`HeightfieldGap`**. **`ResolveHeightfieldEyeClearance`** applies the same heightfield tests to the first-person eye. **`InvalidateCollisionCache()`** clears the stand-radius cache after sculpt strokes
- **Planet swimming:** `TryGetWaterColumn` on the body starts `SwimOnPlanet()` instead of crust walking. Surface float (chest on the table, head/camera dry), WASD tangent, **Space** up, **Ctrl** dive. Releasing Ctrl hovers; look-down + W does not dive. `IsPlanetSwimming` / `IsPlanetSubmerged` / `PlanetSubmergeDepth` expose the mode. `Rigidbody` keeps underwater state only while actually submerged
- Avoids pole-specific movement mode switching; combined with `PlanetSurfaceFrame`, this prevents 180° camera snaps and inverted strafe axes when orbiting the planet
- Smooths camera up-vector transitions to reduce horizon jitter
- Writes smoothed up-vector into `Camera.WorldUp` and first-person `LookEye` (Game View must use the look override, not the nested camera transform)
- Supports both first-person and third-person camera offsets on curved surfaces
- **Surface-swim camera:** lifts the eye to `water table + 0.35 m` and never snaps to the land crust stand (that stand is the seabed)

---

## Camera Integration

`Camera` exposes `WorldUp` (default `Vector3.UnitY`), which is used in `GetViewMatrix()`.

For planet traversal:
- Controllers such as `RigidbodyPlayer` set `Camera.WorldUp` each frame
- Atmosphere and clouds draw on their own sphere mesh and need no `WaterGO`; terrain leaves are **not** drawn as a fallback cloud shell (that was a second full-planet pass)
- First-person / third-person planet cameras set `UseLookOverride` + `LookEye` so Game View is not stuck at a nested local offset (which sat inside the water sphere)
- View matrix uses this vector in `CreateLookAt(...)`
- `Camera.GetViewMatrix()` includes forward/up collinearity safeguards for stability
- Result: the horizon aligns with the local planet surface instead of snapping to global Y-up
- While surface swimming, the eye stays above the water mesh; while diving, it follows the body under the table

---

## Editor and Data Notes

- Biome graphs are saved as `.biomegraph` JSON files
- Planet assets are saved as `.planet` JSON files; voxel strokes as `.planetvox` sidecars
- Graph paths are stored as project-relative paths when possible
- `PlanetTerrain.TryLoadBiomeGraph()` resolves both relative and absolute paths
- `PlanetTerrain` normalizes and persists `PlanetAssetPath`/`BiomeGraphPath` project-relative when possible
- Scene compile applies graph results live and triggers `SceneService.NotifyChanged()`

Recommended setup:
- **Fastest path:** click **Solar System** in the top bar (or **Window → New ▸ New Solar System Tab**) to open the floating **Solar System Creator** (`SolarSystemCreatorPanel`) with its true-scale 3D space viewport (`3D Iso` / `Top` / `Side`, `Fix Overlaps`), generate a preset system or click **`+ Planet`** / **`+ Moon`**, create/assign a `.biomegraph` right from the **Biome Map** card, and click **`Ensure Playable`** to add any missing Skybox, Sun, Main Camera, and Player Spawner. Parented moons render at their accumulated world transform across terrain, water, atmosphere, clouds, rings, and vegetation passes.
- **Manual setup:**
1. Add `PlanetTerrain` to a root GameObject
2. Add `PlanetPlayerSpawner` to the planet (or any scene object) **or** manually add a player with `RigidbodyPlayer` + `Rigidbody` + `CapsuleCollider`. Spawn stands on `SampleCollisionRadius` (same radius the motor snaps to) — not an isosurface / density ray that can hit a pit. `EnsureSunLight` **enables** an existing directional light (and turns on shadows) instead of ignoring it or spawning a second sun. With **`AttachPostProcess`** (default **on**), spawn also adds a global `PostProcessVolume` on the player camera with lighter bloom (fewer iterations), ACES color grading, vignette, and FXAA; **SSAO is off on desktop** and **light SSAO (12 samples) on Xbox UWP** for deferred validation — for SSR, TAA or volumetric fog put your own `PostProcessVolume` on the camera (the spawner then leaves it alone) or turn on **Default effects** in Quality Settings (bloom, AO, TAA); set **`AttachPostProcess: false`** in the scene to skip. Fog stays off so `PlanetWeatherController` can drive it when present
3. Ensure there is a `Camera` for the player/controller
4. Author and compile a biome graph, then assign/verify `BiomeGraphPath`
5. On land biomes, enable `CavesEnabled` in the Biome Graph layer properties (ocean/beach default off)

---

## Scene View LOD, Play LOD, and editor brushes

**Editor (Scene View)** runs the real quadtree LOD on its own schedule (`PlanetTerrain.UpdateSceneViewLod` / `RefreshLodAroundCamera` when not playing):

- While Play is stopped, every cube face stays split to at least LOD depth 2 (96 leaves) so the whole planet is meshed and visible in Scene View before Play. Extra leaf budget still refines toward the Scene camera. Play mode turns this off and streams around the play camera again.
- Authored `MaxLodDepth` is kept; active-chunk / leaf / apply budgets are raised for editor orbit, and never below the depth-2 cover plus room to refine near the camera
- When the fly camera is **inside** the planet, interior chunk budgets apply (higher `VolumetricMaxCellSize`, more leaves, faster mesh apply)
- Parent-hold LOD still applies while orbiting or underground
- Transition mask changes trigger immediate remesh in editor (stitch preview while orbiting)
- **Planet warmup:** while `SurfaceBakePending`, chunk jobs are in flight, any leaf still has no `GeneratedMesh`, or the editor cover is below depth 2 and the leaf budget still has room, Scene View keeps requesting GL frames (`SceneNeedsPlanetWarmupFrames`) so the whole planet shell appears instead of stopping after the first patch
- **Editor mesh apply:** `Time.frameCount` does not advance while Play is stopped. `PlanetChunkManager.Update` still runs on each Scene View refresh so finished terrain meshes are applied. Play keeps the one-update-per-frame guard.

**Play mode (Game View only for LOD split/merge):**

- `GameView` calls `RefreshLodAroundCamera` on a throttled interval (~**0.40 s**) and when the play camera moves ~**18 m** (tighter caps outside crust; see **Interior LOD** above)
- Render delta is clamped (~**0.10 s** max); after a long render pause (> **0.25 s**, e.g. unfocus for screenshot), the first LOD tick **applies finished meshes and commits ready splits only** — no split/merge decisions that frame
- `PlanetChunkManager.Update` runs at most **once per frame**; completed mesh jobs can also be applied from `PlanetTerrain.Update()` without a full LOD pass
- **Distant planets (solar-system depth precision):** planets on orbital LOD beyond `3.1×` radius and outside their atmosphere/ring envelope + 1000 m render right after the sky in a celestial pass (`GameRenderPipeline.RenderDistantCelestialPlanets`) with a near plane scaled to their clearance, then clear depth before local terrain and props draw on top. That prevents 24-bit depth z-fighting between distant ocean patches and the seabed (`Near = 0.2` loses hundreds of meters per depth bit past 25 km). Orbital water also fades vertex waves, detail ripples, and foam smoothly to zero at range and re-enables backface culling above the surface.
- **Scene View during Play** renders the same runtime world but **does not** call `RefreshLodAroundCamera` (avoids dual-view LOD fights that caused chunk splits and refocus glitches). Its preview is throttled (~**0.45 s**) and skips shadow/atmosphere/cloud/planet-leaf-shadow passes while Game View is playing
- **LOD split commit:** when a quadtree node splits, the parent releases its hidden shell/water/cave meshes (`QuadNode.ReleaseHiddenShell`) so coarse parent geometry does not z-fight or float over child mountains without collider contact
- **Crust-band cave mesh:** `GeneratedCaveMesh` is drawn (and shadowed) only when `PlanetConfig.CameraBelowCrust` — surface walking does not pay for the interior cave shell pass
- **Terrain frustum cull:** planet terrain chunks are frustum-culled on the outer crust band (not treated as “draw everything” when the camera is near the surface)
- Game View HUD shows FPS, GL ms, planet chunk/triangle counts, and top script costs when script sampling is enabled

**Scene View planet brushes** (Inspector **Planet brushes (Scene View)** when a GameObject with `PlanetTerrain` is selected):

- Tools: **Dig**, **Build**, **Smooth**, **Flatten**, plus **Radius** / **Strength** / **Falloff** sliders
- Hover shows a ring gizmo on the density surface
- Left-drag paints; right-drag or **Shift** inverts Dig/Build
- Picking: camera ray → `PlanetTerrain.Raycast` (height-cubemap march first unless the hit is a **tunnel mouth**; then density). In Play, **PlanetTool** uses `RaycastDigTarget` (density-first **inside pits** so wall faces are hittable)
- Dig/Build call `DigSphere` / `BuildSphere`; Smooth/Flatten call `SmoothSphere` / `FlattenSphere`
- Mouse-up runs `SaveVoxelEdits()` to the `.planetvox` sidecar

Play-mode **PlanetTool** (Standard Assets, attached by `PlanetPlayerSpawner` when `AttachPlanetTool` is true):
- **Game View:** LMB dig / RMB build along the **camera screen ray** (`TryGetWorldScreenRay` → `RaycastPaintSurface`), `[` `]` radius, `-` `=` strength
- **Scene View during Play:** Hand-tool click uses the cursor hit via `PlanetTool.ApplyStrokeAt`
- On mouse-up (Scene View stroke end) or when the paint button is released, calls `SaveVoxelEdits()` to the `.planetvox` sidecar

`PlanetManipulator.AutoApply` rays from the manipulator GameObject toward the planet center, then away if needed, and paints the **surface hit** (not the planet pivot).

---

## Atmosphere and Clouds

Planet visuals support a dedicated atmosphere workflow via `PlanetAtmosphere`.

- Add `PlanetAtmosphere` beside `PlanetTerrain` on the planet root object
- Atmosphere settings are persisted and editable in Inspector. `SampleCount` (default 8) sets the scattering steps, limited by the quality tier (4 / 6 / 8 / 12)
- Terrain and planet-water shading consume atmosphere uniforms per planet
- Clouds are rendered in a dedicated volumetric spherical-shell pass (`PlanetClouds*` shaders) using analytic ray-sphere intersection across `[PlanetRadius + CloudBaseHeight, PlanetRadius + CloudTopHeight]`, Beer-Lambert transmittance, sun-direction self-shadowing, Henyey-Greenstein forward scattering (silver lining), and smooth day/night terminator lighting.
  - Works seamlessly from ground view (interior sky dome), flying through the cloud layer, and orbit view (exterior front-face shell clipped against the solid planet sphere) without requiring a water mesh.
  - Controlled on `PlanetAtmosphere` via `EnableClouds`, `CloudBaseHeight`, `CloudTopHeight`, `CloudCoverage`, `CloudDensity`, `CloudScale`, `CloudDetail`, `CloudSpeed`, `CloudSoftness`, `CloudLightResponse`, `CloudSilverLining`, `CloudColorR/G/B`, `CloudShadowColorR/G/B`, and `CloudStepCount` (desktop up to 24 steps; Xbox GLES caps at **12** shader steps, **10** when the camera is inside the layer at ground level).

Separation contract:
- Planet atmosphere/clouds are independent from `Skybox`
- `Skybox` remains a background sky system only
- Multi-planet scenes can use different atmosphere/cloud presets per planet

### Day/Night Cycle (PlanetAtmosphere)

`PlanetAtmosphere` now includes a built-in optional day/night cycle:

- `EnableDayNightCycle` toggles cycle logic
- `DayLengthMinutes` and `TimeOfDay` control temporal progression
- `AxisX/Y/Z` + `NoonDirectionX/Y/Z` define orbital sun path
- Optional automatic lighting curves:
  - `AutoAdjustSunIntensity` (`DaySunIntensity` / `NightSunIntensity`)
  - `AutoAdjustAmbient` (`DayAmbient` / `NightAmbient`)
- Optional automatic sky tint transition:
  - `AutoAdjustSkyTint` toggles day->night sky color blending
  - `NightZenithTintR/G/B` and `NightHorizonTintR/G/B` define target night sky colors
  - `NightSkyHueShiftDegrees` and `NightSkyBrightness` add additional nighttime hue/value shaping

Cycle output feeds existing planet terrain/water/atmosphere shaders via `SunDirectionOverride`, `SunIntensity`, and dynamic day/night sky tints.

---

## Vegetation + Weather Runtime Controllers

Planet ecosystem/weather runtime is implemented with companion components on the planet root:

| Type | Role |
|------|------|
| `PlanetVegetationSystem` | Chunk-aware biome vegetation spawning/despawning, growth/decay lifecycle, weather response |
| `PlanetWeatherController` | Hybrid biome-blended weather state machine (`Clear/Cloudy/Rain/Snow/Storm`) driving atmosphere/fog/wind/precipitation |

Weather ↔ ground coupling:
- `PlanetWeatherController` runs `ApplyHeldWeatherIntensities`, `ApplyVegetationCoupling`, and `PublishRuntimeWeather` **every frame** (not only on `StepWeather` ~0.3s ticks). `_cachedColdness`, `_cachedGrowthMul`, and `_cachedWindBias` refresh on weather steps; wetness/snow still track live precipitation between steps
- **`Winterness`** (from graph `Season` + internal season clock) cools temperate biomes in winter so `snowChance` biomes can enter **Snow** without living only on alpine layers. Peak winter strongly prefers snow over rain when the biome supports it
- Rain / storm **holds** `Wetness ≥ 0.9` and `RainIntensity = 1`; snow holds `SnowCoverage ≥ 0.85`. Leaving the state damps toward 0 (it no longer chases a low intensity target)
- `BiomeWeatherRuntime.EffectiveSnowCover` = `max(SnowCoverage, active SnowIntensity)` — bind path for terrain and all vegetation draws. `SceneRenderer`, `PlanetGpuGrass`, `PlanetGpuTrees`, `PlanetWholePlanetForest`, `PlanetScatterRenderer`, and `PlanetVegetationSystem` fall back to this when a per-system cache is stale
- `ApplyVegetationCoupling` calls `ApplyWeather` on **every** `PlanetVegetationSystem.ActiveSystems` entry each frame (not only the planet sibling on the weather controller)
- `SceneRenderer.ResolveWeatherOverlays` also boosts terrain `uWetness` from live `RainIntensity` (`max(wetness, RainIntensity × 0.92)`) and enables overlays when `RainIntensity > 0.05`, so ground wetness appears as soon as rain starts
- Precipitation volumes **within** `PrecipitationHeight` of the camera are always treated as visible. A FOV test treated “straight up the radial” as off-screen and killed rain in under a second
- Vegetation vitality always updates using authored `VegetationRegrowthRate` / `VegetationDecayRate` (wetness helps growth; snow stresses plants)
- Planet terrain shader (`PlanetTerrainFrag`) samples `uWetness` / `uSnowCoverage` / `uWeatherEnabled` for wet tint, **meter-scale FBM puddles** (`groundFlat = smoothstep(0.18, 0.58, slope)`), spec/Fresnel sheen, sky-tinted puddle reflections, and **snow whitening on flat crust** — it **scales the lit texel** and never replaces grass cards with a flat color. GPU grass (`PlanetGpuGrass.frag`) and forest canopy (`PlanetForestCanopy.frag`) mix toward snow using `uSnow` from the same runtime
- **Atmosphere lighting stability:** keep `DriveAtmosphereLighting = false` when `PlanetAtmosphere` day/night auto-adjusts sun/ambient. Weather cloud targets are **damped** slowly; fog density steps use the same damping so snow storms do not strobe terrain/grass like lightning
- **`ForceSnowWeather`** on `PlanetWeatherController` (default **off**) forces continuous snowfall + cover regardless of seasonal selection
- While a player is planet-submerged (`UnderwaterQuery.AnyPlayerPlanetSubmerged`), weather overlay, weather-driven land fog, and atmosphere lighting attenuation are disabled so rain does not drive the underwater post pass. **`IsPrecipitationSheltered`** also stops rain/snow when the camera is underwater (`UnderwaterQuery.GetState`). Weather land fog uses **`ComputeWeatherFogColor`** (local solar elevation on the planet: dark navy night mist vs daytime grey-blue, softened density, **`FogStart` ~22–44 m**) and **does not** enable volumetric fog

### SnowDrift (graph bake) vs runtime snow

| Source | What it does | When it updates |
|--------|----------------|-----------------|
| **SnowDrift** node | Adds wind-biased **height** drifts above `snowLineAltitude` into compiled crust (`PlanetSurfaceUtility` / `SnowDrifts` table) | Graph **Compile & apply** on `PlanetTerrain` (re-bake to see drift depth/snowline edits) |
| **Season** node | `SeasonPhase`, `snowLine`, growth multipliers for compile + weather sine offset | Graph compile + weather season clock |
| **PlanetWeatherController** | Particles + `SnowCoverage` / `BiomeWeatherRuntime` frosting on terrain, GPU grass, canopy, scatter | Every Play frame |

Seasonal **snowfall on green hills** needs runtime weather (`snowChance` on temperate layers + winter bias). Permanent **alpine drift piles** need a **SnowDrift** node in the graph and a fresh planet bake.

### Vegetation Profiles

Vegetation profile data is stored in:

- `Assets/Biomes/vegetation-profiles.json`

Each profile supports:

- global biome-level tuning (`VegetationDensity`, `TreeDensity`, `Patchiness`, `SeasonalGrowthMultiplier`)
- multiple weighted grass types (`GrassItems`)
- multiple weighted tree types (`TreeItems`)
- per-item controls:
  - mesh/model path
  - selection weight
  - density multiplier
  - min/max scale multipliers

Runtime spawning uses weighted selection from the active biome profile.

### PlanetVegetationSystem Manual Spawn Modes

`PlanetVegetationSystem` now supports two explicit manual spawn behaviors via
`FullBiomePopulate` (shown in the Inspector under **Planet Vegetation**):

- `FullBiomePopulate = true` (default):
  - `Spawn Vegetation` / `Respawn` performs a full biome population pass across all renderable leaves
  - ignores near-camera streaming distance filtering for that manual pass
  - uses an expanded one-shot spawn budget for large initial fills
  - scales per-leaf target counts by leaf area so coarse leaves are not underpopulated
- `FullBiomePopulate = false`:
  - manual spawn follows streaming-style behavior (tracked leaves + distance/budget constraints)
  - useful when iterating close to the camera without filling the whole planet

Notes:
- Automatic runtime updates still use normal streaming behavior (`AutoSpawn` update loop).
- `Spawn Vegetation` and `Respawn` always guarantee minimum visible spawn when a biome profile has valid grass/tree entries.

### Saved vegetation in `.planet` files

`PlanetTerrain` writes a `Vegetation` block into the planet asset JSON (see `PlanetVegetationAssetData` / `PlanetVegetationPlacement`).

- **`DirX` / `DirY` / `DirZ`**: unit direction from the **planet pivot** toward the instance. World position is reconstructed with `SampleSurfaceRadius(dir)` (outer crust; not raw `PosX/Y/Z` in the file). For a painted pit or cave mouth, prefer `TrySampleLocalIsosurface` at runtime.
- **`ModelPath` / `PrefabPath` / `TexturePath`**: project-relative asset references. **Imported trees** often store `MeshFilter.ModelPath` only on **child** objects (multi-part FBX); export walks the hierarchy so the `.planet` file still gets the correct model path.
- **`UseStoredPlacements`**: mirrors `PlanetVegetationSystem.UsePlanetAssetPlacements`. Enable **Use .planet Vegetation Placements** in the inspector if you want spawn logic to prefer saved rows; `AutoUseSavedPlacementsWhenPresent` can still opt in when the flag was off but the file contains placements.
- **Spawn budget**: `MaxAssetSpawnsPerUpdate` limits how many saved placements materialize per tick. Grass is spawned **before** trees in that tick so grass is not starved when the budget is small. After scene load, a **one-shot warmup** applies a larger budget so grass and trees both appear quickly.
- **Saving during deferred import**: When synchronous load skips applying vegetation, `PlanetTerrain` keeps a **clone of the vegetation block** and a **snapshot flag** so `SavePlanetAsset` substitutes that clone whenever live export is still empty (including if async hydrate aborts and `AsyncVegetationHydrationPending` is cleared early). The snapshot is dropped only after `PlanetVegetationSystem.ImportAssetData` loads rows into memory or imports an explicit empty `Placements` array.

### Planet Grass Attachment and Rendering Notes

Planet grass spawned through `VegetationPainter.BuildOnPlanetPatch(...)` and biome/asset grass include planet-specific grounding:

- blade placement blends local slope normal with radial-up (`ResolvePlanetGrassWorldUp`, `SeatGrassOnSurface`) for stable terrain contact
- roots are embedded into the sampled surface to reduce floating on steep relief
- trees sink along radial AABB (`TreeRadialSurfaceBias`) so trunks seat into the rendered shell
- planet grass chunk culling uses 3D world distance (X/Y/Z), not flat XZ distance
- grass materials are forced to alpha-cutout behavior to avoid opaque card fallback
- if external texture decode fails, a generated cutout fallback blade texture is used
- `MaxVegetationSpawnsPerUpdate` is capped during play (**8** trees / **8** grass batches per tick by default via `ApplyChunkBudgets`) to keep frame time stable
- **Play spawn caps:** ~**24** trees and ~**32** grass batches near camera; activation distance ~**220 m** for procedural spawn
- **Deferred FBX import:** tree templates load on a background worker (`TemplateLoaderLoop`); spawn waits until the template is ready instead of blocking the main thread — see [Imported models & template cache](#imported-models--template-cache)
- **Play refresh budget:** `RefreshVegetation` spends ~**4 ms**/frame in play; prefers cheaper tree LOD meshes when available
- **Default fallbacks** when a profile item has no texture/model: `Assets/Standard Assets/Planet Vegetation/Simple Grass_01.psd` and `Meadow_Grass_01_Var4.FBX`
- **Grass scale/height**: planet batches clamp `GrassHeight` to roughly **2.0–4.5 m** (via `GrassBaseHeight` and per-item min/max scale) so imported tufts read at landscape scale instead of lawn scale
- **Multi-type grass per leaf**: when `BatchGrassPerLeaf` is on, up to **4** weighted grass items from the profile can spawn as separate patches in the same leaf (offset patch directions), improving variety without extra draw-call churn per blade

### Streaming stability (LOD-safe keys)

Vegetation streaming keys are **not** tied to quadtree leaf IDs (which change on every LOD split/merge). Each plant group uses a fixed **18×18 UV grid per cube face** (`face:iu:iv`) so grass and trees stay put when the planet refines or coarsens around the camera.

| Mechanism | Purpose |
|-----------|---------|
| **Hysteresis** | Despawn distance ~**1.45×** spawn distance — reduces flicker at the stream ring |
| **Per-tick budgets** | `MaxVegetationSpawnsPerUpdate`, `MaxAssetSpawnsPerUpdate`, play caps (~**8** grass batches / **8** trees per tick by default) keep spikes bounded |
| **Warmup** | One-shot higher budget after scene load so carpet + saved placements appear quickly |
| **`RefreshReadyTreeModels`** | Rebuilt only when `s_treeTemplateVersion` changes — avoids resolving every model path every frame |
| **Deferred import** | `SceneService.DeferPlanetVegetationImport` + async `.planet` hydration so scene replace does not block on vegetation |

Leave `CullVegetationWhenLeafNotActive = false` unless you explicitly want leaf-key culling (it fights LOD).

**Separate streaming:** `PlanetLifeStreaming` uses its own face/UV cells for fauna, landmarks, veins, and underwater life — not the vegetation carpet keys above.

### Imported models & template cache

Imported trees/grass/scatter FBX assets go through a shared import path before GPU or GameObject spawn.

#### Import bake (trees & grass)

1. **`LooksLikeImportedGrassModel`** — classifies grass by **filename** (`grass`, `meadow`, `fern`, …) and **excludes** trees (`pine`, `tree`, `oak`, …).
2. **`ReorientImportedTreeMeshesToYUp`** — for non-grass FBX, stand the tallest axis on local **+Y** (Z-up → Rx(-90°), X-up → Rz(+90°)).
3. **Tree template build** (`GetOrLoadTreeTemplate`) — `ModelImporter.ImportModel`, strip billboard meshes, pick best LOD stem, fix SpeedTree materials, keep **live hierarchy** in `ImportedTreeTemplate.Source` (JSON mesh DTOs drop UVs and break alpha-tested needles).
4. **Spawn orientation** — `TransformUtil.AlignLocalUp` on surface normal, then **`SinkTreeRootsToSurface`** along trunk-up and radial.

Use **`ImportedTreeMeshEulerCorrection`** only for one-off asset fixes; most Z-up FBX should be `(0,0,0)` after stand-up.

#### Tree template cache (`PlanetVegetationSystem`)

| Piece | Behavior |
|-------|----------|
| **Cache key** | `Path.GetFullPath(model)` + `TreeTemplateCacheKeySuffix` (a version tag, `hier_v30_pine002` today) + an optional `zupy` tag for grass-oriented imports. **Bump the suffix** when import/orientation/spawn logic changes so stale baked trees are not reused. |
| **Storage** | Up to **128** entries in `s_treeTemplateCache`; oldest evicted when full |
| **Background load** | `RequestTreeTemplateLoad` enqueues paths; `TemplateLoaderLoop` on a thread-pool worker calls `GetOrLoadTreeTemplate` one file at a time (no main-thread Assimp parse). |
| **Ready gate** | `TryGetReadyTreeTemplate` / `_readyTreeScratch` — carpet spawn picks only models whose template finished loading (`_deferSpawnForTemplate` waits instead of synchronous import). |
| **Heavy reject** | `IsExcessivelyHeavySourceModel` skips files over **~1.8 MB** and the stock `Tree/Tree.obj` / `Tree/Tree.fbx` before queueing. There is no triangle limit |
| **Failed imports** | Models that import with **no drawable triangles** are recorded in `s_failedTreeTemplates` keyed by file **last-write time**; they are **not** re-queued until the FBX changes (log: `cannot be used: nothing left to draw after import`). |
| **Play prefetch** | `QueueProfileTemplateLoads` / `QueuePlacementTemplateLoads` enqueue a bounded set of profile/placement models at startup (console limits to **6** paths per queue pass). |
| **Reset** | Scene/planet teardown clears cache, pending queue, failed table, and bumps `s_treeTemplateVersion`. |

Synchronous `TryForceLoadProfileTreesOnMainThread` (up to **3** models) exists as a last resort when nothing is ready yet — prefer letting the background loader finish.

#### Fauna rigs (related, not vegetation GPU)

`PlanetFaunaTableBehavior` uses a **separate** `ImportLoop` worker queue: one species rig at a time, prototype copied per animal (no JSON round-trip). See [Fauna runtime](#fauna-runtime-planetfaunatablebehavior).

#### Small asset cache (`VegetationInstance`)

Per-path mesh/material entries for one-off bushes and props use `GetOrLoadModelCached` (main-thread import on first use, then dictionary cache) — distinct from the tree template pipeline above.

### Planet Precipitation Notes

Planet weather precipitation uses layered particle emitters around the camera:

- supports multiple vertical layers for continuous volume coverage
- **camera-frustum spawn:** when an active `Camera` is resolved, each layer calls `ParticleEmitter.SetCameraFrustumSpawn` with axes from the inverted `GetViewMatrix()` (origin, forward, right, up), `FieldOfView`, aspect from `Input.ViewportSize` (same DIP size Game View uses for projection), and near/far clamped for the layer lift. Particles spawn across the full lens with ~1.18× horizontal/vertical margin — **do not** change the `Camera` projection API for this
- **render path:** Game View and PlayerView draw precipitation **after post-processing** via `RenderParticles(..., overlayPass: true)` so SSAO/shadow half-width viewports do not clip rain to the left half of the screen. Scene View draws particles in the normal transparent pass and skips `BiomeWeatherPrecipitation_*` GOs while Game View is playing
- supports visibility polling so precipitation work is skipped when the volume is not near/in view (near-camera overhead rain is always visible — see weather coupling above)
- rain/snow emission remains continuous while state is active and visible; rain uses velocity-stretched streaks (`StretchAlongVelocity`)
- by default, weather uses a performance budget profile (layer cap + particle cap + emission cap)
- optional planet surface-hit termination can be disabled for weather emitters to reduce script cost
- emitters support planet gravity alignment (nearest active planet center)

**Underwater on planets:** swim starts from `TryGetWaterColumn` (body in a basin). The underwater post pass uses `SampleWaterSurface` vs the **camera** and only while `IsPlanetSwimming && IsPlanetSubmerged` (head ≥ **0.30 m** under the table). Surface float stays dry. See **Planet water** for full rules.

Recommended runtime tuning for weak CPUs:

- `UsePrecipitationPerformanceBudget = true`
- `MaxActivePrecipitationLayers = 1`
- `DisableSurfaceHitForWeatherPrecipitation = true`
- lower `RainEmissionRatePerLayer` and `SnowEmissionRatePerLayer` first before adding layers

---

## Solar System Gameplay, Floating Origin & Planet Navigation

- **Floating Origin (`FloatingOrigin`, `FloatingOriginTracker`):** Accumulates double-precision world shifts (`WorldOffsetX/Y/Z`) and automatically translates root scene objects back near `(0, 0, 0)` whenever the tracked player/camera exceeds `RebaseThreshold` (default 2,500 m, quantized to 1 m steps). Raises `FloatingOrigin.OriginRebased` so `PlanetTerrain`, `SpacecraftController`, `RigidbodyPlayer`, `ParticleEmitter`, `PlanetLifeStreaming`, `PlanetVegetationSystem`, `LightProbeVolume`, `VirtualCamera`, and `StaticRenderBvh` keep cached positions synced.
- **Keplerian Orbits & Axial Spin (`OrbitalBody`):** Drives elliptical orbits (`SemiMajorAxis`, `Eccentricity`, `InclinationDeg`, `OrbitalPeriodSeconds`) and axial spin (`AxialTiltDeg`, `RotationPeriodSeconds`) around a parent or `HostBodyName`. `PlanetSpace` provides rotation-aware `WorldToLocal` / `LocalToWorld` overloads, and `SolarSystemBuilder.AttachOrbitalBody` / `SolarSystemCreatorPanel` expose opt-in orbit setup and ship spawning.
- **Spaceflight & Gravity Handoff (`SpacecraftController`):** Supports surface takeoff, atmospheric drag (`PlanetAtmosphere`), zero-G 6-DOF flight, multi-planet inverse-square gravity capture (`FindDominantPlanet`), atmospheric reentry & landing, and boarding/disembarking with `RigidbodyPlayer` aligned via `PlanetSurfaceFrame`.
- **Budgeted Streaming (`StreamingUploadBudget`):** `PlanetChunkManager.ApplyCompletedMeshJobs` applies a per-frame main-thread time budget (default 3.5 ms) during Play mode, guaranteeing at least one chunk apply per frame so initial loading never starves while automatically trimming per-frame applies during high-speed spacecraft flight (> 60 m/s).
- **Planet-Aware AI & Navigation (`PlanetNavGrid`, `PlanetFaunaBehaviors`):** Builds local `PlanetSurfaceFrame` tangent-plane navigation grids around the player/POIs, sampling planet slope, water/lava hazards, and `CollisionWorld` obstacles (including Block Studio buildings) for 8-directional surface-projected A* pathfinding. `PlanetFaunaTableBehavior` integrates opt-in `UseBehaviorTreeAi` and `UsePlanetNavGrid` with data-driven `FaunaArchetype` (`HerbivoreHerd`, `Predator`, `Aquatic`, `Nocturnal`) trees built on `Core/AI/BehaviorTree`.
- **Resumable Shared Surface Baking (`PlanetSurfaceBakeJob`, `PlanetBakeProgress`):** Surface cubemap bakes are shared across `PlanetTerrain` instances so Play/Stop scene reloads reclaim an in-flight bake instead of restarting. Rows bake nearest to camera `Focus` first, completed faces checkpoint to disk incrementally, and the editor top bar shows live progress and ETA.
- **10 km Mega-Planet Scale, Runtime Landmark Pads & Hydrology:** Large planets switch automatically to camera-following GPU tree streaming (`PlantsTreesAroundCamera`), scale volcano cones/pedestals by `ReliefScale` while keeping biome altitude normalization intact, filter `SpawnWater` biomes on dry land for fauna, scale streaming cells with planet radius, and stream large-planet POI cells (`StreamLargePlanetPoiCells`). Streamed landmarks register `RuntimeLandmarkPad` flattening zones directly into `PlanetDensitySampler` and `PlanetTerrain` (no cubemap rebake needed), seat idempotently across LOD refinements, hide from the Hierarchy (`HideInHierarchy`), and suppress stream/river carving inside pad zones. River channels differentiate the smooth signed field (`SampleRiverSignedField`) to prevent centerline spikes, dampen micro-relief inside carved beds, and validate dug-river water meshes against pre-dig baselines.


