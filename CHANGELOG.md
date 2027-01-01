# Changelog

## Unreleased

### Planet — optional noise sources
- **PlanetNoiseCache** now builds seeded `ValueNoise`, `PerlinNoise`, `WhiteNoise`, `PeriodicNoise`, and `CurlNoise` instances and binds them on `PlanetConfig`. Existing height, biome, river, and cave sampling still uses the previous fractal / simplex / cellular sources.
- **Biome Graph** adds optional `ValueNoise`, `PerlinNoise`, `WhiteNoise`, `PeriodicNoise`, and `CurlNoise` nodes. Current graphs that do not place those nodes keep the same compiled masks and bakes.

### Editor — project open responsiveness
- **Editor reveal pass** — Opening a project or loading a scene in the editor keeps `EditorRevealPending` set until the Hierarchy paints and deferred planets initialize. Scene/Game views clear to gray instead of running a full GPU pass; material rebind is skipped during reveal.
- **Deferred planet init** — `PlanetTerrain` instantiates hierarchy objects first (`DeferPlanetHeavyInit`), then `EnsureInitializedForEditor()` runs async surface bakes with UI paints between planets. Vegetation import and `.planet` saves stay deferred until reveal ends; editor `EnsureSurfaceCubemap()` no longer starts sync cubemap bakes on missing cache files.
- **Editor scene-load bakes** — Loading a multi-planet scene in the editor starts every planet’s surface bake or cache load immediately, including remote planets with no saved bake. The top-bar bake pill shows that work. Play still waits to bake a far planet until the player approaches it.
- **Distant planet water stability** — Distant planets in a multi-planet solar system now render in a celestial pass right after the sky with a near plane matched to their distance before depth clears for local geometry, removing 24-bit depth z-fighting between ocean water and the seabed across tens of kilometers. Orbital water also fades vertex waves, high-frequency ripples, and foam out at range and enables backface culling above the surface.
- **Scene View planet terrain visibility** — `BindPlanetForwardLightsAndProbes` now binds a fallback 2D texture to `uClusterTex` on texture unit 11 when clustered lighting is inactive (Scene View / reflection probes). Previously `uClusterTex` (`sampler2D`) remained on unit 0 and collided with `uBiomeTexArray` (`sampler2DArray`), causing OpenGL to reject forward `RenderPlanetTerrain` draws with `GL_INVALID_OPERATION`.
- **Project panel** — Lazy one-level project tree at open; `AssetDatabase` fingerprint runs after hierarchy paint (`StartPendingAssetRefresh`).
- **Extensions** — `ExtensionService` skips collectible GC when no hot assemblies are loaded; same EditorScripts DLL stamp fast-path.

### Docs
- **02 Editor Guide**, **09 Scene & Project Management**, **13 Planet System**, F1 **Guide** (`EditorGuideContent.cs`): document reveal timing, lazy Project tree, and deferred asset scan.

## 1.0.3 — Engine 1.0.3 Orrery (2026-12-31)

Mega-planet scale & hydrology release alongside playable solar-system travel, Play-mode base building, interior & planetary volumetric lighting, planet-aware fauna AI/navigation, resumable surface bakes, and editor workflow upgrades.

### Highlights
- **10 km Mega-Planet Ecosystems & Landmarks** — Camera-following GPU tree streaming when cubemap cells become too coarse, relief-scaled volcanoes that preserve biome altitude normalization, dry-land fauna biome filtering with radius-scaled streaming cells, large-planet POI cell streaming, and runtime landmark terrain-flattening pads that seat buildings flat across LOD refinements without a full cubemap rebake.
- **Stream & River Hydrology Fixes** — Signed-field gradient evaluation eliminates uncarved centerline spikes, micro-relief roughness is dampened inside carved channels, river fill aligns to carved trenches without raised walls, dug rivers validate against pre-dig baselines, and streams/waterfalls are suppressed inside landmark pad zones.
- **Resumable Shared Planet Surface Bake (`PlanetSurfaceBakeJob`)** — Shared background cubemap bakes survive Play/Stop scene reloads, prioritize rows around the camera focus direction, persist finished faces to disk incrementally, and surface live progress + ETA in the editor top bar.
- **Playable Solar System & Spaceflight** — Double-precision `FloatingOrigin` rebasing across engine subsystems, Keplerian `OrbitalBody` orbits and axial spin, rotation-aware `PlanetSpace`, and `SpacecraftController` supporting takeoff, atmospheric drag, 6-DOF zero-G flight, multi-planet gravity capture, reentry, landing, and boarding/disembarking.
- **Play-Mode Base Building & Block Studio PBR** — `StructureBuilderBehavior` + `StructurePersistence` for planet-aligned in-game block placement/demolition with per-game save persistence, plus Block Studio PBR face maps (Normal/Roughness/Emissive/UV rotation & offset), shape-aware `PrimitiveSocket` snapping, and live **Sync to Scene**.
- **Interior Lighting, Planetary Volumetric Fog & Spatial Culling** — Oriented 3D `LightProbeVolume` sky-visibility/bounce grids with automatic planet cave occlusion, forward `PlanetTerrain` clustered + 8-light point/spot support, spherical `VolumetricFog` + local `FogVolume` components, and `StaticRenderBvh` frustum culling.
- **Planet-Aware AI & Navigation** — Local tangent-plane `PlanetNavGrid` 8-directional A* pathfinding avoiding steep slopes, water/lava, and colliders, paired with `PlanetFaunaBehaviors` `BehaviorTree` archetypes (`HerbivoreHerd`, `Predator`, `Aquatic`, `Nocturnal`).
- **Editor Workflow & Diagnostics** — Isolated `PrefabStage` with override-preserving `PrefabInstanceMerge`, `ScriptTypeReload` state preservation for `[Persist]` and public fields across hot-reloads, Console double-click → `ScriptEditorWindow` line jump, and `SmokePerfBudget` automated performance reports in `Engine.Player --smoke` and CI.

