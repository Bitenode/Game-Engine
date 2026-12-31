# Game Engine — Rendering Pipeline

## Overview

The engine uses a GPU-accelerated rendering pipeline built on Silk.NET OpenGL (or OpenGL ES 3.0 via ANGLE on Windows), supporting both **forward** (Scene View and fallback) and **deferred** (desktop Game View, standalone `Engine.Player`, and **Xbox UWP when shaders link**) paths. Editor `GameView` and standalone `PlayerFrameRenderer` share `GameRenderPipeline` helpers.

**Post-processing** is gated by `ProjectQualitySettings.AllowPostProcessing` (`quality.postProcessing` in `rendering.json`). When it is on, volumes can enable bloom, fog, grading, vignette, FXAA, underwater, **depth of field**, **volumetric fog**, and (when the tier allows) **SSAO/GTAO**, **SSR**, and **TAA**. Tone mapping, color grading, and FXAA still run when post effects are off so the frame does not clip. Screen-space AO/reflections/temporal resolve on the **legacy** path require deferred G-buffer + lighting; the **motion-vector TAA** tier can also run on forward and on planets when enabled (see [Temporal anti-aliasing](#temporal-anti-aliasing-taa)).

On **Xbox UWP**, deferred is the default when project `useDeferredRendering` is true and GBuffer + DeferredLight link (`XboxRenderingRuntime`). Failed links keep `PreferForward`. An incomplete G-buffer falls back for that frame only; once a complete FBO succeeds, deferred stays the default. Override with env `GAMEENGINE_XBOX_DEFERRED=0|1`. Internal 3D is scaled off-screen (1080p on Series S when the panel is larger) and presented at panel size with FSR1; `PlayerFrameState.RenderScale` stays 1 so UI is not letterboxed. Dynamic resolution uses CPU frame time (Xbox GPU timers are unavailable). All editor rendering happens inside Avalonia's `OpenGlControlBase`, where each view maintains its own `ResourceCache` instance tied to its GL context to avoid cross-context resource issues.

---

## Render Loop

Each frame, both SceneView and GameView execute these passes in order:

```
 1. Material Warm-Up        (MaterialRebind.RepairScene — resolve null materials)
 2. Terrain streaming + LOD  (`TerrainStreamer.SyncAll` — tile ring around camera; `UpdateLOD` per terrain — distance-based chunk LOD with optional hysteresis)
 3. Skinned Mesh Update     (Compute bone matrices for SkinnedMeshRenderers)
 4. Shadow Pass             (Depth-only into 4096x4096 shadow FBO)
 5. Sky Pass                (Fullscreen quad — gradient + texture + sun glow)
 6. Grid Pass               (Infinite ground grid with distance fade)
 7. Opaque Pass             (Frustum-culled — standard/terrain/skinned shaders)
 8. Water Pass              (Gerstner wave displacement, Fresnel, foam)
 9. Transparent Pass        (Back-to-front sorted, alpha blending)
10. Particle Pass           (Billboard / streak / flame quads, instanced rendering — Scene View depth-tests non-weather emitters; Game View / Player see note below)
11. Gizmo Pass              (Editor overlays, collider wireframes — Scene View only)
12. Volumetric Fog Pass     (Ray-marched scattering with shadow sampling — when enabled)
13. Post-Processing Pass    (Bloom, Fog, Color Grading, FXAA, Vignette, Underwater)
14. GL State Cleanup        (Restore Avalonia compositor state)
```

**Game View / PlayerView:** shadow and SSAO passes can leave `glViewport` at half width. After post-processing, `SceneRenderer.RenderPlayViewParticles` restores the full `W×H` viewport, binds the scene depth texture (`uSceneDepth`), and the particle shader **discards fragments behind scene depth** for world emitters (fire/smoke) so they do not draw through walls. Weather rain/snow (`BiomeWeatherPrecipitation_*`) is drawn last as a full-viewport overlay with depth test off. Scene View keeps the step-10 particle pass in the main transparent pipeline (non-weather particles depth-test) and passes explicit pixel viewport size to `RenderParticles`.

**Scene View during Play (dual-view perf):** while Game View is playing, Scene View throttles full renders (~0.45 s) and sets thread-local skip flags so it omits the shadow pass, planet atmosphere/cloud shells, and planet leaf shadow draws. Game View keeps the full stack. Flags reset each frame in `finally` blocks.

**Profiler triangle/draw counts:** `Profiler.ShadowPassDepth` suppresses draw/triangle/batch accumulation during shadow map rendering so cascaded shadow passes do not multiply on-screen HUD stats.

**Game View play pacing:** while **Playing**, logic ticks are tied to completed renders when VSync is on (or the cap is ≥ 60 Hz): `OnOpenGlRender` finishes, then the next `TickUpdate` is queued on the UI thread so simulation does not outrun the display. A 16 ms backup timer still runs when the view is hidden or minimized. `_renderInFlight` prevents piling up Avalonia compositor work.

---

## Shadow Mapping

### Setup
- **Desktop Editor & `Engine.Player` (CSM):** 4-cascade texel-snapped `CascadedShadowMap` (CSM) covering up to `MaxShadowDistance` = **160 world units**, with 10% cascade-border blending (`SampleShadowCascaded` in `Common/Shadows.glsl`)
- **Xbox UWP (`#if XBOX_UWP`):** **2-cascade** texel-snapped CSM (resolution clamped **256–512** per map; host default **384×384**, `MaxShadowDistance` = **120** world units) plus a fallback `ShadowMapGPU` at the same resolution. Far cascade skips planet-leaf shadow draws via `SkipPlanetLeafShadows` so crust LOD meshes are not redrawn at full cost for both cascades. Local shadows use a conservative atlas (**≤1024**, one shadowed spot, no cube shadows); allocate failure leaves local lights unshadowed. `XboxGameLoop` logs the budget; desktop is unchanged. Still uses `SampleShadowCascaded` in planet/standard shaders when cascades are bound.
- **Type:** Directional light orthographic projection per cascade
- **Light direction:** Computed from the active directional `Light` (or `Skybox.SunElevation` / `Skybox.Yaw` fallback)
- **Main light drives the maps:** the main light (first enabled directional light, else any light; `Light.FindMainLight`) owns the shadow maps. Its *Cast Shadows*, *Shadow Resolution* (clamped to the project cap, 256–4096), *Cascade Count* (1–4, clamped to the project's Max cascades) and *Cascade Split Lambda* (0 = uniform, 1 = logarithmic) take effect immediately; maps are rebuilt only when resolution or cascade count changes. With *Cast Shadows* off — or **Shadows** off in Quality Settings — the shadow pass is skipped and receivers render fully lit. Game View, Engine.Player and Scene View share this logic.
- **Receive Shadows:** `MeshRenderer.ReceiveShadows = false` keeps a mesh from being darkened by shadow maps in the Standard forward shader, the deferred path (flag packed into the top bit of the G-buffer AO channel, so AO is 7-bit), custom surface shaders and auto-instanced batches (the flag is part of the batch key). The mesh still casts if *Cast Shadows* is on. Terrain and planet shaders ignore the flag.

### Quality Settings
**Settings → Quality Settings…** edits per-project quality, saved in `ProjectSettings/rendering.json` under `"quality"` (`ProjectQualitySettings`; the file is already copied into builds and the player loads it at startup).

| Preset | Shadow cap | Max cascades | Render scale |
|---|---|---|---|
| Low | 512 | 2 | 0.75 |
| Medium (default — matches previous engine behavior) | 1024 | 4 | 1.0 |
| High | 2048 | 4 | 1.0 |
| Ultra | 4096 | 4 | 1.0 |

- **Shadows**: master switch for real-time shadows (Game View, player, Scene View).
- **Shadow resolution cap / Max cascades**: upper bounds for the main light's *Shadow Resolution* and *Cascade Count*.
- **Render scale (0.5–2.0)**: the 3D scene renders at this fraction of the Game View / player resolution and is resampled during post-processing; UI and particles stay at native resolution. Scene View is not scaled.
- **VSync / Target frame rate**: sets the backup play-view tick interval (`ProjectQualitySettings.FrameIntervalMs`). With VSync on (or cap ≥ 60), the main loop is still paced by finished renders (see [Render Loop](#render-loop)).
- **Post processing** (`postProcessing`): master switch for optional effects (bloom, SSAO/GTAO, SSR, TAA, DoF, volumetric fog, vignette, auto exposure). Off keeps tone map + grading + FXAA.
- **Color space** (`colorSpace`: `Gamma` | `Linear`): Linear projects decode color textures and colors to linear light, light in linear space, and encode to sRGB on present. New projects start in Linear. Projects that never saved `colorSpace` stay Gamma. Color space is project-wide and is not changed by the Low/Medium/High/Ultra presets.
- Editing any field switches the preset to **Custom**. Changes preview live; **Save** persists them; closing without saving reverts.

Per-platform tiers (Desktop / Android / Xbox) can override the Default block when **Use a separate tier** is checked in **Settings → Quality Settings…**.

### Extended quality keys (`rendering.json` → `quality`)

These sit beside the preset table and are not changed by Low/Medium/High/Ultra unless you edit them in **Quality Settings…**. New projects start with `ProjectQualitySettings.ApplyModernDefaults` (motion-vector TAA, GTAO, Hi-Z SSR, FSR1, clustered lighting, G-buffer decals); existing projects keep what they saved:

| Key / property | Role |
|----------------|------|
| `msaa` | Forward off-screen MSAA samples (1/2/4/8). Deferred ignores MSAA. |
| `shadowDistance` | Directional CSM range (world units); 0 = engine default (160 desktop, 120 Xbox). |
| `maxTextureSize`, `textureMipLimit`, `lodBias` | Import/render texture and mesh LOD caps. |
| `maxLightsPerObject` | Forward Standard shader point/spot loop (1–8). |
| `maxShadowedSpotLights`, `maxShadowedPointLights` | Local shadow atlas budget (−1 = derive from shadow cap). |
| `ssao` | Tier SSAO sample cap: `Off` / `Low` / `Medium` / `High`. |
| `aoMethod` | `Ssao` (hemisphere kernel) or `Gtao` (ground-truth AO + temporal accumulate + specular occlusion). |
| `ssr`, `ssrMode` | Tier allows SSR; `Legacy` linear march vs `HiZ` pyramid trace (`SsrHiZPass`). |
| `bloom`, `volumetricFog`, `volumetricFogMaxSteps`, `fogLocalLights` | Effect caps; local fog lights need `clusteredLighting` (0–16 samples per ray). |
| `taa`, `taaMode` | `Legacy` (depth reprojection, deferred, no planets) vs `MotionVectors` (`TaaResolveMV.frag.glsl`). |
| `taaForward`, `taaPlanets` | Motion-vector TAA on forward path / while a planet is active. |
| `motionVectorOverlays` | Second draw of grass, forest canopy, planet/cloud/water overlays into the velocity buffer (reduces ghosting; extra GPU cost; default off). |
| `upscaler`, `fsrSharpness` | `Bilinear` or `Fsr1` (EASU + RCAS) when render scale &lt; 1 or dynamic resolution is active. |
| `dynamicResolution`, `dynResMinScale`, `dynResMaxScale`, `dynResTargetMs` | Scales `W×H` between min/max to hold a GPU time budget (sum of `GpuPassTimers` when available). |
| `clusteredLighting`, `maxVisibleLights`, `maxLightsPerCluster` | 3D clustered point/spot lights (`ClusteredLightSystem`) shared by deferred, forward, particles, and fog. |
| `dynamicShadowResolution`, `cacheStaticShadows` | Per-tile local shadow size from screen coverage; reuse static tiles. |
| `gbufferDecals` | Projected decals write G-buffer albedo/roughness before lighting instead of unlit overlays. |
| `motionBlur`, `sunShafts` | The tier allows these volume effects (default on; off in the recommended Android tier). |
| `defaultPostEffects` | Runs bloom, ambient occlusion and TAA when the scene has no volume of its own, or only the one `PlanetPlayerSpawner` adds. Default off. |

**Allowing is not enabling.** Quality settings only allow or cap effects. An effect runs, and its GPU timer reads above 0, when a `PostProcessVolume` (or `defaultPostEffects`) also asks for it. `PostEffectsStatus.Describe()` reports which effects run and which the tier turned off, in the Quality Settings window and in `[FrameProfile]`.

### Shadow Pass
1. Compute sun direction and split the camera frustum into 4 cascades (texel-snapped to eliminate shimmering during camera movement)
2. Bind each cascade's depth FBO and clear the depth buffer
3. Enable **front-face culling** during the shadow pass to reduce self-shadowing artifacts (Peter Panning)
4. Render all shadow-casting meshes with the **DepthOnly** shader (position-only, no fragment color)
5. GPU skinning is supported in the shadow pass for animated meshes

### Shadow Sampling (Fragment Shader)
| Technique | Description |
|-----------|-------------|
| **Cascaded Sampling** | `SampleShadowCascaded` selects the cascade by view-space depth and blends smoothly across the outer 10% of each cascade border |
| **PCF** | 3x3 Percentage Closer Filtering for soft shadow edges |
| **Slope Bias** | Dynamic bias based on `dot(normal, lightDir)` to prevent shadow acne |
| **Edge Fadeout** | Smooth falloff near shadow map / max-distance borders to hide hard boundary artifacts |
| **Minimum Shadow** | 10% minimum light to prevent completely black shadow areas |

Shadow sampling is shared across Standard, Deferred, and Terrain shaders via `Common/Shadows.glsl`. When only a single shadow map is active, the renderer sets `uCascadeCount = 1`, `uShadowVPC[0]` to the single light VP matrix, and `uCascadeSplits[0]` to a large value. Xbox UWP normally binds **two** cascades when `CascadedShadow` is created at init.

### Forward Lights and Local (Point/Spot) Shadows
- **Forward light list:** the Standard forward shader loops over up to **8** point/spot lights per object (`ForwardLightSelector`, `MaxPerObject = 8`), ranked by influence at the object's bounding sphere (range falloff × spot cone × intensity). Deferred keeps the tiled light textures.
- **Local shadow atlas:** `LocalShadowAtlas` (one per view, `LocalShadowAtlas.Active`) renders shadow-casting spot lights (1 tile) and point lights (6 cube-face tiles) into a single depth atlas. `LocalShadowPlanner` picks lights by camera distance / intensity within `ProjectQualitySettings.LocalShadowBudget` (tiles per frame, 0 disables); tile size follows the shadow resolution cap (256–4096). Sampling lives in `Common/LocalShadows.glsl` (3×3 PCF, `Light.ShadowBias`, `Light.ShadowStrength`); forward reads the atlas on unit 13, deferred on unit 5 (slot index packed into the tiled light data).
- `Light.CastShadows` is on by default, so existing point/spot lights start casting once they win an atlas slot; turn it off per light to keep the old look. Game View refreshes local shadows at its throttled shadow rate.
- Light probes / lightmaps are not part of this pipeline (out of scope).

---

## Shaders

### Modular GLSL architecture

Built-in shaders ship as **84 embedded `.glsl` files** under `Core/Rendering/Shaders/` (folders: `Common/`, `Core/`, `Terrain/`, `Planet/`, `Effects/`, `PostProcess/`, `Editor/`, `UI/`). Shared headers include `FrameGlobals.glsl`, `LightingGlobals.glsl`, `PBR.glsl`, `Shadows.glsl`, and `Skinning.glsl`. Planet additions include `PlanetRings.vert/frag.glsl` (tilted annular bands with planet self-shadow).

| Component | Role |
|-----------|------|
| **`ShaderPreprocessor`** | Disk-first load in Editor dev (auto-finds `Core/Rendering/Shaders` next to source) with embedded-resource fallback; comment-aware `#include` / `#pragma once`; platform headers (`#version 330 core` vs `#version 300 es` + precision); variant `#define`s; **line-mapped** compiler errors back to the original file |
| **`ShaderSources`** | Backward-compatible facade — `ShaderSources.Paths` logical paths, lazy `LoadDesktop()` properties, `Adapt()` → `ShaderPreprocessor.AdaptSource()`, `TerrainFragForUnits()` → terrain sampler budget variants |
| **`ShaderLibrary`** | Per-`GL` context owner — built-in + custom `.shader` programs, variant cache (`ShaderVariantKey`), `#include` dependency tracking, **safe hot-reload** (compile candidate first; keep last good program on failure) |
| **`GlobalUniforms`** | std140 UBOs: binding **0** `FrameGlobals`, **1** `LightingGlobals`, **2** `BoneGlobals` (`GlobalUniforms` + `UniformBuffer` / `BoneUniformBuffer` on CPU) |
| **`CustomShaderCache`** | Facade for project `.shader` files via `ShaderLibrary` — passes: **Forward**, **GBuffer** (deferred Surface materials), **ShadowCaster** |
| **`ShaderFileParser`** | Parses `.shader` assets — explicit `VERTEX`/`FRAGMENT` blocks or a single **`Surface { void surf(...) }`** block expanded into Forward/GBuffer/Shadow passes |
| **`MaterialBinder`** | Binds `MaterialPropertyBag` + schema defaults; applies `ShaderRenderState` (queue, cull, ZWrite, blend) with deterministic GL restore |
| **`ShaderHotReloader`** | Watches project `*.shader` / `*.glsl` and (dev) engine built-ins; ~150 ms debounce; marks dirty libraries and redraws viewports |

**ANGLE binary cache:** `ShaderProgram.BinaryCacheDirectory` defaults to `%LOCALAPPDATA%\GameEngine\ShaderCache` in the editor and desktop player (`.glbin` keyed by GPU driver, ANGLE DLL stamp, and preprocessed sources). Xbox builds use their own `LocalCache\Shaders` path.

New rendering code should prefer `ShaderLibrary.GetOrCreate(gl, isES)` over compiling raw strings so variants, UBO binding, hot-reload, and caching stay consistent.

### Shader prewarm (`ShaderPrewarmList` + `ShaderPrewarmScheduler`)

After load (and when quality, deferred vs forward, shader reload generation, or scene content changes), each `ViewRenderResources` instance schedules background compilation of programs that would otherwise link on first use:

1. **`ScenePrewarmFeatures.Scan`** walks the scene once (disabled objects included) for terrain, planets, decals, half-res particles, and active post volumes (TAA/SSAO/SSR).
2. **`ShaderPrewarmList.Build`** returns a list of `(vert, frag, optional variant)` entries from the active `ProjectQualitySettings` and scene features (motion-vector TAA variants, GTAO, Hi-Z SSR, FSR passes, G-buffer terrain/planet variants, overlay velocity shaders, particle composite, IBL filter, etc.). Unknown scenes use the quality-driven superset.
3. **`ShaderPrewarmScheduler`** waits **`StartDelayFrames` (3)** after a list rebuild, then calls `ShaderLibrary.PumpPrewarm` for up to **`ShaderPrewarm.DefaultFrameBudgetMs`** per frame (or uses `KHR_parallel_shader_compile` when supported). `GameView`/`PlayerView` call `ViewRenderResources.PumpShaderPrewarm` from `OnOpenGlRender` so prewarm shares the view's GL context. Set `ShaderPrewarmScheduler.Enabled = false` to disable (first-use hitches return).

Program binaries are still read/written through `ShaderProgram.BinaryCacheDirectory` (see ANGLE cache above).

### Standard Shader (StandardVert + StandardFrag)

Sources: `Core/Standard.vert.glsl` + `Core/Standard.frag.glsl` (includes Common lighting/PBR/shadows; reads global UBOs when present).

The primary shader for most objects. Full feature set:

**Vertex shader features:**
- Standard MVP transformation (model × view × projection)
- Normal matrix computation for correct normal transformation
- Shadow coordinate output for shadow mapping
- **GPU skinning** — when bone matrices are present, transforms vertices and normals by weighted bone matrices
- **Wind animation** — when `uIsVegetation` is set, applies time-based vertex displacement modulated by vertex height

**Fragment shader features:**
- **Cook-Torrance GGX PBR lighting** (matching the Deferred lighting pass via `Common/PBR.glsl`):
  - GGX normal distribution, Smith geometry term, and Schlick Fresnel with metallic/roughness workflow
  - Mipmapped `ReflectionProbe` cubemap specular IBL (falls back to `ProceduralSkyIBL` when no probe is captured)
- **Directional + up to 4 Point lights:** Main directional light plus up to 4 nearest point lights
- **Cascaded shadow mapping:** 4-cascade `SampleShadowCascaded` with 10% border blend and PCF
- **Alpha testing:** Configurable `uAlphaCutoff` for transparent materials
- **Double-sided rendering:** Normal flipping based on `gl_FrontFacing` when `uDoubleSided` is set
- **Ambient lighting:** Global ambient from Skybox `Ambient` property

**Vertex attributes:**

| Location | Attribute     | Type  | Layout   |
|----------|---------------|-------|----------|
| 0        | `aPosition`   | vec3  | Static + Skinned |
| 1        | `aNormal`     | vec3  | Static + Skinned |
| 2        | `aUV`         | vec2  | Static + Skinned |
| 3        | `aBoneIdx`    | ivec4 | Skinned only |
| 4        | `aBoneWeight` | vec4  | Skinned only |

**Key uniforms:**

| Uniform            | Type       | Description                        |
|--------------------|------------|------------------------------------|
| `uModel`           | mat4       | Model (world) matrix               |
| `uView`            | mat4       | Camera view matrix                 |
| `uProj`            | mat4       | Projection matrix                  |
| `uNormalMatrix`    | mat4       | `transpose(inverse(model))`        |
| `uShadowVP`       | mat4       | Light view-projection matrix       |
| `uBaseColor`       | vec4       | Material base color                |
| `uRoughness`       | float      | Surface roughness (0-1)            |
| `uMetallic`        | float      | Metallic value (0-1)               |
| `uAlphaCutoff`     | float      | Alpha test threshold               |
| `uDoubleSided`     | int        | Enable double-sided rendering      |
| `uLightDir`        | vec3       | Direction to light                 |
| `uLightColor`      | vec3       | Light color × intensity            |
| `uLightIsPoint`    | int        | 0 = directional, 1 = point        |
| `uLightPos`        | vec3       | Point light world position         |
| `uLightRange`      | float      | Point light falloff range          |
| `uCamPos`          | vec3       | Camera world position              |
| `uAmbient`         | float      | Global ambient level               |
| `uIsVegetation`    | int        | Enable wind animation              |
| `uTime`            | float      | Elapsed time for animation         |
| `uBones[N]`        | mat4[]     | Bone matrices for skinning         |
| `uAlbedoTex`       | sampler2D  | Albedo texture                     |
| `uNormalTex`       | sampler2D  | Normal map texture                 |
| `uShadowMap`       | sampler2D  | Shadow depth texture               |

### Terrain Shader (TerrainVert + TerrainFrag)

Specialized shader for terrain objects with splatmap-based multi-material blending.

**Features:**
- **Up to 8 texture layers via `GL_TEXTURE_2D_ARRAY`** — weighted by 2 RGBA splatmap textures (`uSplatmap0/1` on units 0–1), with all 8 albedo layers packed into `uLayerAlbedos` (unit 2) and all 8 tangent-space normal maps packed into `uLayerNormals` (unit 3). Layers are resampled on CPU and cached per-`ResourceCache` via `GetOrCreateTexture2DArray` (capped at 512 on ES/Xbox, 1024 on desktop)
- **Per-layer UV tiling & PBR scalars** — independent UV tiling, roughness, and metallic values per layer
- **Cook-Torrance GGX lighting** — same `Common/PBR.glsl` path as Standard/Deferred (direct + ambient IBL); no longer Blinn-Phong
- **Parallax** — driven by normal-map alpha for any active normal-mapped layer
- **4-cascade CSM shadows** — uses `Common/Shadows.glsl` (`SampleShadowCascaded`, units 7–10) matching `Standard.frag.glsl` and `DeferredLighting.frag.glsl`, plus `uHdrOutput` for linear HDR scene targets
- **Total texture-unit budget:** **8 units** (`0, 1, 2, 3, 7, 8, 9, 10`) — well below the 16-sampler OpenGL ES 3.0 / ANGLE limit, with all 8 normal-mapped layers active on every platform
- **Fallback** — uses standard material color when no layers are defined

**Additional uniforms:**

| Uniform        | Type            | Unit  | Description                                         |
|----------------|-----------------|-------|-----------------------------------------------------|
| `uSplatmap0`   | sampler2D       | 0     | Layer weights 0–3 (RGBA float)                      |
| `uSplatmap1`   | sampler2D       | 1     | Layer weights 4–7 (RGBA float)                      |
| `uLayerAlbedos`| sampler2DArray  | 2     | 8-layer terrain albedo array (`GL_TEXTURE_2D_ARRAY`)|
| `uLayerNormals`| sampler2DArray  | 3     | 8-layer tangent-space normal array (alpha = height) |
| `uShadowMap`, `uShadowMapC1..C3` | sampler2D | 7–10 | 4-cascade CSM shadow maps (`Common/Shadows.glsl`) |
| `uLayerCount`  | int             | —     | Number of active layers (0–8)                       |
| `uTiling0..7`  | float           | —     | Per-layer UV tiling scale                           |
| `uRough0..7` / `uMetal0..7` | float | —  | Per-layer PBR roughness / metallic                  |
| `uHasNormal0..7` | int           | —     | 1 when that layer has a bound normal map            |
| `uHdrOutput`   | int             | —     | 1 when writing linear HDR to `SceneFbo`             |

### Water Shader (WaterVert + WaterFrag)

Renders water surfaces with realistic wave simulation.

**Vertex shader:**
- **Gerstner wave displacement** — two wave layers with configurable amplitude, frequency, steepness, and direction
- **Wave normal computation** — analytical normals derived from wave derivatives

**Fragment shader:**
- **Fresnel effect** — `pow(1.0 - dot(viewDir, normal), 5.0)` for angle-dependent transparency
- **Sky reflection** — samples the skybox for reflections
- **Specular highlights** — Blinn-Phong sun specular on the water surface
- **Foam** — white foam on wave crests based on displacement height
- **Color blending** — deep vs shallow water color based on depth

### Particle Shader (ParticleVert + ParticleFrag)

Billboard particle rendering with instanced data.

**Vertex shader:**
- Billboard quads that always face the camera
- Per-particle position, size, color, and alpha from uniform arrays
- Instancing via uniform arrays (not vertex instancing)

**Fragment shader:**
- Soft circular particles with alpha falloff from center to edge (or the emitter texture when bound)
- `smoothstep` distance-based alpha for soft edges
- Scene-depth test against `uSceneDepth` (non-overlay emitters)
- `uPremultiplied` for premultiplied-alpha output, `uLit` for simple lighting (ambient + wrapped sun + the 4 nearest point lights from `LightingGlobals`)

### PostProcess Shader (PostProcessVert + PostProcessFrag)

Full-screen post-processing composite pass.

**Features (all optional, controlled by uniforms):**

| Effect | Implementation |
|--------|---------------|
| **FXAA** | Fast approximate anti-aliasing — edge detection and directional blur |
| **SSAO** | Screen-space ambient occlusion pass before the composite (optional via `PostProcessVolume.SSAOEnabled`) |
| **SSR** | Screen-space reflections (ray-marched in deferred pipeline) |
| **TAA** | **Legacy:** depth reprojection + neighborhood clamp (`TaaResolve.frag.glsl`). **Motion vectors:** Catmull-Rom history, variance clip, disocclusion reject (`TaaResolveMV.frag.glsl`); see [Temporal anti-aliasing (TAA)](#temporal-anti-aliasing-taa) |
| **Depth of Field** | 2-pass separable bokeh DoF (`PostProcess/DepthOfField.frag.glsl`) with focus distance, aperture, focal length, and near/far blur |
| **Bloom** | Multi-level bloom chain (`BloomChain`, `PostProcess/Bloom.frag.glsl`): soft-knee prefilter (`BloomThreshold`, `BloomKnee`), 13-tap downsample through `BloomIterations` mips (max 8), additive tent upsample; composited on unit 2. Falls back to the legacy single-pass 9-tap bloom when the chain shader is unavailable |
| **Auto Exposure** | Average log-luminance of the HDR scene reduced to 1×1 (`PostProcess/Exposure.frag.glsl`), adapted over time (`AutoExposureKey`, `AutoExposureMin/Max`, `AutoExposureSpeedUp/Down`) and applied before tone mapping (unit 3). HDR scenes only |
| **Fog** | World-position Distance & Height Fog reconstructed from `uDepthTex` with configurable color, density, start/end, and height falloff |
| **Color Grading** | `GradingMode` **Legacy**: color filter + exposure (pre tone-map), then Brightness, Contrast, Saturation, Lift / Gamma / Gain in display space (offsets around neutral so defaults are a no-op). **Lut**: a 32³ LUT baked on the CPU when settings change (`ColorGradingLut`, unit 4) and indexed by a log2 shaper of exposed linear HDR color: white balance (`Temperature`/`Tint`, CAT02 LMS), log contrast around middle grey, color filter, saturation, `Shadows`/`Midtones`/`Highlights` (with `ShadowsStart/End`, `HighlightsStart/End`), Lift / Gamma / Gain, tone mapper, sRGB encode, Brightness, then an optional `.cube` LUT (`LutPath`, `LutContribution`) in display space. **Auto** (default) = Lut in Linear projects, Legacy in Gamma projects |
| **Exposure** | `ExposureMode` **Multiplier** (`Exposure` × 2^`ExposureCompensation`, default) or **EV100** (2^`ExposureCompensation` / (1.2 · 2^`ExposureEV100`)); multiplied by auto exposure |
| **Tone Mapping** | HDR to LDR conversion — None, Reinhard, ACES (Hill's ACESFitted in Linear projects; legacy Narkowicz fit with `x *= 0.6` in Gamma projects), Khronos PBR Neutral, AgX. Linear projects add ±1 LSB triangular dither before the 8-bit output |
| **Vignette** | Darkened edges — configurable intensity and smoothness |
| **Motion blur** | Camera movement only: depth reprojection with the previous camera (`CameraMotionHistory`), skipped on cuts and teleports. Moving objects are not blurred |
| **Sun shafts** | Screen-space light streaks from the main directional light toward the sky, when the sun is on or near the screen |
| **Sharpen**, **Chromatic aberration**, **Film grain** | Part of the same final pass; each is off by default |
| **Underwater** | Dual-layer Voronoi caustics (`uUnderwaterCausticScale/Speed`), volumetric god rays, marine snow particles, Beer-Lambert absorption (`uUnderwaterAbsorption`), dual-frequency refraction wobble, chromatic aberration, vignette, tint and distance fog. Uniforms come from `UnderwaterQuery` / `Water` / `PlanetTerrain`. Planet Game View enables this only while `RigidbodyPlayer` is swimming **and** the head/camera is ≥ ~**0.28 m** under the local water table — surface float and weather land fog do not turn it on; weather precipitation does not draw underwater |

**Local volume blending:** `PostProcessVolume.SampleBlended(...)` evaluates all active global and oriented-box local volumes around the camera position, blending settings smoothly by priority and `BlendDistance`.

### Volumetric Fog Shader (VolumetricFogVert + VolumetricFogFrag)

Fullscreen ray-marching shader for volumetric light scattering.

**Fragment shader features:**
- **Ray marching** — steps along the view ray from camera through each pixel, reconstructing world position from depth
- **Height-based density** — exponential falloff above `uFogBaseHeight` controlled by `uFogHeightFalloff`
- **3D noise modulation** — animated 3D noise pattern adds natural density variation
- **Henyey-Greenstein phase function** — directional scattering controlled by `uFogAnisotropy` (positive = forward scattering toward the light, negative = back-scattering)
- **Shadow sampling** — at each ray step, the world position is projected into shadow map space and sampled to occlude in-scattered light in shadowed regions
- **Transmittance accumulation** — Beer-Lambert law for light absorption along the ray

**Key uniforms:**

| Uniform | Type | Description |
|---------|------|-------------|
| `uSceneColor` | sampler2D | Scene color texture |
| `uSceneDepth` | sampler2D | Scene depth texture |
| `uShadowMap` | sampler2D | Shadow depth texture |
| `uInvVP` | mat4 | Inverse view-projection matrix |
| `uShadowVP` | mat4 | Light view-projection matrix |
| `uCamPos` | vec3 | Camera world position |
| `uNear` / `uFar` | float | Camera clipping planes |
| `uSunDir` | vec3 | Directional light direction |
| `uSunColor` | vec3 | Light color × intensity |
| `uFogDensity` | float | Base fog density |
| `uFogAnisotropy` | float | Scattering anisotropy (-1 to 1) |
| `uFogScattering` | float | In-scattered light multiplier |
| `uFogHeightFalloff` | float | Height-based density falloff |
| `uFogBaseHeight` | float | Base height of the fog volume |
| `uFogNoiseScale` | float | 3D noise spatial scale |
| `uFogNoiseSpeed` | float | Noise animation speed |
| `uFogMaxDist` | float | Maximum ray march distance |
| `uFogColor` | vec3 | Fog color tint |
| `uFogSteps` | int | Number of ray march steps |
| `uTime` | float | Elapsed time for noise animation |

### Other Shaders

| Shader        | Purpose                                                |
|---------------|--------------------------------------------------------|
| **DepthOnly** | Shadow map generation — position only, dummy fragment output. Supports GPU skinning for animated shadow casters. |
| **Sky**       | Fullscreen sky rendering — gradient blend + equirectangular texture sampling + sun glow disc at configurable elevation/yaw |
| **Grid**      | Infinite ground grid — per-pixel raycast to Y=0 plane, distance fade, colored axis lines (red X, blue Z), major/minor grid lines |
| **Wireframe** | Solid color lines — used for collider gizmos, selection outlines, and wireframe mode |
| **Blit**      | Fullscreen texture copy — used for post-processing ping-pong and final output |

---

## Shader Graph System

The engine includes a visual **node-based shader graph** (Shader Graph v2) that compiles to the unified **`Surface` `.shader` format**, then to GPU programs through the same path as hand-authored shaders.

### Architecture
```
ShaderGraph (JSON .shadergraph file)
    │ contains
    ▼
ShaderNodes (typed ports, ShaderGraph v2 nodes)
    │ compiled by
    ▼
ShaderGraphCompiler.Compile() → Surface { surf(...) } .shader text
    │ parsed by
    ▼
ShaderFileParser.GeneratePassSources() → Forward / GBuffer / Shadow
    │ owned by
    ▼
ShaderLibrary (per GL context) → ShaderProgram
```

### Node Types
| Node | Description |
|------|-------------|
| **OutputNode** | Terminal node — defines surface BaseColor, Normal, Metallic, Roughness, Emission, Opacity |
| **TextureSampleNode** | Samples a 2D texture at UV coordinates |
| **ColorNode** | Constant color value (RGBA) |
| **FloatNode** | Constant float value with configurable range |
| **MathNode** | Math operations: Add, Subtract, Multiply, Divide, Power, Lerp, Clamp, Abs, Step, SmoothStep |
| **CoordinateNode** | UV coordinates, world position, view direction, normal |
| **FresnelNode** | Fresnel effect (angle-dependent reflection/glow) |
| **NoiseNode** | Procedural noise generation (Perlin, Simplex) |
| **PropertyNode** | Exposes a shader graph property as a data port |
| **SplitNode** / **CombineNode** | Swizzle / pack vector components |
| **UvTransformNode** | Scale / offset UV coordinates |
| **TimeNode** | Elapsed time and sine wave for animation |
| **BlendNode** | Lerp / multiply / add blend modes |

### Custom Shader Files (.shader)

Two authoring styles share one parser:

1. **Surface shader** (preferred) — implement `void surf(in SurfaceInput IN, inout SurfaceOutput OUT)` inside a `Surface { ... }` block; the engine generates Forward, deferred **GBuffer**, and ShadowCaster stages and injects `FrameGlobals` / lighting includes.
2. **Explicit stages** — legacy `VERTEX { ... }` and `FRAGMENT { ... }` blocks for full manual GLSL.

Common header fields: `SHADER "Name"`, `PROPERTIES { _Foo (Type) = default }`, and optional **`RenderState`** (queue, cull, ZWrite, lighting mode).

```
SHADER "My PBR Shader"

PROPERTIES {
    _BaseColor (Color) = (1, 1, 1, 1)
    _Metallic (Float) = 0.5
    _Roughness (Float) = 0.5
    _MainTex (Texture2D)
}

Surface {
    void surf(in SurfaceInput IN, inout SurfaceOutput OUT) {
        OUT.Albedo = _BaseColor.rgb * texture(_MainTex, IN.uv).rgb;
        OUT.Metallic = _Metallic;
        OUT.Roughness = _Roughness;
    }
}
```

`Standard Assets/Shader/Steel PBR.shader` demonstrates a Cook-Torrance BRDF (GGX / Smith / Schlick) in the Surface style.

### CustomShaderCache
Delegates to **`ShaderLibrary`** per GL context:
- Loads and caches `.shader` files and shader-graph output for Forward, GBuffer, and Shadow passes
- `Invalidate(path)` / `ShaderHotReloader` for live reload; failed compiles keep the last valid program
- `TryGetSchema()` exposes PROPERTY metadata for the Inspector without an active GL context

---

## GPU Resource Management

### GLContext
Wraps the Silk.NET `GL` instance obtained from Avalonia's OpenGL control. Detects whether the context is OpenGL ES (ANGLE on Windows) or desktop OpenGL by checking the version string. `ShaderCompileOptions` (`IsES`, `MaxBones`, variant defines) flow into `ShaderPreprocessor` and `ShaderLibrary` for the correct GLSL dialect and skinning limits (48 bones on ES, 128 on desktop).

### ResourceCache
Maps engine objects to GPU resources, handles lazy upload and disposal. **Each view** (SceneView, GameView) has its own `ResourceCache` instance tied to its OpenGL context.

| Method | Returns | Description |
|--------|---------|-------------|
| `GetMesh(Mesh)` | `GPUMesh` | Upload mesh to VAO/VBO/EBO (auto-upload on first use) |
| `GetTexture(Texture2D)` | `GPUTexture` | Upload RGBA8 texture with mipmaps |
| `GetWhiteTexture()` | `GPUTexture` | 1x1 white fallback texture |
| `MarkMeshDirty(Mesh)` | — | Force re-upload after terrain edit |
| `GetTerrainSplatTextures(Terrain)` | GPU textures | Per-context splatmap textures with version tracking |
| `SetTerrainSplatVersion(Terrain, v)` | — | Mark a context as up-to-date |

**Orphan eviction:** Periodically cleans up cached resources for meshes/textures that are no longer referenced.

### Per-Context Splatmap Versioning
Terrain splatmap textures are managed **per-GL-context** to avoid cross-context OpenGL handle issues. Each context tracks the last uploaded `SplatmapVersion` counter. When the terrain's version advances (i.e., the user painted new data), the context independently re-uploads the splatmap. This ensures both SceneView and GameView always display the correct splatmap data without one view's upload "stealing" the dirty flag from the other.

### GPUMesh
Manages VAO (Vertex Array Object), VBO (Vertex Buffer Object), and EBO (Element Buffer Object) for mesh rendering.

**Two vertex layouts:**

| Layout | Stride | Attributes | Usage |
|--------|--------|------------|-------|
| **Static** | 32 bytes | Position(3f) + Normal(3f) + UV(2f) | Standard meshes |
| **Skinned** | 64 bytes | Position(3f) + Normal(3f) + UV(2f) + BoneIdx(4i) + BoneWeight(4f) | Skeletal meshes |

**Index buffers:**
- Triangle EBO — `GL_TRIANGLES` for filled rendering
- Line EBO — `GL_LINES` for wireframe rendering

The `Upload()` method auto-detects whether the mesh has bone data and selects the appropriate layout. `Standard.vert.glsl` `uInstanced`: **`0`** = single draw (`uModel`), **`1`** = planet-aligned packed instance attrs (`aInstPosScale` / `aInstUpYaw` / `aInstTint` at locations `5–7`, used by `PlanetGpuTrees` and `PlanetScatterRenderer`), **`2`** = full per-instance world `mat4` (locations `5–8`, used by `SceneRenderer` auto-instancing). Mode **`1`** draws must also call **`ObjectDraw.Upload`** so binding **5** (`ObjectGlobals` UBO) receives `uInstanced = 1` and weather/model state — otherwise the UBO can retain the previous character draw. `DrawInstanced(instanceVbo, instanceCount, strideBytes, byteOffset)` binds the mode-`1` packed layout with `VertexAttribDivisor = 1` (chunked in groups of 64 on `XBOX_UWP`). `DrawInstancedMatrices(instanceVbo, instanceCount, strideBytes, byteOffset)` binds mode `2` (`4 × vec4`, 64 bytes/instance). Both methods reset divisors to `0` and disable locations `5–8` in a `finally` block (as does `Draw()`) so ANGLE/Xbox never leak instanced divisor state onto non-instanced draws.

### GPUTexture
Supports multiple upload modes for different texture types:

| Method | Format | Description |
|--------|--------|-------------|
| `Upload(Texture2D)` | RGBA8 | Standard textures with mipmap generation |
| `UploadFloat(float[], w, h)` | RGBA32F | Float textures for splatmap data |
| `CreateDepth(w, h)` | Depth24 | Depth textures for shadow maps |
| `CreateColor(w, h)` | RGBA8 | Color textures for FBO attachments |

**Default filtering:** Trilinear (linear mipmap for minification, linear for magnification)
**Default wrapping:** Repeat on both axes

### GPUFramebuffer
Off-screen render targets for shadow mapping and post-processing.

| Configuration | Usage |
|---------------|-------|
| Depth-only | Shadow maps — `DrawBuffers(None)` for no color output |
| Color + Depth | Post-processing ping-pong buffers |
| OpenGL ES 3.0 compatible | Works with ANGLE on Windows |

### FullscreenQuad
A single triangle that covers the entire screen, used for:
- Sky rendering
- Post-processing passes
- Blit (texture copy) operations
- Grid rendering (per-pixel raycast)

Using a single oversized triangle instead of a quad avoids the diagonal seam artifact.

### ShaderProgram
Compiles and links preprocessed GLSL (with optional `ShaderSourceMap` for diagnostics). Provides:
- Uniform location caching (dictionary lookup)
- Type-safe uniform setters: `SetInt`, `SetFloat`, `SetVec2/3/4`, `SetMat4`, `SetTexture`
- Matrix upload with `transpose=false` (row-major to column-major conversion)
- `BindStandardUniformBlocks()` wires `FrameGlobals`, `LightingGlobals`, and `BoneGlobals` when present
- Optional on-disk **program binary** cache via `BinaryCacheDirectory` (see modular architecture above)

---

## Rendering Passes Detail

### Opaque Pass
1. Enable depth test (`GL_LESS`), depth write ON, blending OFF
2. Set the Standard shader + global uniforms (view, projection, light direction/color, shadow VP, camera position, ambient)
3. For each visible opaque mesh (frustum-culled):
   - **If terrain with layers** → switch to Terrain shader, bind splatmaps (units 0-1) + layer textures (units 4-11), set per-layer tiling uniforms
   - **If skinned mesh** → compute and upload bone matrices, use skinned vertex layout
   - **Else** → use Standard shader, bind albedo/normal/metallic/roughness/AO/emissive textures
   - Set per-object uniforms (model matrix, normal matrix, material properties)
   - Set cull face mode (back-face culling, or disabled for double-sided materials)
   - Draw call

**Terrain batching optimization:** Terrain chunks are grouped by their parent `Terrain` reference. Splatmap textures and layer textures are bound once per terrain, not per chunk. Only per-chunk model matrix changes between draw calls.

### Water Pass
1. Bind the Water shader
2. Set wave parameters (amplitude, frequency, steepness, direction for 2 wave layers)
3. Set elapsed time for wave animation
4. Set camera position and sky texture for reflections
5. Enable alpha blending for water transparency
6. Draw the water surface mesh

### Transparent Pass
1. Sort all transparent items **back-to-front** by view-space Z distance
2. Enable blending (`GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA`), depth write OFF
3. Draw each item with the Standard shader
4. Restore depth write after all transparent items are drawn

**Deferred Game View composition (landmarks + glass):** after `RenderDeferredLighting`, the HDR **scene FBO** receives G-buffer depth via `RenderDepthTextureToFramebufferDepth` (`DepthFunc.Always` so depth actually writes). `RenderForwardOverlays` then draws flat terrain, non-deferred custom shaders, optional **`drawWorldBeforeTransparency`** (planet crust + vegetation via `GameRenderPipeline.RenderPlanetSurface`), and finally sorted transparents (window glass, water, UI). Opaque landmark walls are already in the G-buffer; planet geometry must land in scene color/depth **before** transparent blends. `MaterialWantsCutout` limits alpha-test to foliage/opacity-mapped cards so opaque building materials do not punch holes that reveal glass behind walls.

### Particle Pass
1. Bind the Particle shader
2. For each active `ParticleEmitter`:
   - Upload per-particle data (positions, sizes, colors, alphas) as uniform arrays
   - Set billboard orientation from camera view matrix
   - Rain presets may stretch quads along velocity (`StretchAlongVelocity`, `StretchLength`)
   - Draw instanced billboard quads
3. Blending follows `ParticleEmitter.EffectiveBlendMode`: Alpha (`SrcAlpha, OneMinusSrcAlpha`), Additive (`SrcAlpha, One`), Premultiplied (`One, OneMinusSrcAlpha`)
4. Emitters are drawn farthest-first; within an emitter, particles are sorted back-to-front when `SortByDistance` is on and the blend is not additive (`ParticleSort.BackToFront`)
5. Texture: `ParticleEmitter.TexturePath` (cached via `TexturePathCache`), else the albedo of a `MeshRenderer` on the same object

**Play-view particle pass (Game View / PlayerView):** called after post-processing. Restores `W×H`, samples the scene depth texture in `Particle.frag.glsl` (a depth blit onto the presentation framebuffer fails when its depth format differs from the scene FBO's Depth24Stencil8), draws non-weather emitters behind that depth test, then weather emitters (`ParticleEmitter.IsWeather`, or legacy `BiomeWeatherPrecipitation_*` names) with `overlayPass: true` so rain/snow cover the entire screen. Do **not** move weather particles back into the deferred G-buffer path — mid-pipeline draws inherit the half-width viewport from SSAO/shadow FBOs.

**Scene View during Play:** `SkipPlanetVegetationDraws` hides `BiomeWeatherPrecipitation_*` GOs in the editor viewport while Game View is playing so precipitation is not drawn twice.

### Volumetric Fog Pass
Rendered when `PostProcessVolume.VolumetricFogEnabled` is `true`. Uses a dedicated ray-marching shader applied as a fullscreen pass between the main scene render and post-processing.

**Pipeline:**
1. Bind the Volumetric Fog shader and a dedicated FBO
2. Read the scene color texture (unit 0) and scene depth texture (unit 1)
3. Bind the shadow map (unit 2) and set the shadow view-projection matrix
4. Set camera uniforms: inverse view-projection matrix, camera position, near/far planes
5. Set lighting uniforms: sun direction, sun color
6. Set fog parameter uniforms from `PostProcessVolume`:
   - Density, Anisotropy, Scattering intensity, Height falloff, Base height
   - Noise scale, Noise speed, Max distance, Color tint, Step count
7. Set elapsed time for noise animation
8. Draw a fullscreen quad — the fragment shader ray-marches from the camera through each pixel:
   - Steps along the view ray, sampling fog density at each point
   - Applies height-based density falloff (`exp(-heightFalloff * (y - baseHeight))`)
   - Modulates density with 3D noise for natural variation
   - Computes Henyey-Greenstein phase function for directional scattering
   - Samples the shadow map at each step to occlude in-scattered light in shadows
   - Accumulates transmittance and in-scattered light, composites with the scene color
9. Blit the result back to the scene framebuffer

**Supported in both Game View (deferred pipeline) and Scene View (forward pipeline).**

### ReflectionProbe Cubemap Capture & IBL

`SceneRenderer.CaptureReflectionProbes(...)` renders real 6-face cubemaps for active `ReflectionProbe` components — `RGBA16F` with linear HDR output when `ReflectionProbe.Hdr` is on (default), falling back to `RGBA8` if the float cubemap is not renderable:
- **Blending:** each shaded point uses the best two probes (`ReflectionProbe.GetBestTwoForPosition`, score = intensity over box/center distance); the second probe (`uEnvMap2`) is weighted by its `BlendDistance` falloff (`Common/ReflectionProbes.glsl`, `SampleReflectionProbes`)
- **Box projection:** `BoxProjection` parallax-corrects the reflection vector against the probe's world box (`BoxSize`, `BoxOffset`) while the point is inside it
- **Budget:** Captures at most **1 probe per frame** (`Baked` on demand / `NeedsCapture`, `Realtime` every `RealtimeRefreshFrames`)
- **Resources:** Reuses a shared FBO/RBO pair per context and generates **GPU mipmaps** for roughness-based specular IBL sampling
- **Feedback safety:** Disables probe cubemap sampling while capturing so a probe never samples itself
- **Fallback:** When no probe cubemap is available, both Forward (`Standard.frag.glsl`) and Deferred (`DeferredLighting.frag.glsl`) fall back to `ProceduralSkyIBL`

### Projected Decals
`Decal` components with `Projected = true` (default) are drawn by `DecalRenderer` (one per view, `DecalRenderer.Active`) as screen-space box projections (`Effects/Decal.vert.glsl` + `Decal.frag.glsl`):
- Runs after opaque/world geometry and before transparents, into a color-only FBO that attaches the current target's color texture while sampling its depth texture (no feedback loop). In deferred, decals are composited onto the lit scene before transparents.
- World position is reconstructed from depth, transformed into the decal's unit box (`Decal.TryGetProjector`), and discarded outside it; soft fade near the box ends, `AngleFade` against the surface normal, lifetime fade via `EffectiveOpacity`.
- Textures are loaded once per path through `TexturePathCache` (misses retried after 5 s).
- **Fallback:** when the target has no texture-backed color + depth (forward straight to the window without post FX) or the decal shader failed to compile, the legacy quad mesh (`MeshRenderer`) is drawn instead. Non-projected decals always use the quad.

### Post-Processing Pass (True HDR `RGBA16F` & Single-Pass Tone Mapping)
1. `SceneFbo` is allocated via `GPUFramebuffer.SetupHdrColorDepth` (`RGBA16F` linear color + depth, `IsHdr = true`). If a driver/ES context lacks float color-buffer renderability, `SetupHdrColorDepth` detects FBO incompleteness and falls back automatically to `RGBA8` (`IsHdr = false`).
2. When rendering into an HDR `SceneFbo`, `SceneRenderer.HdrOutputActive` sets `uHdrOutput = 1` on `Standard.frag.glsl`, `DeferredLighting.frag.glsl`, `PlanetTerrain.frag.glsl`, and Surface Forward shaders so they output linear HDR radiance without premature Reinhard compression. LDR targets (ReflectionProbe cubemaps, previews, and `RGBA8` fallback) keep `uHdrOutput = 0`.
3. `PostProcessVolume.SampleBlended(...)` resolves blended global + oriented-box local settings. **Deferred** (`GameRenderPipeline.RenderDeferred`): optional **GTAO** (`GtaoPass`) or **SSAO** (+ separable blur) runs **before** `RenderDeferredLighting` when the tier and volume allow AO. After lighting, `RunPostDeferredEffects` runs **SSR** (legacy or **Hi-Z**) → **Volumetric Fog** → **TAA** (`RunTemporalResolve`). **Forward** paths run volumetric fog after the world pass when enabled; motion-vector TAA can run when `taaForward` is on. **Depth of field**, bloom chain, auto exposure, **FSR upscale** (when upscaler = FSR1 and scale &lt; 1), and the final `PostProcess.frag.glsl` composite run in `RunPostProcessAndPresent`. Xbox clamps SSAO samples to **≤16**. When `SceneFbo.IsHdr` is true, effect scratch FBOs use `SetupHdrColorDepth` so bloom and tone mapping retain highlights; if the scene fell back to LDR, `ApplyPostProcessing` adjusts bloom threshold and tone-map behavior to avoid double tonemapping.

#### Temporal anti-aliasing (TAA)

| Piece | Description |
|-------|-------------|
| **Halton jitter** | `GameRenderPipeline.ApplyClipJitter` offsets the projection matrix; `TemporalState` stores current/previous view-projection for reprojection. |
| **Velocity buffer** | Deferred: G-buffer RT3 (`MotionVectors` variant on `GBuffer.frag.glsl`). Cleared to an "unknown motion" sentinel so sky pixels fall back to depth reprojection. Planet terrain uses `GBUFFER_PASS` when planets are in the deferred path. |
| **Overlay velocity** | Optional (`motionVectorOverlays`): `RenderOverlayVelocity` redraws grass, forest canopy, planet/cloud/water (and reactive atmosphere) into a velocity RT for motion-vector TAA. |
| **When TAA runs** | `GameRenderPipeline.TemporalAAActive`: volume `TAAEnabled`, tier `AllowTaa`, and `taaMode`. **Legacy** requires deferred and disables on planets. **MotionVectors** respects `taaForward` and `taaPlanets`. |
| **Resolve** | `RunTemporalResolve` chooses legacy vs MV shader; history ping-pongs in `ViewRenderResources.Temporal`. |

#### Xbox vs Editor — SSAO / SSR / TAA checklist
1. Confirm deferred: Xbox `LocalState\player.log` → `[Host] Render path: deferred (GBuffer + DeferredLight)`, `[XboxProbe]` limits, and chosen G-buffer RT formats (and `ssao` / `ssr` / `taa` shader lines). Forward path cannot show SSAO/SSR/TAA.
2. Enable on a `PostProcessVolume`: `SSAOEnabled`, `SSREnabled`, `TAAEnabled` (Inspector or scene). `PlanetPlayerSpawner` with `AttachPostProcess` turns on **light SSAO** and **TAA** on Xbox; desktop spawn keeps SSAO off. SSR stays volume-gated.
3. Expectation: while deferred is active, planet crust prefers Linear + `GBUFFER_PASS` (Xbox Auto crust also writes the G-buffer in Gamma). Vegetation, water, and atmosphere stay forward. Hi-Z SSR needs RGBA16F; otherwise legacy SSR. Missing velocity → TAA depth reprojection.
4. Perf: watch `FrameProfile` Shadows / Post in `player.log`. Internal 3D is 1080p when the panel is larger. Full console checklist lives in [Engine.Player.XboxUwp/README.md](../../Engine.Player.XboxUwp/README.md#xbox-vs-editor--postprocess-visual-checklist-ssao--ssr--taa).
4. Bind `PostProcess.frag.glsl` with scene color and `uDepthTex`, applying: FXAA → Bloom (bloom-chain texture on unit 2, or legacy 9-tap `> uBloomThreshold`) → World-Position Distance & Height Fog → Color filter × Exposure × Auto Exposure (unit 3) + Single-Pass Tone Mapping (Reinhard / ACES) → Display-Space Color Grading (Brightness, Contrast, Saturation, Lift/Gamma/Gain) → Vignette → Underwater. The bloom chain and exposure reduction run in `GameRenderPipeline.RunPostProcessAndPresent` just before this pass. Motion blur, sun shafts, sharpen, chromatic aberration and film grain run in this same shader. Tone mappers live in `Common/ToneMapping.glsl` (CPU mirror: `ToneMappingMath`). In Gamma projects ACES is the Narkowicz fit with `x *= 0.6` pre-exposure inside `ACESFilm()`; Linear projects use Hill's `ACESFitted()`. With Lut grading the tone map and grading come from the baked 3D LUT instead (see Color Grading above).
5. When `SceneFbo.IsHdr` is true and no `PostProcessVolume` (or color grading) is active, `ApplyPostProcessing` automatically applies default single-pass ACES tone mapping (`Exposure = 1.0`) so linear HDR never clips.

### Rendering Debug Views (`RenderDebugMode`)
`SceneRenderer.DebugViewMode` (exposed as a compact **Debug View** dropdown in the Scene View toolbar, shared with Game View) supports 10 live diagnostic modes via `uDebugViewMode` in `Standard.frag.glsl` / `DeferredLighting.frag.glsl` and `uToneMapCompare` in `PostProcess.frag.glsl`:
- `Lit`, `Wireframe` (Desktop `glPolygonMode(FrontAndBack, Line)`; ES/ANGLE falls back to `RenderWireframeGL` without `GL_INVALID_ENUM`), `Albedo`, `Normals`, `Roughness`, `Metallic`, `Depth`, `SSAO`, `CsmCascades` (4-color view-depth tint for CSM split inspection), and `ToneMapCompare` (5-way vertical split in the same frame, left to right: None, Reinhard, ACES, Neutral, AgX; the legacy grading path is used so all panes share the same exposure and grading).

### Frustum Culling
Each mesh has a bounding sphere computed from its vertices. Before drawing, the sphere (transformed to world space) is tested against the 6 frustum planes extracted from the view-projection matrix. Meshes outside the frustum are skipped entirely.

**Optimization:** Frustum sphere results are cached. Vegetation chunks (with `Chunk_` prefix) are fast-skipped if culled.

### Level of Detail (LOD)

**Procedural Mesh LOD (`MeshLod`):**
- Uses `Projection.EstimateProjectedRadiusPx()` to determine screen-space size
- Default surface size: 1920 x 1080
- Adjusts tessellation for Sphere, Cylinder, and Cone primitives
- `MeshFilter.Mesh` is upgraded in-place when the projected size increases

**Terrain LOD:**
- Per-chunk, up to 3 mesh levels (LOD 0 = full, LOD 1 = half, LOD 2 = quarter vertex step)
- Selected by camera distance to chunk center; thresholds are **`LodDistanceNearChunks`** and **`LodDistanceMidChunks`** times chunk world size
- Optional **`LodHysteresisWorld`** reduces LOD popping at band boundaries
- **`TerrainStreamer.SyncAll`** runs before LOD so streamed tiles exist for the same frame

**Tree LOD (`TreeLOD`):**
- 4 levels: LOD 0 (full mesh), LOD 1 (medium), LOD 2 (low), LOD 3 (billboard impostor)
- Distance thresholds: configurable per tree (default 15m, 30m, 55m)
- Billboard uses yaw-sliced texture atlas for view-dependent appearance

---

## Texture Units Layout

### Standard Shader
| Unit | Texture Type       |
|------|--------------------|
| 0    | Albedo             |
| 1    | Normal map         |
| 2    | Specular           |
| 3    | Metallic           |
| 4    | Roughness          |
| 5    | Ambient Occlusion  |
| 6    | Emissive           |
| 7-10 | Shadow cascades    |
| 11   | Opacity            |
| 12   | Reflection probe (`uEnvMap`) |
| 13   | Local shadow atlas |
| 14   | Second reflection probe (`uEnvMap2`) |

Deferred lighting: 0-2 G-buffer, 3 depth, 4 SSAO (or GTAO output), 5 local shadow atlas, 6 `uEnvMap2`, 7-10 cascades, 11-13 tiled or **clustered** light buffers (`ClusteredLightSystem` when `clusteredLighting` is on), 14 `uEnvMap`. Every sampler is assigned a unit explicitly — ANGLE rejects programs where a 2D and a cube sampler share a unit.

### Dynamic resolution

`ViewRenderResources.DynamicRes` adjusts the internal render width/height each frame as a factor of `RenderScale` when `dynamicResolution` is enabled. The controller reads the summed GPU pass times from the previous measured frame (`GpuPass.Shadow` through `GpuPass.Ui`, including **Present**) or falls back to CPU frame time when timer queries are unavailable. Min/max scale and target milliseconds come from quality settings (`dynResTargetMs` = 0 derives from VSync/cap). UI, screen-space canvas, and the final present/upscale target stay at the viewport resolution. A single slow frame counts for at most 1.5× the average, and a scale that did not fit is retried only after a pause that doubles each time (240 to 1920 frames), because every change reallocates the render targets.

### Profiling and diagnostics

| System | Where | Notes |
|--------|--------|------|
| **`Profiler`** | Game View HUD, **Window → Profiler** | FPS, frame sections (Render, Scripts, Physics), draw/triangles, GPU memory estimate, script spike list, smoothed allocation rate. |
| **`GpuPassTimers`** | Same panel (GPU section) | `GL_TIME_ELAPSED` rings per `GpuPass` (`Shadow`, `Scene`, `Lighting`, `PlanetGround`, `PlanetTrees`, `PlanetGrass`, `Overlays`, `Atmosphere`, `PlanetWater`, `Post`, `Particles`, `Present`, `Ui`). `Post` covers SSR, volumetric fog and TAA; bloom, DoF and the final effects are in `Present`; AO is in `Lighting`. **Post** in the HUD is **Post + Present** (screen-space chain + tone map/upscale to the framebuffer). Needs desktop GL 3.3+ or GLES with `GL_EXT_disjoint_timer_query` (often missing on ANGLE). Enabled with the profiler in Game View; dynamic resolution also reads timers when on. |
| **`FrameProfile`** | Xbox `player.log`; editor `%LOCALAPPDATA%\GameEngine\Logs\editor-*.log` while **Playing** with profiler open | `GameView` logs `[FrameProfile]` every ~10 s: FPS, render vs output resolution, average and slowest GPU ms per pass, which post effects run, a processor line (speed of a fixed reference loop relative to the best of the session, thread count), CPU ms per slice (scripts, physics, planet plants/streaming, shadows, scene, post, particles, UI, **other** = editor wait/compositor). Includes slowest-frame breakdown, draw calls, GC pause, and model import count. |
| **`GlDebug` groups** | RenderDoc / ANGLE captures | Pass labels (`SSR / Volumetric Fog / TAA`, `Particles`, etc.). |

### Terrain Shader
| Unit   | Texture Type                |
|--------|-----------------------------|
| 0      | Splatmap 0 (layers 0-3)    |
| 1      | Splatmap 1 (layers 4-7)    |
| 2      | Shadow map                  |
| 4-11   | Layer albedo textures (0-7) |

---

## Rendering Optimizations

| Optimization | Description |
|--------------|-------------|
| **GameObject culling** | Disabled GameObjects (`Enabled = false`) and their entire subtree are skipped early in all render traversals — `GatherDrawItems`, `RenderShadowNode`, `RenderParticlesRecursive`, `RenderWaterRecursive`, and Canvas `GatherElements`. This is a simple `if (!go.Enabled) return;` check before any matrix or material work. |
| **Frustum culling** | Bounding sphere test against 6 frustum planes |
| **Thread-static buffers** | Reuse draw-item buffers to reduce GC pressure |
| **Terrain batching** | Group chunks by terrain, bind splatmaps once per terrain |
| **Vegetation fast-skip** | Skip culled vegetation chunks by `Chunk_` prefix check |
| **LOD** | Per-mesh procedural LOD, per-chunk terrain LOD, per-tree billboard LOD |
| **Lazy upload** | Meshes and textures are uploaded to GPU on first use |
| **Dirty tracking** | Only re-upload modified meshes (terrain edits, splatmap changes) |
| **Splatmap versioning** | Per-context version counter avoids redundant GPU uploads |
| **Index tracking** | MeshRenderer/MeshFilter pairing via index for fast component lookup |
| **UI batching** | CanvasRenderer merges consecutive quads sharing a texture into single draw calls |
| **Shader prewarm** | `ShaderPrewarmList` + `ShaderPrewarmScheduler` compile likely programs after load within a per-frame budget |
| **Dynamic resolution** | Lowers render scale when GPU frame time exceeds the tier budget (timer-sum driven) |
| **Clustered lights** | Single 3D grid upload replaces per-tile light lists for many point/spot lights |
| **Vegetation buffer orphaning** | `PlanetGpuGrass`, `PlanetGpuTrees`, and `PlanetScatterRenderer` call `glBufferData(null)` before stream uploads to avoid CPU stalls waiting on the GPU. Compiled out on Xbox UWP |
| **Planet culling** | `PlanetVisibility`: planet terrain and water patches are tested against the frustum and the planet's horizon, and terrain is drawn nearest first |
| **Upload staging** | `UploadStaging` reuses one vertex array per thread instead of a large-object array per mesh |

---

## Runtime UI Rendering (CanvasRenderer)

The engine includes a dedicated GPU-accelerated UI rendering pipeline for in-game interfaces. The `CanvasRenderer` draws all active `Canvas` hierarchies after the main 3D scene.

### Render Order

```
1. Shadow pass (depth-only)
2. Opaque pass (MeshRenderers, SkinnedMeshRenderers, Terrain)
3. Transparent pass (Water, Particles except Game View weather overlay, Decals, World-Space Canvases)
4. Volumetric Fog pass (ray-marched scattering — when enabled)
5. Post-processing (Bloom, Fog, Color Grading, Tone Mapping, Vignette, FXAA)
6. Particle pass (Game View / PlayerView: depth-tested world emitters, then weather overlay — full viewport, after post)
7. UI Overlay pass (CanvasRenderer — ScreenSpaceOverlay canvases)
8. Editor overlays (Grid, Gizmos, Collider wireframes)
```

### Architecture

| Component | Role |
|-----------|------|
| `Canvas` | Root component defining render mode, scale mode, and sort order |
| `RectTransform` | Anchor-based 2D layout (relative to parent or canvas root) |
| `UIElement` subclasses | Generate `UIQuad` draw data (position, UV, color, texture) |
| `CanvasRenderer` | Collects quads, batches by texture, uploads to GPU, draws |
| `UIEventSystem` | Per-frame pointer, keyboard, and gamepad UI dispatch |

### Rendering Pipeline

1. **Canvas filtering** — Only canvases where `IsActiveAndEnabled` is `true` are processed. This respects both the Canvas component's own `Enabled` flag and the owning GameObject's `IsActiveInHierarchy`.
2. **Canvas traversal** — Canvases are sorted by `SortOrder` (ascending). Each is traversed depth-first. During traversal, disabled GameObjects (`Enabled = false`) and their entire subtree are skipped, so disabling a UI panel hides all its children automatically.
3. **Quad collection** — Each `UIElement` emits `UIDrawData` (array of `UIQuad` structs) given its computed rect.
4. **Texture batching** — Consecutive quads sharing a texture handle + shader type are merged into a single draw batch.
5. **GPU upload** — Vertices (pos2 + uv2 + color4 = 32 bytes each) and indices are streamed to dynamic VBO/EBO.
6. **Draw calls** — Each batch binds its texture and issues one `glDrawElements` call.

### Shaders

| Shader | Purpose |
|--------|---------|
| `UIVert` | Vertex shader — transforms canvas-space positions by an orthographic or world-space MVP matrix |
| `UIFrag` | Fragment shader — samples texture and multiplies by vertex color |
| `UITextFrag` | Fragment shader — SDF text rendering with alpha-tested font atlas |

### World-Space Canvases

World-space canvases are rendered during the transparent pass. The canvas rect is mapped to a billboard in 3D space using the GameObject's transform. Canvas pixels are scaled to world units via `WorldSizeX`/`WorldSizeY`.

### Screen-Space Scaling

The `CanvasScaleMode.ScaleWithScreenSize` mode computes a scale factor from the viewport vs. reference resolution using a logarithmic blend between width and height matching (controlled by `MatchWidthOrHeight`). This ensures UI elements look consistent across different screen sizes.

---

## Planet Atmosphere and Clouds (Skybox-Decoupled)

Planet atmosphere rendering is now an isolated path and does not depend on `Skybox` runtime values.

- **Planet data source:** `PlanetTerrain` + `PlanetAtmosphere` component state
- **Resolver:** `SceneRenderer.ResolvePlanetAtmosphere(...)` produces per-planet render params
- **Terrain pass:** `PlanetTerrainFrag` applies atmosphere blend on top of biome lighting (radial slope for cave-wall rock texturing) and uses **`GL_TEXTURE_2D_ARRAY`** + **4-cascade CSM shadows** in **9 texture units** (`0, 1, 2, 3, 4, 7, 8, 9, 10`; 8 units on Xbox without dig atlas): `uBiomeTexArray` (unit 0, 8 top biome layers), `uUnderTexArray` (unit 1, 4 under/cliff layers), **splat atlases** (`uPlanetSplat0/1`, units 2–3), **dig atlas** (`uPlanetDigAtlas`, unit 4), and **4-cascade CSM** (`uShadowMap`, `uShadowMapC1..C3`, units 7–10 via `Common/Shadows.glsl` `SampleShadowCascaded`). While a graph bake is still pending and only a scratch cubemap exists, splat atlases are skipped (`uUsePlanetSplat = 0`) and per-vertex biome blend weights from mesh generation are used instead — so the first dig cannot flatten the planet to a single dirt layer. **Triplanar albedo** blends projection axes by slope: flat ground uses **radial** axes (stable at cube-face poles); steep faces use the **surface normal** so top-layer textures do not smear along cliff walls. Below the crust, atmosphere tint is skipped; inward cave faces keep biome under-color; cavity AO darkens ceilings and enclosed walls. **Weather overlays** (`uWetness` / `uSnowCoverage` / `uWeatherEnabled`) tint and add puddle spec / light snow on the **lit texel** — they never replace grass with a flat color. Wetness is resolved every frame in `SceneRenderer.ResolveWeatherOverlays` (including live `RainIntensity`, not only held `Wetness`). Puddles use tangent-space **FBM** (`wetFbm`) at meter scale — not per-pixel hash noise — with `groundFlat = smoothstep(0.18, 0.58, slope)` so planet mesh normals still receive wet sheen. Pooled water adds spec/Fresnel and a simple sky reflection from `uAtmoHorizonTint` / `uAtmoZenithTint`. On OpenGL ES / ANGLE, avoid GLSL identifiers named `flat` (reserved); the terrain shader uses `groundFlat` instead. Overlays are off while any player is planet-submerged. Missing biome slots default to solid white in `uBiomeTexArray` / `uUnderTexArray` so unused layers never sample garbage
- **Crust-band rendering:** when `CameraBelowCrust` or the camera is clearly inside the planet, backface culling may be disabled for cave interiors; on the outer crust, terrain chunks are frustum-culled like other meshes
- **Planet shadows:** renderable planet leaf meshes are drawn in the shadow depth pass (`RenderPlanetLeafShadows`) unless `SkipPlanetLeafShadows` is set (Scene View during Play; Xbox UWP also skips leaf redraw on far CSM cascades). Crust-band `GeneratedCaveMesh` draws in the shadow pass only when `CameraBelowCrust`
- **Atmosphere/cloud proxy:** when no dedicated atmosphere shell mesh exists, the renderer does **not** fall back to drawing all terrain leaves as a cloud shell (removed — that duplicated a full planet draw)
- **Planet water pass:** `PlanetWaterVert` / `PlanetWaterFrag` — three Gerstner swells + procedural ripples/foam/ggx glint on open water; slot **6** lava uses Voronoi basalt, blackbody emission, and thermal heave; flat `vBodyIdx` prevents river/ocean seam lava artifacts. Per-body tint arrays; `PlanetTerrain` water/underwater inspector fields map to shader uniforms in `SceneRenderer.RenderPlanetWater`. **Always prefers** `QuadNode.GeneratedWaterMesh` patches (same LOD grid as terrain, shoreline on the visible edge). The uniform `PlanetWater` orbit shell is a **far-orbit silhouette only** (no chunk patches, camera farther than ~1.6× radius, not inside crust) — it is not a fallback that floods grassland. Rendered **after** planet atmosphere and clouds so haze does not cover the surface. Double-sided, alpha blend, `DepthFunc.Lequal`, **depth write off**, reduced wave amplitude when near the crust. Standalone `PlayerView` compiles the same planet terrain / atmosphere / cloud / water shaders and calls `RefreshLodAroundCamera` plus these passes (the old player only drew heightmap terrain + planar water).
- **Sky and haze:** `PlanetAtmosphere.frag.glsl` integrates single scattering along the view ray with an analytic air mass toward the sun, so there is no inner loop or lookup texture. It works from the ground to orbit, by day, twilight and night. `PlanetAtmosphere.SampleCount` sets the steps, limited to 4 / 6 / 8 / 12 at Low / Medium / High / Ultra and Custom.
- **Cloud noise:** `CloudNoiseTexture` holds the cloud noise lattice as a tiling 64³ texture (unit 0).
- **Atmosphere pass extras:** `PlanetAtmosphere.frag.glsl` can render compiled **aurora** curtain ribbons on the nightside polar cap (from `Aurora` biome nodes)
- **Rings pass:** `SceneRenderer.RenderPlanetRings` draws `PlanetRings.vert/frag.glsl` immediately after atmosphere (alpha blend, depth write off) using ring radii/tilt/color from graph compile → `PlanetAtmosphere` ring properties (`EnableRings`, `RingInnerRadiusMul`, etc.)
- **Cloud pass:** `PlanetCloudsFrag` is rendered as a dedicated planet pass
- **Prop lighting fill:** when the camera is inside a planet atmosphere shell, Standard and deferred shaders set `uHasPlanetFill` / `uPlanetCenter` so placed props get the same radial sky-fill Lambert term as terrain (fixes props and campfires reading nearly black beside the ground)
- **Planet point lights:** terrain pass binds up to four nearest enabled point lights (`BindNearestPointLights`) for campfires and local lamps on the crust
- **Deferred + planet draw order:** opaque props and streamed landmarks go through `RenderGBufferPass`. Planet crust that resolves deferred (`GBUFFER_PASS`, Linear Auto on desktop; Xbox Auto crust also writes the G-buffer) is drawn with the G-buffer. Vegetation stays a forward overlay inside `RenderForwardOverlays` **before** transparents (`drawWorldBeforeTransparency` → `RenderPlanetSurface`), then atmosphere/clouds/water via `RenderWorldEffects`. There is no second full opaque pass that would overwrite deferred color or stomp scene depth (which would break glass/wall ordering).
- **Automatic Static-Mesh GPU Instancing (`SceneRenderer`):** When `SceneRenderer.EnableAutoInstancing` is enabled (default `true`), repeated opaque static props (non-skinned, non-terrain, non-tree, non-water, no custom `.shader`) sharing the same `(Mesh, Material, Color, DoubleSided, InvertFrontFace)` with count `>= SceneRenderer.AutoInstancingMinBatchSize` (default `4`) are automatically batched into a single `GPUMesh.DrawInstancedMatrices` call (`Standard.vert.glsl` `uInstanced = 2`, full per-instance `mat4` across locations `5–8`) across `RenderGPU` and `RenderGBufferPass`. Uses pooled per-frame scratch lists, a per-`ResourceCache` dynamic instance VBO released in `ResourceCache.FlushAll()` / `Dispose()`, and increments `Profiler.CountBatch()`.
- **2-Tier GPU-instanced planet forests, rocks & grass:** `SceneRenderer.RenderPlanetVegetationAfterTerrain` renders `PlanetWholePlanetForest` (`PlanetForestCanopy.vert/frag.glsl`, 1 static-VBO draw call per planet at all camera altitudes with smooth Tier 1 ↔ Tier 2 crossfade), `PlanetGpuTrees` (`Standard.vert.glsl` `uInstanced = 1` + `GPUMesh.DrawInstanced`, 1 draw call per unique tree mesh/material batch), `PlanetScatterRenderer` (`Standard.vert.glsl` `uInstanced = 1` + `GPUMesh.DrawInstanced` with CPU frustum culling and lifted Xbox cap of 512 / desktop 1024), and `PlanetGpuGrass` (`PlanetGpuGrass.vert/frag.glsl` with smooth `uAltitudeFade` transition band). All four key their GPU VAOs/VBOs per `ResourceCache` for multi-GL-context safety (`SceneView` vs `GameView`) and release them in `ResourceCache.FlushAll()` / `Dispose()`.
- **Runtime snow cover:** `PlanetWeatherController.PublishRuntimeWeather` fills `BiomeWeatherRuntime`; `EffectiveSnowCover` drives terrain `uSnowCoverage` in `ResolveWeatherOverlays` and per-pass `uSnow` on GPU grass, forest canopy, scatter, and instanced trees (`max(local cache, EffectiveSnowCover)`). Restart the editor after shader edits so `PlanetGpuGrass.frag` / `PlanetForestCanopy.frag` reload — flakes can show while `uSnow` stays 0 if the weather controller is disabled or vegetation systems are not in `ActiveSystems`.

`Skybox` still controls only the world background sky pass. Changing `Skybox` values should not change planet terrain/water/cloud shading.

---

## Stabilization Notes

- **World-space transforms:** `PostProcessVolume` box-distance blending, `SceneRenderer.CaptureReflectionProbes`, `MeshLodGroup.UpdateLOD`, `TreeLOD.UpdateLOD`, `PlayerFrameRenderer` primary light setup, and `AudioManager.UpdateListenerTransform` now use `SceneGraphUtil.AccumulateWorld(...)` instead of local-only `TransformUtil.WorldFromTransform(...)` so child GameObjects compute accurate world positions and orientations.
- **Custom `TextureCube` properties & Surface GBuffer `uEnvMap`:** `MaterialBinder.BindProperties` handles `ShaderPropertyType.TextureCube` by assigning a dedicated custom texture unit (`3, 5, 6, 11–14`) bound to a 1×1 black fallback cubemap (`ResourceCache.GetBlackCubemap()`), preventing `samplerCube` / `sampler2D` collisions on unit 0 under OpenGL ES / ANGLE. `SceneRenderer.DrawSurfaceToGBuffer` also binds `uEnvMap` to unit 15 (matching `DrawWithCustomShader` and disjoint from `MaterialBinder` custom units).
- **ES 3.0 depth texture wrap:** `GPUTexture.CreateDepth` and `CreateDepthStencil24` check `IsESContext()` (not only `#if XBOX_UWP`) so `GL_CLAMP_TO_EDGE` is used on any OpenGL ES 3.0 context (including Windows ANGLE), keeping `GL_CLAMP_TO_BORDER` + white border color on desktop GL.
- **G-buffer depth → scene FBO:** `RenderDepthTextureToFramebufferDepth` samples the G-buffer depth texture with color writes masked off and **`DepthFunc.Always`** so the scene framebuffer’s depth buffer is populated for subsequent forward overlays (required for correct wall vs glass depth on deferred paths).
- **GL state restoration:** Fullscreen post/effect passes (`ApplyPostProcessing`, `RenderDepthOfField`, `RenderDepthTextureToFramebufferDepth`, `RenderSSAO`, `RenderSSAOBlur`, `RenderSSR`, `RenderTemporalAA`, `RenderVolumetricFog`) and planet shell passes (`RenderPlanetClouds`, `RenderPlanetAtmosphere`, `RenderPlanetRings`) now restore `EnableCap.CullFace`; `RenderPlanetTerrain` and `RenderPlanetWater` restore `DepthFunction.Less`.
- **Custom-shader shadows:** `RenderForwardOverlays` passes `CascadedShadow` into `customCtx`, and `DrawWithCustomShader` binds `uShadowMapC1..C3` alongside `uShadowMap` in its single-shadow-map fallback to match `BindShadowMapsToShader`.
- **LOD & tiled light efficiency:** `GameRenderPipeline.UpdateLod` skips disabled GameObject subtrees (`!go.Enabled`) in `WalkTerrain`, `WalkTree`, and `WalkMeshLod`. `TiledLightTextureSystem.BuildAndUpload` reuses grow-only CPU scratch buffers and short-circuits when `localOut.Count == 0` (clearing tile metadata once when dirty).
- **Resilient optional shader init:** `ViewRenderResources.CompileBuiltinShaders` compiles optional post/effect shaders (`DepthOfField`, `VolFog`, `Ssao`, `SsaoBlur`, `Ssr`, `TaaResolve`, `TaaResolveMV`, GTAO/Hi-Z/FSR/overlay-velocity variants) with `throwOnInitialError: false` so a single optional shader failure degrades gracefully instead of aborting viewport init. On **Xbox UWP**, when deferred compile is attempted and GBuffer + DeferredLight link, the deferred post stack (SSAO/GTAO, SSR, TAA, VolFog, DepthCopy) is also compiled soft-fail; if core deferred link fails, that post stack is skipped and forward + DoF/VolFog remains. Xbox boot also logs a Phase-0 `[XboxProbe]` of GL limits and dummy G-buffer/HDR completeness. `GameView.OnOpenGlInit` logs initialization exceptions via `Log.Error` in addition to `Debug.WriteLine`.
- **HDR scene FBO diagnostics:** `GPUFramebuffer.SetupHdrColorDepth` logs when RGBA16F is ready or when it falls back to RGBA8 (watch `player.log` on Xbox to confirm HDR bloom/grading).
- **Per-GL-context `ReflectionProbe` cubemaps:** `ReflectionProbe` stores cubemap textures and capture state (`ProbeGpuState`) per `GL` context via `ConditionalWeakTable<GL, ProbeGpuState>` so `SceneView`, `GameView`, and `PlayerView` each capture and sample their own valid cubemap handle instead of sharing a single handle across OpenGL contexts. `ReflectionProbe.GetBestForPosition(worldCam, gl)` also scores probes using world-space transforms (`SceneGraphUtil.AccumulateWorld`).

---

## Interior Lighting, Planetary Volumetric Fog & Spatial Culling

- **Interior & Cave Lighting (`LightProbeVolume`):** Oriented 3D RGBA8 probe grid (respecting full transform rotation on tilted planet surfaces) that bakes upper-hemisphere sky visibility against `CollisionWorld` and `PlanetTerrain.TrySampleWorldDensity`, plus subtle bounce from nearby local lights. Persisted via compact Base64 (`BakedDataBase64`) with a live **Bake Light Probes** Inspector button (`BuildInspector`). In `DeferredLighting.frag.glsl` the baked grid is reduced to 2×2×2 corner probes (`uLightProbeCells[8]`) and blended per-pixel, because the pass already uses all 16 fragment samplers GLES 3.0 / ANGLE allows; the full grid is sampled trilinearly per-object on forward `Standard` and `PlanetTerrain` draws. Also includes an amortized camera-following cave occlusion mode (`LightProbeVolume.AutoPlanetCaveOcclusion`) that automatically darkens planet caves without manual volume placement.
- **Forward Planet Multi-Light Support (`PlanetTerrain.frag.glsl`):** Forward planet terrain and caves now support `ClusteredLightSystem` (unit 11) when clustered lighting is enabled, and fall back to up to 8 nearest point and spot lights (`uPlanetFwdPosRange` / `Color` / `DirType` / `Cone`) when clustered lighting is off, closing the old 4-point-light UBO cap.
- **Spherical Volumetric Fog & Local `FogVolume`:** `VolumetricFog.frag.glsl` supports spherical radial altitude (`uFogPlanetCenter`, `uFogPlanetRadius`) on planets and evaluates up to 8 oriented Box/Sphere `FogVolume` components inside the shadowed raymarch pass—even when global `VolumetricFogEnabled` is off (wired in `GameRenderPipeline`, `PlayerFrameRenderer`, and `SceneView`). `PlanetWeatherController.DriveVolumetricFog` provides an opt-in switch to let planet weather drive volumetric fog & sun shafts.
- **Static Spatial Frustum Culling (`StaticRenderBvh`):** `SceneRenderer.GatherSceneDrawItems` builds a per-frame BVH when a scene reaches 64+ renderables (reused across deferred G-buffer and forward overlay passes in the same frame, preserving exact linear scene order and shifting on `FloatingOrigin.OriginRebased`), falling back directly to linear traversal on small scenes.


