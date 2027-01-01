# Game Engine — **Engine 1.0.3 Orrery**

A full-featured 3D game engine and editor built from the ground up in **C# (.NET 9.0)**, using **Avalonia 12** for the cross-platform UI framework and **Silk.NET OpenGL** for GPU-accelerated rendering. The architecture follows a component-based design inspired by Unity, providing a complete scene graph, visual editor, runtime scripting, physics, audio, animation, post-processing, and more.

---

## Key Features

### Core Engine
- **Component-Based Architecture** — GameObject/Behavior system with 34+ built-in component types and lifecycle methods (Awake, Start, Update, FixedUpdate, LateUpdate, OnDestroy)
- **Visual Editor** — Dockable panel layout with Hierarchy, Scene View, Game View, Inspector, Project Browser, Console, Animation, Shader Editor, Biome Graph, floating **Solar System Creator**, floating **Block Studio & 3D Structure Builder**, Blueprint graph editor, Profiler, and Build Settings panels. **Project open** uses an editor-reveal pass so the Hierarchy and lazy Project tree appear before heavy planet surface bakes and the first full Scene frame
- **C# Scripting** — Runtime compilation via Roslyn with hot-reload (`ScriptTypeReload` remaps scene scripts and preserves `[Persist]` / public serializable state on compile/Play), compile-error dialogs, Console double-click → script line jump, `[Persist]` attribute for automatic serialization, and `[Require]` for component dependencies
- **Prefab Stage** — Double-click any `.prefab` in the Project panel to edit in an isolated `PrefabStage` with scene snapshot restore and override-preserving `PrefabInstanceMerge`
- **Visual Blueprints** — node graphs (`.blueprint`) on the **Visual Blueprint** component: typed data pins, pure nodes, variables/functions, events, delays/loops, reflection, and `BlueprintMessageEvent`; ten starter graphs + demo scene ship in Standard Assets ([docs](Game-Engine/Docs/14_Visual_Blueprints.md))
- **Editor Extensions** — Plugin system for custom menus, commands, custom inspectors, and the UIX declarative UI framework (21 widget types)
- **Undo/Redo** — Full command-pattern undo/redo system across all editor operations
- **Play Mode** — Scene snapshot and restore, ensuring runtime changes don't persist after stopping

### Rendering
- **Real-Time 3D Rendering** — Forward & Deferred Cook-Torrance GGX PBR pipelines with 4-cascade texel-snapped CSM shadows (2-cascade on Xbox UWP), real-time 6-face `ReflectionProbe` cubemap IBL, frustum culling, multi-level LOD; Editor ↔ desktop `Engine.Player` deferred parity; Xbox UWP forward path with HDR post-process, DoF, and volumetric fog (SSAO/SSR/TAA desktop-only)
- **Shader Graph v2** — Visual node editor with **GPU live preview** (`ShaderPreviewControl`), compiling to unified **Surface** `.shader` assets (Forward + deferred GBuffer + shadow passes)
- **Custom Shaders** — `Surface { surf(...) }` or explicit `VERTEX`/`FRAGMENT` `.shader` files, `MaterialPropertyBag` Inspector properties, hot-reload; modular **51 embedded GLSL** modules under `Core/Rendering/Shaders/`
- **Water Rendering** — Gerstner wave displacement, Fresnel-based transparency, foam, and underwater post-processing effects
- **Particle System** — Billboard, streak, and flame particle looks with emission shapes (Sphere, Cone, Box), sub-emitters, and presets (Fire, Smoke, Sparks, Rain, Snow, Dust)
- **Decal Projection** — Runtime decal rendering on surfaces with lifetime, fade-out, and projection modes (Forward, Up, Down)
- **Post-Processing** — Linear HDR scene color (`RGBA16F` `SceneFbo` with RGBA8 fallback), bloom, SSAO, Fog, Color Grading, Tone Mapping (Reinhard/ACES), Scene View **Debug View** modes (including ToneMap Compare), Vignette, FXAA, TAA, SSR, Depth of Field, camera motion blur, sun shafts, sharpen, chromatic aberration, film grain, and underwater effects
- **Vegetation System** — GPU-instanced grass, rocks, and debris with chunked rendering, distance culling, and terrain-aware placement
- **Interior Lighting, Planetary Volumetric Fog & Spatial Culling** — Oriented 3D `LightProbeVolume` sky-visibility/bounce grids with automatic planet cave occlusion, clustered + 8-light forward planet terrain lighting, spherical `VolumetricFog` with local oriented `FogVolume` components, and `StaticRenderBvh` frustum culling
- **Static-Mesh Auto-Instancing** — `SceneRenderer.EnableAutoInstancing` batches repeated opaque props (`AutoInstancingMinBatchSize` 4+) via `GPUMesh.DrawInstancedMatrices` (`Standard` `uInstanced = 2`) in forward, G-buffer, and planet forward passes