### Mega-Planets, Life & Hydrology
- **Vegetation (`PlanetVegetationSystem`, `PlanetTerrain`)**: Local camera-following GPU tree streaming (`PlantsTreesAroundCamera`) on large planets, crust-relative altitude culling (`GetTier1TreeRenderRadiusLocal`), and radius-scaled `QuantizeSphereDir` preventing anchor stacking.
- **Volcanoes & Biome Altitude (`PlanetConfig`, `PlanetSurfaceUtility`)**: `VolcanoHeightMeters` and pedestal base height scale with `ReliefScale` while `BiomeAltitudeRelief` preserves baseline altitude normalization so dry lowlands are not misclassified as ocean.
- **Land Fauna & Streamed POIs (`PlanetFaunaTableBehavior`, `PlanetLifeStreaming`)**: Dry-land `SpawnWater` filtering and secondary transition biome matching, relaxed frame-hitch spawn gating, radius-scaled streaming cells (~87 m), large-planet POI cell streaming (`StreamLargePlanetPoiCells`), idempotent `SeatLandmarkOnCrust` across LOD refinements, and `HideInHierarchy = true` on streamed POIs so stopping Play leaves the Hierarchy clean.
- **Runtime Landmark Pads (`PlanetConfig`, `PlanetSurfaceUtility`, `PlanetDensitySampler`, `PlanetTerrain`)**: `RegisterRuntimeLandmarkPad` flattens undug terrain smoothly across chunks, meshes, colliders, stand queries, and vegetation footprints with versioned chunk invalidation.
- **Rivers & Streams (`PlanetWaterSampler`, `PlanetDensitySampler`, `PlanetMeshGenerator`)**: Differentiated `SampleRiverSignedField` in `ChannelFollowsDownhill`, `DampenMicroReliefInChannel`, carved-bed `RiverFillAboveBed`, `SampleUndugUncarvedSurfaceRadius` for dug-river preservation, sloped `ShoreEdgeVert`, steep vertical river face culling, and `InsideLandmarkPadZone` hydrology suppression.
- **Resumable Surface Baking (`PlanetSurfaceBakeJob`, `PlanetBakeProgress`, `PlanetBakeCacheIO`, `PlanetCubemapBaker`, `MainWindow`)**: Shared bake claims with unclaimed grace window, focus-ordered row batches, per-face disk checkpointing, and live top-bar `SurfaceBakePill` status bar.

### Solar System, Building & Performance
- **Solar System (`FloatingOrigin`, `OrbitalBody`, `PlanetSpace`, `SpacecraftController`, `SolarSystemBuilder`, `SolarSystemCreatorPanel`)**: Automatic origin rebasing (`OriginRebased` listeners across terrain, physics, particles, vegetation, POIs, cameras, light probes, and BVH), elliptical orbits + spin, and one-click orbit/ship authoring.
- **Building (`StructureBuilderBehavior`, `StructurePersistence`, `PrimitiveLibrary`, `PrimitiveMeshBuilder`, `PrimitiveBuilderPanel`, `PrimitiveBuilderViewport`, `BuildAssetCollector`)**: Play-mode cycle/rotate/snap-place/demolish aligned to `PlanetSurfaceFrame`, persisted per planet/scene with `primitives.library.json` packaged into builds; Block Studio PBR material slots, socket snap points, and live **Sync to Scene**.
- **Streaming & Culling (`StreamingUploadBudget`, `PlanetChunkManager`, `ColumnSampleMemo`, `StaticRenderBvh`, `SceneRenderer`)**: 3.5 ms Play-mode chunk-apply budget (trimmed during >60 m/s spaceflight) with guaranteed forward progress, and per-frame `StaticRenderBvh` culling for scenes with 64+ renderables.

### Rendering, AI & Editor
- **Lighting & Fog (`LightProbeVolume`, `FogVolume`, `DeferredLighting.frag.glsl`, `Standard.frag.glsl`, `PlanetTerrain.frag.glsl`, `VolumetricFog.frag.glsl`, `PlanetWeatherController`)**: Oriented 3D probe baking with Base64 persistence and `AutoPlanetCaveOcclusion`, clustered + 8-light forward planet terrain lighting, spherical planetary volumetric fog, and up to 8 oriented Box/Sphere `FogVolume` regions.
- **Navigation & Fauna AI (`PlanetNavGrid`, `PlanetFaunaBehaviors`)**: Opt-in `UsePlanetNavGrid` and `UseBehaviorTreeAi` on `PlanetFaunaTableBehavior` with surface-projected A* and archetype behavior trees.
- **Editor & CI (`PrefabStage`, `PrefabInstanceMerge`, `ScriptTypeReload`, `ConsolePanel`, `SmokePerfBudget`, `PlayerSmokeRunner`, `.github/workflows/tests.yml`)**: Double-click `.prefab` isolation banner + commands, state-preserving C# hot-reload, Console → Script source navigation, and JSON smoke perf budget reports uploaded on CI.

### Docs & Tests
- Updated `Game-Engine/Docs/*` (`01`, `02`, `04`, `09`, `13`), `README.md`, and the in-editor F1 Guide (`EditorGuideContent.cs`).
- Expanded `Engine.Tests` to **1,063 passing tests** with 11 new test suites: `SolarSystemGameplayTests`, `RuntimeBuildingTests`, `StreamingPerformanceTests`, `InteriorLightingTests`, `PlanetNavigationAiTests`, `EditorWorkflowAndSmokeTests`, `PlanetSurfaceBakeJobTests`, `PlanetBakeCacheTests`, `PlanetRefineSettleTests`, `PlanetTreePlantingTests`, and `DugRiverMeshTests`, plus expanded `PlanetLandmarkWalkingTests` and `PlanetScaleTests`.

## 1.0.2 — Engine 1.0.2 Orrery (2026-12-29)

Major world-building, planet rendering, and editor tooling release: a true-scale 3D **Solar System Creator**, a project-wide **Block Studio & 3D Structure Builder**, **3D volumetric Voxel Water**, a complete water/lava/underwater rendering overhaul, GPU uniform buffer speedups, and dynamic data-driven planet ecosystems.

### Highlights
- **Solar System Creator (True 3D Space)** — Auto-floating multi-planet authoring workspace with an interactive true 1:1 scale 3D perspective viewport, preset solar system generator (*Earth & Moon*, *Binary Horizon*, *Alien Nebula*, *Inner System*), live planet/moon/star/asteroid-belt editing, one-click Biome Map creation/assignment, 3D overlap detection & auto-separation, and lat/lon surface object placement.
- **Block Studio & 3D Structure Builder** — Project-wide primitive block catalog (`ProjectSettings/primitives.library.json`) with 10 procedural shapes, shared thumbnail texture palette, direct 3D perspective per-face or all-sides painting, automatic Box/Mesh/Trigger/Pass-Through colliders, an interactive 3D grid builder (Place, Box Fill, Paint, Erase, Rotate, Multi-Floor, Undo/Redo, Room/Cabin templates), and one-click `.prefab` export.
- **3D Volumetric Voxel Water** — Optional Biome Graph water mode (`UseVoxelWater`, `VoxelWaterResolution`, `VoxelWaterFloodCaves`) using 3D Transvoxel meshing over tight per-chunk radial water bands; supports dig-flooding of canals/trenches and subterranean flooded caves with full swimming and underwater post-processing.
- **Planet Water, Lava & Underwater Overhaul** — Multi-swell Gerstner waves, procedural ripples, GGX sun glint, crest/shore foam, Voronoi basalt pahoehoe lava with blackbody emission, flat water body/biome IDs (eliminating river-to-ocean lava seam artifacts), and upgraded underwater post-processing (Voronoi caustics, god rays, marine snow, Beer-Lambert absorption, liquid refraction wobble, chromatic edges, vignette).
- **Dynamic Data-Driven Planet Systems** — Cut hardcoded animal-name collider size tables, aquatic species name lists, biome-name canopy tint ladders, and filename heuristics across fauna, POIs, forests, vegetation, and water.

### Editor & World Building
- **Solar System Creator (`SolarSystemCreatorPanel`, `SolarSystemMapCanvas`, `SolarSystemBuilder`)**:
  - Top-bar **Solar System** button, **Window → New ▸ New Solar System Tab**, and Command Palette entry; auto-floats (`1280 × 780`).
  - True 1:1 scale 3D space viewport with parallax starfield, ecliptic polar grid + RGB axes, 3D orbital tracks, elevation drop stems, depth-sorted star-lit planets, depth-split 3D tilted planetary rings, volumetric 3D asteroid belts, `3D Iso` / `Top` / `Side` / `Fit All` / `Fix Overlaps` views, XZ & `Shift`-Y dragging, and double-click framing in Scene View.
  - Live `PlanetTerrain.SyncLiveConfig` and async `RebuildFromSettings` (preserving edits without reverting to `.planet` files), live Edit-mode `PlanetAtmosphere.RefreshPreviewState`, debounced `AsteroidField.Respawn`, and coalesced `SceneService.SceneReplaced` / `Changed` handling so Inspector controls never reset during project load.
  - Biome Graph integration (`+ New Biome Map`, `+ New (Voxel Water)`, project dropdown, `Browse Existing…`, and `Open in Biome Graph` with floating window focus).