### World Building
- **Terrain System** — Heightmap terrain with 10 sculpting/painting tools, splatmaps (up to 8 layers), chunking, tunable per-chunk LOD (optional hysteresis), optional **`.terrain.bin`** assets, **`TerrainStreamer`** for camera-centered tile streaming, tree painting, and O(1) heightmap collision
- **Asteroids** — `Asteroid` rocks with a base texture and multiple ore textures; `AsteroidField` spawns a mixed cluster of small and large rocks; scripts mine with `TryMine`, `TryMineWorld`, or `Mine` and read the ore id and amount from the result
- **Solar System Creator & Spaceflight** — Auto-floating true 1:1 scale 3D space editor for multi-planet systems with preset templates, live planet/moon/star/asteroid-belt editing, 3D overlap detection & separation, Biome Map creation/assignment, lat/lon surface placement, plus runtime `FloatingOrigin` rebasing, Keplerian `OrbitalBody` orbits/spin, and `SpacecraftController` takeoff/6-DOF flight/reentry/boarding
- **Block Studio, 3D Structure Builder & Play-Mode Base Building** — Project-wide primitive block catalog (`ProjectSettings/primitives.library.json`) with 10 procedural shapes, PBR per-face painting (Albedo/Normal/Roughness/Emissive/UV rotation & offset), shape-aware `PrimitiveSocket` snapping, automatic colliders, 3D grid builder with **Sync to Scene** and `.prefab` export, plus `StructureBuilderBehavior` + `StructurePersistence` for planet-aligned Play-mode building
- **Planet System** — Cube-sphere worlds scaling cleanly to 10 km+ radii with height-cubemap crust, resumable focus-first `PlanetSurfaceBakeJob`, crust-band caves, optional **3D volumetric Voxel Water** (`PlanetVoxelWaterGenerator` with dig-flooded canals/caves), and a **73-node biome graph** (`BiomeNodeRegistry`) compiling `CompiledScalarGraph` runtime masks plus life/scatter/fauna/landmark/clearing/audio tables; hydrology (coral reefs, geysers, lava rivers, smooth downhill streams, realistic Gerstner/GGX water & Voronoi basalt lava), runtime landmark terrain-flattening pads, relief-scaled volcanoes, aurora + **planetary rings** passes, `PlanetPhysics` zone gravity/drag/jump, time-budgeted chunk LOD streaming (`StreamingUploadBudget`), camera-following GPU trees/grass and **GPU-instanced scatter rocks** (`PlanetScatterRenderer`), `PlanetAmbientAudio`, `PlanetNavGrid` surface A* + `PlanetFaunaBehaviors` behavior-tree AI, spherical `PlanetSurfaceFrame` movement, vegetation/weather runtime, and underwater post-processing ([docs](Game-Engine/Docs/13_Planet_System.md))
- **3D Model Import** — FBX, OBJ, DAE (and glTF where Assimp supports it) via AssimpNet with automatic material extraction, skeleton building, loose FBX animation clips, and FBX pivot-aware bone animation import; shipped **StarterCharacter** learning asset with Idle/Walk/Run/Wave
- **2D Support** — Camera2D with pixel-perfect rendering, SpriteRenderer, Tilemap with sparse storage and per-tile collision
- **Navigation** — NavMeshAgent with A* pathfinding, navmesh baking from scene geometry, obstacle avoidance, and auto-repath
- **Runtime UI System** — GPU-rendered in-game UI with Canvas (Overlay/Camera/WorldSpace), RectTransform anchor layout, 8 widget types (Text, Image, Button, Panel, Slider, Toggle, InputField), pointer event system, bitmap font rendering (BMFont/SDF), and responsive scaling
- **Scene Management** — Runtime scene loading with deferred transitions, scene queries (`FindByName`, `FindByPath`, `FindBehaviors<T>`), and scene-loaded events