- **Block Studio & 3D Structure Builder (`PrimitiveBuilderPanel`, `PrimitiveBuilderViewport`, `PrimitiveLibrary`, `PrimitiveMeshBuilder`)**:
  - Top-bar **Blocks** button, **Window → New ▸ New Block Builder Tab**, and Command Palette entry; auto-floats (`1320 × 800`).
  - Perspective-accurate 3D affine triangle subdivision texture mapping on all 6 faces and sloped/angled shapes in the 3D viewport.
  - Material-merged `.prefab` export (minimal draw calls) with automatic colliders and separate `Door_PassThrough` nodes, plus editable `.structure.json` blueprints.

### Rendering & Shaders
- **Per-object & per-material UBOs** (`ObjectGlobals`, `MaterialGlobals`, `StandardMaterialDraw`) reducing per-draw uniform upload overhead.
- **Shadow filter variants & cascade reuse** (`ShadowSampling`, `ShadowCasterMotion`) skipping redundant shadow work, plus half-resolution planet atmosphere & clouds (`PlanetSkyPass`, `SkyHalfComposite.frag.glsl`) and cheaper planet ground sampling on High/Ultra.
- **GPU Instanced Trees & Scatter UBO fix** (`PlanetGpuTrees`, `PlanetScatterRenderer`) uploading `ObjectGlobals` (`uInstanced = 1`) so instanced batches never inherit the previous draw's transform.
- **Multi-planet & parented moon world transforms** across `SceneRenderer`, `GameRenderPipeline`, `SceneView`, `PlanetSkyPass`, and `PlanetTerrain.RefreshWorldXformCache` so parented moons render at exact accumulated world positions instead of overlapping inner worlds.
- **Customizable planet water & underwater uniforms** on `PlanetTerrain` and planar `Water`, plus `flat out int vBodyIdx / vShoreBiomeIdx` in `PlanetWater.vert/frag.glsl`.

### Planets, Physics & Weather
- **3D Voxel Water (`PlanetVoxelWaterGenerator`)** wired into `BiomeOutputNode`, `BiomeGraphPanel` toolbar + properties, `SolarSystemCreatorPanel`, `PlanetMeshGenerator`, `PlanetTerrain.TryGetWaterColumn`, and `UnderwaterQuery`.
- **Spherical surface movement & collision (`PlanetSurfaceFrame`, `RigidbodyPlayer`)**: parallel-transport tangent frame eliminating 180° flips/axis glitches far from spawn; sub-stepped horizontal cliff movement (`StepSurfaceHorizontal`), wall sliding, and tunnel-entry validation (`StepEntersTunnel`).
- **Shoreline digging & swimming fix**: meter-scaled `TryGetWaterColumn` cache (~0.35 m instead of 245 m on 10× planets), post-move crust re-sampling inside `SwimOnPlanet`, capsule-scaled swim entry/exit depth (`ShouldPlanetSwim`), and upright `ExitPlanetSwim` alignment so digging near water never traps the player swimming on land.
- **Weather & fog**: local solar elevation night-sky fog tinting (`ComputeWeatherFogColor`, softer density, 22–44 m start) and underwater rain/snow suppression (`IsPrecipitationSheltered` + `SceneRenderer`).
- **Landmark POIs & Dynamic Fauna**: inland anchor backfill (`InlandLandmarkScatter`), meter-scaled exact heightfield slope checks, LOD-refinement re-seating, Scene View POI streaming (`IsRuntimeGenerated`), self-healing recipe binding, dynamic mesh-bounds fauna capsules (`MeasureModelCapsule`), biome `SpawnWater`-driven aquatic habitat (`ResolveIsAquatic`), optional `Habitat` & `ModelPath` on `FaunaLayer`, and configurable `PassThroughNodeTokens` on `PlanetLifeStreaming`.

### Docs & Tests
- Updated `Game-Engine/Docs/*` (`01`, `02`, `03`, `04`, `07`, `09`, `13`) and the in-editor F1 Guide (`EditorGuideContent.cs`).
- Added unit test suites: `SolarSystemBuilderTests`, `VoxelWaterTests`, `PrimitiveBuilderTests`, `PlanetSurfaceFrameTests`, `ShaderDrawSpeedupTests`, and expanded `PlanetLandmarkWalkingTests`, `LavaRiverMeshTests`, and `ParticleWaterTests`.

## 1.0.1 — Engine 1.0.1 Orrery (2026-12-26)

Patch release after 1.0: a renderer and lighting overhaul, planet play performance and 10× world scale, asteroid fields, and Xbox UWP deferred play plus deploy fixes.

### Highlights
- Linear color space, URP-style lighting and skies, temporal effects, and Desktop / Android / Xbox quality tiers.
- Planets support a 10× world radius, taller mountains, downhill streams and waterfall feeders, and lava rivers that stay in the mesh.
- Asteroid fields with ore mining; collider refit no longer tanks play FPS on large belts.
- Xbox UWP ships the deferred play path, App/Game package type, and Series S sky and resolution fixes.

### Rendering
- Linear color space project setting (Gamma remains available for existing projects): sRGB textures, linearized uniforms, and a final sRGB encode.
- HDR emissive G-buffer, HDR TAA history, SSAO/SSR normal fixes, water tone-map fix, particles before post, and FXAA after tone mapping.
- GGX-prefiltered reflection probes, SH diffuse ambient, automatic sky probe, and Gradient / HDRI / Physical skyboxes.
- Shadow Hard/PCF/Soft, contact shadows on desktop deferred, Neutral/AgX/improved ACES, EV100 exposure, LUT grading, and `.cube` import.
- Motion vectors, motion-vector TAA, camera-relative matrices for planet-scale TAA, GTAO, Hi-Z SSR, FSR1, and dynamic resolution from GPU frame time.
- Motion blur, sun shafts, sharpen, chromatic aberration, and film grain (off on volumes by default; tier-gated motion blur and sun shafts).
- Optional Default effects (bloom + AO + TAA), post-effect status in logs and Quality Settings, and a scattering-based planet atmosphere.

### Planets
- 10× world radius with layout noise capped so continents and ranges stay sane. Bake cache format bumped so old bakes are invalidated.
- Stronger mountain relief, altitude/sky/collision bounds for tall peaks, and editor LOD / sky-shell adjustments on steep faces.
- Highland and mountain stream carve rules; carved paths follow downhill so streams and waterfall feeders run downhill.
- Waterfall traces drop under gravity after the lip, keep longer tails, and do not start a second fall on an active path. River water ends only after the face finishes dropping.
- Post-fall escape does not climb ravine walls; outlet streams and mountain rivers use downhill-aligned channel filtering.
- Lava river mesh/carve exemptions so lava rivers are not removed by wall holds and render on water paths.
- Scene View chunk updates and terrain apply while stopped; planet editor cover / warmup so the world is visible before Play.
- Planet play: leaf-budget thrash and endless vegetation replants fixed; reusable GPU upload staging; horizon and frustum culling for ground and water; orphaned instance buffers before stream uploads.

### Asteroids
- `Asteroid`, `AsteroidField`, and `AsteroidOre`: procedural rocks with a base texture and ore layers. Games mine with `TryMine`, `TryMineWorld`, `Mine`, and the `Mined` event.
- Fields mix small and large rocks. Spawned children are runtime-only. Inspector edits wait 15 seconds after the last change before remeshing.
- `Asteroid.FitCollider` skips full mesh vertex rescans when shape and radius are unchanged, so a large field no longer spends tens of milliseconds per frame on collider refit.
- Remeshing an `AsteroidField` destroys the previous runtime rocks instead of only unparenting them, so their sphere colliders leave the physics world.

### Platforms, editor, and tests
- Android ETC2/EAC (KTX2); optional ASTC; per-platform quality tiers. Build collector ships `.hdr` / `.cube`.
- NavMesh skips auto-bake on Play when no `NavMeshAgent` is present. Save/load of `System.Numerics` vectors. Opt-in native window on Windows (`--native-window`).
- Xbox UWP deploy and identity fixes; Build Settings package type App or Game; Save Scene saves in place.
- Xbox UWP defaults to deferred when shaders and G-buffer succeed (forward remains fallback). Internal 1080p cap, DRS floors on ≤720p panels, local-shadow atlas clamp, and Series S fixes: DRS stuck at 576×324 on a 960×540 swapchain, G-buffer realloc flicker, crushed Linear night lighting, stale temporal history, and holes in the planet sky dome.
- GPU profiler pass-timer crash on Play fixed. `[FrameProfile]` logs while playing with the profiler open.
- `AsteroidTests` now joins the engine static-state collection and destroys every object it creates so leftover sphere colliders cannot leak into later physics and navigation tests.
- SECURITY.md names `main` as the default branch.

## 1.0.0 — Engine 1.0 Orrery (2026-12-22)

First stable release of the engine and editor: a component-based 3D/2D game engine written in C# on .NET 9, with an Avalonia 12 editor and a Silk.NET OpenGL renderer (OpenGL 3.3 desktop, OpenGL ES 3.0 through ANGLE).