### Physics & Animation
- **Physics & Collision** — BoxCollider, CapsuleCollider, MeshCollider, BVH spatial acceleration, CharacterController with gravity, slope limiting, step climbing, coyote time, and CCD
- **Physics Joints** — Fixed, Hinge, Spring, Slider, and Ball-Socket joint constraints
- **Player Controllers** — PlayerMovement (sweep-and-slide) and RigidbodyPlayer (momentum-based with planet surface walk and planet swimming)
- **Animation System** — Bone-based skeletal animation with GPU skinning, pose-buffer reuse and `PoseVersion` caching, persisted Animator state machine, Scene View preview from the Animation panel, blend trees, and keyframe editing
- **Inverse Kinematics** — IKConstraint with TwoBone (arms/legs), LookAt (head tracking), and FABRIK (multi-joint chains)

### Audio & Networking
- **Audio System** — Windows editor/Player playback via NAudio 3.0.1 (shared `WaveOutEvent` + `MixingSampleProvider`); cross-platform OpenAL path for non-Windows players; 3D spatial audio, distance attenuation, Doppler, and raycast occlusion
- **Audio Clip Cache** — `AudioClipCache` LRU-decoded PCM (`44.1 kHz` stereo float), cleared on project close; voices read cached buffers concurrently
- **Audio Mixer** — Hierarchical mixer groups (Master > Music/SFX/UI/Voice), per-group `AudioMixerGroupProvider` DSP for all 7 effect types (Reverb, Echo, LowPass, HighPass, Chorus, Distortion, Compressor), `AudioSource.MixerGroup` routing, snapshots, and 10 reverb zone presets
- **Networking** — Static `NetworkManager` API (server/client, RPCs, UDP transport with keepalive and idle disconnect) plus Inspector components NetworkIdentity, NetworkTransform (interpolated sync), and NetworkAnimator (state sync); Standard Assets include sample menu/server UI (`MainMenuController`, `ServerHostController` / `Main Menu.scene`, `Server.scene`). The game loop invokes `NetworkManager.Update` automatically in Game View and Engine.Player.

### Tools & Profiling
- **Profiler** — Real-time FPS, frame time, draw call, triangle/chunk counts, managed allocation/heap/GC gen stats, CPU pass breakdown (`FrameProfile`: scripts, physics, planet slices, post, UI, other), optional GPU timers per pass (shadows, scene, lighting, planet ground/trees/grass/atmosphere/water, post, particles, present, UI), and per-script timing (Game View HUD + Profiler panel); Xbox host and the editor (playing with profiler open) log `[FrameProfile]` lines to `player.log` / `%LOCALAPPDATA%\GameEngine\Logs\editor-*.log`
- **Automated tests** — `Engine.Tests` (xUnit, 1,063 tests) covering serialization and versioned formats, 2D/3D physics, navigation, audio, input and UI, the build pipeline (asset collection, loose staging, texture cooking), solar-system gameplay, Play-mode building, interior lighting, streaming budgets, and planet/hydrology probes; `Engine.Player.Tests` runs player code with the `PLAYER` define. GitHub Actions builds, tests, publishes the Windows player, and uploads `SmokePerfBudget` reports on every push
- **Player file logging** — `FileLogger` async disk log + crash hooks on Editor, desktop, and Android players (Xbox uses `XboxPlayerLog` → `LocalState\player.log`)
- **Build Settings** — Package games for Windows, macOS, Linux (x64/ARM64), Android, **Xbox Dev Mode** (UWP + ANGLE; Package type App or Game), and **Xbox GDK** (native XAudio2 / GameInput / XSAPI scaffold); scene- and script-aware asset collection with Xbox loose `Data/Assets` staging
- **Wind System** — Global wind parameters driving tree and vegetation animation

---

## Technology Stack

| Layer             | Technology                             | Version   |
|-------------------|----------------------------------------|-----------|
| Runtime           | .NET                                   | 9.0       |
| UI Framework      | Avalonia                               | 12.1.1 (11.3.11 on Android `net9.0-android35.0`) |
| Rendering         | Silk.NET OpenGL / OpenGL ES 3.0 (ANGLE)| 2.23.0    |
| Audio (Windows)   | NAudio (decoding + shared mixer)       | 3.0.1     |
| Audio (Non-Win)   | Native OpenAL (`openal` P/Invoke, PCM WAV) | system |
| 3D Model Import   | AssimpNet                              | 4.1.0     |
| Image / Textures  | SkiaSharp, BCnEncoder.Net, Magick.NET  | 4.151.1 (`3.119.2` on Android), 2.3.0, 14.16.0 |
| Scripting         | Roslyn (Microsoft.CodeAnalysis.CSharp) | 5.9.0     |
| Reactive          | System.Reactive                        | 7.0.0     |
| Code Generation   | AutoConstructor                        | 5.6.0     |

---

## Requirements

- **Windows 10 or 11** (x64) for the editor
- **[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)** — the SDK, not just the runtime. The editor builds games by running `dotnet publish` on `Engine.Player`, so it must be run from the full source tree
- A GPU with **OpenGL 3.3+** (or ANGLE)
- Optional, only for those targets:
  - **Android** — the .NET Android workload (`dotnet workload install android`) and an Android SDK
  - **Xbox Dev Mode** — Visual Studio with UWP tooling and Windows SDK 10.0.19041+
  - **Xbox GDK** — the Microsoft GDK

Without the optional workloads, the Android and Xbox projects in the solution fail to load or build. The editor, the desktop player, and the tests are unaffected.

## Getting Started

1. **Clone** the repository (or download the source zip from a release)
2. **Open** `Game-Engine/Game_Engine.sln` in Visual Studio 2022+ or Rider, or build from a terminal:
   ```
   dotnet build Game-Engine/Game_Engine.csproj -c Release
   ```
3. **Build & Run** — the editor window will appear with a default scene (Skybox, Camera, Light, Cube)
4. **Create a Project** — File > New Project to set up a project folder
5. **Start Building** — Right-click in the Hierarchy to add objects, sculpt terrain, write C# scripts, author **visual blueprints** (**Window → New Blueprint Tab**), and more

---

## Project Structure

```
Github Engine/
├── Game-Engine/          # Editor application (Game_Engine)
│   ├── Core/             # Shared engine runtime (components, rendering, physics, audio, networking)
│   ├── Views/            # Editor UI panels (Scene View, Inspector, Shader Editor, Profiler, etc.)
│   ├── Docking/          # Dockable panel system
│   ├── Standard Assets/  # Built-in shaders, skyboxes, code examples
│   └── Docs/             # Topic guides (markdown)
│
├── Engine.Player/              # Desktop Avalonia player (multi-platform publish)
├── Engine.Player.XboxUwp/      # Xbox Dev Mode UWP host (ANGLE on SwapChainPanel)
├── Engine.Player.Gdk/          # Native Microsoft GDK bootstrap (Live / audio / pads)
├── Engine.Player.Android/      # Android APK host
├── Engine.Tests/               # xUnit tests (editor + core)
├── Engine.Player.Tests/        # xUnit tests built with the PLAYER define
│
├── CHANGELOG.md                # Release notes
├── LICENSE                     # MIT (Engine 1.0.3 Orrery)
└── README.md                   # This file
```