The engine is distributed as source. The editor builds games by running `dotnet publish` on `Engine.Player`, so it needs the full repository and the .NET 9 SDK (see [Requirements](README.md#requirements)).

### Highlights
- Full visual editor with docked panels, Play mode, undo/redo, and an in-editor guide (F1).
- Deferred and forward PBR rendering with cascaded shadows, IBL reflection probes, an HDR post-process stack, and Shader Graph.
- Procedural planets: cube-sphere worlds with a 68-node biome graph, caves, water, weather, vegetation, fauna, and atmosphere.
- In-house 3D and 2D physics, navigation meshes, skeletal animation with an Animator state machine and IK.
- Runtime C# scripting with hot reload, plus Visual Blueprints for node-based logic.
- Multiplayer networking with replication, prediction, host migration, and a dedicated-server host.
- Builds for Windows, macOS, Linux, Android, Xbox Dev Mode (UWP), and Xbox GDK.

---

### Editor

**Workflow**
- Docked layout with Hierarchy, Scene View, Game View, Inspector, Project, Console, Animation, Timeline, Shader Editor, Biome Graph, Blueprint, Profiler, and Build Settings panels. Panels can be floated, re-docked, and saved as layout presets.
- Project hub on startup with recent and pinned projects. The last opened scene reloads automatically.
- Unsaved-change guards, per-project autosave, atomic saves with backups, and scene recovery copies after a crash.
- Undo/redo across Hierarchy, Inspector, and editor tools, including changes made around Play mode.
- Play mode snapshots the scene and restores it on Stop. Time scale and pause controls.
- Command palette, Quick Open for assets, and global keyboard shortcuts.
- Theme-aware panels and a polished main window.
- Project validation before builds (missing components, duplicate scene names, newer file formats).
- Project trust prompt before running editor scripts from a downloaded project.
- In-editor Guide (F1) with searchable Basics and Advanced topics.

**Scene View**
- Fly camera, camera bookmarks, infinite grid, and move/rotate/scale gizmos with position and rotation snapping.
- Collider gizmos, camera and light direction icons, and View toggles.
- 2D mode with orthographic zoom and pan; tilemap painting.
- Terrain and planet sculpting and painting tools.
- Drag and drop of models and prefabs from the Project panel.
- Debug View modes: lit, wireframe, albedo, normals, roughness, metallic, depth, SSAO, shadow cascades, and tone-map compare.

**Hierarchy**
- Parenting, collapsing, multi-select, duplicate, rename, search strip, and a context menu anywhere in the panel.
- Additive scenes show their objects with a scene tag.

**Inspector**
- Modular, attribute-driven property editors with a component registry and a rebuild policy.
- Multi-object editing of shared properties.
- Asset inspectors for models (with a preview render), materials, prefabs, textures (import settings), data assets, and localization tables.
- Inspector-wired events: hook a component's event to a method on another object without code.
- Custom inspectors from scripts, list editors, object references, and drag and drop of assets onto fields.
- Lock, folds, Tag and Layer, and an Add Component menu.
- Dialogue editor window.

**Project panel**
- Asset browser with search filter, previews, create menus (folder, script, scene, empty scene, material, data asset, localization table), import, rename, move, and delete.
- Rename-safe asset references: moving or renaming a file rewrites references to it across the project.
- Single click shows an asset in the Inspector; double click opens it in its editor.
- Load Additive / Unload Additive for scenes.
- Watches the Assets folder and reimports changed textures and scripts.

**Console**
- Severity filters, search, details with stack traces and context objects, and jump to source in the Script Editor.
- Console commands.

**Script Editor**
- Built-in C# editor with a script tree, templates, autosave, minimap, line numbers, word wrap, and editing shortcuts.

**Animation and Timeline**
- Animation clip editor with keyframes and editor preview without entering Play mode.
- Animator state machine editor with layers, blend trees, transitions, and animation events.
- Timeline / cutscene sequencer with tracks, clips, GameObject binding, and playback controls.

**Profiler**
- FPS, frame time, draw calls, triangles and chunks, per-pass render timings, GPU timings, managed memory, heap and GC stats, and per-script timing (Profiler panel and Game View HUD).

### Scripting and extensibility
- C# scripts compiled with Roslyn into one assembly, with automatic compile and hot reload that remaps scripts on live scenes.
- Lifecycle: Awake, Start, Update, FixedUpdate, LateUpdate, OnDestroy, collision and trigger callbacks.
- Coroutines and `Invoke`; object pooling; `Mathf` and random helpers; `Resources`-style loading.
- `[Persist]` for automatic serialization, `[Require]` for component dependencies, and Inspector attributes.
- `FormerlySerializedAs` and `MovedFrom` keep old scenes loading after renames; unknown components are preserved as missing behaviors instead of being dropped.
- Data assets and localization tables (`DataAsset.Load`, `LocalizedText`).
- `GameWindow.Fullscreen` and `GameWindow.StartedFullscreen` to switch the player between borderless fullscreen and a window.
- Visual Blueprints (`.blueprint`): typed pins, pure nodes, variables, functions, events, delays, loops, reflection nodes, and `BlueprintMessageEvent`, with ten starter graphs and a demo scene.
- Editor extensions: custom menus, commands, panels, custom inspectors, and the UIX declarative UI framework (21 widget types).

### Rendering
- Forward and deferred Cook-Torrance GGX PBR pipelines with matching lighting in the editor and the player.
- Four-cascade texel-snapped shadow maps (two cascades on Xbox UWP), shadow distance and resolution in project quality settings, and a local shadow atlas for spot and point lights.
- Tiled forward lighting for many lights.
- Real-time six-face reflection probes with IBL.
- HDR scene color (RGBA16F with RGBA8 fallback), bloom chain, auto-exposure, SSAO, SSR, TAA, FXAA, depth of field, fog and volumetric fog, color grading, vignette, and Reinhard/ACES tone mapping.
- Decals with lifetime, fade-out, and projection modes.
- GPU-instanced particles: billboard, streak, and flame looks, emission shapes, sub-emitters, curves, bursts, collision, and presets (fire, smoke, sparks, rain, snow, dust), with correct depth sorting against scene geometry.
- Water with Gerstner waves, Fresnel transparency, foam, and underwater effects.
- Frustum culling, multi-level LOD with hysteresis, static-mesh auto-instancing, texture arrays, and dynamic resolution scaling.
- Shader binary cache so project open skips redundant shader compiles.

### Materials and shaders
- PBR material assets (`.material`) with texture slots (albedo, normal, metallic, roughness, AO, emissive, opacity, detail), transparency, cutout foliage, and per-face materials on primitives.
- Shader Graph v2 with GPU live preview, compiling to Surface `.shader` assets (forward, G-buffer, and shadow passes).
- Hand-written `Surface { surf(...) }` or `VERTEX`/`FRAGMENT` shaders with Inspector properties and hot reload; 51 modular GLSL includes.
- Texture import settings (texture type, sRGB, filter, wrap, anisotropy) and BC texture cooking to `.dds` for builds.

### Terrain
- Heightmap terrain with ten sculpt and paint tools (raise/lower, noise, sculpt, flatten, erode, smooth, and more), splatmaps with up to eight layers, and tree painting.
- Chunked rendering with per-chunk LOD, binary `.terrain.bin` assets, `TerrainStreamer` for camera-centered tile streaming, and O(1) heightmap collision.
- Terrain texture budget and terrain shadows in the cascaded shadow pass.

### Planets
- Cube-sphere planets with a height-cubemap crust, solid interior, and multi-scale caves.
- Biome graph editor with 68 nodes compiling to runtime scalar masks, plus life, scatter, fauna, landmark, clearing, and audio tables.
- Climate and hydrology: multi-level water, shorelines, rivers, lakes, waterfalls, coral reefs, geysers, and lava rivers.
- Atmosphere with day/night cycle, volumetric cloud shell, aurora, and planetary rings.
- Weather: rain, snow and snow cover, precipitation overlays, wetness, and weather-driven lighting.
- Vegetation: GPU grass carpet, biome-driven forests, instanced near trees, whole-planet GPU forests, GPU-instanced scatter rocks, and vegetation clear zones.
- Fauna placement from biome tables, ambient planet audio, and landmark points of interest with solid buildings.
- Play-mode digging and sculpting with persistence (pits, terraces, roofed tunnels), async scene-load baking, and chunk LOD streaming.
- Planet physics: zone gravity, drag, jumping, surface walking, swimming, and a player spawner.

### Models and assets
- FBX, OBJ, DAE, and glTF/GLB import through Assimp, with materials, embedded textures, skeletons, loose animation clips, and pivot-aware bone animation.
- Binary mesh import cache so scenes reload without re-importing models.
- Prefabs with per-instance overrides that survive applying and reverting the prefab.
- StarterCharacter learning asset with Idle, Walk, Run, and Wave.

### Animation
- Skeletal animation with GPU skinning and pose caching.
- Animator with layers, blend trees, root motion, animation events, and multi-condition transitions, persisted with the scene.
- IK: two-bone, look-at, and FABRIK chains.
- Dialogue trees, behavior trees with blackboards, and timeline playback at runtime.

### Physics (in-house)
- Box, sphere, capsule, and mesh colliders with a BVH broadphase and static BVH for level geometry.
- Rigidbodies with a contact solver, friction and restitution, continuous collision detection, and collision Enter/Stay/Exit and trigger events.
- Joints: fixed, hinge, spring, slider, and ball-socket.
- Physics layers with a collision matrix; raycasts, sphere casts, and overlap queries.
- CharacterController with gravity, slope limit, step climbing, coyote time, and CCD.
- Player controllers: PlayerMovement (sweep-and-slide) and RigidbodyPlayer (momentum-based, planet walking and swimming).
- Fixed-step simulation independent of frame rate.

### 2D
- Camera2D with pixel-perfect rendering, SpriteRenderer, and Tilemap with sparse storage and per-tile collision.
- 2D physics: box, circle, capsule, polygon, and edge colliders; physics materials; triggers; raycasts; and fixed, hinge, distance, and spring joints.
- 2D Playground sample scene.

### Navigation and AI
- NavMesh baking from scene geometry, A* pathfinding, NavMeshAgent with avoidance and auto-repath, NavMeshObstacle, and OffMeshLink.
- Behavior trees with blackboards.

### Audio
- NAudio playback on Windows and OpenAL on other platforms.
- Streaming WAV, Ogg Vorbis, and MP3; decoded clip cache.
- 3D spatial audio with distance attenuation, Doppler, and raycast occlusion.
- Mixer groups (Master, Music, SFX, UI, Voice) with reverb, echo, low-pass, high-pass, chorus, distortion, and compressor effects, plus snapshots and reverb zones.

### Input
- Keyboard, mouse, XInput gamepads, and touch.
- Action maps with rebinding UI and persistence, axis smoothing, and multiple local players.

### Runtime UI
- GPU-rendered Canvas (overlay, camera, world space) with RectTransform anchoring and responsive scaling.
- Widgets: text, image, button, panel, slider, toggle, input field, progress bar, scroll view, layout groups, grid layout, and content size fitter.
- Unicode fonts, rich text, text selection and clipboard, focus navigation with keyboard and gamepad, and localized text.
- HUD hotbar and crosshair prefabs in Standard Assets.

### Networking
- `NetworkManager` server/client over UDP with keepalive and idle disconnect.
- NetworkIdentity, NetworkTransform (interpolated), NetworkAnimator, and sync vars.
- Spawning, replication, interest management, client prediction, delta compression, RPCs, and server-authoritative planet streaming.
- Relay and security options, host migration, chat, sessions, and lobby/menu join flow.
- Dedicated-server host with admin limits; menu and server UI samples in Standard Assets.

### Scenes and saves
- JSON scene serialization with versioned formats, `.bak` fallback for corrupt scenes, and safe saving of newer-format files.
- Scene loading with deferred transitions, async and additive loads, and scene queries (`FindByName`, `FindByPath`, `FindBehaviors<T>`).
- Save system with slots, backups, migrations from older save versions, and per-game save folders.

### Standard Assets
- Built-in shaders, skyboxes, Shader Graph assets, and biome textures.
- Gameplay sample behaviors (health with events and a health bar, pickups, sliding doors, and more), code examples, and networking prefabs.
- Sample scenes: main menu, server, 2D Playground, and the Visual Blueprints demo.

### Builds and platforms
- Build Settings for Windows, macOS, Linux (x64 and ARM64), Android, Xbox Dev Mode (UWP + ANGLE, MSIX packaging), and Xbox GDK (native XAudio2, GameInput, and XSAPI scaffold).
- Builds include only what the build scenes reference: scenes, the documents and materials they use, and asset paths named in scripts.
- Every desktop build writes `BuildAssetsReport.txt` listing each shipped file and why it was included.
- Desktop builds ship assets as loose files under `Data/Assets`, so the player starts without unpacking. Unchanged files are skipped on rebuild and stale ones removed.
- Optional texture cooking to `.dds`; source images replaced by a cooked `.dds` are left out.
- Per-game identity: product name, company, version, and executable name; logs and saves go under the company and product folders.
- Build manifest with file hashes checked by the player at startup.

### Players
- Desktop player (`Engine.Player`) with deferred rendering matching the editor, and a self-contained Windows publish.
- Android player and Xbox UWP player (ANGLE, deferred on console, shadow budget), plus a GDK bootstrap.
- Startup error screen with the log path, file logging with crash hooks, and asset unpack progress for packed builds.
- Headless smoke mode (`--smoke`) for CI.

### Tests, CI, and docs
- `Engine.Tests` (466 xUnit tests) covering serialization and formats, physics, navigation, audio, input, UI, rendering helpers, saves, networking, and the build pipeline.
- `Engine.Player.Tests` built with the `PLAYER` define.
- GitHub Actions: build, test with coverage, publish the Windows player artifact, run the headless smoke test, and an advisory formatting check.
- Topic guides in `Game-Engine/Docs/` (engine overview, editor, components, rendering, terrain, scripting, physics, materials, scenes, model import, UIX, build settings, planets, blueprints).
- Contributing guide, code of conduct, security policy, and issue templates.

### Fixed in the final stretch
- Selecting a model, material, prefab, or image in the Project panel could freeze the editor in large projects: selection triggered an endless Project tree rescan.
- A script string such as `"Assets/"` made builds ship the entire Assets folder; path prefixes ending in `/` are no longer treated as folders to ship.
- Fullscreen players could end up as a borderless window at the windowed size.
- Windows player publish failed with `CS0246: WaveOut` because NAudio's WinMM backend needs a Windows target framework.
- Packed desktop builds sat on "preparing assets" for minutes while unpacking multi-gigabyte archives.
- Load Additive scenes did not appear in the Hierarchy.
- Typing in a play-mode UI input field was blocked by editor hotkeys.
- Particles drew over geometry in front of them.

### Known limitations
- Xbox UWP uses two shadow cascades and a conservative local-shadow atlas; SSAO, SSR, and TAA run on the shared deferred path when the volume and quality tier allow them.
- Android and Xbox targets need extra workloads and SDKs (see the README).
- The editor runs on Windows; macOS and Linux are player targets.
- Code formatting is not yet uniform; the CI formatting check reports but does not fail.

---

### How we got here
- **Aug–Oct 2025:** project manager, script editor, model import, scene save/load, lighting and shadows, material system, colliders, character controller, input system, Roslyn script compilation, custom inspectors and menus, and the first terrain tools.
- **Feb 2026:** move from the CPU rasterizer to full GPU rendering; standalone player and Build Settings; transvoxel planets with atmosphere, underwater effects, and swimming.
- **Mar–Apr 2026:** weather, day/night, and vegetation profiles; editor quality-of-life (autosave, recent projects, validation); Visual Blueprints; terrain streaming; multiplayer transport; Android and Xbox build targets.
- **Aug–Oct 2026:** solid planet interiors and caves, play-mode sculpting, biome graph overhaul, GPU grass, height-cubemap crust, StarterCharacter and Animator persistence, modular Inspector, gamepad support, shared render pipeline, BVH physics, fauna, and Blueprints v2.
- **Nov 2026:** Xbox UWP player and GDK scaffold, scene-scoped builds, modular Surface shaders with GPU preview, HDR and ACES, whole-planet GPU forests, GPU particles, async and additive loads, and the 68-node biome graph.
- **Dec 2026:** Xbox deferred rendering, waterfalls, planet digging, asset workflow (previews, Quick Open, drag and drop), community docs, landmark buildings, unified PBR lighting, in-editor Guide, full multiplayer (prediction, host migration, dedicated server), 2D physics and tilemaps, animator upgrades, data and localization, tests and CI, loose desktop builds, and the 1.0 stabilization pass.