---

## Documentation

Documentation for the engine and editor is in `Game-Engine/Docs/`:

| Document | Topic |
|----------|-------|
| [01 — Engine Overview](Game-Engine/Docs/01_Engine_Overview.md) | Architecture, tech stack, core concepts, services, data flow |
| [02 — Editor Guide](Game-Engine/Docs/02_Editor_Guide.md) | Editor panels, Scene View, Game View, Inspector, Shader Editor, Blueprint panel, Profiler, Build Settings |
| [03 — Components Reference](Game-Engine/Docs/03_Components_Reference.md) | 34+ built-in components with properties, defaults, and usage |
| [04 — Rendering Pipeline](Game-Engine/Docs/04_Rendering_Pipeline.md) | Render passes, shaders, shader graph, GPU resources, post-processing, particles, water |
| [05 — Terrain System](Game-Engine/Docs/05_Terrain_System.md) | Terrain creation, 10 brush tools, splatmap painting, tree painting, chunking, LOD, binary assets, `TerrainStreamer` |
| [06 — Scripting & Extensibility](Game-Engine/Docs/06_Scripting_And_Extensibility.md) | C# scripting, lifecycle, APIs, editor extensions, command registry, custom inspectors |
| [07 — Physics & Collision](Game-Engine/Docs/07_Physics_And_Collision.md) | Colliders, CharacterController, physics joints, BVH, raycasting, terrain collision |
| [08 — Materials & Textures](Game-Engine/Docs/08_Materials_And_Textures.md) | PBR materials, shader graph materials, texture slots, transparency, custom shaders |
| [09 — Scene & Project Management](Game-Engine/Docs/09_Scene_And_Project_Management.md) | Projects, scenes, serialization, undo/redo, play mode, audio mixer, networking, profiler |
| [10 — Model Import & Assets](Game-Engine/Docs/10_Model_Import_And_Assets.md) | 3D model import, animation import, skeletal meshes, primitives, asset pipeline |
| [11 — UIX Framework](Game-Engine/Docs/11_UIX_Framework.md) | Declarative UI framework, 21 widget types, WindowKit, builder API, custom tool windows |
| [12 — Build Settings](Game-Engine/Docs/12_Build_Settings.md) | Solution structure, desktop/Xbox/Android hosts, PlayerBootstrap, asset staging, ANGLE/OpenGL setup |
| [13 — Planet System](Game-Engine/Docs/13_Planet_System.md) | Height cubemap crust, expanded biome graph (scalar masks, landmarks, rings/aurora, PlanetPhysics), async scene load, play/editor chunk LOD, post-process spawn |
| [14 — Visual Blueprints](Game-Engine/Docs/14_Visual_Blueprints.md) | `.blueprint` graphs (typed pins, variables, functions), Visual Blueprint component, EventBus |

---

## Community

Join the [Discord](https://discord.gg/KTVjHfFfP2) to ask questions or suggest what to add next.

| Resource | Link |
|----------|------|
| **Contributing** | [.github/CONTRIBUTING.md](.github/CONTRIBUTING.md) |
| **Community guidelines** | [.github/CODE_OF_CONDUCT.md](.github/CODE_OF_CONDUCT.md) |
| **Security** | [.github/SECURITY.md](.github/SECURITY.md) |
| **Report bugs / ideas** | GitHub **Issues** (templates under `.github/ISSUE_TEMPLATE/`) |
